// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using EchoExpress.Bridge;
using EchoExpress.Services;

namespace EchoExpress.Api;

/// <summary>
/// 供 <see cref="EchoExpressApiHost"/> 读取运行时状态的轻量后端契约。
/// </summary>
public interface IEchoExpressRuntimeProvider
{
    bool IsVoiceRunning { get; }
    string BoundAddress { get; }
    int BoundPort { get; }
    int ActiveClientCount { get; }
    int PendingClientCount { get; }
    int ActiveSpeakerCount { get; }
    long TotalPackets { get; }
    bool IsRecordingEnabled { get; }
    string EffectiveRecordDir { get; }
    string CurrentRoundBase { get; }
    BridgeMode BridgeMode { get; }
    RecordingCatalog Catalog { get; }
    RecordingUsageService UsageService { get; }
    IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers();
    void SetRecordingEnabled(bool enabled);
}

/// <summary>
/// EchoExpress 公开 C# API 实例实现（线程安全、事件异常隔离，可独立实例化进行单测）。
/// </summary>
public sealed class EchoExpressApiHost : IEchoExpressApi
{
    private readonly IEchoExpressRuntimeProvider _provider;
    private readonly Func<DateTime> _utcNow;
    private readonly object _recordingStateLock = new object();

    public EchoExpressApiHost(IEchoExpressRuntimeProvider provider, Func<DateTime>? utcNow = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool IsVoiceRunning => _provider.IsVoiceRunning;
    public bool IsRecordingEnabled => _provider.IsRecordingEnabled;
    public string EffectiveRecordDir => _provider.EffectiveRecordDir;
    public string CurrentRoundBase => _provider.CurrentRoundBase;
    public BridgeMode BridgeMode => _provider.BridgeMode;

    public event Action<VoicePacketCapturedEventArgs>? VoicePacketCaptured;
    public event Action<SpeakerActivityChangedEventArgs>? SpeakerActivityChanged;
    public event Action<RecordingRoundStartedEventArgs>? RecordingRoundStarted;
    public event Action<RecordingRoundFinalizedEventArgs>? RecordingRoundFinalized;
    public event Action<RecordingStateChangedEventArgs>? RecordingStateChanged;

    public bool HasVoicePacketSubscribers => VoicePacketCaptured != null;

    public EchoExpressStatusSnapshot GetStatusSnapshot()
    {
        return new EchoExpressStatusSnapshot(
            isVoiceRunning: _provider.IsVoiceRunning,
            boundAddress: _provider.BoundAddress,
            boundPort: _provider.BoundPort,
            activeClientCount: _provider.ActiveClientCount,
            pendingClientCount: _provider.PendingClientCount,
            activeSpeakerCount: _provider.ActiveSpeakerCount,
            totalPackets: _provider.TotalPackets,
            isRecordingEnabled: _provider.IsRecordingEnabled,
            effectiveRecordDir: _provider.EffectiveRecordDir,
            currentRoundBase: _provider.CurrentRoundBase,
            bridgeMode: _provider.BridgeMode,
            usage: _provider.UsageService.Latest,
            capturedAtUtc: _utcNow().ToUniversalTime());
    }

    public IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers() =>
        _provider.GetActiveSpeakers() ?? Array.Empty<EchoSpeakerSnapshot>();

    public RecordingCatalogResult ListRecordings(int? limit = null) =>
        _provider.Catalog.List(limit, _provider.IsRecordingEnabled, _provider.CurrentRoundBase);

    public RecordingCatalogResult GetRecordingTimeline(
        string recordingId,
        IEnumerable<string>? include = null,
        IEnumerable<string>? exclude = null) =>
        _provider.Catalog.GetTimeline(recordingId, include, exclude, _provider.CurrentRoundBase);

    public RecordingFileResolution ResolveRecordingStream(
        string recordingId,
        string? fileKind,
        string? trackId = null,
        IEnumerable<string>? include = null,
        IEnumerable<string>? exclude = null) =>
        _provider.Catalog.ResolveFileForStream(recordingId, fileKind, trackId, include, exclude, _provider.CurrentRoundBase);

    public RecordingMixSession OpenMixSession(string recordingId, RecordingMixPlan plan) =>
        _provider.Catalog.OpenMixSession(recordingId, plan);

    public RecordingUsageStatus? GetUsageSnapshot(bool forceRescan = false) =>
        forceRescan ? _provider.UsageService.ScanNow(notifyIfChanged: true) : _provider.UsageService.GetLatestOrScan();

    public void SetRecordingEnabled(bool enabled)
    {
        bool previous;
        bool current;
        lock (_recordingStateLock)
        {
            previous = _provider.IsRecordingEnabled;
            _provider.SetRecordingEnabled(enabled);
            current = _provider.IsRecordingEnabled;
        }

        if (previous != current)
        {
            PublishRecordingStateChanged(previous, current);
            if (ReferenceEquals(EchoExpressApi.CurrentHost, this))
                EchoExpressApi.RaiseStaticRecordingStateChanged(previous, current);
        }
    }

    public void PublishVoicePacket(VoicePacketCapturedEventArgs args)
    {
        if (args == null) return;
        SafeInvoke(VoicePacketCaptured, args, nameof(VoicePacketCaptured));
    }

    public void PublishSpeakerActivityChanged(EchoSpeakerSnapshot speaker, bool isActive)
    {
        if (speaker == null) return;
        SafeInvoke(
            SpeakerActivityChanged,
            new SpeakerActivityChangedEventArgs(speaker, isActive, _utcNow().ToUniversalTime()),
            nameof(SpeakerActivityChanged));
    }

    public void PublishRecordingRoundStarted(string roundBase, string recordDir)
    {
        if (string.IsNullOrWhiteSpace(roundBase)) return;
        SafeInvoke(
            RecordingRoundStarted,
            new RecordingRoundStartedEventArgs(roundBase, recordDir ?? "", _utcNow().ToUniversalTime()),
            nameof(RecordingRoundStarted));
    }

    public void PublishRecordingRoundFinalized(string roundBase, string? zipPath)
    {
        if (string.IsNullOrWhiteSpace(roundBase)) return;
        SafeInvoke(
            RecordingRoundFinalized,
            new RecordingRoundFinalizedEventArgs(roundBase, zipPath, _utcNow().ToUniversalTime()),
            nameof(RecordingRoundFinalized));
    }

    public void PublishRecordingStateChanged(bool previousEnabled, bool currentEnabled)
    {
        SafeInvoke(
            RecordingStateChanged,
            new RecordingStateChangedEventArgs(previousEnabled, currentEnabled, _utcNow().ToUniversalTime()),
            nameof(RecordingStateChanged));
    }

    private static void SafeInvoke<T>(Action<T>? handler, T arg, string eventName)
    {
        if (handler == null) return;
        foreach (Delegate d in handler.GetInvocationList())
        {
            try
            {
                ((Action<T>)d)(arg);
            }
            catch (Exception ex)
            {
                VoiceLog.Warn($"[EchoExpress] 公开事件 {eventName} 订阅方抛出异常（已隔离）: {ex.Message}");
            }
        }
    }
}

/// <summary>
/// EchoExpress 面向第三方 LabAPI 插件的静态公开 API 入口。
/// 第三方插件只需引用 EchoExpress.dll 即可查询语音状态、读取分轨录音目录/混音流或订阅实时语音与录音事件。
/// </summary>
public static class EchoExpressApi
{
    private static EchoExpressApiHost? _current;

