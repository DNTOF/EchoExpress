// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EchoExpress.Api;
using EchoExpress.Bridge;
using EchoExpress.Services;
using Xunit;

namespace EchoExpress.Tests;

[Collection("VoiceLogSerial")]
public sealed class EchoExpressApiTests : IDisposable
{
    private readonly string _tempDir;

    public EchoExpressApiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "echoexpress-api-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        EchoExpressApi.Detach();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeRuntimeProvider : IEchoExpressRuntimeProvider
    {
        public bool IsVoiceRunning { get; set; } = true;
        public string BoundAddress { get; set; } = "0.0.0.0";
        public int BoundPort { get; set; } = 8082;
        public int ActiveClientCount { get; set; } = 2;
        public int PendingClientCount { get; set; } = 1;
        public int ActiveSpeakerCount => ActiveSpeakers.Count;
        public long TotalPackets { get; set; } = 420;
        public bool IsRecordingEnabled { get; set; } = true;
        public string EffectiveRecordDir { get; }
        public string CurrentRoundBase { get; set; } = "voice_round_1_20261219_210000";
        public BridgeMode BridgeMode { get; set; } = BridgeMode.Standalone;
        public RecordingCatalog Catalog { get; }
        public RecordingUsageService UsageService { get; }
        public List<EchoSpeakerSnapshot> ActiveSpeakers { get; } = new();

        public FakeRuntimeProvider(string recordDir)
        {
            EffectiveRecordDir = recordDir;
            Catalog = new RecordingCatalog(recordDir);
            UsageService = new RecordingUsageService();
            UsageService.Init(() => recordDir, () => 1024 * 1024, scheduleInitialScan: false);
        }

        public IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers() => ActiveSpeakers;

        public void SetRecordingEnabled(bool enabled)
        {
            IsRecordingEnabled = enabled;
        }
    }

    [Fact]
    public void StatusSnapshot_ReturnsExpectedRuntimeFields()
    {
        var fixedNow = new DateTime(2026, 12, 19, 13, 0, 0, DateTimeKind.Utc);
        var provider = new FakeRuntimeProvider(_tempDir);
        provider.ActiveSpeakers.Add(new EchoSpeakerSnapshot(
            netId: 101,
            playerId: 7,
            userId: "76561198000000001@steam",
            nickname: "Alpha",
            role: "九尾狐指挥官",
            roleCode: "NtfCaptain",
            channel: 2,
            onLandline: false,
            lastSeenUtc: fixedNow));

        var host = new EchoExpressApiHost(provider, () => fixedNow);

        EchoExpressStatusSnapshot snap = host.GetStatusSnapshot();
        Assert.True(snap.IsVoiceRunning);
        Assert.Equal("0.0.0.0", snap.BoundAddress);
        Assert.Equal(8082, snap.BoundPort);
        Assert.Equal(2, snap.ActiveClientCount);
        Assert.Equal(1, snap.PendingClientCount);
        Assert.Equal(1, snap.ActiveSpeakerCount);
        Assert.Equal(420, snap.TotalPackets);
        Assert.True(snap.IsRecordingEnabled);
        Assert.Equal(_tempDir, snap.EffectiveRecordDir);
        Assert.Equal(BridgeMode.Standalone, snap.BridgeMode);
        Assert.Equal(fixedNow, snap.CapturedAtUtc);

        IReadOnlyList<EchoSpeakerSnapshot> speakers = host.GetActiveSpeakers();
        Assert.Single(speakers);
        Assert.Equal("Alpha", speakers[0].Nickname);
        Assert.Equal(7, speakers[0].PlayerId);
    }

    [Fact]
    public void SetRecordingEnabled_RaisesStateChangedOnlyWhenValueChanges()
    {
        var provider = new FakeRuntimeProvider(_tempDir);
        var host = new EchoExpressApiHost(provider);
        var events = new List<RecordingStateChangedEventArgs>();
        host.RecordingStateChanged += e => events.Add(e);

        host.SetRecordingEnabled(true); // unchanged
        Assert.Empty(events);

        host.SetRecordingEnabled(false);
        Assert.Single(events);
        Assert.True(events[0].PreviousEnabled);
        Assert.False(events[0].CurrentEnabled);
        Assert.False(host.IsRecordingEnabled);

        host.SetRecordingEnabled(true);
        Assert.Equal(2, events.Count);
        Assert.False(events[1].PreviousEnabled);
        Assert.True(events[1].CurrentEnabled);
    }

