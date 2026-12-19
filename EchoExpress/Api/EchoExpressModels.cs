// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using EchoExpress.Bridge;

namespace EchoExpress.Api;

/// <summary>EchoExpress 当前活跃说话者只读快照。</summary>
public sealed class EchoSpeakerSnapshot
{
    public uint NetId { get; }
    public int PlayerId { get; }
    public string UserId { get; }
    public string Nickname { get; }
    public string Role { get; }
    public string RoleCode { get; }
    public byte Channel { get; }
    public bool? OnLandline { get; }
    public DateTime LastSeenUtc { get; }

    public EchoSpeakerSnapshot(
        uint netId,
        int playerId,
        string userId,
        string nickname,
        string role,
        string roleCode,
        byte channel,
        bool? onLandline,
        DateTime lastSeenUtc)
    {
        NetId = netId;
        PlayerId = playerId;
        UserId = userId ?? "";
        Nickname = nickname ?? "";
        Role = role ?? "";
        RoleCode = roleCode ?? "";
        Channel = channel;
        OnLandline = onLandline;
        LastSeenUtc = lastSeenUtc;
    }
}

/// <summary>EchoExpress 运行时整体状态只读快照。</summary>
public sealed class EchoExpressStatusSnapshot
{
    public bool IsVoiceRunning { get; }
    public string BoundAddress { get; }
    public int BoundPort { get; }
    public int ActiveClientCount { get; }
    public int PendingClientCount { get; }
    public int ActiveSpeakerCount { get; }
    public long TotalPackets { get; }
    public bool IsRecordingEnabled { get; }
    public string EffectiveRecordDir { get; }
    public string CurrentRoundBase { get; }
    public BridgeMode BridgeMode { get; }
    public RecordingUsageStatus? Usage { get; }
    public DateTime CapturedAtUtc { get; }

    public EchoExpressStatusSnapshot(
        bool isVoiceRunning,
        string boundAddress,
        int boundPort,
        int activeClientCount,
        int pendingClientCount,
        int activeSpeakerCount,
        long totalPackets,
        bool isRecordingEnabled,
        string effectiveRecordDir,
        string currentRoundBase,
        BridgeMode bridgeMode,
        RecordingUsageStatus? usage,
        DateTime capturedAtUtc)
    {
        IsVoiceRunning = isVoiceRunning;
        BoundAddress = boundAddress ?? "";
        BoundPort = boundPort;
        ActiveClientCount = activeClientCount;
        PendingClientCount = pendingClientCount;
        ActiveSpeakerCount = activeSpeakerCount;
        TotalPackets = totalPackets;
        IsRecordingEnabled = isRecordingEnabled;
        EffectiveRecordDir = effectiveRecordDir ?? "";
        CurrentRoundBase = currentRoundBase ?? "";
        BridgeMode = bridgeMode;
        Usage = usage;
        CapturedAtUtc = capturedAtUtc;
    }
}

/// <summary>解码后的单帧语音事件参数（面向第三方 LabAPI 插件订阅）。</summary>
public sealed class VoicePacketCapturedEventArgs : EventArgs
{
    public uint NetId { get; }
    public int PlayerId { get; }
    public string UserId { get; }
    public string Nickname { get; }
    public string Role { get; }
    public string RoleCode { get; }
    public byte Channel { get; }
    public bool? OnLandline { get; }
    public int SampleRate { get; }
    public int SampleCount { get; }
    public float[] Samples { get; }
    public DateTime CapturedAtUtc { get; }

    public VoicePacketCapturedEventArgs(
        uint netId,
        int playerId,
        string userId,
        string nickname,
        string role,
        string roleCode,
        byte channel,
        bool? onLandline,
        int sampleRate,
        float[] samples,
        DateTime capturedAtUtc)
    {
        NetId = netId;
        PlayerId = playerId;
        UserId = userId ?? "";
        Nickname = nickname ?? "";
        Role = role ?? "";
        RoleCode = roleCode ?? "";
        Channel = channel;
        OnLandline = onLandline;
        SampleRate = sampleRate;
        Samples = samples ?? Array.Empty<float>();
        SampleCount = Samples.Length;
        CapturedAtUtc = capturedAtUtc;
    }
}