    /// <summary>当前是否已绑定运行中的 EchoExpress 插件实例。</summary>
    public static bool IsAvailable => Volatile.Read(ref _current) != null;

    /// <summary>当前公开 API 实例（插件未启用时为 null）。</summary>
    public static IEchoExpressApi? Current => Volatile.Read(ref _current);

    internal static EchoExpressApiHost? CurrentHost => Volatile.Read(ref _current);

    public static event Action<VoicePacketCapturedEventArgs>? VoicePacketCaptured;
    public static event Action<SpeakerActivityChangedEventArgs>? SpeakerActivityChanged;
    public static event Action<RecordingRoundStartedEventArgs>? RecordingRoundStarted;
    public static event Action<RecordingRoundFinalizedEventArgs>? RecordingRoundFinalized;
    public static event Action<RecordingStateChangedEventArgs>? RecordingStateChanged;

    internal static bool HasVoicePacketSubscribers =>
        VoicePacketCaptured != null || (Volatile.Read(ref _current)?.HasVoicePacketSubscribers ?? false);

    public static void Attach(EchoExpressApiHost host)
    {
        if (host == null) throw new ArgumentNullException(nameof(host));
        Interlocked.Exchange(ref _current, host);
    }

    public static void Detach(EchoExpressApiHost? expected = null)
    {
        if (expected == null)
            Interlocked.Exchange(ref _current, null);
        else
            Interlocked.CompareExchange(ref _current, null, expected);
    }

    public static EchoExpressStatusSnapshot? GetStatusSnapshot() => Volatile.Read(ref _current)?.GetStatusSnapshot();

    public static IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers() =>
        Volatile.Read(ref _current)?.GetActiveSpeakers() ?? Array.Empty<EchoSpeakerSnapshot>();