    [Fact]
    public void Events_IsolateThrowingSubscriberAndDeliverToOthers()
    {
        var provider = new FakeRuntimeProvider(_tempDir);
        var host = new EchoExpressApiHost(provider);

        int delivered = 0;
        host.VoicePacketCaptured += _ => throw new InvalidOperationException("boom");
        host.VoicePacketCaptured += e =>
        {
            delivered++;
            Assert.Equal(48000, e.SampleRate);
            Assert.Equal(3, e.SampleCount);
        };

        var pkt = new VoicePacketCapturedEventArgs(
            netId: 55,
            playerId: 3,
            userId: "u@steam",
            nickname: "Tester",
            role: "D级人员",
            roleCode: "ClassD",
            channel: 1,
            onLandline: null,
            sampleRate: 48000,
            samples: new[] { 0.1f, -0.2f, 0.3f },
            capturedAtUtc: DateTime.UtcNow);

        host.PublishVoicePacket(pkt);
        Assert.Equal(1, delivered);
    }

    [Fact]
    public void StaticFacade_AttachDetachAndForwardEvents()
    {
        EchoExpressApi.Detach();
        Assert.False(EchoExpressApi.IsAvailable);
        Assert.Null(EchoExpressApi.GetStatusSnapshot());
        Assert.Equal(503, EchoExpressApi.ListRecordings().Status);

        var provider = new FakeRuntimeProvider(_tempDir);
        var host = new EchoExpressApiHost(provider);
        EchoExpressApi.Attach(host);

        Assert.True(EchoExpressApi.IsAvailable);
        Assert.NotNull(EchoExpressApi.GetStatusSnapshot());
        Assert.True(EchoExpressApi.ListRecordings().Success);

        int staticRoundStarts = 0;
        int staticRoundFinals = 0;
        int staticStateChanges = 0;
        Action<RecordingRoundStartedEventArgs> onStart = e =>
        {
            if (e.RoundBase == "voice_round_9_20261219_211000") staticRoundStarts++;
        };
        Action<RecordingRoundFinalizedEventArgs> onFin = e =>
        {
            if (e.RoundBase == "voice_round_9_20261219_211000") staticRoundFinals++;
        };
        Action<RecordingStateChangedEventArgs> onState = _ => staticStateChanges++;

        EchoExpressApi.RecordingRoundStarted += onStart;
        EchoExpressApi.RecordingRoundFinalized += onFin;
        EchoExpressApi.RecordingStateChanged += onState;
        try
        {
            EchoExpressApi.RaiseRecordingRoundStarted("voice_round_9_20261219_211000", _tempDir);
            EchoExpressApi.RaiseRecordingRoundFinalized("voice_round_9_20261219_211000", null);
            EchoExpressApi.SetRecordingEnabled(false);

            Assert.Equal(1, staticRoundStarts);
            Assert.Equal(1, staticRoundFinals);
            Assert.Equal(1, staticStateChanges);
        }
        finally
        {
            EchoExpressApi.RecordingRoundStarted -= onStart;
            EchoExpressApi.RecordingRoundFinalized -= onFin;
            EchoExpressApi.RecordingStateChanged -= onState;
            EchoExpressApi.Detach(host);
        }

        Assert.False(EchoExpressApi.IsAvailable);
    }

    [Fact]
    public void UsageSnapshot_ScansConfiguredDirectory()
    {
        var provider = new FakeRuntimeProvider(_tempDir);
        File.WriteAllBytes(Path.Combine(_tempDir, "voice_round_1_20261219_210000.zip"), new byte[2048]);
        var host = new EchoExpressApiHost(provider);

        RecordingUsageStatus? usage = host.GetUsageSnapshot(forceRescan: true);
        Assert.NotNull(usage);
        Assert.True(usage!.TotalBytes >= 2048);
    }