/// <summary>玩家开始说话或停止说话状态变更事件参数。</summary>
public sealed class SpeakerActivityChangedEventArgs : EventArgs
{
    public EchoSpeakerSnapshot Speaker { get; }
    public bool IsActive { get; }
    public DateTime ChangedAtUtc { get; }

    public SpeakerActivityChangedEventArgs(EchoSpeakerSnapshot speaker, bool isActive, DateTime changedAtUtc)
    {
        Speaker = speaker ?? throw new ArgumentNullException(nameof(speaker));
        IsActive = isActive;
        ChangedAtUtc = changedAtUtc;
    }
}

/// <summary>录音回合开始事件参数。</summary>
public sealed class RecordingRoundStartedEventArgs : EventArgs
{
    public string RoundBase { get; }
    public string RecordDir { get; }
    public DateTime StartedAtUtc { get; }

    public RecordingRoundStartedEventArgs(string roundBase, string recordDir, DateTime startedAtUtc)
    {
        RoundBase = roundBase ?? "";
        RecordDir = recordDir ?? "";
        StartedAtUtc = startedAtUtc;
    }
}

/// <summary>录音回合归档完成事件参数。</summary>
public sealed class RecordingRoundFinalizedEventArgs : EventArgs
{
    public string RoundBase { get; }
    public string? ZipPath { get; }
    public DateTime FinalizedAtUtc { get; }

    public RecordingRoundFinalizedEventArgs(string roundBase, string? zipPath, DateTime finalizedAtUtc)
    {
        RoundBase = roundBase ?? "";
        ZipPath = zipPath;
        FinalizedAtUtc = finalizedAtUtc;
    }
}

/// <summary>录音开关切换事件参数。</summary>
public sealed class RecordingStateChangedEventArgs : EventArgs
{
    public bool PreviousEnabled { get; }
    public bool CurrentEnabled { get; }
    public DateTime ChangedAtUtc { get; }

    public RecordingStateChangedEventArgs(bool previousEnabled, bool currentEnabled, DateTime changedAtUtc)
    {
        PreviousEnabled = previousEnabled;
        CurrentEnabled = currentEnabled;
        ChangedAtUtc = changedAtUtc;
    }
}

/// <summary>EchoExpress 对外公开 API 抽象契约（零 Unity / LabAPI 依赖，便于第三方插件集成与单元测试）。</summary>
public interface IEchoExpressApi
{
    bool IsVoiceRunning { get; }
    bool IsRecordingEnabled { get; }
    string EffectiveRecordDir { get; }
    string CurrentRoundBase { get; }
    BridgeMode BridgeMode { get; }

    EchoExpressStatusSnapshot GetStatusSnapshot();
    IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers();
    RecordingCatalogResult ListRecordings(int? limit = null);
    RecordingCatalogResult GetRecordingTimeline(string recordingId, IEnumerable<string>? include = null, IEnumerable<string>? exclude = null);
    RecordingFileResolution ResolveRecordingStream(string recordingId, string? fileKind, string? trackId = null, IEnumerable<string>? include = null, IEnumerable<string>? exclude = null);
    RecordingMixSession OpenMixSession(string recordingId, RecordingMixPlan plan);
    RecordingUsageStatus? GetUsageSnapshot(bool forceRescan = false);
    void SetRecordingEnabled(bool enabled);

    event Action<VoicePacketCapturedEventArgs>? VoicePacketCaptured;
    event Action<SpeakerActivityChangedEventArgs>? SpeakerActivityChanged;
    event Action<RecordingRoundStartedEventArgs>? RecordingRoundStarted;
    event Action<RecordingRoundFinalizedEventArgs>? RecordingRoundFinalized;
    event Action<RecordingStateChangedEventArgs>? RecordingStateChanged;
}
