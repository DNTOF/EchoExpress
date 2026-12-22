// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using EchoExpress.Services;

namespace EchoExpress;

/// <summary>
/// EchoExpress 独立插件配置（无需 SLDataAPI 即可独立运行）。
/// </summary>
public sealed class VoiceConfig
{
    /// <summary>日志级别：Debug / Info / Warn / Error（默认 Info）。</summary>
    public string LogLevel { get; set; } = "Info";

    /// <summary>是否开启调试日志（为 true 时等效于 LogLevel=Debug）。</summary>
    public bool Debug { get; set; } = false;

    /// <summary>接口输出语言：zh-CN（默认）或 en。</summary>
    public string Language { get; set; } = "zh-CN";

    // ────────────── 实时语音流（WebSocket） ──────────────

    /// <summary>是否启用游戏内实时语音流管线（默认 true）。</summary>
    public bool VoiceEnabled { get; set; } = true;

    /// <summary>语音 WebSocket 监听绑定地址（默认 0.0.0.0，支持 127.0.0.1 或指定网卡 IP）。</summary>
    public string BindAddress { get; set; } = "0.0.0.0";

    /// <summary>语音 WebSocket 监听端口（默认 8082）。</summary>
    public int VoicePort { get; set; } = 8082;

    /// <summary>是否允许匿名连接语音流/状态口（默认 false，安全闭环；非匿名模式下需配置 AccessToken）。</summary>
    public bool AllowAnonymous { get; set; } = false;

    /// <summary>独立运行模式下的访问密钥（通过 Authorization: Bearer 或 X-DNTOF-Voice-Key 传递；亦兼容可选的 X-SLDataAPI-Key）。</summary>
    public string AccessToken { get; set; } = "";

    /// <summary>可选的多访问密钥列表（任一非空项匹配即放行）。</summary>
    public List<string> AccessTokens { get; set; } = new List<string>();

    /// <summary>最大已鉴权并发监听客户端数（默认 8，范围 1..64）。</summary>
    public int MaxClients { get; set; } = 8;

    // ────────────── 多轨录音、时间轴与磁盘配额 ──────────────

    /// <summary>是否启用每局按说话人分轨录音（默认 false，需同时开启 VoiceEnabled）。</summary>
    public bool VoiceRecordEnabled { get; set; } = false;

    /// <summary>录音最多保留局数（0 或负数表示不自动清理，默认 10）。</summary>
    public int VoiceRecordMaxRounds { get; set; } = 10;

    /// <summary>录音保存目录（留空则使用默认 %AppData%/SCP Secret Laboratory/EchoExpress/VoiceRecords）。</summary>
    public string VoiceRecordDir { get; set; } = "";

    /// <summary>录音目录总大小告警配额阈值（字节，默认 2 GiB；0 或负数表示关闭告警）。</summary>
    public long VoiceRecordWarnTotalBytes { get; set; } = RecordingUsagePolicy.DefaultWarnTotalBytes;

    /// <summary>录音分块读取单块上限（字节，默认 4 MiB，范围 64 KiB..16 MiB）。</summary>
    public int RecordingChunkBytes { get; set; } = RecordingLimits.DefaultRecordingChunkBytes;

    /// <summary>开启录音时是否在每局开局向玩家提示录音隐私告知（默认 true）。</summary>
    public bool NotifyPlayersOnRecord { get; set; } = true;

    // ────────────── SLDataAPI 可选桥接 ──────────────

    /// <summary>是否允许在同进程存在 SLDataAPI 时自动挂载桥接端点（默认 true；未安装 SLDataAPI 时静默独立运行）。</summary>
    public bool SlDataApiBridgeEnabled { get; set; } = true;

    /// <summary>是否允许 SLDataAPI 动作路由 recording_toggle 切换本插件录音开关（默认 true）。</summary>
    public bool AllowBridgeRecordingToggle { get; set; } = true;
}
