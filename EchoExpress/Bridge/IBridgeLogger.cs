// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

namespace EchoExpress.Bridge;

/// <summary>
/// 轻量日志抽象，供桥接层与宿主插件（LabAPI / 单元测试）解耦。
/// </summary>
public interface IBridgeLogger
{
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>空日志实现，未注入外部日志器时静默丢弃。</summary>
public sealed class NullBridgeLogger : IBridgeLogger
{
    public static readonly NullBridgeLogger Instance = new NullBridgeLogger();

    private NullBridgeLogger() { }

    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}
