// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using EchoExpress;
using EchoExpress.Api;
using EchoExpress.Bridge;
using EchoExpress.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace EchoExpress.Tests;

/// <summary>
/// 明确验证 EchoExpress 在未安装 SLDataAPI 时的独立启动、配置、公开 API、录音目录与混音行为。
/// </summary>
[Collection("VoiceLogSerial")]
public sealed class StandaloneIndependenceTests : IDisposable
{
    private readonly string _tempDir;

    public StandaloneIndependenceTests()
    {
        VoiceLocalization.SetLanguage("zh-CN");
        VoiceLog.SetSink(null);
        VoiceLog.Configure("Info", false);
        EchoExpressApi.Detach();
        _tempDir = Path.Combine(Path.GetTempPath(), "dntof_echoexpress_standalone_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        EchoExpressApi.Detach();
        VoiceLog.SetSink(null);
        VoiceLog.Configure("Info", false);
        VoiceLocalization.SetLanguage("zh-CN");
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class CapturingLogger : IBridgeLogger
    {
        public List<string> Infos { get; } = new();
        public List<string> Warns { get; } = new();
        public List<string> Errors { get; } = new();

        public void Info(string message) => Infos.Add(message);
        public void Warn(string message) => Warns.Add(message);
        public void Error(string message) => Errors.Add(message);
    }

    private sealed class StandaloneRuntimeProvider : IEchoExpressRuntimeProvider
    {
        public bool IsVoiceRunning { get; set; } = true;
        public string BoundAddress { get; set; } = "127.0.0.1";
        public int BoundPort { get; set; } = 8082;
        public int ActiveClientCount { get; set; }
        public int PendingClientCount { get; set; }
        public int ActiveSpeakerCount => Speakers.Count;
        public long TotalPackets { get; set; }
        public bool IsRecordingEnabled { get; set; }
        public string EffectiveRecordDir { get; }
        public string CurrentRoundBase { get; set; } = "";
        public BridgeMode BridgeMode { get; set; } = BridgeMode.Standalone;
        public RecordingCatalog Catalog { get; }
        public RecordingUsageService UsageService { get; }
        public List<EchoSpeakerSnapshot> Speakers { get; } = new();

        public StandaloneRuntimeProvider(string recordDir, VoiceConfig config)
        {
            EffectiveRecordDir = recordDir;
            IsRecordingEnabled = config.VoiceRecordEnabled;
            BoundAddress = config.BindAddress;
            BoundPort = config.VoicePort;
            Catalog = new RecordingCatalog(recordDir);
            UsageService = new RecordingUsageService();
            UsageService.Init(() => recordDir, () => config.VoiceRecordWarnTotalBytes, scheduleInitialScan: false);
        }

        public IReadOnlyList<EchoSpeakerSnapshot> GetActiveSpeakers() => Speakers;

        public void SetRecordingEnabled(bool enabled) => IsRecordingEnabled = enabled;
    }

    [Fact]
    public void TestProcess_DoesNotLoadSlDataApiAssembly()
    {
        Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
        Assert.DoesNotContain(loaded, asm =>
        {
            string? name = null;
            try { name = asm.GetName().Name; } catch { }
            return string.Equals(name, "SLDataAPI", StringComparison.OrdinalIgnoreCase);
        });
        Assert.Null(SlDataApiBridgeAdapter.DiscoverRegistryType());
    }

    [Fact]
    public void PluginProject_HasNoCompileTimeSlDataApiReference()
    {
        string repoRoot = FindRepoRoot();
        string csproj = File.ReadAllText(Path.Combine(repoRoot, "EchoExpress", "EchoExpress.csproj"));
        Assert.DoesNotContain("SLDataAPI.dll", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<Reference Include=\"SLDataAPI\"", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HintPath>$(SLDATAAPI", csproj, StringComparison.OrdinalIgnoreCase);

        string testsProj = File.ReadAllText(Path.Combine(repoRoot, "tests", "EchoExpress.Tests", "EchoExpress.Tests.csproj"));
        Assert.DoesNotContain("SLDataAPI.dll", testsProj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<Reference Include=\"SLDataAPI\"", testsProj, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DefaultConfig_IsStandaloneReadyWithoutSlDataApi()
    {
        var cfg = new VoiceConfig();
        Assert.True(cfg.VoiceEnabled);
        Assert.False(cfg.AllowAnonymous);
        Assert.Equal("", cfg.AccessToken);
        Assert.Empty(cfg.AccessTokens);
        Assert.False(cfg.VoiceRecordEnabled);
        Assert.Equal("", cfg.VoiceRecordDir);
        Assert.True(cfg.SlDataApiBridgeEnabled);
        Assert.True(cfg.AllowBridgeRecordingToggle);

        // 独立模式 fail-closed：未配置令牌时拒绝访问，错误文案不假定必须安装 SLDataAPI。
        Assert.False(VoiceAuthPolicy.TryAuthenticate(cfg, "anything", out string message, out string code));
        Assert.Equal(VoiceLocalization.CodeTokenNotConfigured, code);
        Assert.DoesNotContain("SLDataAPI", message, StringComparison.OrdinalIgnoreCase);

        cfg.AccessToken = "standalone-secret";
        string? bearer = VoiceAuthPolicy.ExtractTokenFromRawHeader(
            "GET /status HTTP/1.1\r\nAuthorization: Bearer standalone-secret\r\n\r\n");
        Assert.Equal("standalone-secret", bearer);
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, bearer, out _, out _));

        string? nativeHeader = VoiceAuthPolicy.ExtractTokenFromRawHeader(
            "GET /ws HTTP/1.1\r\nX-DNTOF-Voice-Key: standalone-secret\r\n\r\n");
        Assert.Equal("standalone-secret", nativeHeader);
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, nativeHeader, out _, out _));
    }

    [Fact]
    public void OptionalCompatHeader_StillWorksButIsNotRequiredForStandaloneAuth()
    {
        var cfg = new VoiceConfig { AccessToken = "standalone-secret" };
        string? compat = VoiceAuthPolicy.ExtractTokenFromRawHeader(
            "GET /status HTTP/1.1\r\nX-SLDataAPI-Key: standalone-secret\r\n\r\n");
        Assert.Equal("standalone-secret", compat);
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, compat, out _, out _));

        // 仅提供独立头即可通过，不依赖兼容头。
        string? nativeOnly = VoiceAuthPolicy.ExtractTokenFromRawHeader(
            "GET /status HTTP/1.1\r\nX-DNTOF-Voice-Key: standalone-secret\r\n\r\n");
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, nativeOnly, out _, out _));
    }

    [Fact]
    public void BridgeAutoDetect_WithoutSlDataApi_StaysStandaloneAndSilent()
    {
        var logger = new CapturingLogger();
        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeStandaloneBridgeRuntime(cfg, _tempDir);

        using var bridge = new EchoExpressSlDataApiBridge(runtime, version: "1.0.0", logger: logger);
        BridgeAttachResult result = bridge.Attach();

        Assert.Equal(BridgeMode.Standalone, result.Mode);
        Assert.False(result.IsAttached);
        Assert.False(bridge.IsAttached);
        Assert.Null(result.Error);
        Assert.Empty(logger.Errors);
        Assert.Empty(logger.Warns);
        Assert.DoesNotContain(logger.Infos, msg => msg.IndexOf("SLDataAPI", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.False(bridge.Detach());
    }

    [Fact]
    public void PublicApi_StandaloneBoot_ListsCatalogScansUsageAndMixesWithoutSlDataApi()
    {
        const string recordingId = "voice_round_3_20261222_150000";
        WriteStandaloneRecordingFixture(recordingId);

        var cfg = new VoiceConfig
        {
            BindAddress = "127.0.0.1",
            VoicePort = 18082,
            VoiceRecordEnabled = true,
            VoiceRecordDir = _tempDir,
            VoiceRecordWarnTotalBytes = 1024 * 1024,
            SlDataApiBridgeEnabled = true,
        };

        var provider = new StandaloneRuntimeProvider(_tempDir, cfg)
        {
            CurrentRoundBase = "",
            TotalPackets = 12,
        };
        provider.Speakers.Add(new EchoSpeakerSnapshot(
            netId: 9,
            playerId: 4,
            userId: "76561198000000004@steam",
            nickname: "Standalone",
            role: "科学家",
            roleCode: "Scientist",
            channel: 1,
            onLandline: null,
            lastSeenUtc: DateTime.UtcNow));

        var host = new EchoExpressApiHost(provider);
        EchoExpressApi.Attach(host);
        try
        {
            Assert.True(EchoExpressApi.IsAvailable);
            Assert.Equal(BridgeMode.Standalone, host.BridgeMode);

            EchoExpressStatusSnapshot? snap = EchoExpressApi.GetStatusSnapshot();
            Assert.NotNull(snap);
            Assert.True(snap!.IsVoiceRunning);
            Assert.Equal("127.0.0.1", snap.BoundAddress);
            Assert.Equal(18082, snap.BoundPort);
            Assert.Equal(BridgeMode.Standalone, snap.BridgeMode);
            Assert.Equal(1, snap.ActiveSpeakerCount);
            Assert.True(snap.IsRecordingEnabled);

            IReadOnlyList<EchoSpeakerSnapshot> speakers = EchoExpressApi.GetActiveSpeakers();
            Assert.Single(speakers);
            Assert.Equal("Standalone", speakers[0].Nickname);

            RecordingCatalogResult list = EchoExpressApi.ListRecordings(limit: 10);
            Assert.True(list.Success);
            JObject listData = Assert.IsType<JObject>(list.Data);
            Assert.True(listData["count"]!.Value<int>() >= 1);

            RecordingCatalogResult timeline = EchoExpressApi.GetRecordingTimeline(recordingId);
            Assert.True(timeline.Success);
            JObject timelineData = Assert.IsType<JObject>(timeline.Data);
            Assert.Equal(2, timelineData["version"]!.Value<int>());

            RecordingFileResolution mix = EchoExpressApi.ResolveRecordingStream(recordingId, "mix");
            Assert.True(mix.Success);
            Assert.NotNull(mix.MixPlan);
            using (RecordingMixSession session = EchoExpressApi.Current!.OpenMixSession(recordingId, mix.MixPlan!))
            {
                byte[] wav = new byte[mix.MixPlan!.TotalBytes];
                int read = session.ReadBytes(0, wav, 0, wav.Length);
                Assert.Equal(wav.Length, read);
                Assert.Equal((byte)'R', wav[0]);
                Assert.Equal((byte)'I', wav[1]);
                Assert.Equal((byte)'F', wav[2]);
                Assert.Equal((byte)'F', wav[3]);
            }

            RecordingUsageStatus? usage = EchoExpressApi.GetUsageSnapshot(forceRescan: true);
            Assert.NotNull(usage);
            Assert.True(usage!.TotalBytes > 0);

            EchoExpressApi.SetRecordingEnabled(false);
            Assert.False(host.IsRecordingEnabled);
        }
        finally
        {
            EchoExpressApi.Detach(host);
        }

        Assert.False(EchoExpressApi.IsAvailable);
        Assert.Equal(503, EchoExpressApi.ListRecordings().Status);
    }

    [Fact]
    public void PublicApi_WhenPluginNotAttached_ReturnsStandaloneNotReadyWithoutSlDataApiErrors()
    {
        EchoExpressApi.Detach();
        Assert.False(EchoExpressApi.IsAvailable);
        Assert.Null(EchoExpressApi.GetStatusSnapshot());
        Assert.Empty(EchoExpressApi.GetActiveSpeakers());
        Assert.Null(EchoExpressApi.GetUsageSnapshot());

        RecordingCatalogResult list = EchoExpressApi.ListRecordings();
        Assert.False(list.Success);
        Assert.Equal(503, list.Status);
        Assert.Equal("NOT_READY", list.Code);
        Assert.DoesNotContain("SLDataAPI", list.Message ?? "", StringComparison.OrdinalIgnoreCase);

        RecordingFileResolution stream = EchoExpressApi.ResolveRecordingStream("voice_round_1_20261222_150000", "mix");
        Assert.False(stream.Success);
        Assert.Equal(503, stream.ErrorStatus);
        Assert.DoesNotContain("SLDataAPI", stream.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private void WriteStandaloneRecordingFixture(string recordingId)
    {
        short[] p4 = Enumerable.Repeat((short)1200, 480).ToArray();
        short[] p8 = Enumerable.Repeat((short)800, 480).ToArray();
        string p4Path = Path.Combine(_tempDir, RecordingFiles.TrackFileName(recordingId, "p4"));
        string p8Path = Path.Combine(_tempDir, RecordingFiles.TrackFileName(recordingId, "p8"));
        byte[] p4Bytes = WriteTrackWav(p4Path, p4);
        byte[] p8Bytes = WriteTrackWav(p8Path, p8);

        const long durationMs = 20;
        var builder = new SpeakerTimelineBuilder();
        builder.OnFrame(4u, 4, "Standalone", "u4", "Proximity", 0.0, 0, 480, null);
        builder.OnFrame(8u, 8, "Peer", "u8", "Radio", 0.0, 0, 480, null);
        builder.CloseAll(durationMs);

        var trackMetas = new[]
        {
            new SpeakerTrackMeta("p4", 4, "u4", "Standalone", RecordingFiles.TrackFileName(recordingId, "p4"), 480, p4Bytes.Length, Sha256Hex(p4Bytes)),
            new SpeakerTrackMeta("p8", 8, "u8", "Peer", RecordingFiles.TrackFileName(recordingId, "p8"), 480, p8Bytes.Length, Sha256Hex(p8Bytes)),
        };

        string speakersJson = builder.ToJObject(
                durationMs,
                3,
                new DateTime(2026, 12, 22, 15, 0, 0, DateTimeKind.Utc),
                trackMetas,
                recordingId)
            .ToString(Newtonsoft.Json.Formatting.None);
        File.WriteAllBytes(
            Path.Combine(_tempDir, RecordingFiles.SpeakersFileName(recordingId)),
            new UTF8Encoding(false).GetBytes(speakersJson));
        File.WriteAllBytes(Path.Combine(_tempDir, RecordingFiles.ZipFileName(recordingId)), new byte[] { 0x50, 0x4B, 0x03, 0x04 });
    }

    private static byte[] WriteTrackWav(string path, short[] samples)
    {
        byte[] header = RecordingMixer.BuildWavHeader(samples.Length);
        byte[] all = new byte[header.Length + samples.Length * 2];
        Buffer.BlockCopy(header, 0, all, 0, header.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            all[44 + i * 2] = (byte)(samples[i] & 0xFF);
            all[44 + i * 2 + 1] = (byte)((samples[i] >> 8) & 0xFF);
        }
        File.WriteAllBytes(path, all);
        return all;
    }

    private static string Sha256Hex(byte[] data)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EchoExpress", "EchoExpress.csproj")) &&
                File.Exists(Path.Combine(dir.FullName, "EchoExpress.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Unable to locate EchoExpress repository root from test output directory.");
    }

    private sealed class FakeStandaloneBridgeRuntime : IVoiceBridgeRuntime
    {
        public VoiceConfig Config { get; }
        public bool IsVoiceRunning => true;
        public int BoundPort => Config.VoicePort;
        public string BoundAddress => Config.BindAddress;
        public int ActiveClientCount => 0;
        public int PendingClientCount => 0;
        public int ActiveSpeakerCount => 0;
        public long TotalPackets => 0;
        public bool IsRecordingEnabled => Config.VoiceRecordEnabled;
        public string EffectiveRecordDir { get; }
        public string CurrentRoundBase => "";
        public RecordingCatalog Catalog { get; }
        public RecordingUsageService UsageService { get; }

        public FakeStandaloneBridgeRuntime(VoiceConfig config, string recordDir)
        {
            Config = config;
            EffectiveRecordDir = recordDir;
            Catalog = new RecordingCatalog(recordDir);
            UsageService = new RecordingUsageService();
            UsageService.Init(() => recordDir, () => config.VoiceRecordWarnTotalBytes, scheduleInitialScan: false);
        }

        public void SetRecordingEnabled(bool enabled) => Config.VoiceRecordEnabled = enabled;
    }
}
