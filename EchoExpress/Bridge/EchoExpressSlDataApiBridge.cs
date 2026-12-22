// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using EchoExpress.Bridge;
using EchoExpress.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoExpress.Bridge;

/// <summary>
/// 供 SLDataAPI 桥接适配器读取/操作 EchoExpress 运行时状态的抽象契约（解耦 Unity / LabAPI 便于独立测试）。
/// </summary>
public interface IVoiceBridgeRuntime
{
    VoiceConfig Config { get; }
    bool IsVoiceRunning { get; }
    int BoundPort { get; }
    string BoundAddress { get; }
    int ActiveClientCount { get; }
    int PendingClientCount { get; }
    int ActiveSpeakerCount { get; }
    long TotalPackets { get; }
    bool IsRecordingEnabled { get; }
    string EffectiveRecordDir { get; }
    string CurrentRoundBase { get; }
    RecordingCatalog Catalog { get; }
    RecordingUsageService UsageService { get; }
    void SetRecordingEnabled(bool enabled);
}

/// <summary>
/// EchoExpress 专属 SLDataAPI 桥接适配器：
///   - 以 ID <c>echoexpress</c> 注册 statusCallback、只读路由（status / catalog / usage）与动作路由（usage_refresh / recording_toggle）；
///   - 未检测到 SLDataAPI 时自动降级为 Standalone 独立模式，零异常、零强引用。
/// </summary>
public sealed class EchoExpressSlDataApiBridge : IDisposable
{
    public const string PluginId = "echoexpress";
    public const string PluginName = "EchoExpress";

    private readonly IVoiceBridgeRuntime _runtime;
    private readonly string _version;
    private readonly SlDataApiBridgeAdapter _adapter;
    private readonly object _usageLock = new object();
    private bool _usageSubscribed;
    private RecordingUsageStatus? _lastPublishedUsage;

    public BridgeMode Mode => _adapter.Mode;
    public bool IsAttached => _adapter.IsAttached;

    public EchoExpressSlDataApiBridge(
        IVoiceBridgeRuntime runtime,
        string version = "1.0.0",
        IBridgeLogger? logger = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version;
        _adapter = new SlDataApiBridgeAdapter(logger ?? VoiceLog.AsBridgeLogger());
    }

    /// <summary>支持注入模拟 Registry 类型的构造函数（传 null 强制进入独立模式，便于单测）。</summary>
    public EchoExpressSlDataApiBridge(
        IVoiceBridgeRuntime runtime,
        Type? registryType,
        string version = "1.0.0",
        IBridgeLogger? logger = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version;
        _adapter = new SlDataApiBridgeAdapter(registryType, logger ?? VoiceLog.AsBridgeLogger());
    }

    public BridgeAttachResult Attach()
    {
        if (!_runtime.Config.SlDataApiBridgeEnabled)
        {
            UnsubscribeUsageEvents();
            if (_adapter.IsAttached)
                _adapter.Detach();
            return BridgeAttachResult.Standalone();
        }

        var registration = new BridgeRegistration
        {
            Id = PluginId,
            Name = PluginName,
            Version = _version,
            Capabilities = new[]
            {
                "voice.stream",
                "voice.recording",
                "voice.catalog",
                "voice.usage",
            },
            StatusCallback = BuildStatusJson,
            Routes = new[]
            {
                new BridgeRoute
                {
                    Path = "status",
                    Handler = _ => BuildStatusJson(),
                },
                new BridgeRoute
                {
                    Path = "catalog",
                    Handler = HandleCatalogRoute,
                },
                new BridgeRoute
                {
                    Path = "usage",
                    Handler = _ => BuildUsageJson(_runtime.UsageService.GetLatestOrScan()),
                },
            },
            Actions = new[]
            {
                new BridgeAction
                {
                    Path = "usage_refresh",
                    Description = "Trigger an immediate recording directory quota rescan",
                    Handler = HandleUsageRefreshAction,
                },
                new BridgeAction
                {
                    Path = "recording_toggle",
                    Description = "Toggle or query voice recording state; body: {\"enabled\": true|false}",
                    Handler = HandleRecordingToggleAction,
                },
            },
        };

        BridgeAttachResult result = _adapter.TryAttach(registration);
        if (result.Mode == BridgeMode.AttachedFull || result.Mode == BridgeMode.AttachedReadOnly)
        {
            SubscribeUsageEvents();
            PublishCurrentUsageOrScheduleScan();
        }
        else
        {
            UnsubscribeUsageEvents();
        }
        return result;
    }

