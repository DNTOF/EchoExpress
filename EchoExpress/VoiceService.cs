// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using EchoExpress.Api;
using EchoExpress.Services;
using MEC;
using VoiceChat;
using VoiceChat.Networking;
using Player = LabApi.Features.Wrappers.Player;

namespace EchoExpress;

/// <summary>
/// 独立游戏内实时语音转发 WebSocket 服务（零 SLDataAPI 内部依赖）：
///   - GET /ws     → WebSocket 实时语音流（48kHz / float32 / 单声道）
///   - GET /status → JSON 当前活跃说话者列表
/// 鉴权走 <see cref="VoiceAuthPolicy"/>（支持独立 AccessToken 或显式 AllowAnonymous）。
/// </summary>
public static class VoiceService
{
    private const int DefaultMaxClients = 8;
    private const int MaxPendingClients = 8;
    private const float HandshakeTimeoutSec = 10f;
    private const float UnwritableDropSec = 3f;
    private const long MaxMessageBytes = 256 * 1024;
    private const int MaxQueuedPackets = 4096;
    private const int MaxSamplesPerPacket = 48000 * 120 / 1000;

    private static TcpListener? _listener;
    private static CoroutineHandle _coroutine;
    private static volatile bool _running;
    private static VoiceConfig _config = new VoiceConfig();
    private static int _boundPort;
    private static string _boundAddress = "0.0.0.0";
    private static int _maxClients = DefaultMaxClients;

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private static double NowSec => Clock.Elapsed.TotalSeconds;
    private static readonly object StateLock = new object();

    private static readonly List<VoiceClient> Clients = new();
    private static readonly Queue<PcmPacket> OutQueue = new();
    private static readonly Dictionary<uint, VoiceChat.Codec.OpusDecoder> Decoders = new();
    private static readonly Dictionary<uint, VoiceChat.Codec.OpusDecoder> MimicryDecoders = new();
    private static readonly Dictionary<uint, VoiceActivity> Activities = new();
    private static readonly Dictionary<uint, double> LastPacketTime = new();
    private static readonly Dictionary<uint, ulong> DupSeen = new();
    private static readonly Dictionary<uint, ulong> MimicryDupSeen = new();

    private static int _pktCount;
    private static long _totalPackets;
    private static double _lastStatsLog;
    private static double _lastHeartbeat;
    private static double _lastWarnLog;
    private static double _lastConnLog;

    public static bool IsRunning => _running;
    public static int BoundPort => _boundPort;
    public static string BoundAddress => _boundAddress;
    public static int AuthenticatedClientCount => CountAuthenticated();
    public static int PendingClientCount => CountPending();
    public static int ActiveSpeakerCount => CountActiveSpeakers();
    public static long TotalPackets => Volatile.Read(ref _totalPackets);

    public static IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakersSnapshot()
    {
        double now = NowSec;
        DateTime utcNow = DateTime.UtcNow;
        lock (StateLock)
        {
            if (Activities.Count == 0)
                return Array.Empty<EchoSpeakerSnapshot>();

            var list = new List<EchoSpeakerSnapshot>(Activities.Count);
            foreach (var kv in Activities)
            {
                VoiceActivity a = kv.Value;
                double ageSec = Math.Max(0.0, now - a.LastSeen);
                list.Add(new EchoSpeakerSnapshot(
                    netId: kv.Key,
                    playerId: a.PlayerId,
                    userId: a.UserId,
                    nickname: a.Nickname,
                    role: a.Role,
                    roleCode: a.RoleCode,
                    channel: a.Channel,
                    onLandline: a.OnLandline,
                    lastSeenUtc: utcNow.AddSeconds(-ageSec)));
            }
            return list;
        }
    }

