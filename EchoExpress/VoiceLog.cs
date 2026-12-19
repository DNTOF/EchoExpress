// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using EchoExpress.Bridge;
using EchoExpress.Services;

namespace EchoExpress;

public enum VoiceLogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
    None = 4,
}

/// <summary>
/// 日志底层输出槽抽象：运行时由 LabAPI Plugin 绑定到 LabApi.Features.Console.Logger，单元测试可注入内存采集器。
/// </summary>
public interface IVoiceLogSink
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>
/// EchoExpress 独立日志门面：统一控制字符转义防日志注入、支持日志级别门控与测试 sink 注入。
/// </summary>
public static class VoiceLog
{
    private static readonly object Gate = new object();
    private static IVoiceLogSink? _sink;
    private static VoiceLogLevel _minLevel = VoiceLogLevel.Info;

    public static VoiceLogLevel MinLevel
    {
        get
        {
            lock (Gate)
                return _minLevel;
        }
    }

    public static void Configure(string? levelText, bool debugFlag)
    {
        VoiceLogLevel parsed = ParseLevel(levelText, debugFlag);
        lock (Gate)
            _minLevel = parsed;
    }

    public static void SetSink(IVoiceLogSink? sink)
    {
        lock (Gate)
            _sink = sink;
    }

    public static VoiceLogLevel ParseLevel(string? levelText, bool debugFlag)
    {
        if (debugFlag)
            return VoiceLogLevel.Debug;

        if (string.IsNullOrWhiteSpace(levelText))
            return VoiceLogLevel.Info;

        switch (levelText!.Trim().ToLowerInvariant())
        {
            case "debug":
            case "verbose":
            case "trace":
                return VoiceLogLevel.Debug;
            case "info":
            case "information":
                return VoiceLogLevel.Info;
            case "warn":
            case "warning":
                return VoiceLogLevel.Warn;
            case "error":
            case "err":
                return VoiceLogLevel.Error;
            case "none":
            case "off":
                return VoiceLogLevel.None;
            default:
                return VoiceLogLevel.Info;
        }
    }

    public static void Debug(string message)
    {
        IVoiceLogSink? sink;
        lock (Gate)
        {
            if (_minLevel > VoiceLogLevel.Debug)
                return;
            sink = _sink;
        }

        string safe = VoiceLogSanitizer.SanitizeLine(message);
        if (sink != null)
            sink.Debug(safe);
    }

    public static void Info(string message)
    {
        IVoiceLogSink? sink;
        lock (Gate)
        {
            if (_minLevel > VoiceLogLevel.Info)
                return;
            sink = _sink;
        }

        string safe = VoiceLogSanitizer.SanitizeLine(message);
        if (sink != null)
            sink.Info(safe);
    }

    public static void Warn(string message)
    {
        IVoiceLogSink? sink;
        lock (Gate)
        {
            if (_minLevel > VoiceLogLevel.Warn)
                return;
            sink = _sink;
        }

        string safe = VoiceLogSanitizer.SanitizeLine(message);
        if (sink != null)
            sink.Warn(safe);
    }

    public static void Error(string message)
    {
        IVoiceLogSink? sink;
        lock (Gate)
        {
            if (_minLevel > VoiceLogLevel.Error)
                return;
            sink = _sink;
        }

        string safe = VoiceLogSanitizer.SanitizeLine(message);
        if (sink != null)
            sink.Error(safe);
    }

    /// <summary>桥接适配器日志转发器。</summary>
    public static IBridgeLogger AsBridgeLogger() => VoiceBridgeLogger.Instance;

    private sealed class VoiceBridgeLogger : IBridgeLogger
    {
        public static readonly VoiceBridgeLogger Instance = new VoiceBridgeLogger();
        private VoiceBridgeLogger() { }

        public void Info(string message) => VoiceLog.Info(message);
        public void Warn(string message) => VoiceLog.Warn(message);
        public void Error(string message) => VoiceLog.Error(message);
    }
}
