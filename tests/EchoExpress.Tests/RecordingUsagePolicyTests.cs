// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EchoExpress;
using EchoExpress.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace EchoExpress.Tests;

public sealed class RecordingUsagePolicyTests : IDisposable
{
    private readonly string _tempDir;

    public RecordingUsagePolicyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "dntof_voice_usage_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Tracker_TransitionsOnExceed_SuppressesDuplicates_Recovers_AndReExceeds()
    {
        var tracker = new RecordingUsageTracker();
        const long threshold = 1000L;

        var t1 = tracker.Update(new RecordingUsageMeasurement(999L, 3), threshold, out var s1);
        Assert.Equal(RecordingUsageTransition.None, t1);
        Assert.False(s1.Exceeded);
        Assert.Equal(999L, s1.TotalBytes);
        Assert.Equal(1000L, s1.WarnTotalBytes);
        Assert.Equal(3, s1.FileCount);

        var t2 = tracker.Update(new RecordingUsageMeasurement(1000L, 4), threshold, out var s2);
        Assert.Equal(RecordingUsageTransition.Exceeded, t2);
        Assert.True(s2.Exceeded);
        Assert.True(tracker.IsExceeded);

        var t3 = tracker.Update(new RecordingUsageMeasurement(5000L, 8), threshold, out var s3);
        Assert.Equal(RecordingUsageTransition.None, t3);
        Assert.True(s3.Exceeded);

        var t4 = tracker.Update(new RecordingUsageMeasurement(500L, 2), threshold, out var s4);
        Assert.Equal(RecordingUsageTransition.Recovered, t4);
        Assert.False(s4.Exceeded);
        Assert.False(tracker.IsExceeded);

        var t5 = tracker.Update(new RecordingUsageMeasurement(200L, 1), threshold, out var s5);
        Assert.Equal(RecordingUsageTransition.None, t5);
        Assert.False(s5.Exceeded);

        var t6 = tracker.Update(new RecordingUsageMeasurement(1500L, 5), threshold, out var s6);
        Assert.Equal(RecordingUsageTransition.Exceeded, t6);
        Assert.True(s6.Exceeded);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-100000L)]
    public void Tracker_ZeroOrNegativeThreshold_DisablesWarningAndRecoversIfPreviouslyExceeded(long disabledThreshold)
    {
        Assert.Equal(0L, RecordingUsagePolicy.NormalizeThreshold(disabledThreshold));

        var tracker = new RecordingUsageTracker();

        var t0 = tracker.Update(new RecordingUsageMeasurement(10_000_000_000L, 50), disabledThreshold, out var s0);
        Assert.Equal(RecordingUsageTransition.None, t0);
        Assert.False(s0.Exceeded);
        Assert.Equal(0L, s0.WarnTotalBytes);

        Assert.Equal(RecordingUsageTransition.Exceeded,
            tracker.Update(new RecordingUsageMeasurement(2000L, 2), 1000L, out var sOn));
        Assert.True(sOn.Exceeded);

        var tOff = tracker.Update(new RecordingUsageMeasurement(2000L, 2), disabledThreshold, out var sOff);
        Assert.Equal(RecordingUsageTransition.Recovered, tOff);
        Assert.False(sOff.Exceeded);
        Assert.Equal(0L, sOff.WarnTotalBytes);
    }

    [Fact]
    public void WsPayloadAndDefaults_MatchContract()
    {
        Assert.Equal(2147483648L, RecordingUsagePolicy.DefaultWarnTotalBytes);
        Assert.Equal("recordings.size_warning", RecordingUsagePolicy.WsEventName);

        var status = new RecordingUsageStatus(totalBytes: 3_000_000_000L, warnTotalBytes: 2147483648L, fileCount: 15, exceeded: true);
        JObject payload = status.ToWsEventPayload();

        Assert.Equal(3_000_000_000L, payload["total_bytes"]!.Value<long>());
        Assert.Equal(2147483648L, payload["warn_total_bytes"]!.Value<long>());
        Assert.Equal(15, payload["file_count"]!.Value<int>());
        Assert.True(payload["exceeded"]!.Value<bool>());
    }

    [Fact]
    public void ScanDirectory_ComputesTotalBytesAndFileCountRecursively_AndToleratesMissingDir()
    {
        var missing = RecordingUsagePolicy.ScanDirectory(Path.Combine(_tempDir, "nonexistent"));
        Assert.Equal(0L, missing.TotalBytes);
        Assert.Equal(0, missing.FileCount);

        var empty = RecordingUsagePolicy.ScanDirectory("");
        Assert.Equal(0L, empty.TotalBytes);
        Assert.Equal(0, empty.FileCount);

        string voiceRoot = Path.Combine(_tempDir, "VoiceRecords");
        string nestedA = Path.Combine(voiceRoot, "2026-12");
        string nestedB = Path.Combine(nestedA, "deep");
        Directory.CreateDirectory(nestedB);

        File.WriteAllBytes(Path.Combine(voiceRoot, "voice_round_1_20261212_100000.zip"), new byte[1200]);
        File.WriteAllBytes(Path.Combine(voiceRoot, "voice_round_1_20261212_100000.player_p1.wav"), new byte[800]);
        File.WriteAllBytes(Path.Combine(nestedA, "voice_round_1_20261212_100000.speakers.json"), new byte[345]);
        File.WriteAllBytes(Path.Combine(nestedB, "extra.bin"), new byte[55]);

        var m = RecordingUsagePolicy.ScanDirectory(voiceRoot);
        Assert.Equal(4, m.FileCount);
        Assert.Equal(1200L + 800L + 345L + 55L, m.TotalBytes);

        var tracker = new RecordingUsageTracker();
        Assert.Equal(RecordingUsageTransition.Exceeded, tracker.Update(m, 2400L, out var sExceeded));
        Assert.True(sExceeded.Exceeded);
        Assert.Equal(2400L, sExceeded.TotalBytes);
        Assert.Equal(4, sExceeded.FileCount);

        File.Delete(Path.Combine(voiceRoot, "voice_round_1_20261212_100000.zip"));
        var mAfter = RecordingUsagePolicy.ScanDirectory(voiceRoot);
        Assert.Equal(3, mAfter.FileCount);
        Assert.Equal(1200L, mAfter.TotalBytes);
        Assert.Equal(RecordingUsageTransition.Recovered, tracker.Update(mAfter, 2400L, out var sRecovered));
        Assert.False(sRecovered.Exceeded);
    }

    [Fact]
    public void UsageService_StopDuringInFlightScan_DiscardsStaleResultAndSuppressesCallback()
    {
        string voiceRoot = Path.Combine(_tempDir, "VoiceStopRace");
        Directory.CreateDirectory(voiceRoot);
        File.WriteAllBytes(Path.Combine(voiceRoot, "voice_round_1_20261212_100000.zip"), new byte[4096]);

        using var enteredProvider = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);
        int transitionCallbacks = 0;

        var svc = new RecordingUsageService();
        svc.Init(
            dirProvider: () =>
            {
                enteredProvider.Set();
                allowFinish.Wait(TimeSpan.FromSeconds(5));
                return voiceRoot;
            },
            thresholdProvider: () => 1024L,
            onTransition: (_, _) => Interlocked.Increment(ref transitionCallbacks),
            scheduleInitialScan: false);

        RecordingUsageStatus? result = new RecordingUsageStatus(1, 1, 1, true);
        var scanThread = new Thread(() => result = svc.ScanNow(notifyIfChanged: true)) { IsBackground = true };
        scanThread.Start();
        Assert.True(enteredProvider.Wait(TimeSpan.FromSeconds(3)));

        svc.Stop();
        allowFinish.Set();

        Assert.True(scanThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(result);
        Assert.Null(svc.Latest);
        Assert.Equal(0, Volatile.Read(ref transitionCallbacks));
    }
}