    public static void Start(VoiceConfig config)
    {
        if (_running) return;
        _config = config ?? new VoiceConfig();
        _maxClients = Math.Max(1, Math.Min(64, _config.MaxClients > 0 ? _config.MaxClients : DefaultMaxClients));

        IPAddress bindIp = IPAddress.Any;
        string rawBind = (_config.BindAddress ?? "0.0.0.0").Trim();
        if (rawBind.Length > 0 && !rawBind.Equals("*", StringComparison.Ordinal))
        {
            if (!IPAddress.TryParse(rawBind, out bindIp!))
            {
                VoiceLog.Warn($"[EchoExpress] 无效绑定地址 \"{rawBind}\"，已回退至 0.0.0.0");
                bindIp = IPAddress.Any;
            }
        }

        int port = _config.VoicePort > 0 && _config.VoicePort <= 65535 ? _config.VoicePort : 8082;
        try
        {
            _listener = new TcpListener(bindIp, port);
            _listener.Start();
            _boundAddress = bindIp.ToString();
            _boundPort = port;
        }
        catch (Exception ex)
        {
            _listener = null;
            VoiceLog.Error($"[EchoExpress] 语音服务无法监听 {bindIp}:{port}: {ex.Message}");
            return;
        }

        _running = true;
        _coroutine = Timing.RunCoroutine(Tick());
        VoiceLog.Info($"[EchoExpress] 语音转发服务已启动: ws://{_boundAddress}:{_boundPort}/ws（allow_anonymous={_config.AllowAnonymous}）");
    }

    public static void UpdateConfig(VoiceConfig config)
    {
        if (config == null) return;
        _config = config;
        _maxClients = Math.Max(1, Math.Min(64, config.MaxClients > 0 ? config.MaxClients : DefaultMaxClients));

        List<VoiceClient> snapshot;
        lock (StateLock)
            snapshot = new List<VoiceClient>(Clients);

        List<VoiceClient>? revoked = null;
        for (int i = 0; i < snapshot.Count; i++)
        {
            VoiceClient c = snapshot[i];
            if (!c.Authenticated)
                continue;
            if (!VoiceAuthPolicy.TryAuthenticate(config, c.SuppliedToken, out _, out _))
            {
                try { c.Dispose(); } catch { }
                (revoked ??= new List<VoiceClient>()).Add(c);
            }
        }

        if (revoked != null)
        {
            lock (StateLock)
            {
                for (int i = 0; i < revoked.Count; i++)
                    Clients.Remove(revoked[i]);
            }
            VoiceLog.Info($"[EchoExpress] 语音鉴权配置已变更，已断开 {revoked.Count} 个不再有效的监听连接");
        }
    }

    public static void Stop()
    {
        if (!_running) return;
        _running = false;
        if (_coroutine.IsRunning) Timing.KillCoroutines(_coroutine);
        try { _listener?.Stop(); } catch { }
        _listener = null;
        List<VoiceClient> clientsToDispose;
        lock (StateLock)
        {
            clientsToDispose = new List<VoiceClient>(Clients);
            Clients.Clear();
            Activities.Clear();
        }
        foreach (var c in clientsToDispose)
        {
            try { c.Dispose(); } catch { }
        }
        OutQueue.Clear();
        foreach (var d in Decoders.Values)
        {
            try { d.Dispose(); } catch { }
        }
        Decoders.Clear();
        foreach (var d in MimicryDecoders.Values)
        {
            try { d.Dispose(); } catch { }
        }
        MimicryDecoders.Clear();
        LastPacketTime.Clear();
        DupSeen.Clear();
        MimicryDupSeen.Clear();
    }

