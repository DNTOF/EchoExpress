// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoExpress.Api;
using EchoExpress.Services;
using MapGeneration;
using Newtonsoft.Json;
using VoiceChat;
using Player = LabApi.Features.Wrappers.Player;
using Room = LabApi.Features.Wrappers.Room;

namespace EchoExpress;

/// <summary>
/// 独立语音录音取证模块（按说话人分轨 + 原子打包 zip + speakers.json v2 索引）。
/// </summary>
public static class VoiceRecorder
{
    private const int SampleRate = 48000;
    private const int BytesPerSample = 2;
    private const int MaxQueuedFrames = 800;
    private const float BurstGapSeconds = 0.8f;

    private static volatile bool _enabled;
    private static int _maxRounds = 10;
    private static string _dir = "";

    public static bool IsEnabled => _enabled;
    public static string EffectiveDir => _dir;

    private static string _currentRoundBase = "";
    public static string CurrentRoundBase => Volatile.Read(ref _currentRoundBase);

    private static int _roundNumber;
    private static DateTime _roundStart;
    private static string _baseName = "";

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private static double Now => Clock.Elapsed.TotalSeconds;
    private static double _roundStartTime;
    private static long _cumulativeSamples;
    private static readonly Dictionary<string, long> TrackSamples = new(StringComparer.Ordinal);

    private static BlockingCollection<object>? _queue;
    private static Thread? _writer;
    private static long _droppedFrames;
    private static double _lastDropWarn;

    private static StringBuilder? _timeline;
    private static SpeakerTimelineBuilder? _speakerTimeline;
    private static readonly object StateLock = new object();
    private static readonly object FinalizeTaskLock = new object();
    private static Task _finalizeTask = Task.CompletedTask;

    public static Action<string>? OnZipFinalized;
    public static Action<string>? OnRoundFinalized;
    public static Action<string, string?>? OnRoundFinalizedWithZip;

    private static readonly Dictionary<uint, (double StartTime, long StartSample)> OpenBursts = new();
    private static readonly Dictionary<uint, double> LastPacket = new();
    private static readonly Dictionary<uint, (string Name, string UserId, string Role, byte Channel, string TrackId)> BurstMeta = new();
    private static readonly Dictionary<string, TrackSpeakerInfo> TrackMeta = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingTracks = new(StringComparer.Ordinal);

    private static WriterResult? _writerResult;

    private sealed class TrackSpeakerInfo
    {
        public int PlayerId;
        public string UserId = "";
        public string Nickname = "";
    }

    private sealed class WriterResult
    {
        public readonly List<PlayerTrack> Tracks = new();
    }

    private struct VoiceFrame
    {
        public float[] Data;
        public int Count;
        public string TrackId;
    }

    private struct VoiceOpenTrack
    {
        public string TrackId;
    }

    private sealed class PlayerTrack
    {
        public string TrackId = "";
        public string FilePath = "";
        public BinaryWriter? Writer;
        public long SamplesWritten;
    }

    public static void Configure(bool enabled, int maxRounds, string? dir)
    {
        string resolvedDir = string.IsNullOrWhiteSpace(dir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SCP Secret Laboratory",
                "EchoExpress",
                "VoiceRecords")
            : dir!.Trim();

        lock (StateLock)
        {
            _enabled = enabled;
            _maxRounds = maxRounds;
            _dir = resolvedDir;
        }
    }

    /// <summary>运行时切换录音开关（关闭时安全收尾当前回合；开启时将在下回合生效或在回合进行中由调用方决定）。</summary>
    public static void SetEnabled(bool enabled)
    {
        bool prev = _enabled;
        _enabled = enabled;
        if (prev && !enabled)
            EndRound(waitFinalize: false);
    }

    public static void BeginRound()
    {
        if (!_enabled) return;

        EndRound();

        string roundDir;
        lock (StateLock)
            roundDir = _dir;

        try { Directory.CreateDirectory(roundDir); }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 无法创建录音目录 {roundDir}: {ex.Message}，本局录音已跳过");
            return;
        }

