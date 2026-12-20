// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using EchoExpress.Bridge;
using EchoExpress;
using EchoExpress.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace EchoExpress.Tests;

[Collection("VoiceLogSerial")]
public sealed class VoiceBridgeTests : IDisposable
{
    private readonly string _tempDir;

    public VoiceBridgeTests()
    {
        VoiceLocalization.SetLanguage("zh-CN");
        VoiceLog.SetSink(null);
        VoiceLog.Configure("Info", false);
        FakeVoiceRegistry.Clear();
        FakeLegacyVoiceRegistry.Clear();
        _tempDir = Path.Combine(Path.GetTempPath(), "dntof_voice_bridge_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        VoiceLog.SetSink(null);
        VoiceLog.Configure("Info", false);
        VoiceLocalization.SetLanguage("zh-CN");
        FakeVoiceRegistry.Clear();
        FakeLegacyVoiceRegistry.Clear();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ────────────── 模拟 SLDataAPI Registry（精确对齐 PluginEndpointRegistry） ──────────────

    public sealed class AdaptedRoute
    {
        public string Path { get; set; } = "";
        public Func<AdaptedRouteRequest, string?>? Handler { get; set; }
    }

    public sealed class AdaptedRouteRequest
    {
        public string PluginId { get; set; } = "";
        public string Path { get; set; } = "";
        public string Query { get; set; } = "";
    }

    public sealed class AdaptedAction
    {
        public string Path { get; set; } = "";
        public string Description { get; set; } = "";
        public Func<AdaptedActionRequest, string?>? Handler { get; set; }
    }

    public sealed class AdaptedActionRequest
    {
        public string PluginId { get; set; } = "";
        public string Path { get; set; } = "";
        public string BodyJson { get; set; } = "{}";
        public string Actor { get; set; } = "";
        public string Transport { get; set; } = "";
    }

    public sealed class AdaptedActionException : Exception
    {
        public int StatusCode { get; }
        public AdaptedActionException(string message, int statusCode = 400) : base(message) => StatusCode = statusCode;
    }

    public sealed class RegistryEntry
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string[] Capabilities = Array.Empty<string>();
        public Func<string?>? StatusCallback;
        public List<AdaptedRoute> Routes = new();
        public List<AdaptedAction> Actions = new();
    }

    public static class FakeVoiceRegistry
    {
        private static readonly Dictionary<string, RegistryEntry> Map = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Map.Clear();
        public static RegistryEntry? Get(string id) => Map.TryGetValue(id, out var e) ? e : null;

        public static bool TryRegister(
            string id,
            string name,
            string version,
            IEnumerable<string>? capabilities,
            Func<string?>? statusCallback,
            IEnumerable<AdaptedRoute>? routes,
            out string error)
        {
            error = "";
            if (Map.ContainsKey(id))
            {
                error = $"duplicate id '{id}'";
                return false;
            }
            Map[id] = new RegistryEntry
            {
                Id = id,
                Name = name,
                Version = version,
                Capabilities = capabilities?.ToArray() ?? Array.Empty<string>(),
                StatusCallback = statusCallback,
                Routes = routes?.ToList() ?? new List<AdaptedRoute>(),
            };
            return true;
        }

        public static bool TryRegisterActions(string id, IEnumerable<AdaptedAction>? actions, out string error)
        {
            error = "";
            if (!Map.TryGetValue(id, out var e))
            {
                error = "not registered";
                return false;
            }
            e.Actions = actions?.ToList() ?? new List<AdaptedAction>();
            return true;
        }

        public static bool Unregister(string id) => Map.Remove(id);
    }

    public static class FakeLegacyVoiceRegistry
    {
        private static readonly Dictionary<string, RegistryEntry> Map = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Map.Clear();
        public static RegistryEntry? Get(string id) => Map.TryGetValue(id, out var e) ? e : null;

        public static bool TryRegister(
            string id,
            string name,
            string version,
            IEnumerable<string>? capabilities,
            Func<string?>? statusCallback,
            IEnumerable<AdaptedRoute>? routes,
            out string error)
        {
            error = "";
            Map[id] = new RegistryEntry
            {
                Id = id,
                Name = name,
                Version = version,
                Capabilities = capabilities?.ToArray() ?? Array.Empty<string>(),
                StatusCallback = statusCallback,
                Routes = routes?.ToList() ?? new List<AdaptedRoute>(),
            };
            return true;
        }

        public static bool Unregister(string id) => Map.Remove(id);
    }

    private sealed class FakeVoiceRuntime : IVoiceBridgeRuntime
    {
        public VoiceConfig Config { get; }
        public bool IsVoiceRunning { get; set; } = true;
        public int BoundPort => Config.VoicePort;
        public string BoundAddress => Config.BindAddress;
        public int ActiveClientCount { get; set; } = 2;
        public int PendingClientCount { get; set; } = 1;
        public int ActiveSpeakerCount { get; set; } = 3;
        public long TotalPackets { get; set; } = 12345;
        public bool IsRecordingEnabled { get; private set; }
        public string EffectiveRecordDir { get; }
        public string CurrentRoundBase { get; set; } = "voice_round_5_20261219_120000";
        public RecordingCatalog Catalog { get; }
        public RecordingUsageService UsageService { get; }

        public FakeVoiceRuntime(VoiceConfig config, string recordDir)
        {
            Config = config;
            EffectiveRecordDir = recordDir;
            IsRecordingEnabled = config.VoiceRecordEnabled;
            Catalog = new RecordingCatalog(recordDir);
            UsageService = new RecordingUsageService();
            UsageService.Init(
                () => EffectiveRecordDir,
                () => Config.VoiceRecordWarnTotalBytes,
                scheduleInitialScan: false);
        }

        public void SetRecordingEnabled(bool enabled)
        {
            IsRecordingEnabled = enabled;
            Config.VoiceRecordEnabled = enabled;
        }
    }

    private sealed class MemoryVoiceLogSink : IVoiceLogSink
    {
        public List<string> Entries { get; } = new();
        public void Debug(string message) => Entries.Add("DEBUG:" + message);
        public void Info(string message) => Entries.Add("INFO:" + message);
        public void Warn(string message) => Entries.Add("WARN:" + message);
        public void Error(string message) => Entries.Add("ERROR:" + message);
    }

    // ──────────────────── 测试用例 ────────────────────

    [Fact]
    public void StandaloneConfigLogAndAuthPolicy_WorkIndependentlyWithoutSlDataApi()
    {
        var cfg = new VoiceConfig();
        Assert.True(cfg.VoiceEnabled);
        Assert.Equal("0.0.0.0", cfg.BindAddress);
        Assert.Equal(8082, cfg.VoicePort);
        Assert.False(cfg.AllowAnonymous);
        Assert.False(cfg.VoiceRecordEnabled);
        Assert.Equal(RecordingUsagePolicy.DefaultWarnTotalBytes, cfg.VoiceRecordWarnTotalBytes);
        Assert.True(cfg.SlDataApiBridgeEnabled);

        // Fail-closed: non-anonymous with empty token rejects
        Assert.False(VoiceAuthPolicy.TryAuthenticate(cfg, "anything", out _, out string codeMissing));
        Assert.Equal(VoiceLocalization.CodeTokenNotConfigured, codeMissing);

        // Configured token accepts Bearer and X-DNTOF-Voice-Key, rejects wrong token
        cfg.AccessToken = "SecretVoiceToken#2026";
        string? bearer = VoiceAuthPolicy.ExtractTokenFromRawHeader("GET /ws HTTP/1.1\r\nAuthorization: Bearer SecretVoiceToken#2026\r\n\r\n");
        Assert.Equal("SecretVoiceToken#2026", bearer);
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, bearer, out _, out _));