    public static void HandleIncoming(Player? player, VoiceMessage msg)
    {
        if (!_running || player == null || msg.Data == null || msg.DataLength <= 0)
            return;

        ReferenceHub? speaker = msg.Speaker;
        if (speaker == null)
        {
            try { speaker = player.ReferenceHub; } catch { }
        }
        if (speaker == null)
        {
            RateLimitedWarn("[EchoExpress] 语音包被跳过: speaker 为 null");
            return;
        }

        uint netId;
        try { netId = speaker.netId; }
        catch (Exception ex)
        {
            RateLimitedWarn($"[EchoExpress] 读取 netId 失败: {ex.Message}");
            return;
        }

        bool isMimicryStream = msg.Channel == VoiceChatChannel.Mimicry;
        var dupMap = isMimicryStream ? MimicryDupSeen : DupSeen;

        ulong hash = FnvHash(msg.Data, msg.DataLength);
        if (dupMap.TryGetValue(netId, out ulong prevHash) && prevHash == hash)
            return;
        dupMap[netId] = hash;

        var decoderMap = isMimicryStream ? MimicryDecoders : Decoders;
        if (!decoderMap.TryGetValue(netId, out VoiceChat.Codec.OpusDecoder? dec) || dec == null)
        {
            try { dec = new VoiceChat.Codec.OpusDecoder(); }
            catch (Exception ex)
            {
                VoiceLog.Error($"[EchoExpress] 创建 Opus 解码器失败: {ex}");
                return;
            }
            decoderMap[netId] = dec;
        }

        float[] buf = new float[MaxSamplesPerPacket];
        int samples;
        try { samples = dec.Decode(msg.Data, msg.DataLength, buf); }
        catch (Exception ex)
        {
            RateLimitedWarn($"[EchoExpress] Opus 解码异常(已重置解码器): {ex.Message}");
            try { dec.Dispose(); } catch { }
            decoderMap.Remove(netId);
            return;
        }
        if (samples <= 0) return;

        byte effectiveChannel = (byte)msg.Channel;
#if SCPSL15
        try
        {
            bool roundSummaryActive = global::RoundSummary.SummaryActive;
            bool intercomBroadcast = !roundSummaryActive && PlayerRoles.Voice.Intercom.CheckPerms(speaker, msg.Channel);
            effectiveChannel = VoiceCompat.ResolveEffectiveVoiceChannel(
                (byte)msg.Channel, intercomBroadcast, roundSummaryActive);
        }
        catch { }
#endif

        double now = NowSec;

        string roleText = VoiceLocalization.T("未知", "Unknown");
        string roleCode = "";
        try
        {
            roleCode = player.Role.ToString();
            roleText = VoiceLocalization.VoiceRoleText(roleCode);
        }
        catch { }

        int playerId = 0;
        try { playerId = player.PlayerId; } catch { }

        VoiceRecorder.HandlePcm(
            netId,
            buf,
            samples,
            player.Nickname ?? "?",
            player.UserId ?? "?",
            roleText,
            effectiveChannel,
            playerId,
            player);

        bool? onLandline = LandlineCallProbe.TryIsOnLandline(speaker);

        var activity = new VoiceActivity
        {
            PlayerId = playerId,
            Nickname = player.Nickname ?? "?",
            UserId = player.UserId ?? "?",
            Role = roleText,
            RoleCode = roleCode,
            Channel = effectiveChannel,
            OnLandline = onLandline,
            LastSeen = now,
        };
        bool becameActive;
        lock (StateLock)
        {
            becameActive = !Activities.ContainsKey(netId);
            Activities[netId] = activity;
        }

        if (becameActive)
        {
            EchoExpressApi.RaiseSpeakerActivityChanged(
                new EchoSpeakerSnapshot(
                    netId, playerId, activity.UserId, activity.Nickname,
                    roleText, roleCode, effectiveChannel, onLandline, DateTime.UtcNow),
                isActive: true);
        }

        if (EchoExpressApi.HasVoicePacketSubscribers)
        {
            var apiSamples = new float[samples];
            Array.Copy(buf, apiSamples, samples);
            EchoExpressApi.RaiseVoicePacket(new VoicePacketCapturedEventArgs(
                netId, playerId, activity.UserId, activity.Nickname,
                roleText, roleCode, effectiveChannel, onLandline, 48000, apiSamples, DateTime.UtcNow));
        }

        _pktCount++;
        Interlocked.Increment(ref _totalPackets);
        if (now - _lastStatsLog > 10.0)
        {
            _lastStatsLog = now;
            VoiceLog.Debug($"[EchoExpress] 语音流活跃: 近10秒 {_pktCount} 包, 最近说话者={player.Nickname} channel={effectiveChannel} samples={samples} clients={CountAuthenticated()}");
            _pktCount = 0;
        }

        if (CountAuthenticated() == 0) return;

        bool newBurst = false;
        if (LastPacketTime.TryGetValue(netId, out double lastT))
        {
            if (now - lastT > 0.8) newBurst = true;
        }
        else newBurst = true;
        LastPacketTime[netId] = now;

        var pkt = new PcmPacket
        {
            Channel = effectiveChannel,
            PlayerId = (ushort)(playerId & 0xFFFF),
            Nickname = player.Nickname ?? "?",
            UserId = player.UserId ?? "?",
            Role = roleText,
            RoleCode = roleCode,
            OnLandline = onLandline,
            NewBurst = newBurst,
            Samples = new float[samples],
        };
        Array.Copy(buf, pkt.Samples, samples);

        OutQueue.Enqueue(pkt);
        while (OutQueue.Count > MaxQueuedPackets) OutQueue.Dequeue();
    }

