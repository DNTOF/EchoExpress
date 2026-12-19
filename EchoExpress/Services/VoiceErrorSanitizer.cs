// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace EchoExpress.Services;

/// <summary>
/// 客户端错误消息路径脱敏（防异常信息向远端泄露宿主绝对路径）。
/// </summary>
public static class VoiceErrorSanitizer
{
    public const string GenericPathPlaceholder = "<path>";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex QuotedTextRegex = new Regex(
        @"(?<q>['""])(?<body>[^'""\r\n]{2,1024})\k<q>",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FileUriRegex = new Regex(
        @"file://[^\s'""<>)\]},;]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex WindowsBackslashPathRegex = new Regex(
        @"(?:\\\\[?.]\\|(?<![A-Za-z0-9_]))[A-Za-z]:\\(?:[^\s\\/:*?""<>|\r\n]+(?: [^\s\\/:*?""<>|\r\n]+){0,4}\\)*[^\s\\/:*?""<>|,\r\n;)\]}]*",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex WindowsForwardSlashPathRegex = new Regex(
        @"(?<![A-Za-z0-9_])[A-Za-z]:/(?!/)[^\s'""<>|,\r\n;)\]}]*",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UncPathRegex = new Regex(
        @"\\\\[^\s\\/'""<>|,\r\n;)\]}]+\\[^\s\\/'""<>|,\r\n;)\]}]+(?:\\[^\s'""<>|,\r\n;)\]}]*)*",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnixAbsolutePathRegex = new Regex(
        @"(?<![A-Za-z0-9_.:/\-])/(?:(?:[A-Za-z0-9._~@+\-]+/)+[A-Za-z0-9._~@+\-]*|(?:etc|home|root|var|tmp|srv|opt|usr|proc|sys|dev|mnt|run|boot|lib|lib64|bin|sbin|Users|Volumes|private|Applications)(?![A-Za-z0-9._~@+\-/]))",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> KnownUnixTopDirs = new HashSet<string>(StringComparer.Ordinal)
    {
        "etc", "home", "root", "var", "tmp", "srv", "opt", "usr",
        "proc", "sys", "dev", "mnt", "run", "boot", "lib", "lib64",
        "bin", "sbin", "Users", "Volumes", "private", "Applications",
    };

    private static readonly HashSet<string> AllowedExactApiRoutes = new HashSet<string>(StringComparer.Ordinal)
    {
        "/ws",
        "/status",
        "/health",
    };

    public static string SanitizeForClient(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return "";

        string text = message!;
        if (text.IndexOf('/') < 0 && text.IndexOf('\\') < 0)
            return text;

        try
        {
            text = QuotedTextRegex.Replace(text, m =>
            {
                string quote = m.Groups["q"].Value;
                string body = m.Groups["body"].Value;
                if (TrySanitizeAbsolutePathToken(body, allowSingleSegmentKnownUnixDir: true, out string replacement))
                    return quote + replacement + quote;
                return m.Value;
            });

            if (text.IndexOf("file://", StringComparison.OrdinalIgnoreCase) >= 0)
                text = FileUriRegex.Replace(text, m => SanitizeUnquotedMatch(m.Value, allowSingleSegmentKnownUnixDir: true));

            if (text.IndexOf('\\') >= 0)
            {
                text = WindowsBackslashPathRegex.Replace(text, m => SanitizeUnquotedMatch(m.Value, allowSingleSegmentKnownUnixDir: false));
                text = UncPathRegex.Replace(text, m => SanitizeUnquotedMatch(m.Value, allowSingleSegmentKnownUnixDir: false));
            }

            if (text.IndexOf(":/", StringComparison.Ordinal) >= 0)
                text = WindowsForwardSlashPathRegex.Replace(text, m => SanitizeUnquotedMatch(m.Value, allowSingleSegmentKnownUnixDir: false));

            if (text.IndexOf('/') >= 0)
                text = UnixAbsolutePathRegex.Replace(text, m => SanitizeUnquotedMatch(m.Value, allowSingleSegmentKnownUnixDir: true));

            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            return VoiceLocalization.InternalError;
        }
    }

    private static string SanitizeUnquotedMatch(string raw, bool allowSingleSegmentKnownUnixDir)
    {
        int end = raw.Length;
        while (end > 0 && IsTrailingSentencePunctuation(raw[end - 1]))
            end--;

        string core = raw.Substring(0, end);
        string suffix = raw.Substring(end);

        if (TrySanitizeAbsolutePathToken(core, allowSingleSegmentKnownUnixDir, out string replacement))
            return replacement + suffix;

        return raw;
    }

    private static bool IsTrailingSentencePunctuation(char c) =>
        c == '.' || c == '。' || c == '，' || c == '；' || c == '：' || c == '）' || c == '】' || c == '》';

    private static bool TrySanitizeAbsolutePathToken(string token, bool allowSingleSegmentKnownUnixDir, out string replacement)
    {
        replacement = "";
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string trimmed = token.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            replacement = ExtractSafeLeaf(trimmed.Substring("file://".Length), isUnixSingleSegmentOpaque: true);
            return true;
        }

        if (IsWindowsDrivePath(trimmed))
        {
            replacement = ExtractSafeLeaf(trimmed, isUnixSingleSegmentOpaque: false);
            return true;
        }

        if (IsUncPath(trimmed))
        {
            replacement = ExtractSafeLeaf(trimmed, isUnixSingleSegmentOpaque: true);
            return true;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            if (AllowedExactApiRoutes.Contains(trimmed))
                return false;

            string[] parts = trimmed.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;

            if (parts.Length == 1)
            {
                if (!allowSingleSegmentKnownUnixDir || !KnownUnixTopDirs.Contains(parts[0]))
                    return false;
                replacement = GenericPathPlaceholder;
                return true;
            }

            replacement = ExtractSafeLeaf(trimmed, isUnixSingleSegmentOpaque: true);
            return true;
        }

        return false;
    }

    private static bool IsWindowsDrivePath(string s)
    {
        int idx = 0;
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            s.StartsWith(@"\\.\", StringComparison.Ordinal))
            idx = 4;

        return s.Length >= idx + 3 &&
               IsAsciiLetter(s[idx]) &&
               s[idx + 1] == ':' &&
               (s[idx + 2] == '\\' || s[idx + 2] == '/');
    }

    private static bool IsUncPath(string s)
    {
        if (!s.StartsWith(@"\\", StringComparison.Ordinal) || s.Length < 5)
            return false;
        if (s[2] == '?' || s[2] == '.' || s[2] == '\\')
            return false;
        int sep = s.IndexOf('\\', 3);
        return sep > 3 && sep + 1 < s.Length;
    }

    private static string ExtractSafeLeaf(string path, bool isUnixSingleSegmentOpaque)
    {
        if (string.IsNullOrWhiteSpace(path))
            return GenericPathPlaceholder;

        string p = path.Trim();
        if (p.EndsWith("/", StringComparison.Ordinal) || p.EndsWith("\\", StringComparison.Ordinal))
            return GenericPathPlaceholder;

        string body = p;
        if (body.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            body.StartsWith(@"\\.\", StringComparison.Ordinal))
            body = body.Substring(4);
        if (body.Length >= 2 && IsAsciiLetter(body[0]) && body[1] == ':')
            body = body.Substring(2);

        string[] parts = body.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return GenericPathPlaceholder;
        if (isUnixSingleSegmentOpaque && parts.Length == 1)
            return GenericPathPlaceholder;
        if (IsUncPath(p) && parts.Length <= 2)
            return GenericPathPlaceholder;

        string leaf = parts[parts.Length - 1];
        if (string.IsNullOrWhiteSpace(leaf) || leaf == "." || leaf == ".." || leaf.IndexOf(':') >= 0 || leaf.Length > 128)
            return GenericPathPlaceholder;

        return leaf;
    }

    private static bool IsAsciiLetter(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
}
