// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace EchoExpress.Services;

/// <summary>
/// 语音流独立鉴权策略（不依赖 SLDataAPI.Auth）：
///   - 支持 AllowAnonymous=true 匿名放行；
///   - 默认 AllowAnonymous=false（fail-closed）：通过 Authorization: Bearer / X-DNTOF-Voice-Key 校验访问令牌；
///   - 另兼容可选请求头 X-SLDataAPI-Key，便于与同进程其它工具共用令牌，但独立运行并不依赖该头；
///   - 常数时间比较防止时序侧信道。
/// </summary>
public static class VoiceAuthPolicy
{
    public static string? ExtractTokenFromRawHeader(string? rawHeader)
    {
        if (string.IsNullOrEmpty(rawHeader))
            return null;

        string? bearer = null;
        string? custom = null;
        string? legacy = null;

        foreach (string rawLine in rawHeader!.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            int idx = line.IndexOf(':');
            if (idx <= 0)
                continue;

            string name = line.Substring(0, idx).Trim();
            string val = line.Substring(idx + 1).Trim();
            if (val.Length == 0)
                continue;

            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                const string prefix = "Bearer ";
                if (val.Length > prefix.Length && val.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = val.Substring(prefix.Length).Trim();
                    if (candidate.Length > 0)
                        bearer = candidate;
                }
            }
            else if (name.Equals("X-DNTOF-Voice-Key", StringComparison.OrdinalIgnoreCase))
            {
                custom = val;
            }
            else if (name.Equals("X-SLDataAPI-Key", StringComparison.OrdinalIgnoreCase))
            {
                legacy = val;
            }
        }

        return bearer ?? custom ?? legacy;
    }

    public static bool TryAuthenticate(
        VoiceConfig config,
        string? suppliedToken,
        out string errorMessage,
        out string errorCode)
    {
        errorMessage = "";
        errorCode = "";

        if (config == null)
        {
            errorMessage = VoiceLocalization.T("语音配置未初始化", "Voice configuration is not initialized");
            errorCode = VoiceLocalization.CodeInternalError;
            return false;
        }

        if (config.AllowAnonymous)
            return true;

        List<string> configured = CollectConfiguredTokens(config);
        if (configured.Count == 0)
        {
            errorMessage = VoiceLocalization.T(
                "未配置语音访问令牌（请设置 access_token 或显式开启 allow_anonymous）",
                "Voice access token is not configured (set access_token or enable allow_anonymous)");
            errorCode = VoiceLocalization.CodeTokenNotConfigured;
            return false;
        }

        if (string.IsNullOrWhiteSpace(suppliedToken))
        {
            errorMessage = VoiceLocalization.T("缺少语音访问令牌", "Missing voice access token");
            errorCode = VoiceLocalization.CodeUnauthorized;
            return false;
        }

        string candidate = suppliedToken!.Trim();
        for (int i = 0; i < configured.Count; i++)
        {
            if (FixedTimeEquals(candidate, configured[i]))
                return true;
        }

        errorMessage = VoiceLocalization.T("语音访问令牌无效", "Invalid voice access token");
        errorCode = VoiceLocalization.CodeUnauthorized;
        return false;
    }

    private static List<string> CollectConfiguredTokens(VoiceConfig config)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.AccessToken))
            list.Add(config.AccessToken.Trim());

        if (config.AccessTokens != null)
        {
            for (int i = 0; i < config.AccessTokens.Count; i++)
            {
                string? t = config.AccessTokens[i];
                if (!string.IsNullOrWhiteSpace(t))
                    list.Add(t!.Trim());
            }
        }
        return list;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        int diff = ba.Length ^ bb.Length;
        int len = Math.Min(ba.Length, bb.Length);
        for (int i = 0; i < len; i++)
            diff |= ba[i] ^ bb[i];
        return diff == 0;
    }
}
