// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using EchoExpress.Api;
using EchoExpress.Bridge;
using EchoExpress.Services;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using MEC;

namespace EchoExpress;

/// <summary>
/// EchoExpress 独立 LabAPI 插件入口：
///   - 不依赖 SLDataAPI 即可独立运行实时语音转发、分轨录音、说话人时间轴与配额监控；
///   - 通过 <see cref="EchoExpressApi"/> 向第三方 LabAPI 插件开放状态查询、录音目录/混音接口与实时事件；
///   - 若同进程存在 SLDataAPI 且配置启用桥接，自动通过内置反射桥接挂载为 echoexpress 适配端点。
/// </summary>
public sealed class Plugin : LabApi.Loader.Features.Plugins.Plugin<VoiceConfig>
{
    public static Plugin? Instance { get; private set; }

    private bool _voiceEventSubscribed;
    private RecordingUsageService? _usageService;
    private RecordingCatalog? _catalog;
    private EchoExpressSlDataApiBridge? _bridge;
    private EchoExpressApiHost? _apiHost;

    public override string Name => "EchoExpress";
    public override string Description => "独立语音转发、按说话人分轨录音、服务端按需混音与配额监控插件（提供公开 C# API，可选桥接 SLDataAPI）";
    public override string Author => "DNT_OF";
    public override Version Version => new Version(1, 0, 0);
#if SCPSL15
    public override Version RequiredApiVersion => new Version(2, 0, 0);
#else
    public override Version RequiredApiVersion => new Version(1, 1, 7);
#endif

    public override void Enable()
    {
        Instance = this;
        VoiceConfig cfg = Config ?? new VoiceConfig();

        VoiceLog.SetSink(new LabApiVoiceLogSink());
        VoiceLog.Configure(cfg.LogLevel, cfg.Debug);

        if (!VoiceLocalization.SetLanguage(cfg.Language))
            VoiceLog.Warn($"[EchoExpress] 配置 language 值非法: \"{cfg.Language}\"，本次按 zh-CN 处理。");

        VoiceRecorder.Configure(cfg.VoiceRecordEnabled, cfg.VoiceRecordMaxRounds, cfg.VoiceRecordDir);
        RecordingFileGuard.ClearRegisteredPaths();
        RecordingFileGuard.RegisterProtectedDirectory(VoiceRecorder.EffectiveDir);

        _catalog = new RecordingCatalog(VoiceRecorder.EffectiveDir);
        _usageService = new RecordingUsageService();
        _usageService.Init(
            dirProvider: () => VoiceRecorder.EffectiveDir,
            thresholdProvider: () => (Config ?? cfg).VoiceRecordWarnTotalBytes);

        VoiceRecorder.OnRoundFinalizedWithZip = (roundBase, zipPath) =>
        {
            _usageService?.ScheduleScan();
            EchoExpressApi.RaiseRecordingRoundFinalized(roundBase, zipPath);
        };

        LabApi.Events.Handlers.ServerEvents.RoundStarted += OnRoundStarted;
        LabApi.Events.Handlers.ServerEvents.RoundEnded += OnRoundEnded;

        if (cfg.VoiceEnabled)
        {
            LabApi.Events.Handlers.PlayerEvents.SendingVoiceMessage += OnSendingVoiceMessage;
            _voiceEventSubscribed = true;
            VoiceService.Start(cfg);
        }

        var runtimeProvider = new LiveEchoExpressRuntime(this, _catalog, _usageService);
        _apiHost = new EchoExpressApiHost(runtimeProvider);
        EchoExpressApi.Attach(_apiHost);

        if (cfg.SlDataApiBridgeEnabled)
        {
            try
            {
                var bridgeRuntime = new LiveVoiceBridgeRuntime(this, _catalog, _usageService, _apiHost);
                _bridge = new EchoExpressSlDataApiBridge(bridgeRuntime, Version.ToString(3));
                _bridge.Attach();
            }
            catch (Exception ex)
            {
                // 可选桥接失败不得阻断独立语音/录音/API 主路径。
                VoiceLog.Warn($"[EchoExpress] 可选桥接初始化失败，继续以独立模式运行: {ex.Message}");
                SafeExecute(() => _bridge?.Dispose());
                _bridge = null;
            }
        }

        VoiceLog.Info($"[EchoExpress] 插件已启用（voice={cfg.VoiceEnabled}, record={cfg.VoiceRecordEnabled}, bridge={_bridge?.Mode.ToString() ?? "Standalone"}）");
    }