        string roundBase;
        Thread? writerToStart = null;
        lock (StateLock)
        {
            if (!_enabled) return;

            _roundNumber++;
            _roundStart = DateTime.Now;
            _roundStartTime = Now;
            _baseName = $"voice_round_{_roundNumber}_{_roundStart:yyyyMMdd_HHmmss}";
            roundBase = _baseName;
            roundDir = _dir;

            try
            {
                _timeline = new StringBuilder();
                _speakerTimeline = new SpeakerTimelineBuilder();
                AppendTimelineHeader();
                AppendTimeline("回合开始");
                _queue = new BlockingCollection<object>(MaxQueuedFrames);
                _droppedFrames = 0;
                _cumulativeSamples = 0;
                TrackSamples.Clear();
                PendingTracks.Clear();
                TrackMeta.Clear();

                var result = new WriterResult();
                _writerResult = result;
                var queue = _queue;
                writerToStart = new Thread(() => WriterLoop(queue, result, roundDir, roundBase))
                {
                    IsBackground = true,
                    Name = "EchoExpress-VoiceRecorder",
                };
                _writer = writerToStart;
                Volatile.Write(ref _currentRoundBase, roundBase);
            }
            catch (Exception ex)
            {
                VoiceLog.Error($"[EchoExpress] 录音初始化失败，本局录音已跳过: {ex.Message}");
                Volatile.Write(ref _currentRoundBase, "");
                try { _queue?.Dispose(); } catch { }
                _queue = null;
                _writer = null;
                _writerResult = null;
                _timeline = null;
                _speakerTimeline = null;
                return;
            }
        }

        try
        {
            writerToStart.Start();
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 录音写盘线程启动失败，本局录音已跳过: {ex.Message}");
            lock (StateLock)
            {
                Volatile.Write(ref _currentRoundBase, "");
                try { _queue?.Dispose(); } catch { }
                _queue = null;
                _writer = null;
                _writerResult = null;
                _timeline = null;
                _speakerTimeline = null;
            }
            return;
        }