    public static RecordingCatalogResult ListRecordings(int? limit = null)
    {
        EchoExpressApiHost? host = Volatile.Read(ref _current);
        return host != null
            ? host.ListRecordings(limit)
            : RecordingCatalogResult.Fail(503, "EchoExpress 插件尚未启用", "NOT_READY");
    }

    public static RecordingCatalogResult GetRecordingTimeline(
        string recordingId,
        IEnumerable<string>? include = null,
        IEnumerable<string>? exclude = null)
    {
        EchoExpressApiHost? host = Volatile.Read(ref _current);
        return host != null
            ? host.GetRecordingTimeline(recordingId, include, exclude)
            : RecordingCatalogResult.Fail(503, "EchoExpress 插件尚未启用", "NOT_READY");
    }

    public static RecordingFileResolution ResolveRecordingStream(
        string recordingId,
        string? fileKind,
        string? trackId = null,
        IEnumerable<string>? include = null,
        IEnumerable<string>? exclude = null)
    {
        EchoExpressApiHost? host = Volatile.Read(ref _current);
        return host != null
            ? host.ResolveRecordingStream(recordingId, fileKind, trackId, include, exclude)
            : RecordingFileResolution.Fail(503, "NOT_READY", "EchoExpress 插件尚未启用");
    }

    public static RecordingUsageStatus? GetUsageSnapshot(bool forceRescan = false) =>
        Volatile.Read(ref _current)?.GetUsageSnapshot(forceRescan);

    public static void SetRecordingEnabled(bool enabled) =>
        Volatile.Read(ref _current)?.SetRecordingEnabled(enabled);

    internal static void RaiseVoicePacket(VoicePacketCapturedEventArgs args)
    {
        if (args == null) return;
        Volatile.Read(ref _current)?.PublishVoicePacket(args);
        SafeInvokeStatic(VoicePacketCaptured, args, nameof(VoicePacketCaptured));
    }

    internal static void RaiseSpeakerActivityChanged(EchoSpeakerSnapshot speaker, bool isActive)
    {
        if (speaker == null) return;
        Volatile.Read(ref _current)?.PublishSpeakerActivityChanged(speaker, isActive);
        Action<SpeakerActivityChangedEventArgs>? handler = SpeakerActivityChanged;
        if (handler != null)
            SafeInvokeStatic(
                handler,
                new SpeakerActivityChangedEventArgs(speaker, isActive, DateTime.UtcNow),
                nameof(SpeakerActivityChanged));
    }

    internal static void RaiseRecordingRoundStarted(string roundBase, string recordDir)
    {
        if (string.IsNullOrWhiteSpace(roundBase)) return;
        Volatile.Read(ref _current)?.PublishRecordingRoundStarted(roundBase, recordDir);
        Action<RecordingRoundStartedEventArgs>? handler = RecordingRoundStarted;
        if (handler != null)
            SafeInvokeStatic(
                handler,
                new RecordingRoundStartedEventArgs(roundBase, recordDir ?? "", DateTime.UtcNow),
                nameof(RecordingRoundStarted));
    }

    internal static void RaiseRecordingRoundFinalized(string roundBase, string? zipPath)
    {
        if (string.IsNullOrWhiteSpace(roundBase)) return;
        Volatile.Read(ref _current)?.PublishRecordingRoundFinalized(roundBase, zipPath);
        Action<RecordingRoundFinalizedEventArgs>? handler = RecordingRoundFinalized;
        if (handler != null)
            SafeInvokeStatic(
                handler,
                new RecordingRoundFinalizedEventArgs(roundBase, zipPath, DateTime.UtcNow),
                nameof(RecordingRoundFinalized));
    }

    internal static void RaiseStaticRecordingStateChanged(bool previousEnabled, bool currentEnabled)
    {
        Action<RecordingStateChangedEventArgs>? handler = RecordingStateChanged;
        if (handler != null)
            SafeInvokeStatic(
                handler,
                new RecordingStateChangedEventArgs(previousEnabled, currentEnabled, DateTime.UtcNow),
                nameof(RecordingStateChanged));
    }

    internal static void RaiseRecordingStateChanged(bool previousEnabled, bool currentEnabled)
    {
        Volatile.Read(ref _current)?.PublishRecordingStateChanged(previousEnabled, currentEnabled);
        RaiseStaticRecordingStateChanged(previousEnabled, currentEnabled);
    }

    private static void SafeInvokeStatic<T>(Action<T>? handler, T arg, string eventName)
    {
        if (handler == null) return;
        foreach (Delegate d in handler.GetInvocationList())
        {
            try
            {
                ((Action<T>)d)(arg);
            }
            catch (Exception ex)
            {
                VoiceLog.Warn($"[EchoExpress] 静态公开事件 {eventName} 订阅方抛出异常（已隔离）: {ex.Message}");
            }
        }
    }
}