        string? headerKey = VoiceAuthPolicy.ExtractTokenFromRawHeader("GET /status HTTP/1.1\r\nX-DNTOF-Voice-Key: SecretVoiceToken#2026\r\n\r\n");
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, headerKey, out _, out _));

        Assert.False(VoiceAuthPolicy.TryAuthenticate(cfg, "wrong", out _, out string codeUnauth));
        Assert.Equal(VoiceLocalization.CodeUnauthorized, codeUnauth);

        // AllowAnonymous permits empty token
        cfg.AllowAnonymous = true;
        Assert.True(VoiceAuthPolicy.TryAuthenticate(cfg, null, out _, out _));

        // VoiceLog sink injection & level filtering & control-char sanitization
        var sink = new MemoryVoiceLogSink();
        VoiceLog.SetSink(sink);
        VoiceLog.Configure("Warn", debugFlag: false);
        VoiceLog.Debug("ignored-debug");
        VoiceLog.Info("ignored-info");
        VoiceLog.Warn("bad\r\nline");
        Assert.Single(sink.Entries);
        Assert.Equal(@"WARN:bad\r\nline", sink.Entries[0]);
    }

    [Fact]
    public void Bridge_WhenSlDataApiAbsentOrDisabled_DegradesSilentlyToStandalone()
    {
        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);

        // 1. SLDataAPI absent -> Standalone
        using (var bridge = new EchoExpressSlDataApiBridge(runtime, registryType: null, version: "1.0.0"))
        {
            BridgeAttachResult res = bridge.Attach();
            Assert.Equal(BridgeMode.Standalone, res.Mode);
            Assert.False(bridge.IsAttached);
            Assert.False(bridge.Detach());
        }

        // 2. Config disables bridge even if registry is present
        cfg.SlDataApiBridgeEnabled = false;
        using (var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeVoiceRegistry), version: "1.0.0"))
        {
            BridgeAttachResult res = bridge.Attach();
            Assert.Equal(BridgeMode.Standalone, res.Mode);
            Assert.Null(FakeVoiceRegistry.Get(EchoExpressSlDataApiBridge.PluginId));
        }
    }

    [Fact]
    public void Bridge_WhenAttachedToSimulatedRegistry_ExposesStatusCatalogUsageAndActions()
    {
        string recId = "voice_round_1_20261219_100000";
        File.WriteAllBytes(Path.Combine(_tempDir, RecordingFiles.ZipFileName(recId)), new byte[512]);

        var cfg = new VoiceConfig
        {
            VoicePort = 8099,
            BindAddress = "127.0.0.1",
            VoiceRecordEnabled = false,
            VoiceRecordDir = _tempDir,
            VoiceRecordWarnTotalBytes = 1000L,
            SlDataApiBridgeEnabled = true,
            AllowBridgeRecordingToggle = true,
        };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);
        runtime.UsageService.ScanNow(notifyIfChanged: false);

        using var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeVoiceRegistry), version: "1.0.0");
        BridgeAttachResult res = bridge.Attach();

        Assert.Equal(BridgeMode.AttachedFull, res.Mode);
        Assert.True(bridge.IsAttached);

        RegistryEntry? entry = FakeVoiceRegistry.Get("echoexpress");
        Assert.NotNull(entry);
        Assert.Equal("EchoExpress", entry!.Name);
        Assert.Contains("voice.stream", entry.Capabilities);
        Assert.Contains("voice.recording", entry.Capabilities);

        // 1. statusCallback
        JObject statusCb = JObject.Parse(entry.StatusCallback!()!);
        Assert.True(statusCb["ok"]!.Value<bool>());
        Assert.Equal("echoexpress", statusCb["plugin"]!.ToString());
        Assert.Equal(8099, statusCb["voice"]!["port"]!.Value<int>());
        Assert.Equal(2, statusCb["voice"]!["active_clients"]!.Value<int>());
        Assert.Equal("voice_round_5_20261219_120000", statusCb["recording"]!["current_round"]!.ToString());
        Assert.Equal(512L, statusCb["usage"]!["total_bytes"]!.Value<long>());
        Assert.False(statusCb["usage"]!["exceeded"]!.Value<bool>());

        // 2. Read-only route: status
        AdaptedRoute statusRoute = entry.Routes.Single(r => r.Path == "status");
        JObject statusResp = JObject.Parse(statusRoute.Handler!(new AdaptedRouteRequest { PluginId = "echoexpress", Path = "status" })!);
        Assert.True(statusResp["ok"]!.Value<bool>());

        // 3. Read-only route: catalog
        AdaptedRoute catalogRoute = entry.Routes.Single(r => r.Path == "catalog");
        JObject catalogResp = JObject.Parse(catalogRoute.Handler!(new AdaptedRouteRequest { PluginId = "echoexpress", Path = "catalog", Query = "limit=10" })!);
        Assert.True(catalogResp["ok"]!.Value<bool>());
        Assert.Equal(2, catalogResp["data"]!["count"]!.Value<int>()); // finalized recId + CurrentRoundBase

        // 4. Read-only route: usage
        AdaptedRoute usageRoute = entry.Routes.Single(r => r.Path == "usage");
        JObject usageResp = JObject.Parse(usageRoute.Handler!(new AdaptedRouteRequest { PluginId = "echoexpress", Path = "usage" })!);
        Assert.Equal(512L, usageResp["usage"]!["total_bytes"]!.Value<long>());

        // 5. Action route: usage_refresh after adding file pushing over 1000-byte quota
        File.WriteAllBytes(Path.Combine(_tempDir, "voice_round_2_20261219_110000.zip"), new byte[700]);
        AdaptedAction refreshAction = entry.Actions.Single(a => a.Path == "usage_refresh");
        JObject refreshResp = JObject.Parse(refreshAction.Handler!(new AdaptedActionRequest
        {
            PluginId = "echoexpress",
            Path = "usage_refresh",
            Actor = "ops-bot",
            BodyJson = "{}",
        })!);
        Assert.True(refreshResp["ok"]!.Value<bool>());
        Assert.True(refreshResp["refreshed"]!.Value<bool>());
        Assert.Equal("ops-bot", refreshResp["caller"]!.ToString());
        Assert.Equal(1212L, refreshResp["usage"]!["total_bytes"]!.Value<long>());
        Assert.True(refreshResp["usage"]!["exceeded"]!.Value<bool>());

        // 6. Action route: recording_toggle (enable, query, invalid body -> 400, forbidden by config -> 403)
        AdaptedAction toggleAction = entry.Actions.Single(a => a.Path == "recording_toggle");
        JObject toggleOn = JObject.Parse(toggleAction.Handler!(new AdaptedActionRequest
        {
            PluginId = "echoexpress",
            Path = "recording_toggle",
            Actor = "admin",
            BodyJson = "{\"enabled\":true}",
        })!);
        Assert.True(toggleOn["recording_enabled"]!.Value<bool>());
        Assert.False(toggleOn["previous_enabled"]!.Value<bool>());
        Assert.True(toggleOn["changed"]!.Value<bool>());
        Assert.True(runtime.IsRecordingEnabled);

        // Query only (empty body)
        JObject toggleQuery = JObject.Parse(toggleAction.Handler!(new AdaptedActionRequest
        {
            PluginId = "echoexpress",
            Path = "recording_toggle",
            Actor = "admin",
            BodyJson = "{}",
        })!);
        Assert.True(toggleQuery["recording_enabled"]!.Value<bool>());
        Assert.False(toggleQuery["changed"]!.Value<bool>());

        // Bad type -> 400 AdaptedActionException
        var badEx = Assert.Throws<AdaptedActionException>(() => toggleAction.Handler!(new AdaptedActionRequest
        {
            PluginId = "echoexpress",
            Path = "recording_toggle",
            BodyJson = "{\"enabled\":\"yes\"}",
        }));
        Assert.Equal(400, badEx.StatusCode);

        // Forbidden by config -> 403 AdaptedActionException
        cfg.AllowBridgeRecordingToggle = false;
        var forbidEx = Assert.Throws<AdaptedActionException>(() => toggleAction.Handler!(new AdaptedActionRequest
        {
            PluginId = "echoexpress",
            Path = "recording_toggle",
            BodyJson = "{\"enabled\":false}",
        }));
        Assert.Equal(403, forbidEx.StatusCode);
        Assert.True(runtime.IsRecordingEnabled);

        // Detach cleans up cleanly
        Assert.True(bridge.Detach());
        Assert.Null(FakeVoiceRegistry.Get("echoexpress"));
    }

    [Fact]
    public void Bridge_WithLegacyRegistryWithoutActions_DegradesGracefullyToReadOnly()
    {
        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);

        using var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeLegacyVoiceRegistry), version: "1.0.0");
        BridgeAttachResult res = bridge.Attach();

        Assert.Equal(BridgeMode.AttachedReadOnly, res.Mode);
        Assert.True(bridge.IsAttached);

        RegistryEntry? entry = FakeLegacyVoiceRegistry.Get("echoexpress");
        Assert.NotNull(entry);
        Assert.Equal(3, entry!.Routes.Count);
        Assert.Empty(entry.Actions);

        Assert.True(bridge.Detach());
        Assert.Null(FakeLegacyVoiceRegistry.Get("echoexpress"));
    }

    [Theory]
    [InlineData("limit=%ZZ")]
    [InlineData("limit=%2")]
    [InlineData("limit=%")]
    [InlineData("%ZZ=1&limit=1")]
    [InlineData("a=%E0%A4%A&limit=1")]
    [InlineData("limit=+1+")]
    [InlineData("limit=-999999")]
    [InlineData("limit=999999999999999999999")]
    public void CatalogRoute_MalformedPercentEncodingAndEdgeQueries_DoNotThrow(string query)
    {
        File.WriteAllBytes(Path.Combine(_tempDir, RecordingFiles.ZipFileName("voice_round_1_20261219_100000")), new byte[128]);
        File.WriteAllBytes(Path.Combine(_tempDir, RecordingFiles.ZipFileName("voice_round_2_20261219_100500")), new byte[128]);

        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);
        using var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeVoiceRegistry), version: "1.0.0");
        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        AdaptedRoute catalogRoute = FakeVoiceRegistry.Get("echoexpress")!.Routes.Single(r => r.Path == "catalog");
        string? raw = catalogRoute.Handler!(new AdaptedRouteRequest
        {
            PluginId = "echoexpress",
            Path = "catalog",
            Query = query,
        });

        Assert.NotNull(raw);
        JObject json = JObject.Parse(raw!);
        Assert.True(json["ok"]!.Value<bool>());
        Assert.NotNull(json["data"]!["recordings"]);
    }

    [Fact]
    public void CatalogRoute_OversizedQueryString_DoesNotThrow()
    {
        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);
        using var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeVoiceRegistry), version: "1.0.0");
        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        string longQuery = "pad=" + new string('x', 16384) + "&limit=5";
        AdaptedRoute catalogRoute = FakeVoiceRegistry.Get("echoexpress")!.Routes.Single(r => r.Path == "catalog");
        JObject json = JObject.Parse(catalogRoute.Handler!(new AdaptedRouteRequest
        {
            PluginId = "echoexpress",
            Path = "catalog",
            Query = longQuery,
        })!);
        Assert.True(json["ok"]!.Value<bool>());
    }

    [Fact]
    public void Bridge_DisablingConfigAndReattaching_DetachesExistingRegistration()
    {
        var cfg = new VoiceConfig { VoiceRecordDir = _tempDir, SlDataApiBridgeEnabled = true };
        var runtime = new FakeVoiceRuntime(cfg, _tempDir);
        using var bridge = new EchoExpressSlDataApiBridge(runtime, typeof(FakeVoiceRegistry), version: "1.0.0");

        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);
        Assert.NotNull(FakeVoiceRegistry.Get("echoexpress"));

        cfg.SlDataApiBridgeEnabled = false;
        BridgeAttachResult res = bridge.Attach();
        Assert.Equal(BridgeMode.Standalone, res.Mode);
        Assert.False(bridge.IsAttached);
        Assert.Null(FakeVoiceRegistry.Get("echoexpress"));
    }

    [Fact]
    public void AuthPolicy_BlankBearerDoesNotShadowCustomHeaderAndNullConfigFailsClosed()
    {
        string raw = "GET /ws HTTP/1.1\r\nAuthorization: Bearer    \r\nX-DNTOF-Voice-Key: fallback-secret\r\n\r\n";
        Assert.Equal("fallback-secret", VoiceAuthPolicy.ExtractTokenFromRawHeader(raw));

        Assert.False(VoiceAuthPolicy.TryAuthenticate(null!, "any", out _, out string code));
        Assert.Equal(VoiceLocalization.CodeInternalError, code);
    }

    private sealed class OverloadedContainsKeyTarget
    {
        private readonly object _present;
        public OverloadedContainsKeyTarget(object present) => _present = present;
        public bool ContainsKey(int id) => id == 1;
        public int ContainsKey(string s) => s.Length;
        public bool ContainsKey(object key) => ReferenceEquals(key, _present);
    }

    [Fact]
    public void LandlineCallProbe_OverloadedContainsKey_ResolvesCompatibleMethodWithoutAmbiguousMatch()
    {
        object present = new object();
        object absent = new object();
        var target = new OverloadedContainsKeyTarget(present);

        Assert.True(LandlineCallProbe.EvaluateIsOnLandline(target, present));
        Assert.False(LandlineCallProbe.EvaluateIsOnLandline(target, absent));
    }

    // ────────────── 模拟宿主：同时暴露 PluginEndpointRegistry 与 RecordingUsageBridge ──────────────

    private static class SimulatedHostWithUsageBridge
    {
        public static class PluginEndpointRegistry
        {
            private static readonly Dictionary<string, RegistryEntry> Map = new(StringComparer.OrdinalIgnoreCase);

            public static void Clear()
            {
                Map.Clear();
                RecordingUsageBridge.Reset();
            }

            public static bool TryRegister(
                string id,
                string name,
                string version,
                IEnumerable<string>? capabilities,
                Func<string?>? statusCallback,
                IEnumerable<AdaptedRoute>? routes,
                out string error)
            {
                error = "";
                if (Map.ContainsKey(id))
                {
                    error = "duplicate";
                    return false;
                }
                Map[id] = new RegistryEntry
                {
                    Id = id,
                    Name = name,
                    Version = version,
                    Capabilities = capabilities?.ToArray() ?? Array.Empty<string>(),
                    StatusCallback = statusCallback,
                    Routes = routes?.ToList() ?? new List<AdaptedRoute>(),
                };
                return true;
            }

            public static bool TryRegisterActions(string id, IEnumerable<AdaptedAction>? actions, out string error)
            {
                error = "";
                if (!Map.TryGetValue(id, out var e))
                {
                    error = "not registered";
                    return false;
                }
                e.Actions = actions?.ToList() ?? new List<AdaptedAction>();
                return true;
            }

            public static bool Unregister(string id)
            {
                bool removed = Map.Remove(id);
                if (removed && string.Equals(id, "echoexpress", StringComparison.OrdinalIgnoreCase))
                    RecordingUsageBridge.Clear();
                return removed;
            }
        }

        public static class RecordingUsageBridge
        {
            private static readonly object Gate = new object();
            public static readonly List<(string PluginId, JObject Payload, string Transition)> Published = new();
            public static JObject? Latest { get; private set; }

            public static void Reset()
            {
                lock (Gate)
                {
                    Published.Clear();
                    Latest = null;
                }
            }

            public static void Clear()
            {
                lock (Gate)
                    Latest = null;
            }

            public static bool Publish(string pluginId, string payloadJson, string transition)
            {
                JObject obj = JObject.Parse(payloadJson);
                lock (Gate)
                {
                    Latest = (JObject)obj.DeepClone();
                    Published.Add((pluginId, obj, transition));
                }
                return true;
            }

            public static List<(string PluginId, JObject Payload, string Transition)> SnapshotPublished()
            {
                lock (Gate)
                    return Published.ToList();
            }

            public static JObject? SnapshotLatest()
            {
                lock (Gate)
                    return Latest == null ? null : (JObject)Latest.DeepClone();
            }
        }
    }

    private static void WaitForCondition(Func<bool> condition, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(5))
                Assert.Fail(failureMessage);
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void Bridge_PushesRecordingUsageAndTransitionsToSlDataApiRecordingUsageBridge()
    {
        SimulatedHostWithUsageBridge.PluginEndpointRegistry.Clear();
        string recDir = Path.Combine(_tempDir, "usage_bridge_rec");
        Directory.CreateDirectory(recDir);

        var cfg = new VoiceConfig
        {
            VoiceRecordDir = recDir,
            VoiceRecordWarnTotalBytes = 1000L,
            SlDataApiBridgeEnabled = true,
        };
        var runtime = new FakeVoiceRuntime(cfg, recDir);
        using var bridge = new EchoExpressSlDataApiBridge(
            runtime,
            typeof(SimulatedHostWithUsageBridge.PluginEndpointRegistry),
            version: "1.0.0");

        // 先完成一次扫描，让 Attach 走缓存发布，避免与 Latest==null 时的异步初扫竞态。
        runtime.UsageService.ScanNow(notifyIfChanged: true);
        Assert.NotNull(runtime.UsageService.Latest);
        Assert.Equal(0L, runtime.UsageService.Latest!.TotalBytes);

        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        var published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Single(published);
        Assert.Equal("echoexpress", published[0].PluginId);
        Assert.Equal("none", published[0].Transition);
        Assert.Equal(0L, published[0].Payload["total_bytes"]!.Value<long>());
        Assert.Equal(0, published[0].Payload["file_count"]!.Value<int>());

        // 1. 低于阈值：transition=none，更新缓存
        string f1 = Path.Combine(recDir, "voice_round_1_20261220_100000.zip");
        File.WriteAllBytes(f1, new byte[400]);
        runtime.UsageService.ScanNow(notifyIfChanged: true);

        published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Equal(2, published.Count);
        var p1 = published[1];
        Assert.Equal("echoexpress", p1.PluginId);
        Assert.Equal("none", p1.Transition);
        Assert.Equal(400L, p1.Payload["total_bytes"]!.Value<long>());
        Assert.Equal(1000L, p1.Payload["warn_total_bytes"]!.Value<long>());
        Assert.Equal(1, p1.Payload["file_count"]!.Value<int>());
        Assert.False(p1.Payload["exceeded"]!.Value<bool>());

        // 2. 超过阈值：transition=exceeded
        string f2 = Path.Combine(recDir, "voice_round_2_20261220_100500.zip");
        File.WriteAllBytes(f2, new byte[800]);
        runtime.UsageService.ScanNow(notifyIfChanged: true);

        published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Equal(3, published.Count);
        var p2 = published[2];
        Assert.Equal("exceeded", p2.Transition);
        Assert.Equal(1200L, p2.Payload["total_bytes"]!.Value<long>());
        Assert.Equal(2, p2.Payload["file_count"]!.Value<int>());
        Assert.True(p2.Payload["exceeded"]!.Value<bool>());

        // 3. 持续超限：transition=none（仍更新 /control/logs/status 缓存，不重复推告警）
        string f3 = Path.Combine(recDir, "voice_round_3_20261220_101000.zip");
        File.WriteAllBytes(f3, new byte[300]);
        runtime.UsageService.ScanNow(notifyIfChanged: true);

        published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Equal(4, published.Count);
        Assert.Equal("none", published[3].Transition);
        Assert.Equal(1500L, SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotLatest()!["total_bytes"]!.Value<long>());

        // 4. 清理恢复：transition=recovered
        File.Delete(f2);
        File.Delete(f3);
        runtime.UsageService.ScanNow(notifyIfChanged: true);

        published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Equal(5, published.Count);
        var p4 = published[4];
        Assert.Equal("recovered", p4.Transition);
        Assert.Equal(400L, p4.Payload["total_bytes"]!.Value<long>());
        Assert.False(p4.Payload["exceeded"]!.Value<bool>());

        // 5. Detach 后清除缓存且后续扫描不再推送
        Assert.True(bridge.Detach());
        Assert.Null(SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotLatest());
        runtime.UsageService.ScanNow(notifyIfChanged: true);
        Assert.Equal(5, SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished().Count);
    }

    [Fact]
    public void Bridge_AttachAfterInitialScan_ImmediatelyPublishesCachedUsage()
    {
        SimulatedHostWithUsageBridge.PluginEndpointRegistry.Clear();
        string recDir = Path.Combine(_tempDir, "usage_bridge_preexisting");
        Directory.CreateDirectory(recDir);
        File.WriteAllBytes(Path.Combine(recDir, "voice_round_1_20261220_100000.zip"), new byte[1500]);

        var cfg = new VoiceConfig
        {
            VoiceRecordDir = recDir,
            VoiceRecordWarnTotalBytes = 1000L,
            SlDataApiBridgeEnabled = true,
        };
        var runtime = new FakeVoiceRuntime(cfg, recDir);
        // 在 Attach 之前已完成扫描
        runtime.UsageService.ScanNow(notifyIfChanged: true);
        Assert.NotNull(runtime.UsageService.Latest);
        Assert.True(runtime.UsageService.Latest!.Exceeded);

        using var bridge = new EchoExpressSlDataApiBridge(
            runtime,
            typeof(SimulatedHostWithUsageBridge.PluginEndpointRegistry),
            version: "1.0.0");
        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        var published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Single(published);
        var first = published[0];
        Assert.Equal("exceeded", first.Transition);
        Assert.Equal(1500L, first.Payload["total_bytes"]!.Value<long>());
    }

    [Fact]
    public void Bridge_AttachWithoutCachedUsage_PublishesInitialScanOnce()
    {
        SimulatedHostWithUsageBridge.PluginEndpointRegistry.Clear();
        string recDir = Path.Combine(_tempDir, "usage_bridge_attach_scan");
        Directory.CreateDirectory(recDir);

        var cfg = new VoiceConfig
        {
            VoiceRecordDir = recDir,
            VoiceRecordWarnTotalBytes = 1000L,
            SlDataApiBridgeEnabled = true,
        };
        var runtime = new FakeVoiceRuntime(cfg, recDir);
        Assert.Null(runtime.UsageService.Latest);

        using var bridge = new EchoExpressSlDataApiBridge(
            runtime,
            typeof(SimulatedHostWithUsageBridge.PluginEndpointRegistry),
            version: "1.0.0");
        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        WaitForCondition(
            () => runtime.UsageService.Latest != null
                && SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished().Count >= 1,
            "Attach 后应完成初扫并向 RecordingUsageBridge 发布一次占用状态。");

        var published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Single(published);
        Assert.Equal("none", published[0].Transition);
        Assert.Equal(0L, published[0].Payload["total_bytes"]!.Value<long>());
        Assert.Equal(0, published[0].Payload["file_count"]!.Value<int>());

        string f1 = Path.Combine(recDir, "voice_round_1_20261220_100000.zip");
        File.WriteAllBytes(f1, new byte[400]);
        runtime.UsageService.ScanNow(notifyIfChanged: true);

        published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Equal(2, published.Count);
        Assert.Equal("none", published[1].Transition);
        Assert.Equal(400L, published[1].Payload["total_bytes"]!.Value<long>());
        Assert.Equal(1, published[1].Payload["file_count"]!.Value<int>());
    }

    [Fact]
    public void Bridge_AttachWhileInitialScanInFlight_DoesNotPublishSameSnapshotTwice()
    {
        SimulatedHostWithUsageBridge.PluginEndpointRegistry.Clear();
        string recDir = Path.Combine(_tempDir, "usage_bridge_inflight_scan");
        Directory.CreateDirectory(recDir);
        File.WriteAllBytes(Path.Combine(recDir, "voice_round_1_20261220_100000.zip"), new byte[1500]);

        var cfg = new VoiceConfig
        {
            VoiceRecordDir = recDir,
            VoiceRecordWarnTotalBytes = 1000L,
            SlDataApiBridgeEnabled = true,
        };
        var runtime = new FakeVoiceRuntime(cfg, recDir);
        runtime.UsageService.ScheduleScan();

        using var bridge = new EchoExpressSlDataApiBridge(
            runtime,
            typeof(SimulatedHostWithUsageBridge.PluginEndpointRegistry),
            version: "1.0.0");
        Assert.Equal(BridgeMode.AttachedFull, bridge.Attach().Mode);

        WaitForCondition(
            () => runtime.UsageService.Latest != null
                && SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished().Count >= 1,
            "在途初扫完成后应向 RecordingUsageBridge 发布占用状态。");

        // 给可能的重复派发扫描留出完成窗口，确认不会把同一占用状态发布第二次。
        WaitForCondition(
            () => !runtime.UsageService.HasPendingOrActiveScan,
            "初扫结束后扫描队列应回到空闲。");

        var published = SimulatedHostWithUsageBridge.RecordingUsageBridge.SnapshotPublished();
        Assert.Single(published);
        Assert.Equal("exceeded", published[0].Transition);
        Assert.Equal(1500L, published[0].Payload["total_bytes"]!.Value<long>());
        Assert.True(published[0].Payload["exceeded"]!.Value<bool>());
    }
}
