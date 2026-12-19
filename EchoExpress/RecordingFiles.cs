// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace EchoExpress;

/// <summary>
/// 语音录音文件名与保留分组纯逻辑辅助（仅依赖 BCL）。
///
/// 一局录音在同一目录下可能产出以下同组文件（共享基础名 &lt;base&gt; = voice_round_&lt;n&gt;_&lt;yyyyMMdd_HHmmss&gt;）：
///   - &lt;base&gt;.zip                       取证归档包（含全部玩家音轨 WAV、timeline.log 与 speakers.json）
///   - &lt;base&gt;.zip.sldtmp                zip 打包临时文件（写完后原子改名为 .zip）
///   - &lt;base&gt;.player_&lt;track_id&gt;.wav     按说话人分轨的 48 kHz / 16-bit / 单声道原始语音 WAV
///   - &lt;base&gt;.speakers.json             说话人分段、音轨索引与状态快照 sidecar（v2）
///   - &lt;base&gt;.timeline.log              散件时间轴（定稿打包前/失败兜底时存在，打包成功后删除散件）
///   - &lt;base&gt;.&lt;Channel&gt;.wav             旧版 2.6.3 遗留频道分轨 WAV（保留分组仍可识别清理）
/// </summary>
public static class RecordingFiles
{
    public const string VoiceRoundPrefix = "voice_round_";
    public const string ReplayRoundPrefix = "replay_round_";

    public const string ZipSuffix = ".zip";
    public const string ZipTempSuffix = ".zip.sldtmp";
    public const string TimelineSuffix = ".timeline.log";
    public const string SpeakersSuffix = ".speakers.json";
    public const string WavSuffix = ".wav";

    public const string PlayerTrackSegmentPrefix = ".player_";
    public const string MixDownloadSuffix = ".mix.wav";

    private static readonly Regex TrackIdRegex = new Regex(
        @"\A(p[0-9]{1,9}|n[0-9]{1,10})\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidTrackId(string? trackId) =>
        !string.IsNullOrEmpty(trackId) && TrackIdRegex.IsMatch(trackId!);

    public static string FormatTrackId(int playerId, uint netId) =>
        playerId > 0 && playerId <= 999999999
            ? "p" + playerId.ToString(CultureInfo.InvariantCulture)
            : "n" + netId.ToString(CultureInfo.InvariantCulture);

    public static string TrackFileName(string roundBase, string trackId) =>
        (roundBase ?? "") + PlayerTrackSegmentPrefix + (trackId ?? "") + WavSuffix;

    public static string MixDownloadFileName(string roundBase) =>
        (roundBase ?? "") + MixDownloadSuffix;

    public static string SpeakersFileName(string roundBase) => (roundBase ?? "") + SpeakersSuffix;

    public static string ZipFileName(string roundBase) => (roundBase ?? "") + ZipSuffix;

    public static string TimelineFileName(string roundBase) => (roundBase ?? "") + TimelineSuffix;

    public static bool TryParsePlayerTrackFileName(string? fileName, out string roundBase, out string trackId)
    {
        roundBase = "";
        trackId = "";

        string name = ExtractFileName(fileName);
        if (!EndsWithIgnoreCase(name, WavSuffix))
            return false;

        string stem = name.Substring(0, name.Length - WavSuffix.Length);
        int dot = stem.LastIndexOf('.');
        if (dot <= 0)
            return false;

        string segment = stem.Substring(dot + 1);
        const string prefix = "player_";
        if (segment.Length <= prefix.Length || !segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string candidateTrackId = segment.Substring(prefix.Length).ToLowerInvariant();
        if (!IsValidTrackId(candidateTrackId))
            return false;

        roundBase = stem.Substring(0, dot);
        trackId = candidateTrackId;
        return roundBase.Length > 0;
    }

    public static string RoundBaseOf(string? fileName)
    {
        string name = ExtractFileName(fileName);
        if (name.Length == 0)
            return "";

        if (EndsWithIgnoreCase(name, TimelineSuffix))
            return name.Substring(0, name.Length - TimelineSuffix.Length);
        if (EndsWithIgnoreCase(name, SpeakersSuffix))
            return name.Substring(0, name.Length - SpeakersSuffix.Length);
        if (EndsWithIgnoreCase(name, ZipSuffix))
            return name.Substring(0, name.Length - ZipSuffix.Length);
        if (EndsWithIgnoreCase(name, ZipTempSuffix))
            return name.Substring(0, name.Length - ZipTempSuffix.Length);

        if (EndsWithIgnoreCase(name, WavSuffix))
        {
            string stem = name.Substring(0, name.Length - WavSuffix.Length);
            int dot = stem.LastIndexOf('.');
            return dot > 0 ? stem.Substring(0, dot) : stem;
        }

        int fallbackDot = name.LastIndexOf('.');
        return fallbackDot > 0 ? name.Substring(0, fallbackDot) : name;
    }

    public static bool IsRecordingFileName(string? fileName)
    {
        string name = ExtractFileName(fileName);
        if (name.Length <= VoiceRoundPrefix.Length)
            return false;
        if (!name.StartsWith(VoiceRoundPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        bool knownSuffix =
            EndsWithIgnoreCase(name, ZipSuffix) ||
            EndsWithIgnoreCase(name, ZipTempSuffix) ||
            EndsWithIgnoreCase(name, TimelineSuffix) ||
            EndsWithIgnoreCase(name, SpeakersSuffix) ||
            EndsWithIgnoreCase(name, WavSuffix);

        if (!knownSuffix)
            return false;

        string roundBase = RoundBaseOf(name);
        return roundBase.Length > VoiceRoundPrefix.Length &&
               roundBase.StartsWith(VoiceRoundPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> SelectExpiredFiles(
        IEnumerable<(string Path, DateTime LastWriteUtc)>? files,
        int maxRounds)
    {
        if (maxRounds <= 0 || files == null)
            return Array.Empty<string>();

        var entries = files.Where(x => !string.IsNullOrWhiteSpace(x.Path)).ToList();
        if (entries.Count == 0)
            return Array.Empty<string>();

        var groups = entries
            .GroupBy(x => RoundBaseOf(x.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Base = g.Key,
                Latest = g.Max(x => x.LastWriteUtc),
                Files = g.Select(x => x.Path).ToList(),
            })
            .OrderByDescending(g => g.Latest)
            .ThenByDescending(g => g.Base, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var toDelete = new List<string>();
        foreach (var old in groups.Skip(maxRounds))
            toDelete.AddRange(old.Files);
        return toDelete;
    }

    private static bool EndsWithIgnoreCase(string value, string suffix) =>
        value.Length > suffix.Length && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static string ExtractFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        string trimmed = path!.Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            return "";
        int slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
    }
}
