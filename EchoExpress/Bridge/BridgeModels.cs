// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace EchoExpress.Bridge;

/// <summary>
/// 只读查询路由定义（对应 SLDataAPI 的 GET /plugins/adapted/&lt;id&gt;/&lt;path&gt;）。
/// </summary>
public sealed class BridgeRoute
{
    public string Path { get; set; } = "";

    /// <summary>
    /// 路由处理回调：入参为查询串或路由段（宿主提供查询串时优先传查询串，否则传路由 Path），返回 JSON 字符串或 null。
    /// </summary>
    public Func<string, string?>? Handler { get; set; }
}

/// <summary>
/// 写/动作路由调用上下文（自动兼容 SLDataAPI 的 AdaptedActionRequest 与扩展字段）。
/// </summary>
public sealed class BridgeActionContext
{
    public string PluginId { get; set; } = "";
    public string Path { get; set; } = "";
    public string CallerName { get; set; } = "";
    public string Role { get; set; } = "";
    public string KeyFingerprint { get; set; } = "";
    public string RawBody { get; set; } = "{}";
    public string RemoteIp { get; set; } = "";
    public string Transport { get; set; } = "";
}

/// <summary>
/// 动作处理器抛出以向 SLDataAPI 返回 4xx 错误与可读消息（桥接层会自动映射为宿主 AdaptedActionException）。
/// </summary>
public sealed class BridgeActionException : Exception
{
    public int StatusCode { get; }

    public BridgeActionException(string message, int statusCode = 400) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// 写/动作路由定义（对应 SLDataAPI 的 POST /control/adapted/&lt;id&gt;/&lt;path&gt;）。
/// </summary>
public sealed class BridgeAction
{
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public Func<BridgeActionContext, string?>? Handler { get; set; }
}

/// <summary>
/// 插件向 SLDataAPI 桥接注册的完整描述。
/// </summary>
public sealed class BridgeRegistration
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public IReadOnlyList<string> Capabilities { get; set; } = Array.Empty<string>();
    public Func<string?>? StatusCallback { get; set; }
    public IReadOnlyList<BridgeRoute> Routes { get; set; } = Array.Empty<BridgeRoute>();
    public IReadOnlyList<BridgeAction> Actions { get; set; } = Array.Empty<BridgeAction>();
}

/// <summary>桥接适配器当前运行模式。</summary>
public enum BridgeMode
{
    /// <summary>同进程未检测到 SLDataAPI，插件以完全独立模式运行。</summary>
    Standalone = 0,

    /// <summary>已挂载到 SLDataAPI，但仅注册了只读路由/状态（例如旧版 SLDataAPI 不支持动作路由，或动作注册降级）。</summary>
    AttachedReadOnly = 1,

    /// <summary>已完整挂载到 SLDataAPI（状态、只读路由与动作路由均已生效）。</summary>
    AttachedFull = 2,

    /// <summary>检测到 SLDataAPI，但基础注册被拒绝或发生异常。</summary>
    Failed = 3,
}

/// <summary>单次桥接挂载尝试的结果快照。</summary>
public sealed class BridgeAttachResult
{
    public BridgeMode Mode { get; }
    public bool IsAttached => Mode == BridgeMode.AttachedFull || Mode == BridgeMode.AttachedReadOnly;
    public bool ActionsRegistered => Mode == BridgeMode.AttachedFull;
    public string? Error { get; }

    private BridgeAttachResult(BridgeMode mode, string? error)
    {
        Mode = mode;
        Error = error;
    }

    public static BridgeAttachResult Standalone() => new BridgeAttachResult(BridgeMode.Standalone, null);

    public static BridgeAttachResult AttachedFull() => new BridgeAttachResult(BridgeMode.AttachedFull, null);

    public static BridgeAttachResult AttachedReadOnly(string? reason = null) =>
        new BridgeAttachResult(BridgeMode.AttachedReadOnly, reason);

    public static BridgeAttachResult Failed(string error) =>
        new BridgeAttachResult(BridgeMode.Failed, error);
}