    private static void Cleanup()
    {
        try
        {
            double now = NowSec;
            List<uint>? stale = null;
            lock (StateLock)
            {
                if (Decoders.Count == 0 && MimicryDecoders.Count == 0 && Activities.Count == 0 &&
                    LastPacketTime.Count == 0 && DupSeen.Count == 0 && MimicryDupSeen.Count == 0)
                    return;

                foreach (var kv in Activities)
                {
                    if (now - kv.Value.LastSeen > 6.0)
                        (stale ??= new List<uint>()).Add(kv.Key);
                }
                CollectOrphanedNetIds(Decoders.Keys, ref stale);
                CollectOrphanedNetIds(MimicryDecoders.Keys, ref stale);
                CollectOrphanedNetIds(DupSeen.Keys, ref stale);
                CollectOrphanedNetIds(MimicryDupSeen.Keys, ref stale);
                CollectOrphanedNetIds(LastPacketTime.Keys, ref stale);
            }

            if (stale != null)
            {
                foreach (uint netId in stale)
                {
                    if (Decoders.TryGetValue(netId, out var dec))
                    {
                        try { dec.Dispose(); } catch { }
                        Decoders.Remove(netId);
                    }
                    if (MimicryDecoders.TryGetValue(netId, out var mdec))
                    {
                        try { mdec.Dispose(); } catch { }
                        MimicryDecoders.Remove(netId);
                    }
                    VoiceActivity? gone = null;
                    lock (StateLock)
                    {
                        if (Activities.TryGetValue(netId, out var found))
                        {
                            gone = found;
                            Activities.Remove(netId);
                        }
                    }
                    if (gone != null)
                    {
                        EchoExpressApi.RaiseSpeakerActivityChanged(
                            new EchoSpeakerSnapshot(
                                netId, gone.PlayerId, gone.UserId, gone.Nickname,
                                gone.Role, gone.RoleCode, gone.Channel, gone.OnLandline, DateTime.UtcNow),
                            isActive: false);
                    }
                    VoiceRecorder.OnSpeakerGone(netId);
                    LastPacketTime.Remove(netId);
                    DupSeen.Remove(netId);
                    MimicryDupSeen.Remove(netId);
                }
            }
        }
        catch (Exception ex)
        {
            RateLimitedWarn($"[EchoExpress] Cleanup 异常: {ex.Message}");
        }
    }

    private static void CollectOrphanedNetIds(IEnumerable<uint> keys, ref List<uint>? stale)
    {
        foreach (uint netId in keys)
        {
            if (!Activities.ContainsKey(netId))
                (stale ??= new List<uint>()).Add(netId);
        }
    }

    private static IEnumerator<float> Tick()
    {
        while (_running)
        {
            try { TickOnce(); }
            catch (Exception ex)
            {
                RateLimitedWarn($"[EchoExpress] 语音主循环异常: {ex.Message}");
            }
            yield return Timing.WaitForOneFrame;
        }
    }

    private static void TickOnce()
    {
        try
        {
            while (_listener != null && _listener.Pending())
            {
                Socket sock = _listener.AcceptSocket();
                if (CountPending() >= MaxPendingClients)
                {
                    RateLimitedWarn($"[EchoExpress] 语音未握手连接数已满（上限 {MaxPendingClients}），已拒绝新连接");
                    try { sock.Close(); } catch { }
                    continue;
                }
                lock (StateLock)
                    Clients.Add(new VoiceClient(sock));
                RateLimitedInfo("语音监听客户端已连接", CountAuthenticated());
            }
        }
        catch (Exception ex) when (_running)
        {
            RateLimitedWarn($"[EchoExpress] 语音 Accept 异常: {ex.Message}");
        }

        List<VoiceClient> snapshot;
        lock (StateLock)
            snapshot = new List<VoiceClient>(Clients);

        List<VoiceClient>? dead = null;
        for (int i = snapshot.Count - 1; i >= 0; i--)
        {
            VoiceClient c = snapshot[i];
            try
            {
                c.Pump();
                if (!c.IsOpen || c.HandshakeTimedOut)
                {
                    try { c.Dispose(); } catch { }
                    (dead ??= new List<VoiceClient>()).Add(c);
                }
            }
            catch
            {
                try { c.Dispose(); } catch { }
                (dead ??= new List<VoiceClient>()).Add(c);
            }
        }

        if (dead != null)
        {
            lock (StateLock)
            {
                for (int i = 0; i < dead.Count; i++)
                    Clients.Remove(dead[i]);
            }
        }

        List<VoiceClient> sendSnapshot;
        lock (StateLock)
            sendSnapshot = new List<VoiceClient>(Clients);

        int sent = 0;
        while (OutQueue.Count > 0 && sent < 32)
        {
            PcmPacket pkt = OutQueue.Dequeue();
            foreach (var c in sendSnapshot)
            {
                if (c.IsOpen && c.Authenticated)
                    c.SendVoice(pkt);
            }
            sent++;
        }

        Cleanup();

        double now = NowSec;
        if (now - _lastHeartbeat > 300.0)
        {
            _lastHeartbeat = now;
            int activeSpeakers = CountActiveSpeakers();
            VoiceLog.Debug($"[EchoExpress] 语音心跳: 累计语音包={TotalPackets}, 已鉴权监听={CountAuthenticated()}/{_maxClients}, 握手中={CountPending()}/{MaxPendingClients}, 活跃说话者={activeSpeakers}");
        }
    }