    public bool Detach()
    {
        UnsubscribeUsageEvents();
        return _adapter.Detach();
    }

    public void Dispose()
    {
        UnsubscribeUsageEvents();
        _adapter.Dispose();
    }

    private void SubscribeUsageEvents()
    {
        lock (_usageLock)
        {
            if (_usageSubscribed)
                return;
            _runtime.UsageService.ScanCompleted += OnUsageScanCompleted;
            _usageSubscribed = true;
        }
    }

    private void UnsubscribeUsageEvents()
    {
        lock (_usageLock)
        {
            if (!_usageSubscribed)
                return;
            _runtime.UsageService.ScanCompleted -= OnUsageScanCompleted;
            _usageSubscribed = false;
            _lastPublishedUsage = null;
        }
    }

    private void PublishCurrentUsageOrScheduleScan()
    {
        if (TryPublishCachedUsage())
            return;

        if (!_runtime.UsageService.IsRunning)
            return;

        // 尚无缓存时：若初扫已在排队/执行，订阅后的 ScanCompleted 会发布一次；否则再派发扫描。
        if (_runtime.UsageService.HasPendingOrActiveScan)
        {
            TryPublishCachedUsage();
            return;
        }

        _runtime.UsageService.ScheduleScan();
        // 扫描若已同步完成，补发缓存；与 ScanCompleted 交叉时由快照去重保证只发布一次。
        TryPublishCachedUsage();
    }

    private bool TryPublishCachedUsage()
    {
        RecordingUsageStatus? current = _runtime.UsageService.Latest;
        if (current == null)
            return false;

        PublishUsageToHost(
            current,
            current.Exceeded ? RecordingUsageTransition.Exceeded : RecordingUsageTransition.None);
        return true;
    }

    private void OnUsageScanCompleted(RecordingUsageStatus status, RecordingUsageTransition transition)
    {
        PublishUsageToHost(status, transition);
    }

    private void PublishUsageToHost(RecordingUsageStatus status, RecordingUsageTransition transition)
    {
        string transitionName = transition switch
        {
            RecordingUsageTransition.Exceeded => "exceeded",
            RecordingUsageTransition.Recovered => "recovered",
            _ => "none",
        };

        lock (_usageLock)
        {
            if (!_usageSubscribed)
                return;
            // 同一扫描快照只向宿主发布一次，避免 Attach 缓存补发与 ScanCompleted 交叉重复推送。
            if (ReferenceEquals(_lastPublishedUsage, status))
                return;
            _lastPublishedUsage = status;
            _adapter.PublishRecordingUsage(status.ToWsEventPayload().ToString(Formatting.None), transitionName);
        }
    }

    public string BuildStatusJson()
    {
        RecordingUsageStatus? usage = _runtime.UsageService.Latest;
        var obj = new JObject
        {
            ["ok"] = true,
            ["plugin"] = PluginId,
            ["version"] = _version,
            ["bridge_mode"] = _adapter.Mode.ToString(),
            ["voice"] = new JObject
            {
                ["running"] = _runtime.IsVoiceRunning,
                ["bind_address"] = _runtime.BoundAddress,
                ["port"] = _runtime.BoundPort,
                ["active_clients"] = _runtime.ActiveClientCount,
                ["pending_clients"] = _runtime.PendingClientCount,
                ["active_speakers"] = _runtime.ActiveSpeakerCount,
                ["total_packets"] = _runtime.TotalPackets,
            },
            ["recording"] = new JObject
            {
                ["enabled"] = _runtime.IsRecordingEnabled,
                ["dir_configured"] = !string.IsNullOrWhiteSpace(_runtime.EffectiveRecordDir),
                ["current_round"] = string.IsNullOrEmpty(_runtime.CurrentRoundBase)
                    ? JValue.CreateNull()
                    : (JToken)new JValue(_runtime.CurrentRoundBase),
                ["max_rounds"] = _runtime.Config.VoiceRecordMaxRounds,
            },
            ["usage"] = usage != null
                ? (JToken)usage.ToWsEventPayload()
                : JValue.CreateNull(),
            ["lang"] = VoiceLocalization.Language,
        };
        return obj.ToString(Formatting.None);
    }