    public override void Disable()
    {
        SafeExecute(() => _bridge?.Dispose());
        _bridge = null;

        SafeExecute(() => EchoExpressApi.Detach(_apiHost));
        _apiHost = null;

        SafeExecute(() => LabApi.Events.Handlers.ServerEvents.RoundStarted -= OnRoundStarted);
        SafeExecute(() => LabApi.Events.Handlers.ServerEvents.RoundEnded -= OnRoundEnded);
        if (_voiceEventSubscribed)
        {
            _voiceEventSubscribed = false;
            SafeExecute(() => LabApi.Events.Handlers.PlayerEvents.SendingVoiceMessage -= OnSendingVoiceMessage);
        }

        SafeExecute(VoiceService.Stop);
        SafeExecute(() => VoiceRecorder.EndRound(waitFinalize: true));
        VoiceRecorder.OnZipFinalized = null;
        VoiceRecorder.OnRoundFinalized = null;
        VoiceRecorder.OnRoundFinalizedWithZip = null;
        SafeExecute(() => _usageService?.Stop());
        _usageService = null;
        _catalog = null;
        RecordingFileGuard.ClearRegisteredPaths();

        VoiceLog.Info("[EchoExpress] 插件已停用。");
        VoiceLog.SetSink(null);
        Instance = null;
    }

    public override void LoadConfigs()
    {
        base.LoadConfigs();
        if (Instance != this || Config == null)
            return;

        VoiceLog.Configure(Config.LogLevel, Config.Debug);
        VoiceLocalization.SetLanguage(Config.Language);
        VoiceService.UpdateConfig(Config);
        _usageService?.ScheduleScan();
    }

    private void OnSendingVoiceMessage(PlayerSendingVoiceMessageEventArgs ev)
    {
        if (!ev.IsAllowed) return;
        var message = ev.Message;
        VoiceService.HandleIncoming(ev.Player, message);
    }

