// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace EchoExpress.Services;

/// <summary>非特权路径访问受保护录音/取证文件时抛出的异常。</summary>
public sealed class ProtectedRecordingFileException : UnauthorizedAccessException
{
    public ProtectedRecordingFileException(string message) : base(message)
    {
    }
}

/// <summary>
/// 语音录音与受保护目录安全守卫（纯逻辑，仅依赖 BCL，零 SLDataAPI 依赖）。
/// 防止通过前缀混淆（如 VoiceRecords vs VoiceRecords2）、文件名模式或 Windows 8.3 短文件名越权访问录音/取证文件。
/// </summary>
public static class RecordingFileGuard
{
    private static readonly object RegistryLock = new object();
    private static readonly List<string> RegisteredPaths = new List<string>();
    private static readonly List<string> RegisteredDirectories = new List<string>();

    private static readonly Regex ShortNamePattern =
        new Regex("~[0-9]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ProtectedNamePrefixes =
    {
        "voice_round_",
        "replay_round_",
    };

    public static void RegisterProtectedPath(string? path)
    {
        string? normalized = TryNormalizePath(path);
        if (string.IsNullOrEmpty(normalized))
            return;

        StringComparison cmp = DefaultComparison;
        lock (RegistryLock)
        {
            for (int i = 0; i < RegisteredPaths.Count; i++)
            {
                if (string.Equals(RegisteredPaths[i], normalized, cmp))
                    return;
            }
            RegisteredPaths.Add(normalized!);
        }
    }

    public static void RegisterProtectedDirectory(string? directoryPath)
    {
        string? normalized = TryNormalizePath(directoryPath);
        if (string.IsNullOrEmpty(normalized))
            return;

        StringComparison cmp = DefaultComparison;
        lock (RegistryLock)
        {
            for (int i = 0; i < RegisteredDirectories.Count; i++)
            {
                if (string.Equals(RegisteredDirectories[i], normalized, cmp))
                    return;
            }
            RegisteredDirectories.Add(normalized!);
        }
    }

    public static void ClearRegisteredPaths()
    {
        lock (RegistryLock)
        {
            RegisteredPaths.Clear();
            RegisteredDirectories.Clear();
        }
    }

    public static IReadOnlyList<string> GetRegisteredPaths()
    {
        lock (RegistryLock)
            return RegisteredPaths.ToArray();
    }

    public static IReadOnlyList<string> GetRegisteredDirectories()
    {
        lock (RegistryLock)
            return RegisteredDirectories.ToArray();
    }

    public static bool MatchesProtectedFileName(string? fileName, bool? caseInsensitive = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        string name = fileName!.Trim();
        StringComparison cmp = GetComparison(caseInsensitive);
        foreach (string prefix in ProtectedNamePrefixes)
        {
            if (name.StartsWith(prefix, cmp))
                return true;
        }
        return false;
    }

    public static bool IsProtected(string? fullPath, bool? caseInsensitive = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        string trimmed = fullPath!.Trim();
        string normalized = TryNormalizePath(trimmed) ?? trimmed;
        string name = ExtractFileName(normalized);
        if (MatchesProtectedFileName(name, caseInsensitive))
            return true;

        if (GetComparison(caseInsensitive) == StringComparison.OrdinalIgnoreCase && ShortNamePattern.IsMatch(name))
            return true;

        StringComparison cmp = GetComparison(caseInsensitive);
        string[] pathSnapshot;
        string[] dirSnapshot;
        lock (RegistryLock)
        {
            pathSnapshot = RegisteredPaths.ToArray();
            dirSnapshot = RegisteredDirectories.ToArray();
        }

        foreach (string reg in pathSnapshot)
        {
            if (string.Equals(normalized, reg, cmp))
                return true;
            if (normalized.Length > reg.Length + 1 &&
                normalized[reg.Length] == '.' &&
                normalized.StartsWith(reg, cmp))
                return true;
        }

        foreach (string regDir in dirSnapshot)
        {
            if (IsInsideDirectory(normalized, regDir, cmp))
                return true;
        }

        return false;
    }

    public static void EnsureAllowedForNonRoot(string? fullPath, bool? caseInsensitive = null)
    {
        if (IsProtected(fullPath, caseInsensitive))
            throw new ProtectedRecordingFileException(VoiceLocalization.ProtectedRecordingFileForbidden);
    }

    public static IEnumerable<string> FilterAllowedPaths(IEnumerable<string>? paths, bool? caseInsensitive = null)
    {
        if (paths == null)
            yield break;

        foreach (string p in paths)
        {
            if (!IsProtected(p, caseInsensitive))
                yield return p;
        }
    }

    private static StringComparison DefaultComparison =>
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparison GetComparison(bool? caseInsensitive) =>
        (caseInsensitive ?? (Path.DirectorySeparatorChar == '\\'))
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static bool IsInsideDirectory(string normalizedPath, string normalizedDir, StringComparison cmp)
    {
        if (string.IsNullOrEmpty(normalizedDir))
            return false;
        if (string.Equals(normalizedPath, normalizedDir, cmp))
            return true;

        char last = normalizedDir[normalizedDir.Length - 1];
        if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
            return normalizedPath.StartsWith(normalizedDir, cmp);

        return normalizedPath.Length > normalizedDir.Length &&
               (normalizedPath[normalizedDir.Length] == Path.DirectorySeparatorChar ||
                normalizedPath[normalizedDir.Length] == Path.AltDirectorySeparatorChar) &&
               normalizedPath.StartsWith(normalizedDir, cmp);
    }

    private static string ExtractFileName(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0)
            return "";
        int slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
    }

    private static string? TryNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            string full = Path.GetFullPath(path!.Trim());
            string? root = Path.GetPathRoot(full);
            if (!string.Equals(full, root, StringComparison.Ordinal))
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch
        {
            return null;
        }
    }
}
