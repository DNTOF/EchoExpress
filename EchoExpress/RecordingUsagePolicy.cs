// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;

namespace EchoExpress;

/// <summary>录音目录磁盘占用原始测量值（递归统计所有文件）。</summary>
public readonly struct RecordingUsageMeasurement
{
    public long TotalBytes { get; }
    public int FileCount { get; }

    public RecordingUsageMeasurement(long totalBytes, int fileCount)
    {
        TotalBytes = Math.Max(0L, totalBytes);
        FileCount = Math.Max(0, fileCount);
    }
}

/// <summary>录音目录总大小告警评估状态（供日志输出、桥接端点与告警事件回调共用）。</summary>
public sealed class RecordingUsageStatus
{
    public long TotalBytes { get; }
    public long WarnTotalBytes { get; }
    public int FileCount { get; }
    public bool Exceeded { get; }

    public RecordingUsageStatus(long totalBytes, long warnTotalBytes, int fileCount, bool exceeded)
    {
        TotalBytes = Math.Max(0L, totalBytes);
        WarnTotalBytes = Math.Max(0L, warnTotalBytes);
        FileCount = Math.Max(0, fileCount);
        Exceeded = exceeded;
    }

    public JObject ToWsEventPayload() => new JObject
    {
        ["total_bytes"] = TotalBytes,
        ["warn_total_bytes"] = WarnTotalBytes,
        ["file_count"] = FileCount,
        ["exceeded"] = Exceeded,
    };
}

/// <summary>录音目录总大小告警状态跃迁。</summary>
public enum RecordingUsageTransition
{
    None = 0,
    Exceeded = 1,
    Recovered = 2,
}

/// <summary>录音目录总大小扫描与阈值评估纯逻辑（无 Unity / LabAPI 依赖）。</summary>
public static class RecordingUsagePolicy
{
    public const long DefaultWarnTotalBytes = 2147483648L; // 2 GiB
    public const string WsEventName = "recordings.size_warning";

    public static long NormalizeThreshold(long configuredBytes) =>
        configuredBytes <= 0 ? 0L : configuredBytes;

    public static RecordingUsageMeasurement ScanDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return new RecordingUsageMeasurement(0L, 0);

        string root;
        try
        {
            root = Path.GetFullPath(directoryPath!.Trim());
            if (!Directory.Exists(root))
                return new RecordingUsageMeasurement(0L, 0);
        }
        catch
        {
            return new RecordingUsageMeasurement(0L, 0);
        }

        StringComparer cmp = Path.DirectorySeparatorChar == '\\'
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var visitedDirs = new HashSet<string>(cmp);
        var stack = new Stack<string>();
        stack.Push(root);
        visitedDirs.Add(root);

        long totalBytes = 0L;
        int fileCount = 0;

        while (stack.Count > 0)
        {
            string currentDir = stack.Pop();

            IEnumerable<string>? files = null;
            try { files = Directory.EnumerateFiles(currentDir); }
            catch { }

            if (files != null)
            {
                try
                {
                    foreach (string file in files)
                    {
                        try
                        {
                            var fi = new FileInfo(file);
                            if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            totalBytes += Math.Max(0L, fi.Length);
                            fileCount++;
                        }
                        catch { }
                    }
                }
                catch { }
            }

            IEnumerable<string>? subDirs = null;
            try { subDirs = Directory.EnumerateDirectories(currentDir); }
            catch { }

            if (subDirs != null)
            {
                try
                {
                    foreach (string sub in subDirs)
                    {
                        try
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                                continue;
                            string fullSub = Path.GetFullPath(sub);
                            if (visitedDirs.Add(fullSub))
                                stack.Push(fullSub);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        return new RecordingUsageMeasurement(totalBytes, fileCount);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;

        if (bytes >= gib)
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} GiB", bytes / gib);
        if (bytes >= mib)
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} MiB", bytes / mib);
        if (bytes >= kib)
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} KiB", bytes / kib);
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }
}

/// <summary>录音目录总大小告警状态跃迁追踪器（线程安全）。</summary>
public sealed class RecordingUsageTracker
{
    private readonly object _gate = new object();
    private bool _exceeded;

    public bool IsExceeded
    {
        get
        {
            lock (_gate)
                return _exceeded;
        }
    }

    public RecordingUsageTransition Update(
        RecordingUsageMeasurement measurement,
        long configuredWarnTotalBytes,
        out RecordingUsageStatus status)
    {
        long threshold = RecordingUsagePolicy.NormalizeThreshold(configuredWarnTotalBytes);
        bool nowExceeded = threshold > 0L && measurement.TotalBytes >= threshold;
        status = new RecordingUsageStatus(measurement.TotalBytes, threshold, measurement.FileCount, nowExceeded);

        lock (_gate)
        {
            if (!_exceeded && nowExceeded)
            {
                _exceeded = true;
                return RecordingUsageTransition.Exceeded;
            }
            if (_exceeded && !nowExceeded)
            {
                _exceeded = false;
                return RecordingUsageTransition.Recovered;
            }
            return RecordingUsageTransition.None;
        }
    }

    public void Reset()
    {
        lock (_gate)
            _exceeded = false;
    }
}