    private void OnRoundStarted()
    {
        try
        {
            VoiceConfig cfg = Config ?? new VoiceConfig();
            if (cfg.VoiceEnabled)
                VoiceRecorder.BeginRound();
            NotifyRecordingHint(cfg);
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] RoundStarted 处理器异常（已兜底）: {ex.Message}");
        }
    }

    private void OnRoundEnded(RoundEndedEventArgs ev)
    {
        try
        {
            VoiceConfig cfg = Config ?? new VoiceConfig();
            if (cfg.VoiceEnabled)
                VoiceRecorder.EndRound();
        }
        catch (Exception ex)
        {
            VoiceLog.Error($"[EchoExpress] RoundEnded 处理器异常（已兜底）: {ex.Message}");
        }
    }

    private static void NotifyRecordingHint(VoiceConfig cfg)
    {
        if (!cfg.NotifyPlayersOnRecord || !cfg.VoiceEnabled || !VoiceRecorder.IsEnabled)
            return;

        string text = VoiceLocalization.T(
            "为了保证游戏公平性，本局游戏将会被录音，具体详询服务器管理员。",
            "For fair play, voice chat in this round is being recorded. Contact server admins for details.");
        Timing.CallDelayed(1f, () =>
        {
            if (!Round.IsRoundStarted) return;
            try
            {
                foreach (Player p in Player.List)
                {
                    if (p.IsHost || p.IsNpc || p.IsDummy || !p.IsPlayer || !p.IsReady)
                        continue;
                    try { p.SendHint(text, 3f); }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                VoiceLog.Warn($"[EchoExpress] 录音声明提示发送异常（忽略）: {ex.Message}");
            }
        });
    }

    private static void SafeExecute(Action action)
    {
        try { action(); }
        catch { }
    }

    private sealed class LabApiVoiceLogSink : IVoiceLogSink
    {
        public void Debug(string message) => Logger.Debug(message, true);
        public void Info(string message) => Logger.Info(message);
        public void Warn(string message) => Logger.Warn(message);
        public void Error(string message) => Logger.Error(message);
    }

    private sealed class LiveEchoExpressRuntime : IEchoExpressRuntimeProvider
    {
        private readonly Plugin _plugin;
        private readonly RecordingCatalog _catalog;
        private readonly RecordingUsageService _usageService;

        public LiveEchoExpressRuntime(Plugin plugin, RecordingCatalog catalog, RecordingUsageService usageService)
        {
            _plugin = plugin;
            _catalog = catalog;
            _usageService = usageService;
        }

        public bool IsVoiceRunning => VoiceService.IsRunning;
        public string BoundAddress => VoiceService.BoundAddress;
        public int BoundPort => VoiceService.BoundPort;
        public int ActiveClientCount => VoiceService.AuthenticatedClientCount;
        public int PendingClientCount => VoiceService.PendingClientCount;
        public int ActiveSpeakerCount => VoiceService.ActiveSpeakerCount;
        public long TotalPackets => VoiceService.TotalPackets;
        public bool IsRecordingEnabled => VoiceRecorder.IsEnabled;
        public string EffectiveRecordDir => VoiceRecorder.EffectiveDir;
        public string CurrentRoundBase => VoiceRecorder.CurrentRoundBase;
        public BridgeMode BridgeMode => _plugin._bridge?.Mode ?? BridgeMode.Standalone;
        public RecordingCatalog Catalog => _catalog;
        public RecordingUsageService UsageService => _usageService;
        public IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers() => VoiceService.GetActiveSpeakersSnapshot();

        public void SetRecordingEnabled(bool enabled)
        {
            if (_plugin.Config != null)
                _plugin.Config.VoiceRecordEnabled = enabled;
            VoiceRecorder.SetEnabled(enabled);
        }
    }

    private sealed class LiveVoiceBridgeRuntime : IVoiceBridgeRuntime
    {
        private readonly Plugin _plugin;
        private readonly RecordingCatalog _catalog;
        private readonly RecordingUsageService _usageService;
        private readonly EchoExpressApiHost _apiHost;

        public LiveVoiceBridgeRuntime(
            Plugin plugin,
            RecordingCatalog catalog,
            RecordingUsageService usageService,
            EchoExpressApiHost apiHost)
        {
            _plugin = plugin;
            _catalog = catalog;
            _usageService = usageService;
            _apiHost = apiHost;
        }

        public VoiceConfig Config => _plugin.Config ?? new VoiceConfig();
        public bool IsVoiceRunning => VoiceService.IsRunning;
        public int BoundPort => VoiceService.BoundPort;
        public string BoundAddress => VoiceService.BoundAddress;
        public int ActiveClientCount => VoiceService.AuthenticatedClientCount;
        public int PendingClientCount => VoiceService.PendingClientCount;
        public int ActiveSpeakerCount => VoiceService.ActiveSpeakerCount;
        public long TotalPackets => VoiceService.TotalPackets;
        public bool IsRecordingEnabled => VoiceRecorder.IsEnabled;
        public string EffectiveRecordDir => VoiceRecorder.EffectiveDir;
        public string CurrentRoundBase => VoiceRecorder.CurrentRoundBase;
        public RecordingCatalog Catalog => _catalog;
        public RecordingUsageService UsageService => _usageService;

        public void SetRecordingEnabled(bool enabled) => _apiHost.SetRecordingEnabled(enabled);
    }
}