    private string HandleCatalogRoute(string queryOrPath)
    {
        int? limit = TryParseIntQuery(queryOrPath, "limit");
        RecordingCatalogResult res = _runtime.Catalog.List(
            limit: limit,
            recordingEnabled: _runtime.IsRecordingEnabled,
            currentRoundBase: _runtime.CurrentRoundBase);

        if (!res.Success)
        {
            return JsonConvert.SerializeObject(new
            {
                ok = false,
                status = res.Status,
                code = res.Code,
                message = res.Message,
                lang = VoiceLocalization.Language,
            });
        }

        var payload = res.Data as JObject ?? JObject.FromObject(res.Data ?? new object());
        var root = new JObject
        {
            ["ok"] = true,
            ["lang"] = VoiceLocalization.Language,
            ["data"] = payload,
        };
        return root.ToString(Formatting.None);
    }

    private string HandleUsageRefreshAction(BridgeActionContext ctx)
    {
        RecordingUsageStatus? latest = _runtime.UsageService.ScanNow(notifyIfChanged: true);
        var root = new JObject
        {
            ["ok"] = true,
            ["refreshed"] = true,
            ["caller"] = ctx.CallerName,
            ["usage"] = latest != null ? (JToken)latest.ToWsEventPayload() : JValue.CreateNull(),
            ["lang"] = VoiceLocalization.Language,
        };
        return root.ToString(Formatting.None);
    }

    private string HandleRecordingToggleAction(BridgeActionContext ctx)
    {
        bool previous = _runtime.IsRecordingEnabled;
        bool? requested = null;

        string rawBody = string.IsNullOrWhiteSpace(ctx.RawBody) ? "{}" : ctx.RawBody;
        try
        {
            JObject body = JObject.Parse(rawBody);
            JToken? enabledToken = body["enabled"];
            if (enabledToken != null && enabledToken.Type != JTokenType.Null)
            {
                if (enabledToken.Type != JTokenType.Boolean)
                    throw new BridgeActionException("field 'enabled' must be a boolean", 400);
                requested = enabledToken.Value<bool>();
            }
        }
        catch (BridgeActionException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new BridgeActionException("request body must be valid JSON object, e.g. {\"enabled\": true}", 400);
        }

        bool changed = false;
        if (requested.HasValue)
        {
            if (!_runtime.Config.AllowBridgeRecordingToggle)
                throw new BridgeActionException("recording_toggle is disabled by VoiceConfig.AllowBridgeRecordingToggle", 403);

            if (requested.Value != previous)
            {
                _runtime.SetRecordingEnabled(requested.Value);
                changed = true;
            }
        }

        var root = new JObject
        {
            ["ok"] = true,
            ["recording_enabled"] = _runtime.IsRecordingEnabled,
            ["previous_enabled"] = previous,
            ["changed"] = changed,
            ["current_round"] = string.IsNullOrEmpty(_runtime.CurrentRoundBase)
                ? JValue.CreateNull()
                : (JToken)new JValue(_runtime.CurrentRoundBase),
            ["caller"] = ctx.CallerName,
            ["lang"] = VoiceLocalization.Language,
        };
        return root.ToString(Formatting.None);
    }

    private static string BuildUsageJson(RecordingUsageStatus? usage)
    {
        var root = new JObject
        {
            ["ok"] = true,
            ["usage"] = usage != null ? (JToken)usage.ToWsEventPayload() : JValue.CreateNull(),
            ["lang"] = VoiceLocalization.Language,
        };
        return root.ToString(Formatting.None);
    }

    private static int? TryParseIntQuery(string? queryOrPath, string key)
    {
        if (string.IsNullOrWhiteSpace(queryOrPath))
            return null;

        string raw = queryOrPath!.Trim();
        int q = raw.IndexOf('?');
        if (q >= 0)
            raw = raw.Substring(q + 1);
        if (raw.IndexOf('=') < 0)
            return null;

        foreach (string pair in raw.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            string? k = TrySafeUnescapeQueryPart(pair.Substring(0, eq));
            if (k == null || !k.Equals(key, StringComparison.OrdinalIgnoreCase))
                continue;
            string? v = TrySafeUnescapeQueryPart(pair.Substring(eq + 1));
            if (v != null && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return parsed;
        }
        return null;
    }

    private static string? TrySafeUnescapeQueryPart(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%')
            {
                if (i + 2 >= raw.Length || !IsHexDigit(raw[i + 1]) || !IsHexDigit(raw[i + 2]))
                    return null;
                i += 2;
            }
        }

        try
        {
            return Uri.UnescapeDataString(raw.Replace('+', ' ')).Trim();
        }
        catch (UriFormatException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') ||
        (c >= 'a' && c <= 'f') ||
        (c >= 'A' && c <= 'F');
}
