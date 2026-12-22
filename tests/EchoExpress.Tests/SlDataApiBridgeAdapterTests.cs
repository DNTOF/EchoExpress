// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using EchoExpress.Bridge;
using Xunit;

namespace EchoExpress.Tests;

public sealed class SlDataApiBridgeAdapterTests : IDisposable
{
    public SlDataApiBridgeAdapterTests()
    {
        FakeFullRegistry.Clear();
        FakeLegacyRegistry.Clear();
        FakeRejectActionsRegistry.Clear();
        FakeFailingRegistry.Clear();
        FakeBlockingRegistry.Reset();
        FakeOverloadedRegistry.Clear();
        FakeBadRouteOnlyRegistry.Clear();
        FakeBadActionRegistry.Clear();
    }

    public void Dispose()
    {
        FakeFullRegistry.Clear();
        FakeLegacyRegistry.Clear();
        FakeRejectActionsRegistry.Clear();
        FakeFailingRegistry.Clear();
        FakeBlockingRegistry.Reset();
        FakeOverloadedRegistry.Clear();
        FakeBadRouteOnlyRegistry.Clear();
        FakeBadActionRegistry.Clear();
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

    // ────────────── 与 SLDataAPI.Integrations.PluginEndpointRegistry 签名严格一致的模拟类型 ──────────────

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
        public string Role { get; set; } = "";
        public string KeyFingerprint { get; set; } = "";
        public string RemoteIp { get; set; } = "";
    }

    public sealed class AdaptedActionException : Exception
    {
        public int StatusCode { get; }
        public AdaptedActionException(string message, int statusCode = 400) : base(message) => StatusCode = statusCode;
    }

