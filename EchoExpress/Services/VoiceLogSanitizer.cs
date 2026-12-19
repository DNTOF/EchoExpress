// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System.Text;

namespace EchoExpress.Services;

/// <summary>
/// 日志行与时间轴文本控制字符转义（防日志伪造与终端控制序列注入）。
/// </summary>
public static class VoiceLogSanitizer
{
    public static string SanitizeLine(string? message, bool preserveTab = false)
    {
        if (string.IsNullOrEmpty(message))
            return "";

        string s = message!;
        int firstUnsafe = -1;
        for (int i = 0; i < s.Length; i++)
        {
            if (NeedsEscape(s[i], preserveTab))
            {
                firstUnsafe = i;
                break;
            }
        }

        if (firstUnsafe < 0)
            return s;

        var sb = new StringBuilder(s.Length + 16);
        if (firstUnsafe > 0)
            sb.Append(s, 0, firstUnsafe);

        for (int i = firstUnsafe; i < s.Length; i++)
        {
            char c = s[i];
            if (!NeedsEscape(c, preserveTab))
            {
                sb.Append(c);
                continue;
            }

            switch (c)
            {
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\0':
                    sb.Append("\\0");
                    break;
                default:
                    sb.Append("\\u");
                    sb.Append(((int)c).ToString("X4"));
                    break;
            }
        }

        return sb.ToString();
    }

    private static bool NeedsEscape(char c, bool preserveTab)
    {
        if (c == '\t')
            return !preserveTab;
        if (c == '\r' || c == '\n' || c == '\0' || c == '\u2028' || c == '\u2029')
            return true;
        return char.IsControl(c);
    }
}