    public static string BuildStatusJson()
    {
        double now = NowSec;
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"speakers\":[");
        bool first = true;
        lock (StateLock)
        {
            foreach (var kv in Activities)
            {
                if (now - kv.Value.LastSeen > 1.5) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"playerid\":").Append(kv.Value.PlayerId)
                  .Append(",\"nickname\":\"").Append(JsonEscape(kv.Value.Nickname))
                  .Append("\",\"userid\":\"").Append(JsonEscape(kv.Value.UserId))
                  .Append("\",\"role\":\"").Append(JsonEscape(kv.Value.Role))
                  .Append("\",\"channel\":").Append(kv.Value.Channel)
                  .Append(",\"role_code\":\"").Append(JsonEscape(kv.Value.RoleCode))
                  .Append('"');
                if (kv.Value.OnLandline.HasValue)
                    sb.Append(",\"on_landline\":").Append(kv.Value.OnLandline.Value ? "true" : "false");
                sb.Append('}');
            }
        }
        sb.Append("],\"lang\":\"").Append(JsonEscape(VoiceLocalization.Language)).Append("\"}");
        return sb.ToString();
    }

    private static int CountAuthenticated()
    {
        lock (StateLock)
        {
            int n = 0;
            foreach (var c in Clients)
            {
                if (c.Authenticated) n++;
            }
            return n;
        }
    }

    private static int CountPending()
    {
        lock (StateLock)
        {
            int n = 0;
            foreach (var c in Clients)
            {
                if (c.IsOpen && !c.Authenticated) n++;
            }
            return n;
        }
    }

    private static int CountActiveSpeakers()
    {
        double now = NowSec;
        lock (StateLock)
        {
            int n = 0;
            foreach (var kv in Activities)
            {
                if (now - kv.Value.LastSeen <= 1.5) n++;
            }
            return n;
        }
    }

    internal sealed class PcmPacket
    {
        public byte Channel;
        public ushort PlayerId;
        public string Nickname = "";
        public string UserId = "";
        public string Role = "";
        public string RoleCode = "";
        public bool? OnLandline;
        public bool NewBurst;
        public float[] Samples = Array.Empty<float>();
    }

    private sealed class VoiceActivity
    {
        public int PlayerId;
        public string Nickname = "";
        public string UserId = "";
        public string Role = "";
        public string RoleCode = "";
        public byte Channel;
        public bool? OnLandline;
        public double LastSeen;
    }

    private static void RateLimitedWarn(string message)
    {
        double now = NowSec;
        if (now - _lastWarnLog > 10.0)
        {
            _lastWarnLog = now;
            VoiceLog.Warn(message);
        }
    }

    private static void RateLimitedInfo(string what, int count)
    {
        double now = NowSec;
        if (now - _lastConnLog > 10.0)
        {
            _lastConnLog = now;
            VoiceLog.Debug($"[EchoExpress] {what} (共 {count})");
        }
    }

    private sealed class VoiceClient : IDisposable
    {
        private readonly Socket _socket;
        private readonly NetworkStream _stream;
        private readonly byte[] _inBuf = new byte[4096];
        private int _inLen;
        private int _state; // 0=HTTP 待握手 1=已握手 -1=已关闭
        private int _frameSeq;
        private string? _suppliedToken;
        private readonly Dictionary<ushort, string> _speakerKeys = new();
        private double _unwritableSince = -1.0;
        private readonly int _connectedTick = Environment.TickCount;

        public bool IsOpen => _socket.Connected && _state >= 0;
        public bool Authenticated => _state == 1;
        public string? SuppliedToken => _suppliedToken;
        public bool HandshakeTimedOut =>
            _state == 0 && unchecked(Environment.TickCount - _connectedTick) > (int)(HandshakeTimeoutSec * 1000);

        public VoiceClient(Socket socket)
        {
            _socket = socket;
            _socket.NoDelay = true;
            _socket.ReceiveTimeout = 1;
            _socket.SendTimeout = 250;
            _stream = new NetworkStream(socket, false);
        }

        public void Pump()
        {
            if (_state < 0) return;
            try
            {
                while (_socket.Available > 0 && _inLen < _inBuf.Length)
                {
                    int n = _socket.Receive(_inBuf, _inLen, _inBuf.Length - _inLen, SocketFlags.None);
                    if (n <= 0) { _state = -1; return; }
                    _inLen += n;
                }

                if (_state == 0)
                {
                    int headerEnd = FindHeaderEnd();
                    if (headerEnd >= 0)
                    {
                        string header = Encoding.ASCII.GetString(_inBuf, 0, headerEnd);
                        int remaining = _inLen - headerEnd;
                        if (remaining > 0)
                            Array.Copy(_inBuf, headerEnd, _inBuf, 0, remaining);
                        _inLen = remaining;
                        HandleHttp(header);
                        if (_state == 1 && _inLen > 0)
                            ProcessWsFrames();
                    }
                    else if (_inLen >= _inBuf.Length)
                    {
                        SendHttp("431 Request Header Fields Too Large", "application/json",
                            VoiceErrorJson(
                                VoiceLocalization.T("请求头过大", "Request header fields too large"),
                                VoiceLocalization.CodeBadRequest));
                        _state = -1;
                    }
                }
                else if (_state == 1)
                {
                    ProcessWsFrames();
                }
            }
            catch (SocketException) { _state = -1; }
            catch (IOException) { _state = -1; }
        }

        private int FindHeaderEnd()
        {
            for (int i = 0; i + 3 < _inLen; i++)
            {
                if (_inBuf[i] == '\r' && _inBuf[i + 1] == '\n' && _inBuf[i + 2] == '\r' && _inBuf[i + 3] == '\n')
                    return i + 4;
            }
            return -1;
        }

        private void HandleHttp(string header)
        {
            string firstLine = header.Split('\n')[0];
            string[] parts = firstLine.Split(' ');
            if (parts.Length < 2) { _state = -1; return; }
            string method = parts[0];
            string path = parts[1];

            string clientIp = "";
            try { clientIp = ((IPEndPoint)_socket.RemoteEndPoint).Address.ToString(); } catch { }

            string? token = VoiceAuthPolicy.ExtractTokenFromRawHeader(header);
            if (!VoiceAuthPolicy.TryAuthenticate(_config, token, out string authErr, out string authCode))
            {
                RateLimitedWarn($"[EchoExpress] 鉴权失败 from {VoiceLogSanitizer.SanitizeLine(clientIp)}: {authErr}");
                SendHttp("401 Unauthorized", "application/json", VoiceErrorJson(authErr, authCode));
                _state = -1;
                return;
            }
            _suppliedToken = token;

            string pathOnly = path;
            int q = pathOnly.IndexOf('?');
            if (q >= 0) pathOnly = pathOnly.Substring(0, q);

            if (method == "GET" &&
                (pathOnly.Equals("/ws", StringComparison.OrdinalIgnoreCase) ||
                 pathOnly.Equals("/ws/", StringComparison.OrdinalIgnoreCase)))
            {
                if (CountAuthenticated() >= _maxClients)
                {
                    SendHttp("503 Service Unavailable", "application/json",
                        VoiceErrorJson(
                            VoiceLocalization.T("语音已鉴权监听数已满", "Voice listener limit reached"),
                            VoiceLocalization.CodeServiceUnavailable));
                    _state = -1;
                    return;
                }
                if (TryHandshake(header))
                {
                    _state = 1;
                    SendWsFrame(0x1, Encoding.UTF8.GetBytes(
                        "{\"type\":\"hello\",\"sampleRate\":48000,\"channels\":1,\"format\":\"float32\"," +
                        "\"lang\":\"" + JsonEscape(VoiceLocalization.Language) + "\"}"));
                }
                else
                {
                    SendHttp("400 Bad Request", "application/json",
                        VoiceErrorJson(
                            VoiceLocalization.T("无效 WebSocket 握手请求头", "Invalid WebSocket upgrade headers"),
                            VoiceLocalization.CodeBadRequest));
                    _state = -1;
                }
                return;
            }

            if (method == "GET" &&
                (pathOnly.Equals("/status", StringComparison.OrdinalIgnoreCase) ||
                 pathOnly.Equals("/status/", StringComparison.OrdinalIgnoreCase)))
            {
                SendHttp("200 OK", "application/json", BuildStatusJson());
                _state = -1;
                return;
            }

            SendHttp("404 Not Found", "application/json",
                VoiceErrorJson(VoiceLocalization.T("not found", "not found"), VoiceLocalization.CodeNotFound));
            _state = -1;
        }

        private bool TryHandshake(string header)
        {
            string? wsKey = null;
            bool hasUpgradeWebSocket = false;
            bool hasConnectionUpgrade = false;
            foreach (var rawLine in header.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                int idx = line.IndexOf(':');
                if (idx <= 0) continue;
                string name = line.Substring(0, idx).Trim();
                string val = line.Substring(idx + 1).Trim();
                if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    wsKey = val;
                else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) &&
                         val.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                    hasUpgradeWebSocket = true;
                else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                         val.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasConnectionUpgrade = true;
            }
            if (!hasUpgradeWebSocket || !hasConnectionUpgrade || string.IsNullOrEmpty(wsKey) || wsKey!.Length > 64)
                return false;
            for (int i = 0; i < wsKey.Length; i++)
            {
                char ch = wsKey[i];
                if (ch <= 0x20 || ch >= 0x7F)
                    return false;
            }

            using var sha1 = SHA1.Create();
            string accept = Convert.ToBase64String(
                sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

            string response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n" +
                "\r\n";
            _socket.Send(Encoding.ASCII.GetBytes(response));
            return true;
        }

        private void ProcessWsFrames()
        {
            while (_inLen >= 2)
            {
                int b0 = _inBuf[0];
                int b1 = _inBuf[1];
                int opcode = b0 & 0x0F;
                bool masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7F;
                if (!masked)
                {
                    _state = -1;
                    return;
                }
                if ((opcode & 0x08) != 0 && len > 125)
                {
                    _state = -1;
                    return;
                }
                int off = 2;
                if (len == 126)
                {
                    if (_inLen < 4) return;
                    len = (_inBuf[2] << 8) | _inBuf[3];
                    off = 4;
                }
                else if (len == 127)
                {
                    if (_inLen < 10) return;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | _inBuf[2 + i];
                    off = 10;
                }

                if (len < 0 || len > MaxMessageBytes)
                {
                    _state = -1;
                    return;
                }

                byte[]? mask = null;
                if (masked)
                {
                    if (_inLen < off + 4) return;
                    mask = new byte[4];
                    Array.Copy(_inBuf, off, mask, 0, 4);
                    off += 4;
                }

                int total = off + (int)len;
                if (total > _inBuf.Length)
                {
                    _state = -1;
                    return;
                }
                if (_inLen < total) return;

                byte[] payload = new byte[len];
                Array.Copy(_inBuf, off, payload, 0, (int)len);
                if (mask != null)
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

                int consumed = off + (int)len;
                Array.Copy(_inBuf, consumed, _inBuf, 0, _inLen - consumed);
                _inLen -= consumed;

                if (opcode == 0x8) { _state = -1; return; }
                if (opcode == 0x9) { SendWsFrame(0xA, payload); }
            }
        }

        public void SendVoice(PcmPacket pkt)
        {
            string key = pkt.OnLandline.HasValue
                ? $"{pkt.Channel}|{pkt.Role}|{pkt.Nickname}|{(pkt.OnLandline.Value ? "1" : "0")}"
                : $"{pkt.Channel}|{pkt.Role}|{pkt.Nickname}";
            if (pkt.NewBurst || !_speakerKeys.TryGetValue(pkt.PlayerId, out string? lastKey) || lastKey != key)
            {
                string landlineField = pkt.OnLandline.HasValue
                    ? (pkt.OnLandline.Value ? ",\"on_landline\":true" : ",\"on_landline\":false")
                    : "";
                string json =
                    $"{{\"type\":\"speaker\",\"nickname\":\"{JsonEscape(pkt.Nickname)}\",\"userid\":\"{JsonEscape(pkt.UserId)}\",\"playerid\":{pkt.PlayerId},\"role\":\"{JsonEscape(pkt.Role)}\",\"channel\":{pkt.Channel},\"role_code\":\"{JsonEscape(pkt.RoleCode)}\"{landlineField},\"lang\":\"{JsonEscape(VoiceLocalization.Language)}\"}}";
                SendWsFrame(0x1, Encoding.UTF8.GetBytes(json));
                _speakerKeys[pkt.PlayerId] = key;
            }

            int count = pkt.Samples.Length;
            byte[] frame = new byte[8 + count * 4];
            frame[0] = 0x01;
            frame[1] = pkt.Channel;
            frame[2] = (byte)(pkt.PlayerId & 0xFF);
            frame[3] = (byte)(pkt.PlayerId >> 8);
            int seq = ++_frameSeq;
            frame[4] = (byte)(seq & 0xFF);
            frame[5] = (byte)((seq >> 8) & 0xFF);
            frame[6] = (byte)((seq >> 16) & 0xFF);
            frame[7] = (byte)((seq >> 24) & 0xFF);
            Buffer.BlockCopy(pkt.Samples, 0, frame, 8, count * 4);
            SendWsFrame(0x2, frame);
        }

        private bool PrepareSend()
        {
            try
            {
                if (_socket.Poll(0, SelectMode.SelectWrite))
                {
                    _unwritableSince = -1f;
                    return true;
                }
            }
            catch
            {
                _state = -1;
                return false;
            }

            if (_unwritableSince < 0.0)
                _unwritableSince = NowSec;
            else if (NowSec - _unwritableSince > UnwritableDropSec)
                _state = -1;
            return false;
        }

        private void SendWsFrame(int opcode, byte[] payload)
        {
            try
            {
                if (!PrepareSend()) return;
                byte[] header;
                int off;
                if (payload.Length < 126)
                {
                    header = new byte[2];
                    header[0] = (byte)(0x80 | opcode);
                    header[1] = (byte)payload.Length;
                    off = 2;
                }
                else if (payload.Length < 65536)
                {
                    header = new byte[4];
                    header[0] = (byte)(0x80 | opcode);
                    header[1] = 126;
                    header[2] = (byte)(payload.Length >> 8);
                    header[3] = (byte)(payload.Length & 0xFF);
                    off = 4;
                }
                else
                {
                    header = new byte[10];
                    header[0] = (byte)(0x80 | opcode);
                    header[1] = 127;
                    long l = payload.Length;
                    for (int i = 0; i < 8; i++) header[9 - i] = (byte)(l >> (8 * i));
                    off = 10;
                }
                byte[] full = new byte[off + payload.Length];
                Array.Copy(header, full, off);
                Array.Copy(payload, 0, full, off, payload.Length);
                _socket.Send(full);
            }
            catch { _state = -1; }
        }

        private void SendHttp(string status, string contentType, string body)
        {
            if (!PrepareSend()) return;
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string head =
                $"HTTP/1.1 {status}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n" +
                "\r\n";
            try
            {
                _socket.Send(Encoding.ASCII.GetBytes(head));
                _socket.Send(bodyBytes);
            }
            catch { }
        }

        public void Dispose()
        {
            _state = -1;
            try { _socket.Close(); } catch { }
            try { _stream.Dispose(); } catch { }
        }
    }

    private static ulong FnvHash(byte[]? data, int len)
    {
        if (data == null || len <= 0)
            return 14695981039346656037UL;
        ulong h = 14695981039346656037UL;
        int n = len < data.Length ? len : data.Length;
        for (int i = 0; i < n; i++)
        {
            h ^= data[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    private static string VoiceErrorJson(string message, string code) =>
        "{\"ok\":false,\"error\":\"" + JsonEscape(message) + "\",\"code\":\"" + JsonEscape(code) +
        "\",\"lang\":\"" + JsonEscape(VoiceLocalization.Language) + "\"}";

    private static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 16);
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append(' '); break;
                case '\r': break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