    public sealed class FakeRegistrationEntry
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string[] Capabilities = Array.Empty<string>();
        public Func<string?>? StatusCallback;
        public List<AdaptedRoute> Routes = new();
        public List<AdaptedAction> Actions = new();
    }

    public static class FakeFullRegistry
    {
        private static readonly Dictionary<string, FakeRegistrationEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Entries.Clear();

        public static FakeRegistrationEntry? Get(string id) =>
            Entries.TryGetValue(id, out var e) ? e : null;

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
            if (Entries.ContainsKey(id))
            {
                error = $"duplicate id '{id}'";
                return false;
            }
            Entries[id] = new FakeRegistrationEntry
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
            if (!Entries.TryGetValue(id, out var e))
            {
                error = $"plugin '{id}' not registered";
                return false;
            }
            e.Actions = actions?.ToList() ?? new List<AdaptedAction>();
            return true;
        }

        public static bool Unregister(string id) => Entries.Remove(id);
    }

    /// <summary>模拟旧版 SLDataAPI：有 TryRegister 和 Unregister，但缺少 TryRegisterActions。</summary>
    public static class FakeLegacyRegistry
    {
        private static readonly Dictionary<string, FakeRegistrationEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Entries.Clear();
        public static FakeRegistrationEntry? Get(string id) => Entries.TryGetValue(id, out var e) ? e : null;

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
            Entries[id] = new FakeRegistrationEntry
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

        public static bool Unregister(string id) => Entries.Remove(id);
    }

    /// <summary>模拟 TryRegister 成功但 TryRegisterActions 拒绝的场景。</summary>
    public static class FakeRejectActionsRegistry
    {
        private static readonly Dictionary<string, FakeRegistrationEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Entries.Clear();
        public static FakeRegistrationEntry? Get(string id) => Entries.TryGetValue(id, out var e) ? e : null;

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
            Entries[id] = new FakeRegistrationEntry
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
            error = "actions disabled by policy";
            return false;
        }

        public static bool Unregister(string id) => Entries.Remove(id);
    }

    /// <summary>模拟 TryRegister 抛出异常或返回失败的场景。</summary>
    public static class FakeFailingRegistry
    {
        public static bool ThrowOnRegister { get; set; }

        public static void Clear() => ThrowOnRegister = false;

        public static bool TryRegister(
            string id,
            string name,
            string version,
            IEnumerable<string>? capabilities,
            Func<string?>? statusCallback,
            IEnumerable<AdaptedRoute>? routes,
            out string error)
        {
            if (ThrowOnRegister)
                throw new InvalidOperationException("host registry crashed");
            error = "rejected by host";
            return false;
        }

        public static bool Unregister(string id) => false;
    }

    // ──────────────────── 测试用例 ────────────────────

    [Fact]
    public void TryAttach_WhenSlDataApiNotLoaded_FallsBackToStandaloneWithoutException()
    {
        var logger = new CapturingLogger();
        // 默认自动探测（当前测试进程未加载 SLDataAPI）与显式 null 均应进入 Standalone
        using var autoAdapter = new SlDataApiBridgeAdapter(logger);
        using var nullAdapter = new SlDataApiBridgeAdapter(registryType: null, logger: logger);

        var reg = BuildSampleRegistration("dntof.standalone_demo");

        BridgeAttachResult r1 = autoAdapter.TryAttach(reg);
        Assert.Equal(BridgeMode.Standalone, r1.Mode);
        Assert.False(r1.IsAttached);
        Assert.False(r1.ActionsRegistered);
        Assert.Null(r1.Error);
        Assert.Equal(BridgeMode.Standalone, autoAdapter.Mode);
        Assert.False(autoAdapter.Detach());

        BridgeAttachResult r2 = nullAdapter.TryAttach(reg);
        Assert.Equal(BridgeMode.Standalone, r2.Mode);
        Assert.False(r2.IsAttached);
        Assert.Empty(logger.Errors);
        Assert.Empty(logger.Warns);
        Assert.DoesNotContain(logger.Infos, msg => msg.IndexOf("SLDataAPI", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void TryAttach_WithFullRegistry_RegistersStatusRoutesAndActionsAndDispatchesCorrectly()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeFullRegistry), logger);

        BridgeActionContext? capturedCtx = null;
        string? capturedRouteArg = null;

        var reg = new BridgeRegistration
        {
            Id = "dntof.demo",
            Name = "DNTOF Demo",
            Version = "1.2.3",
            Capabilities = new[] { "demo.read", "demo.write" },
            StatusCallback = () => "{\"ok\":true,\"ready\":true}",
            Routes = new[]
            {
                new BridgeRoute
                {
                    Path = "info",
                    Handler = arg =>
                    {
                        capturedRouteArg = arg;
                        return $"{{\"ok\":true,\"arg\":\"{arg}\"}}";
                    },
                },
            },
            Actions = new[]
            {
                new BridgeAction
                {
                    Path = "echo",
                    Description = "Echo payload",
                    Handler = ctx =>
                    {
                        capturedCtx = ctx;
                        return $"{{\"ok\":true,\"caller\":\"{ctx.CallerName}\",\"body\":{ctx.RawBody}}}";
                    },
                },
                new BridgeAction
                {
                    Path = "reject",
                    Description = "Reject with 422",
                    Handler = _ => throw new BridgeActionException("bad payload", 422),
                },
            },
        };

        BridgeAttachResult res = adapter.TryAttach(reg);
        Assert.Equal(BridgeMode.AttachedFull, res.Mode);
        Assert.True(res.IsAttached);
        Assert.True(res.ActionsRegistered);
        Assert.Equal("dntof.demo", adapter.RegisteredId);

        FakeRegistrationEntry? entry = FakeFullRegistry.Get("dntof.demo");
        Assert.NotNull(entry);
        Assert.Equal("DNTOF Demo", entry!.Name);
        Assert.Equal("1.2.3", entry.Version);
        Assert.Equal(new[] { "demo.read", "demo.write" }, entry.Capabilities);

        // StatusCallback
        Assert.Equal("{\"ok\":true,\"ready\":true}", entry.StatusCallback?.Invoke());

        // Read-only route dispatch (with query and without query)
        AdaptedRoute route = Assert.Single(entry.Routes);
        Assert.Equal("info", route.Path);
        string? routeRespWithQuery = route.Handler!.Invoke(new AdaptedRouteRequest
        {
            PluginId = "dntof.demo",
            Path = "info",
            Query = "limit=10",
        });
        Assert.Equal("limit=10", capturedRouteArg);
        Assert.Equal("limit=10", JObject.Parse(routeRespWithQuery!)["arg"]!.ToString());

        string? routeRespNoQuery = route.Handler!.Invoke(new AdaptedRouteRequest
        {
            PluginId = "dntof.demo",
            Path = "info",
        });
        Assert.Equal("info", capturedRouteArg);
        Assert.Equal("info", JObject.Parse(routeRespNoQuery!)["arg"]!.ToString());

        // Action dispatch & full context mapping
        AdaptedAction echoAction = entry.Actions.Single(a => a.Path == "echo");
        Assert.Equal("Echo payload", echoAction.Description);
        string? actionResp = echoAction.Handler!.Invoke(new AdaptedActionRequest
        {
            PluginId = "dntof.demo",
            Path = "echo",
            BodyJson = "{\"n\":42}",
            Actor = "admin-key-1",
            Transport = "ws",
            Role = "admin",
            KeyFingerprint = "fp-abc",
            RemoteIp = "127.0.0.1",
        });
        Assert.NotNull(capturedCtx);
        Assert.Equal("dntof.demo", capturedCtx!.PluginId);
        Assert.Equal("echo", capturedCtx.Path);
        Assert.Equal("admin-key-1", capturedCtx.CallerName);
        Assert.Equal("admin", capturedCtx.Role);
        Assert.Equal("fp-abc", capturedCtx.KeyFingerprint);
        Assert.Equal("127.0.0.1", capturedCtx.RemoteIp);
        Assert.Equal("ws", capturedCtx.Transport);
        Assert.Equal("{\"n\":42}", capturedCtx.RawBody);

        JObject actionJson = JObject.Parse(actionResp!);
        Assert.True(actionJson["ok"]!.Value<bool>());
        Assert.Equal("admin-key-1", actionJson["caller"]!.ToString());
        Assert.Equal(42, actionJson["body"]!["n"]!.Value<int>());

        // BridgeActionException translates to host AdaptedActionException with StatusCode preserved
        AdaptedAction rejectAction = entry.Actions.Single(a => a.Path == "reject");
        AdaptedActionException thrown = Assert.Throws<AdaptedActionException>(() =>
            rejectAction.Handler!.Invoke(new AdaptedActionRequest { PluginId = "dntof.demo", Path = "reject" }));
        Assert.Equal(422, thrown.StatusCode);
        Assert.Equal("bad payload", thrown.Message);

        // Detach invokes Unregister and cleans up cleanly
        Assert.True(adapter.Detach());
        Assert.Null(FakeFullRegistry.Get("dntof.demo"));
        Assert.Equal(BridgeMode.Standalone, adapter.Mode);
        Assert.False(adapter.IsAttached);
        Assert.Null(adapter.RegisteredId);
        // Repeat Detach is idempotent
        Assert.False(adapter.Detach());
    }

    [Fact]
    public void TryAttach_WithLegacyRegistryMissingTryRegisterActions_DegradesGracefullyToReadOnly()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeLegacyRegistry), logger);

        BridgeAttachResult res = adapter.TryAttach(BuildSampleRegistration("dntof.legacy_target"));

        Assert.Equal(BridgeMode.AttachedReadOnly, res.Mode);
        Assert.True(res.IsAttached);
        Assert.False(res.ActionsRegistered);
        Assert.NotNull(res.Error);
        Assert.Empty(logger.Errors);
        Assert.NotEmpty(logger.Warns);

        FakeRegistrationEntry? entry = FakeLegacyRegistry.Get("dntof.legacy_target");
        Assert.NotNull(entry);
        Assert.Equal("{\"ok\":true}", entry!.StatusCallback?.Invoke());
        Assert.Single(entry.Routes);
        Assert.Empty(entry.Actions);

        // Detach still cleans up the read-only registration
        Assert.True(adapter.Detach());
        Assert.Null(FakeLegacyRegistry.Get("dntof.legacy_target"));
    }

    [Fact]
    public void TryAttach_WhenTryRegisterActionsReturnsFalse_DegradesToReadOnly()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeRejectActionsRegistry), logger);

        BridgeAttachResult res = adapter.TryAttach(BuildSampleRegistration("dntof.reject_actions"));

        Assert.Equal(BridgeMode.AttachedReadOnly, res.Mode);
        Assert.True(res.IsAttached);
        Assert.False(res.ActionsRegistered);
        Assert.Contains("actions disabled", res.Error);
        Assert.NotNull(FakeRejectActionsRegistry.Get("dntof.reject_actions"));
    }

    [Fact]
    public void TryAttach_WhenTryRegisterFailsOrThrows_ReturnsFailedWithoutCrashing()
    {
        var logger = new CapturingLogger();

        // 1. TryRegister returns false
        using var adapter1 = new SlDataApiBridgeAdapter(typeof(FakeFailingRegistry), logger);
        BridgeAttachResult r1 = adapter1.TryAttach(BuildSampleRegistration("dntof.fail_return"));
        Assert.Equal(BridgeMode.Failed, r1.Mode);
        Assert.False(r1.IsAttached);
        Assert.Equal("rejected by host", r1.Error);
        Assert.Equal("rejected by host", adapter1.LastError);

        // 2. TryRegister throws
        FakeFailingRegistry.ThrowOnRegister = true;
        using var adapter2 = new SlDataApiBridgeAdapter(typeof(FakeFailingRegistry), logger);
        BridgeAttachResult r2 = adapter2.TryAttach(BuildSampleRegistration("dntof.fail_throw"));
        Assert.Equal(BridgeMode.Failed, r2.Mode);
        Assert.False(r2.IsAttached);
        Assert.Contains("host registry crashed", r2.Error);
        Assert.NotEmpty(logger.Errors);

        // 3. Duplicate ID in FullRegistry
        using var first = new SlDataApiBridgeAdapter(typeof(FakeFullRegistry), logger);
        using var second = new SlDataApiBridgeAdapter(typeof(FakeFullRegistry), logger);
        Assert.Equal(BridgeMode.AttachedFull, first.TryAttach(BuildSampleRegistration("dntof.dup")).Mode);
        BridgeAttachResult dupRes = second.TryAttach(BuildSampleRegistration("dntof.dup"));
        Assert.Equal(BridgeMode.Failed, dupRes.Mode);
        Assert.Contains("duplicate id", dupRes.Error);
    }

    private static BridgeRegistration BuildSampleRegistration(string id) => new BridgeRegistration
    {
        Id = id,
        Name = "Sample Plugin",
        Version = "1.0.0",
        Capabilities = new[] { "sample.cap" },
        StatusCallback = () => "{\"ok\":true}",
        Routes = new[]
        {
            new BridgeRoute { Path = "status", Handler = _ => "{\"ok\":true}" },
        },
        Actions = new[]
        {
            new BridgeAction { Path = "ping", Description = "Ping action", Handler = _ => "{\"pong\":true}" },
        },
    };

    // ──────────────────── 并发生命周期 / 重载筛选 / 畸形 DTO 回归测试 ────────────────────

    public static class FakeBlockingRegistry
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<string> Registered = new(StringComparer.OrdinalIgnoreCase);
        public static ManualResetEventSlim EnteredTryRegister = new ManualResetEventSlim(false);
        public static ManualResetEventSlim AllowContinue = new ManualResetEventSlim(false);

        public static void Reset()
        {
            lock (Gate) Registered.Clear();
            EnteredTryRegister.Reset();
            AllowContinue.Reset();
        }

        public static bool Contains(string id)
        {
            lock (Gate) return Registered.Contains(id);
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
            lock (Gate) Registered.Add(id);
            EnteredTryRegister.Set();
            AllowContinue.Wait(TimeSpan.FromSeconds(5));
            return true;
        }

        public static bool TryRegisterActions(string id, IEnumerable<AdaptedAction>? actions, out string error)
        {
            error = "";
            return true;
        }

        public static bool Unregister(string id)
        {
            lock (Gate) return Registered.Remove(id);
        }
    }

    public sealed class BrokenRouteNoWritableHandler
    {
        public string Path { get; set; } = "";
        public Action<int>? Handler { get; set; }
    }

    public sealed class BrokenActionIncompatibleHandler
    {
        public string Path { get; set; } = "";
        public string Description { get; set; } = "";
        public Func<int, int>? Handler { get; set; }
    }

    public static class FakeOverloadedRegistry
    {
        private static readonly Dictionary<string, FakeRegistrationEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

        public static void Clear() => Entries.Clear();
        public static FakeRegistrationEntry? Get(string id) => Entries.TryGetValue(id, out var e) ? e : null;

        // 泛型及参数类型不兼容的干扰重载（位于正确重载之前）
        public static bool TryRegister<T>(
            string id, string name, string version,
            IEnumerable<string>? caps, Func<string?>? status, IEnumerable<T>? routes, out string error)
        {
            error = "wrong generic overload";
            return false;
        }

        public static bool TryRegister(
            string id, string name, string version,
            int flags, Action? status, string? rawRoutes, out string error)
        {
            error = "wrong parameter types overload";
            return false;
        }

        public static bool TryRegister(
            string id, string name, string version,
            IEnumerable<string>? caps, Func<string?>? status, IEnumerable<BrokenRouteNoWritableHandler>? routes, out string error)
        {
            error = "wrong route dto overload";
            return false;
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
            Entries[id] = new FakeRegistrationEntry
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

        public static bool TryRegisterActions<T>(string id, IEnumerable<T>? actions, out string error)
        {
            error = "wrong generic actions overload";
            return false;
        }

        public static bool TryRegisterActions(string id, string rawJson, out string error)
        {
            error = "wrong string actions overload";
            return false;
        }

        public static bool TryRegisterActions(string id, IEnumerable<BrokenActionIncompatibleHandler>? actions, out string error)
        {
            error = "wrong action dto overload";
            return false;
        }

        public static bool TryRegisterActions(string id, IEnumerable<AdaptedAction>? actions, out string error)
        {
            error = "";
            if (!Entries.TryGetValue(id, out var e))
            {
                error = "not registered";
                return false;
            }
            e.Actions = actions?.ToList() ?? new List<AdaptedAction>();
            return true;
        }

        public static bool Unregister(string id) => Entries.Remove(id);
    }

    public static class FakeBadRouteOnlyRegistry
    {
        public static int RegisterCalls { get; private set; }
        public static void Clear() => RegisterCalls = 0;

        public static bool TryRegister(
            string id, string name, string version,
            IEnumerable<string>? caps, Func<string?>? status,
            IEnumerable<BrokenRouteNoWritableHandler>? routes, out string error)
        {
            RegisterCalls++;
            error = "";
            return true;
        }

        public static bool Unregister(string id) => true;
    }

    public static class FakeBadActionRegistry
    {
        private static readonly Dictionary<string, FakeRegistrationEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public static int ActionRegisterCalls { get; private set; }

        public static void Clear()
        {
            Entries.Clear();
            ActionRegisterCalls = 0;
        }

        public static FakeRegistrationEntry? Get(string id) => Entries.TryGetValue(id, out var e) ? e : null;

        public static bool TryRegister(
            string id, string name, string version,
            IEnumerable<string>? capabilities, Func<string?>? statusCallback,
            IEnumerable<AdaptedRoute>? routes, out string error)
        {
            error = "";
            Entries[id] = new FakeRegistrationEntry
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

        public static bool TryRegisterActions(string id, IEnumerable<BrokenActionIncompatibleHandler>? actions, out string error)
        {
            ActionRegisterCalls++;
            error = "";
            return true;
        }

        public static bool Unregister(string id) => Entries.Remove(id);
    }

    [Fact]
    public void TryAttach_ConcurrentDispose_UnregistersCleanlyAndPreventsReattach()
    {
        var logger = new CapturingLogger();
        var adapter = new SlDataApiBridgeAdapter(typeof(FakeBlockingRegistry), logger);

        BridgeAttachResult? attachResult = null;
        var attachThread = new Thread(() => attachResult = adapter.TryAttach(BuildSampleRegistration("dntof.race")))
        { IsBackground = true };
        attachThread.Start();
        Assert.True(FakeBlockingRegistry.EnteredTryRegister.Wait(TimeSpan.FromSeconds(3)));

        var disposeThread = new Thread(() => adapter.Dispose()) { IsBackground = true };
        disposeThread.Start();
        Thread.Sleep(50);
        FakeBlockingRegistry.AllowContinue.Set();

        Assert.True(attachThread.Join(TimeSpan.FromSeconds(5)));
        Assert.True(disposeThread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(attachResult);

        Assert.False(adapter.IsAttached);
        Assert.Equal(BridgeMode.Standalone, adapter.Mode);
        Assert.Null(adapter.RegisteredId);
        Assert.False(FakeBlockingRegistry.Contains("dntof.race"));

        // Disposed adapter refuses subsequent TryAttach
        BridgeAttachResult afterDispose = adapter.TryAttach(BuildSampleRegistration("dntof.race2"));
        Assert.Equal(BridgeMode.Failed, afterDispose.Mode);
        Assert.False(adapter.IsAttached);
        Assert.False(FakeBlockingRegistry.Contains("dntof.race2"));
    }

    [Fact]
    public void TryAttach_WithIncompatibleOverloads_PicksTypeCompatibleMethod()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeOverloadedRegistry), logger);

        BridgeAttachResult res = adapter.TryAttach(BuildSampleRegistration("dntof.overload"));
        Assert.Equal(BridgeMode.AttachedFull, res.Mode);

        FakeRegistrationEntry? entry = FakeOverloadedRegistry.Get("dntof.overload");
        Assert.NotNull(entry);
        AdaptedRoute route = Assert.Single(entry!.Routes);
        Assert.NotNull(route.Handler);
        Assert.Equal("{\"ok\":true}", route.Handler!.Invoke(new AdaptedRouteRequest { PluginId = "dntof.overload", Path = "status" }));

        AdaptedAction action = Assert.Single(entry.Actions);
        Assert.NotNull(action.Handler);
        Assert.Equal("{\"pong\":true}", action.Handler!.Invoke(new AdaptedActionRequest { PluginId = "dntof.overload", Path = "ping" }));
    }

    [Fact]
    public void TryAttach_WhenHostRouteHandlerIncompatible_FailsWithoutCreatingNullHandlerRoutes()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeBadRouteOnlyRegistry), logger);

        BridgeAttachResult res = adapter.TryAttach(BuildSampleRegistration("dntof.badroute"));
        Assert.Equal(BridgeMode.Failed, res.Mode);
        Assert.False(adapter.IsAttached);
        Assert.Equal(0, FakeBadRouteOnlyRegistry.RegisterCalls);
    }

    [Fact]
    public void TryAttach_WhenHostActionHandlerIncompatible_DegradesToReadOnlyWithoutNullHandlerActions()
    {
        var logger = new CapturingLogger();
        using var adapter = new SlDataApiBridgeAdapter(typeof(FakeBadActionRegistry), logger);

        BridgeAttachResult res = adapter.TryAttach(BuildSampleRegistration("dntof.badaction"));
        Assert.Equal(BridgeMode.AttachedReadOnly, res.Mode);
        Assert.True(adapter.IsAttached);
        Assert.Equal(0, FakeBadActionRegistry.ActionRegisterCalls);
        Assert.NotNull(FakeBadActionRegistry.Get("dntof.badaction"));
    }
}