        EchoExpressApi.RaiseRecordingRoundStarted(roundBase, roundDir);
        VoiceLog.Info($"[EchoExpress] 本局语音录音开始: {roundBase}（目录: {roundDir}，按玩家分轨）");
    }

    public static void EndRound(bool waitFinalize = false)
    {
        BlockingCollection<object>? queue;
        Thread? writer;
        WriterResult? writerResult;
        StringBuilder? timeline;
        Dictionary<string, TrackSpeakerInfo>? trackMetaSnapshot = null;
        SpeakerTimelineBuilder? speakerTimeline = null;
        string roundDir;
        string baseName;
        int roundNumber;
        DateTime roundStart;
        double roundStartTime;
        int maxRounds;
        long durationMs = 0;

        lock (StateLock)
        {
            if (_queue == null && _timeline == null)
            {
                queue = null;
                writer = null;
                writerResult = null;
                timeline = null;
                roundDir = "";
                baseName = "";
                roundNumber = 0;
                roundStart = default;
                roundStartTime = 0.0;
                maxRounds = 0;
            }
            else
            {
                roundDir = _dir;
                baseName = _baseName;
                roundNumber = _roundNumber;
                roundStart = _roundStart;
                roundStartTime = _roundStartTime;
                maxRounds = _maxRounds;
                queue = _queue;
                writer = _writer;
                writerResult = _writerResult;
                timeline = _timeline;
                speakerTimeline = _speakerTimeline;

                try
                {
                    double endNow = Now;
                    double endNowMs = Math.Max(0.0, (endNow - _roundStartTime) * 1000.0);
                    durationMs = (long)Math.Round(endNowMs, MidpointRounding.AwayFromZero);

                    foreach (uint netId in new List<uint>(OpenBursts.Keys))
                        CloseBurst(netId, endNow);
                    _speakerTimeline?.CloseAll(endNowMs);

                    long roundEndSample = _cumulativeSamples;
                    AppendTimeline("回合结束",
                        $"内容时长={roundEndSample / (double)SampleRate:F3}s 丢帧={Interlocked.Read(ref _droppedFrames)} 终点采样={roundEndSample}");

                    trackMetaSnapshot = new Dictionary<string, TrackSpeakerInfo>(TrackMeta.Count, StringComparer.Ordinal);
                    foreach (var kv in TrackMeta)
                    {
                        trackMetaSnapshot[kv.Key] = new TrackSpeakerInfo
                        {
                            PlayerId = kv.Value.PlayerId,
                            UserId = kv.Value.UserId,
                            Nickname = kv.Value.Nickname,
                        };
                    }
                }
                catch (Exception ex)
                {
                    VoiceLog.Error($"[EchoExpress] 录音收尾状态快照异常（{baseName}）: {ex.Message}");
                }
                finally
                {
                    OpenBursts.Clear();
                    LastPacket.Clear();
                    BurstMeta.Clear();
                    TrackSamples.Clear();
                    PendingTracks.Clear();
                    TrackMeta.Clear();
                    _queue = null;
                    _writer = null;
                    _writerResult = null;
                    _timeline = null;
                    _speakerTimeline = null;
                }
            }
        }

        if (queue == null && timeline == null)
        {
            if (waitFinalize)
                WaitPendingFinalize();
            return;
        }

        List<PlayerTrack>? tracks = null;
        string? timelineText = null;
        try
        {
            queue?.CompleteAdding();
            bool joined = writer?.Join(waitFinalize ? 15000 : 3000) ?? true;
            if (!joined)
            {
                Interlocked.CompareExchange(ref _currentRoundBase, "", baseName);
                VoiceLog.Error(
                    $"[EchoExpress] 录音写盘线程未及时退出，本局 {baseName} 不定稿（散件保留在录音目录）");
                return;
            }

            try { queue?.Dispose(); } catch { }

            tracks = writerResult?.Tracks ?? new List<PlayerTrack>();
            foreach (var t in tracks)
                AppendTimelineTo(timeline, roundStartTime, "音轨归档",
                    $"{t.TrackId}\t{Path.GetFileName(t.FilePath)}\t样本数={t.SamplesWritten}");
            timelineText = timeline?.ToString();
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 录音收尾异常（{baseName}）: {ex.Message}");
        }

        if (waitFinalize)
        {
            WaitPendingFinalize();
            ExecuteFinalizeSafe(tracks, trackMetaSnapshot, speakerTimeline, roundDir, baseName, roundNumber, roundStart, timelineText, durationMs, maxRounds);
        }
        else
        {
            lock (FinalizeTaskLock)
            {
                Task previous = _finalizeTask;
                _finalizeTask = previous.ContinueWith(
                    _ => ExecuteFinalizeSafe(tracks, trackMetaSnapshot, speakerTimeline, roundDir, baseName, roundNumber, roundStart, timelineText, durationMs, maxRounds),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
        }
    }

    private static void WaitPendingFinalize()
    {
        Task pending;
        lock (FinalizeTaskLock)
            pending = _finalizeTask;

        try
        {
            if (!pending.Wait(10000))
                VoiceLog.Warn("[EchoExpress] 等待后台录音定稿任务超时（10s），继续后续清理流程。");
        }
        catch (Exception ex)
        {
            VoiceLog.Warn($"[EchoExpress] 等待后台录音定稿任务时捕获异常: {ex.Message}");
        }
    }

    private static void ExecuteFinalizeSafe(
        List<PlayerTrack>? tracks,
        Dictionary<string, TrackSpeakerInfo>? trackMetaSnapshot,
        SpeakerTimelineBuilder? speakerTimeline,
        string roundDir,
        string baseName,
        int roundNumber,
        DateTime roundStart,
        string? timelineText,
        long durationMs,
        int maxRounds)
    {
        try
        {
            FinalizeRound(tracks, trackMetaSnapshot, speakerTimeline, roundDir, baseName, roundNumber, roundStart, timelineText, durationMs, maxRounds);
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 后台录音定稿任务发生未预期异常（{baseName}）: {ex.Message}");
        }
    }

    private static void FinalizeRound(
        List<PlayerTrack>? tracks,
        Dictionary<string, TrackSpeakerInfo>? trackMetaSnapshot,
        SpeakerTimelineBuilder? speakerTimeline,
        string roundDir,
        string baseName,
        int roundNumber,
        DateTime roundStart,
        string? timelineText,
        long durationMs,
        int maxRounds)
    {
        try
        {
            var finalizedTrackMetas = new List<SpeakerTrackMeta>();
            var existingTrackFiles = new List<string>();
            foreach (var track in tracks ?? Enumerable.Empty<PlayerTrack>())
            {
                PatchAndClose(track);
                if (track.FilePath.Length > 0 && File.Exists(track.FilePath))
                {
                    existingTrackFiles.Add(track.FilePath);
                    long sizeBytes = 0L;
                    string sha256 = "";
                    try
                    {
                        sizeBytes = new FileInfo(track.FilePath).Length;
                        sha256 = ComputeSha256Hex(track.FilePath);
                    }
                    catch (Exception hexEx)
                    {
                        VoiceLog.Warn($"[EchoExpress] 计算录音音轨 sha256 失败（{Path.GetFileName(track.FilePath)}）: {hexEx.Message}");
                    }

                    TrackSpeakerInfo? meta = null;
                    trackMetaSnapshot?.TryGetValue(track.TrackId, out meta);
                    finalizedTrackMetas.Add(new SpeakerTrackMeta(
                        trackId: track.TrackId,
                        playerId: meta?.PlayerId ?? 0,
                        userId: meta?.UserId ?? "",
                        nickname: meta?.Nickname ?? "",
                        file: Path.GetFileName(track.FilePath),
                        samples: track.SamplesWritten,
                        sizeBytes: sizeBytes,
                        sha256: sha256));
                }
            }

            string timelinePath = Path.Combine(roundDir, RecordingFiles.TimelineFileName(baseName));
            if (timelineText != null)
                File.WriteAllText(timelinePath, timelineText, Encoding.UTF8);

            string speakersPath = Path.Combine(roundDir, RecordingFiles.SpeakersFileName(baseName));
            if (speakerTimeline != null)
            {
                string speakersJson = speakerTimeline
                    .ToJObject(durationMs, roundNumber, roundStart, finalizedTrackMetas, baseName)
                    .ToString(Formatting.None);
                File.WriteAllText(speakersPath, speakersJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            var filesToZipAndKeep = new List<string>(existingTrackFiles);
            if (File.Exists(speakersPath)) filesToZipAndKeep.Add(speakersPath);

            var filesToZipAndDelete = new List<string>();
            if (File.Exists(timelinePath)) filesToZipAndDelete.Add(timelinePath);

            string? finalizedZipPath = null;
            if (filesToZipAndDelete.Count > 0 || filesToZipAndKeep.Count > 0)
            {
                string zipPath = Path.Combine(roundDir, RecordingFiles.ZipFileName(baseName));
                string zipTmpPath = zipPath.Substring(0, zipPath.Length - RecordingFiles.ZipSuffix.Length) + RecordingFiles.ZipTempSuffix;
                try { if (File.Exists(zipTmpPath)) File.Delete(zipTmpPath); } catch { }
                using (var zip = ZipFile.Open(zipTmpPath, ZipArchiveMode.Create))
                {
                    foreach (string f in filesToZipAndKeep)
                        zip.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
                    foreach (string f in filesToZipAndDelete)
                        zip.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
                }
                if (File.Exists(zipPath)) File.Delete(zipPath);
                File.Move(zipTmpPath, zipPath);
                finalizedZipPath = zipPath;
                foreach (string f in filesToZipAndDelete)
                {
                    try { File.Delete(f); } catch { }
                }

                try { OnZipFinalized?.Invoke(zipPath); }
                catch (Exception hookEx)
                {
                    VoiceLog.Warn($"[EchoExpress] 录音定稿后回调失败（忽略）: {hookEx.Message}");
                }
            }

            CleanupOldRounds(roundDir, maxRounds);
            VoiceLog.Info($"[EchoExpress] 本局录音已打包: {RecordingFiles.ZipFileName(baseName)}（{existingTrackFiles.Count} 条玩家音轨）");
            try { OnRoundFinalized?.Invoke(baseName); }
            catch (Exception finalizedEx)
            {
                VoiceLog.Warn($"[EchoExpress] 录音定稿收尾回调失败（忽略）: {finalizedEx.Message}");
            }
            try { OnRoundFinalizedWithZip?.Invoke(baseName, finalizedZipPath); }
            catch (Exception finalizedDetailEx)
            {
                VoiceLog.Warn($"[EchoExpress] 录音定稿详情回调失败（忽略）: {finalizedDetailEx.Message}");
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 录音定稿失败（{baseName}）: {ex.Message} —— 散件文件保留在录音目录");
        }
        finally
        {
            Interlocked.CompareExchange(ref _currentRoundBase, "", baseName);
        }
    }

    public static void HandlePcm(uint netId, float[] pcm, int sampleCount,
        string nickname, string userId, string role, byte channel,
        int playerId = 0, Player? player = null)
    {
        if (pcm == null || sampleCount <= 0) return;

        lock (StateLock)
        {
            if (_queue == null) return;

            nickname = CleanField(nickname);
            userId = CleanField(userId);
            role = CleanField(role);

            string trackId = RecordingFiles.FormatTrackId(playerId, netId);
            string trackFileName = RecordingFiles.TrackFileName(_baseName, trackId);

            double now = Now;
            double wallSec = Math.Max(0.0, now - _roundStartTime);

            if (PendingTracks.Add(trackId))
            {
                if (!_queue.TryAdd(new VoiceOpenTrack { TrackId = trackId }))
                {
                    PendingTracks.Remove(trackId);
                    Interlocked.Increment(ref _droppedFrames);
                    WarnDropRateLimited(now);
                    return;
                }
                AppendTimeline("音轨开始", $"{trackId}\t{trackFileName}");
            }

            long startSample = TrackSamples.TryGetValue(trackId, out long cur) ? cur : 0L;

            if (!_queue.TryAdd(new VoiceFrame { Data = pcm, Count = sampleCount, TrackId = trackId }))
            {
                Interlocked.Increment(ref _droppedFrames);
                WarnDropRateLimited(now);
                return;
            }

            TrackSamples[trackId] = startSample + sampleCount;
            _cumulativeSamples += sampleCount;

            if (!TrackMeta.TryGetValue(trackId, out TrackSpeakerInfo? info))
            {
                info = new TrackSpeakerInfo
                {
                    PlayerId = playerId,
                    UserId = userId,
                    Nickname = nickname,
                };
                TrackMeta[trackId] = info;
            }
            else
            {
                if (playerId > 0) info.PlayerId = playerId;
                if (userId.Length > 0) info.UserId = userId;
                if (nickname.Length > 0) info.Nickname = nickname;
            }

            bool continuing = LastPacket.TryGetValue(netId, out double lastPkt) &&
                              now - lastPkt <= BurstGapSeconds;
            if (!continuing)
            {
                CloseBurst(netId, now);
                OpenBursts[netId] = (now, startSample);
                AppendTimeline("说话开始",
                    $"{nickname}\t{userId}\t{role}\t{channel}\t{netId}\t{trackFileName}\t文件采样号={startSample}");
            }
            LastPacket[netId] = now;
            BurstMeta[netId] = (nickname, userId, role, channel, trackId);

            if (_speakerTimeline != null)
            {
                double nowMs = wallSec * 1000.0;
                _speakerTimeline.OnFrame(
                    netId,
                    playerId,
                    nickname,
                    userId,
                    SafeChannelName(channel),
                    nowMs,
                    startSample,
                    sampleCount,
                    player != null ? () => BuildSpeakerSnapshot(player) : null,
                    trackId);
            }
        }
    }

    public static void OnSpeakerGone(uint netId)
    {
        lock (StateLock)
        {
            double now = Now;
            CloseBurst(netId, now);
            LastPacket.Remove(netId);
            if (_speakerTimeline != null)
            {
                double nowMs = Math.Max(0.0, (now - _roundStartTime) * 1000.0);
                _speakerTimeline.OnSpeakerGone(netId, nowMs);
            }
        }
    }

    private static void WarnDropRateLimited(double now)
    {
        if (now - _lastDropWarn > 5f)
        {
            _lastDropWarn = now;
            VoiceLog.Warn($"[EchoExpress] 录音写入队列已满，丢弃音频帧（累计 {_droppedFrames}）——请检查录音目录 {_dir}");
        }
    }

    private static SpeakerSnapshot BuildSpeakerSnapshot(Player player)
    {
        int playerId = 0;
        try { playerId = player.PlayerId; } catch { }

        string userId = "";
        try { userId = player.UserId ?? ""; } catch { }

        string nickname = "";
        try { nickname = player.Nickname ?? ""; } catch { }

        string roleCode = "";
        string roleText = "";
        try
        {
            var r = player.Role;
            roleCode = r.ToString();
            roleText = VoiceLocalization.DataRoleText(roleCode, (int)r);
        }
        catch { }

        string teamCode = "";
        string teamText = "";
        try
        {
            teamCode = player.Team.ToString();
            teamText = VoiceLocalization.TeamText(teamCode);
        }
        catch { }

        string zoneCode = "";
        string roomCode = "";
        Room? resolvedRoom = null;
        try { resolvedRoom = player.Room; } catch { }
        if (resolvedRoom == null)
        {
            try
            {
                if (player.IsAlive && Room.TryGetRoomAtPosition(player.Position, out Room? atPos))
                    resolvedRoom = atPos;
            }
            catch { }
        }
        try
        {
            var z = player.Zone;
            if (z == FacilityZone.None && resolvedRoom != null)
                z = resolvedRoom.Zone;
            zoneCode = z.ToString();
        }
        catch
        {
            try { zoneCode = resolvedRoom?.Zone.ToString() ?? ""; } catch { }
        }

        try { roomCode = resolvedRoom?.Name.ToString() ?? ""; } catch { }

        string zoneText = VoiceLocalization.ZoneText(zoneCode);
        string roomText = VoiceLocalization.RoomText(roomCode);

        float health = 0f;
        try { health = player.Health; } catch { }

        var items = new List<SpeakerItem>();
        try
        {
            var rawItems = player.Items;
            if (rawItems != null)
            {
                foreach (var it in rawItems)
                {
                    if (it == null) continue;
                    try
                    {
                        string itemCode = it.Type.ToString();
                        string itemText = VoiceLocalization.ItemText(itemCode);
                        int serial = it.Serial;
                        items.Add(new SpeakerItem(itemCode, itemText, serial));
                    }
                    catch { }
                }
            }
        }
        catch { }

        return new SpeakerSnapshot(
            playerId,
            userId,
            nickname,
            roleCode,
            roleText,
            teamCode,
            teamText,
            zoneCode,
            zoneText,
            roomCode,
            roomText,
            health,
            items);
    }

    private static void CloseBurst(uint netId, double now)
    {
        if (OpenBursts.TryGetValue(netId, out var burst))
        {
            if (BurstMeta.TryGetValue(netId, out var meta))
            {
                long trackEnd = TrackSamples.TryGetValue(meta.TrackId, out long te) ? te : burst.StartSample;
                AppendTimeline("说话结束",
                    $"{meta.Name}\t{meta.UserId}\t{meta.Role}\t{meta.Channel}\t{netId}\t" +
                    $"时长={now - burst.StartTime:F3}s 文件起点采样={burst.StartSample} 文件终点采样={trackEnd}");
            }
            OpenBursts.Remove(netId);
        }
        BurstMeta.Remove(netId);
    }

    private static void OpenTrack(string trackId, Dictionary<string, PlayerTrack> trackMap, string roundDir, string roundBase)
    {
        if (trackMap.ContainsKey(trackId))
            return;

        PlayerTrack? track = null;
        FileStream? stream = null;
        try
        {
            string fileName = RecordingFiles.TrackFileName(roundBase, trackId);
            track = new PlayerTrack
            {
                TrackId = trackId,
                FilePath = Path.Combine(roundDir, fileName),
            };
            stream = new FileStream(track.FilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            track.Writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false);
            stream = null;
            WriteWavHeader(track.Writer);
            trackMap[trackId] = track;
            VoiceLog.Debug($"[EchoExpress] 录音玩家音轨 {trackId} 已创建");
        }
        catch (Exception ex)
        {
            try { track?.Writer?.Dispose(); } catch { }
            try { stream?.Dispose(); } catch { }
            VoiceLog.Error($"[EchoExpress] 录音玩家音轨 {trackId} 创建失败: {ex.Message}");
        }
    }

    private static string CleanField(string? s) => SpeakerTimelineBuilder.CleanField(s);

    private static string SafeChannelName(byte channel)
    {
        try
        {
            string name = ((VoiceChatChannel)channel).ToString();
            if (!string.IsNullOrEmpty(name) && name.All(char.IsLetterOrDigit))
                return name;
        }
        catch { }
        return "Ch" + channel;
    }

    private static void WriterLoop(
        BlockingCollection<object> queue,
        WriterResult result,
        string roundDir,
        string roundBase)
    {
        var trackMap = new Dictionary<string, PlayerTrack>(StringComparer.Ordinal);

        try
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                if (item is VoiceOpenTrack open)
                    OpenTrack(open.TrackId, trackMap, roundDir, roundBase);
                else if (item is VoiceFrame frame)
                    WritePcm(frame, trackMap);
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] 录音写盘线程异常终止: {ex.Message}");
        }
        finally
        {
            result.Tracks.AddRange(trackMap.Values);
        }
    }

    private static void WritePcm(VoiceFrame frame, Dictionary<string, PlayerTrack> trackMap)
    {
        if (!trackMap.TryGetValue(frame.TrackId, out var track) || track.Writer == null || frame.Count <= 0)
        {
            if (frame.Count > 0)
                Interlocked.Increment(ref _droppedFrames);
            return;
        }

        int n = Math.Min(frame.Count, frame.Data.Length);
        for (int i = 0; i < n; i++)
        {
            float v = frame.Data[i] * 32767f;
            short s = (short)Math.Max(-32768, Math.Min(32767, v));
            track.Writer.Write(s);
        }
        track.SamplesWritten += n;
    }

    private static void WriteWavHeader(BinaryWriter w)
    {
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(0u);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16u);
        w.Write((ushort)1);
        w.Write((ushort)1);
        w.Write(SampleRate);
        w.Write(SampleRate * BytesPerSample);
        w.Write((ushort)BytesPerSample);
        w.Write((ushort)(BytesPerSample * 8));
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(0u);
        w.Flush();
    }

    private static void PatchAndClose(PlayerTrack track)
    {
        var w = track.Writer;
        if (w == null) return;
        try
        {
            long dataBytesLong = track.SamplesWritten * BytesPerSample;
            uint dataBytes = dataBytesLong >= uint.MaxValue ? uint.MaxValue : (uint)dataBytesLong;
            uint riffSize = dataBytesLong >= uint.MaxValue - 36L ? uint.MaxValue : (uint)(36L + dataBytesLong);
            w.Seek(4, SeekOrigin.Begin);
            w.Write(riffSize);
            w.Seek(40, SeekOrigin.Begin);
            w.Write(dataBytes);
            w.Flush();
        }
        finally
        {
            w.Close();
            track.Writer = null;
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(fs);
        var sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
            sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static void AppendTimelineHeader()
    {
        _timeline!.AppendLine("# EchoExpress 语音时间轴（v1.0.0）");
        _timeline.AppendLine($"# 局号: {_roundNumber}  回合开始: {_roundStart:yyyy-MM-dd HH:mm:ss.fff}  采样率: {SampleRate}Hz");
        _timeline.AppendLine("# 列: 回合内秒\t绝对时间\t事件\t昵称\tsteamid\t角色\t频道\tnetid\t音轨文件\t详情");
        _timeline.AppendLine("# 对齐: 文件采样号 = 该说话人音轨 WAV 文件内采样偏移（字节偏移 = 44 + 文件采样号 × 2，连续拼接）");
        _timeline.AppendLine("# 分轨: 每位说话人独立一个 48kHz/16bit/单声道 WAV（<局名>.player_<track_id>.wav），跨频道共用同一音轨");
    }

    private static void AppendTimeline(string evt, string detail = "")
    {
        AppendTimelineTo(_timeline, _roundStartTime, evt, detail);
    }

    private static void AppendTimelineTo(StringBuilder? timeline, double roundStartTime, string evt, string detail = "")
    {
        if (timeline == null) return;
        string t = (Now - roundStartTime).ToString("F3", CultureInfo.InvariantCulture);
        timeline.Append(t).Append('\t').Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append('\t')
                .Append(VoiceLogSanitizer.SanitizeLine(evt));
        if (detail.Length > 0)
            timeline.Append('\t').Append(VoiceLogSanitizer.SanitizeLine(detail, preserveTab: true));
        timeline.AppendLine();
    }

    private static void CleanupOldRounds(string roundDir, int maxRounds)
    {
        if (maxRounds <= 0) return;
        try
        {
            string[] files = Directory.GetFiles(roundDir, "voice_round_*");
            var entries = files.Select(f => (Path: f, LastWriteUtc: File.GetLastWriteTimeUtc(f)));
            foreach (string f in RecordingFiles.SelectExpiredFiles(entries, maxRounds))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Debug($"[EchoExpress] 录音旧局清理失败（忽略）: {ex.Message}");
        }
    }
}