    [Fact]
    public void RaiseEvents_IgnoreNullOrBlankArgumentsWithoutThrowing()
    {
        var provider = new FakeRuntimeProvider(_tempDir);
        var host = new EchoExpressApiHost(provider);
        EchoExpressApi.Attach(host);

        int instancePacketCount = 0;
        int staticPacketCount = 0;
        int instanceSpeakerCount = 0;
        int staticSpeakerCount = 0;
        int instanceStartCount = 0;
        int staticStartCount = 0;
        int instanceFinCount = 0;
        int staticFinCount = 0;

        host.VoicePacketCaptured += _ => instancePacketCount++;
        host.SpeakerActivityChanged += _ => instanceSpeakerCount++;
        host.RecordingRoundStarted += _ => instanceStartCount++;
        host.RecordingRoundFinalized += _ => instanceFinCount++;

        Action<VoicePacketCapturedEventArgs> onStaticPkt = _ => staticPacketCount++;
        Action<SpeakerActivityChangedEventArgs> onStaticSpeaker = _ => staticSpeakerCount++;
        Action<RecordingRoundStartedEventArgs> onStaticStart = _ => staticStartCount++;
        Action<RecordingRoundFinalizedEventArgs> onStaticFin = _ => staticFinCount++;

        EchoExpressApi.VoicePacketCaptured += onStaticPkt;
        EchoExpressApi.SpeakerActivityChanged += onStaticSpeaker;
        EchoExpressApi.RecordingRoundStarted += onStaticStart;
        EchoExpressApi.RecordingRoundFinalized += onStaticFin;
        try
        {
            EchoExpressApi.RaiseVoicePacket(null!);
            EchoExpressApi.RaiseSpeakerActivityChanged(null!, true);
            EchoExpressApi.RaiseRecordingRoundStarted("", _tempDir);
            EchoExpressApi.RaiseRecordingRoundStarted("   ", _tempDir);
            EchoExpressApi.RaiseRecordingRoundFinalized("", null);
            EchoExpressApi.RaiseRecordingRoundFinalized("   ", "/tmp/a.zip");

            Assert.Equal(0, instancePacketCount);
            Assert.Equal(0, staticPacketCount);
            Assert.Equal(0, instanceSpeakerCount);
            Assert.Equal(0, staticSpeakerCount);
            Assert.Equal(0, instanceStartCount);
            Assert.Equal(0, staticStartCount);
            Assert.Equal(0, instanceFinCount);
            Assert.Equal(0, staticFinCount);
        }
        finally
        {
            EchoExpressApi.VoicePacketCaptured -= onStaticPkt;
            EchoExpressApi.SpeakerActivityChanged -= onStaticSpeaker;
            EchoExpressApi.RecordingRoundStarted -= onStaticStart;
            EchoExpressApi.RecordingRoundFinalized -= onStaticFin;
            EchoExpressApi.Detach(host);
        }
    }

    [Fact]
    public void SetRecordingEnabled_ConcurrentToggles_DispatchStateChangeOnce()
    {
        var provider = new FakeRuntimeProvider(_tempDir) { IsRecordingEnabled = true };
        var host = new EchoExpressApiHost(provider);
        EchoExpressApi.Attach(host);

        int instanceChanges = 0;
        int staticChanges = 0;
        host.RecordingStateChanged += _ => Interlocked.Increment(ref instanceChanges);
        Action<RecordingStateChangedEventArgs> onStatic = _ => Interlocked.Increment(ref staticChanges);
        EchoExpressApi.RecordingStateChanged += onStatic;

        const int threadCount = 8;
        using var barrier = new Barrier(threadCount);
        try
        {
            Thread[] threads = new Thread[threadCount];
            for (int i = 0; i < threadCount; i++)
            {
                threads[i] = new Thread(() =>
                {
                    barrier.SignalAndWait();
                    host.SetRecordingEnabled(false);
                })
                { IsBackground = true };
                threads[i].Start();
            }
            for (int i = 0; i < threadCount; i++)
                Assert.True(threads[i].Join(TimeSpan.FromSeconds(5)));

            Assert.False(host.IsRecordingEnabled);
            Assert.Equal(1, Volatile.Read(ref instanceChanges));
            Assert.Equal(1, Volatile.Read(ref staticChanges));
        }
        finally
        {
            EchoExpressApi.RecordingStateChanged -= onStatic;
            EchoExpressApi.Detach(host);
        }
    }

    [Fact]
    public void StaticFacade_DetachWithOldHostDoesNotClearNewHost()
    {
        var host1 = new EchoExpressApiHost(new FakeRuntimeProvider(_tempDir));
        var host2 = new EchoExpressApiHost(new FakeRuntimeProvider(_tempDir));

        EchoExpressApi.Attach(host1);
        EchoExpressApi.Attach(host2);
        EchoExpressApi.Detach(host1);

        Assert.True(EchoExpressApi.IsAvailable);
        Assert.Same(host2, EchoExpressApi.Current);

        EchoExpressApi.Detach(host2);
        Assert.False(EchoExpressApi.IsAvailable);
    }
}
