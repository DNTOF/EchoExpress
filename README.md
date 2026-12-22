# EchoExpress

面向 **SCP: Secret Laboratory 15.0 / LabAPI 2.0.0** 的独立实时语音转发、按玩家分轨录音、说话人时间轴与服务端按需混音插件。

EchoExpress 是可单独安装、单独配置、单独对外提供 HTTP/WebSocket 与公开 C# API 的 LabAPI 插件。它不依赖 SLDataAPI，也不把 SLDataAPI 当作启动前提。

- 项目地址：<https://github.com/DNTOF/EchoExpress>
- 作者：DNTOF（DNT_OF）
- 开源协议：[Apache-2.0](LICENSE)
- 目标运行时：SCP:SL 15.0 专用服务器（内置 LabAPI 2.0.0）

## 核心特性

- **独立运行（单 DLL）**：只需 LabAPI 与游戏自带依赖即可启用语音流、录音、目录查询与混音。
- **实时语音流转发**：内置独立 HTTP/WebSocket 服务（48kHz / float32 / 单声道）。默认启用访问令牌鉴权（`access_token` / `access_tokens`），也可显式开启匿名模式。自动适配 SCP:SL 15.0 语音频道优先级映射与座机电话状态探测。
- **按玩家分轨录音与说话人时间轴**：按回合录制每个说话人的独立 WAV 音轨，生成 `speakers.json` 时间轴索引并原子打包归档。
- **服务端确定性按需混音**：支持按玩家 / 音轨筛选并在服务端流式混音输出，内置软限幅防削波与目录配额监控。
- **公开 C# API 与事件**：第三方 LabAPI 插件直接引用 `EchoExpress.dll` 即可查询语音状态、读取录音目录与混音流，或订阅实时语音帧与回合录音事件。
- **可选 SLDataAPI 反射桥接**：仅当同进程已加载 SLDataAPI 且开启 `sl_data_api_bridge_enabled` 时才会挂载；未安装时静默保持独立模式。

## 独立安装与部署

1. 确认专用服务器为 SCP:SL 15.0，且 `SCPSL_Data/Managed/LabApi.dll` 可用（LabAPI 2.0.0 随专用服务器提供）。
2. 将 `EchoExpress.dll` 放入 LabAPI 插件目录（常见做法为 `LabAPI/plugins/global/`，或按服部署到对应端口的插件目录）。
3. 若服务器运行环境尚未提供 `Newtonsoft.Json.dll`，请按 LabAPI 常规做法一并提供该依赖。
4. 启动服务器生成默认 YAML 配置。默认 `allow_anonymous: false`，请先配置 `access_token`（或 `access_tokens`），再按需调整监听地址/端口、录音开关与配额阈值。
5. 使用 `Authorization: Bearer <token>` 或 `X-DNTOF-Voice-Key: <token>` 访问 `GET /status` 与 `GET /ws`。

独立部署**不需要**安装 SLDataAPI，也**不需要**配置任何 SLDataAPI 专用密钥或端点。

从 GitHub Actions 下载制品时，校验 `SHA256SUMS.txt` 后再部署 `EchoExpress.dll`。

## 配置说明

配置文件采用 YAML `snake_case` 键名（对应 `EchoExpress/VoiceConfig.cs` 中的配置属性）。下列键全部服务于独立运行；桥接相关键见后文可选章节。

| 配置键（YAML） | 默认值 | 说明 |
| --- | --- | --- |
| `log_level` | `Info` | 日志级别，可选 `Debug` / `Info` / `Warn` / `Error` |
| `debug` | `false` | 是否开启调试日志；设为 `true` 时等效于 `log_level: Debug` |
| `language` | `zh-CN` | 接口错误文案与玩家提示语言，支持 `zh-CN` 或 `en`（非法值回退为 `zh-CN`） |
| `voice_enabled` | `true` | 是否启用游戏内实时语音流管线并启动独立 HTTP/WebSocket 服务 |
| `bind_address` | `0.0.0.0` | 语音服务监听绑定地址，支持 `0.0.0.0`、`*`、`127.0.0.1` 或指定网卡 IP（无效值回退至 `0.0.0.0`） |
| `voice_port` | `8082` | 语音服务监听端口（有效范围 `1..65535`，非法值回退至 `8082`） |
| `allow_anonymous` | `false` | 是否允许匿名访问语音流与状态接口；默认 `false`（需配置令牌后方可连接） |
| `access_token` | `""` | 独立运行模式下的单个访问令牌（非匿名模式下生效） |
| `access_tokens` | `[]` | 可选的多访问令牌列表，任一非空项匹配即放行（便于多端分发或令牌轮换） |
| `max_clients` | `8` | 最大已鉴权并发 WebSocket 监听客户端数（有效范围 `1..64`，超出上限返回 `503`） |
| `voice_record_enabled` | `false` | 是否启用每局按说话人分轨录音（需同时开启 `voice_enabled`） |
| `voice_record_max_rounds` | `10` | 录音最多保留局数；设为 `0` 或负数表示不自动清理旧归档 |
| `voice_record_dir` | `""` | 录音保存目录；留空时默认使用应用数据目录下的 `SCP Secret Laboratory/EchoExpress/VoiceRecords`（Windows 上为 `%AppData%/SCP Secret Laboratory/EchoExpress/VoiceRecords`） |
| `voice_record_warn_total_bytes` | `2147483648` | 录音目录总大小告警配额阈值（单位：字节，默认 `2 GiB`）；设为 `0` 或负数表示关闭告警 |
| `recording_chunk_bytes` | `4194304` | 录音分块读取单块上限（单位：字节，默认 `4 MiB`，有效范围 `65536`..`16777216`，即 `64 KiB`..`16 MiB`） |
| `notify_players_on_record` | `true` | 开启录音时，是否在每局开局向在线玩家发送录音隐私告知 Hint |

## 独立 HTTP / WebSocket 服务

当 `voice_enabled: true` 时，插件在 `bind_address:voice_port`（默认 `0.0.0.0:8082`）启动内置 HTTP/WebSocket 服务。该服务由 EchoExpress 自己监听，不经过 SLDataAPI。

服务**仅提供以下两个对外路由**，其余所有路径统一返回 `404 Not Found` JSON（`code: "not_found"`）：

### 1. `GET /ws` — 实时语音流（WebSocket）

- 音频格式：`48000 Hz` / `float32` / 单声道。
- 需携带标准 WebSocket 升级头完成握手。
- 连接限制：已鉴权客户端数受 `max_clients` 限制（默认 `8`，范围 `1..64`），满额时返回 `503 Service Unavailable`（`code: "service_unavailable"`）；同时最多允许 `8` 个未完成握手的待连接客户端，握手超时 `10` 秒。
- 支持 WebSocket `Ping` / `Pong` 保活与 `Close` 帧正常断开。

握手成功后立即推送首条文本帧（JSON）：

```json
{"type":"hello","sampleRate":48000,"channels":1,"format":"float32","lang":"zh-CN"}
```

当说话者开始新一轮发言，或角色、频道等元数据变化时，推送文本帧（JSON）：

```json
{"type":"speaker","nickname":"...","userid":"...","playerid":1,"role":"...","channel":1,"role_code":"...","on_landline":false,"lang":"zh-CN"}
```

> `on_landline` 为可选字段，仅在 SCP:SL 15.0 等支持座机电话状态探测的运行时环境中输出。

音频采样通过二进制帧推送，结构为 **8 字节帧头 + 小端 `float32` PCM 采样数据**：

| 字节偏移 | 类型 | 说明 |
| --- | --- | --- |
| `0` | `uint8` | 固定为 `0x01` |
| `1` | `uint8` | `channel`（有效语音频道编号） |
| `2..3` | `uint16`（小端） | `playerId` |
| `4..7` | `int32`（小端） | `seq`（每连接递增的帧序号） |
| `8..` | `float32[]`（小端） | 连续 PCM 采样数组（48kHz、单声道） |

### 2. `GET /status` — 活跃说话者列表（HTTP JSON）

返回 `200 OK`，列出最近 `1.5` 秒内有语音活动的说话者：

```json
{"ok":true,"speakers":[{"playerid":1,"nickname":"...","userid":"...","role":"...","channel":1,"role_code":"...","on_landline":false}],"lang":"zh-CN"}
```

> `on_landline` 同样为可选字段，仅在探测到座机状态时包含。

## 鉴权说明

所有请求（`GET /ws` 与 `GET /status`）在进入路由分发前均先执行鉴权校验：

- **默认安全闭环**：`allow_anonymous` 默认为 `false`。在该模式下，若 `access_token` 与 `access_tokens` 均未配置有效非空值，所有请求均会被拒绝并返回 `401 Unauthorized`（`code: "token_not_configured"`）。
- **独立运行推荐的令牌传递方式**（服务端按以下顺序取第一个非空值）：
  1. `Authorization: Bearer <token>`
  2. `X-DNTOF-Voice-Key: <token>`
- **可选兼容头**：`X-SLDataAPI-Key: <token>`。仅用于与同进程其它工具共用既有请求头，独立部署不必使用。
- **校验机制**：服务端合并 `access_token` 与 `access_tokens` 中的所有非空令牌（去除首尾空白），任一匹配即放行；比较过程采用常数时间比对以防止时序侧信道。
- **失败响应**：统一返回 `401 Unauthorized` 与 JSON 错误体，例如：

```json
{"ok":false,"error":"缺少语音访问令牌","code":"unauthorized","lang":"zh-CN"}
```

- **匿名模式提示**：仅建议在受信任本机或隔离内网中结合 `bind_address: 127.0.0.1` 显式设置 `allow_anonymous: true`；公网监听时请保持 `allow_anonymous: false` 并配置高强度随机令牌。

调用示例（查询当前活跃说话者）：

```bash
curl -H "Authorization: Bearer <your-token>" http://127.0.0.1:8082/status
```

## 公开 C# API 与事件（第三方 LabAPI 插件集成）

其他 LabAPI 插件只需在编译期引用 `EchoExpress.dll`（`<Private>false</Private>`），即可通过 `EchoExpress.Api.EchoExpressApi` 访问运行时快照、录音目录或订阅事件。该 API 在独立模式下完整可用，不要求安装 SLDataAPI。

```csharp
using EchoExpress.Api;

// 1. 查询当前状态与活跃说话者
if (EchoExpressApi.IsAvailable)
{
    EchoExpressStatusSnapshot? status = EchoExpressApi.GetStatusSnapshot();
    var speakers = EchoExpressApi.GetActiveSpeakers();
    var recordings = EchoExpressApi.ListRecordings(limit: 20);
    var usage = EchoExpressApi.GetUsageSnapshot();
}

// 2. 订阅实时语音与录音生命周期事件（订阅方异常自动隔离）
EchoExpressApi.SpeakerActivityChanged += ev =>
{
    // ev.Speaker (PlayerId, UserId, Nickname, Role, Channel), ev.IsActive
};

EchoExpressApi.VoicePacketCaptured += ev =>
{
    // ev.Samples (48kHz float32 PCM), ev.SampleCount, ev.Channel
};

EchoExpressApi.RecordingRoundStarted += ev =>
{
    // ev.RoundBase, ev.RecordDir
};

EchoExpressApi.RecordingRoundFinalized += ev =>
{
    // ev.RoundBase, ev.ZipPath
};

EchoExpressApi.RecordingStateChanged += ev =>
{
    // ev.PreviousEnabled -> ev.CurrentEnabled
};
```

主要公开接口位于 `EchoExpress.Api` 命名空间：

| 类型 / 成员 | 说明 |
| --- | --- |
| `EchoExpressApi` | 静态公开入口，提供状态快照、活跃说话者列表、录音目录/时间轴/混音解析、配额查询与开关控制 |
| `IEchoExpressApi` | 抽象接口契约，便于依赖注入与无游戏环境单元测试 |
| `EchoExpressStatusSnapshot` | 语音服务监听状态、客户端数、活跃说话者、总包数、录音状态、配额与桥接模式快照 |
| `EchoSpeakerSnapshot` | 单个活跃说话者的 `NetId / PlayerId / UserId / Nickname / Role / Channel / OnLandline` 快照 |
| `VoicePacketCaptured` | 解码后的 48kHz float32 PCM 语音帧事件（仅在存在订阅方时分配数组） |
| `SpeakerActivityChanged` | 玩家开始说话 / 停止说话状态变更事件 |
| `RecordingRoundStarted` / `RecordingRoundFinalized` / `RecordingStateChanged` | 回合录音生命周期与开关切换事件 |

独立模式下，`EchoExpressStatusSnapshot.BridgeMode` 为 `Standalone`。

## 可选：SLDataAPI 桥接

本节仅在服务器**已经**安装 SLDataAPI 时有意义。EchoExpress 的语音、录音、混音、HTTP/WebSocket 与公开 C# API 都不依赖本节内容。

当同进程加载了 SLDataAPI 且 `sl_data_api_bridge_enabled: true` 时，内置反射桥接会自动以插件 ID `echoexpress` 注册以下能力与端点：

| 配置键（YAML） | 默认值 | 说明 |
| --- | --- | --- |
| `sl_data_api_bridge_enabled` | `true` | 是否允许在同进程存在 SLDataAPI 时自动挂载反射桥接端点；未安装 SLDataAPI 时保持独立模式 |
| `allow_bridge_recording_toggle` | `true` | 是否允许 SLDataAPI 桥接动作路由 `recording_toggle` 修改本插件录音开关（设为 `false` 时修改请求返回 `403`） |

- 注册能力：`voice.stream`、`voice.recording`、`voice.catalog`、`voice.usage`
- 状态回调与只读查询路由：`status`、`catalog`、`usage`
- 动作控制路由：`usage_refresh`、`recording_toggle`（受 `allow_bridge_recording_toggle` 控制）

桥接通过运行时反射探测 `SLDataAPI.Integrations.PluginEndpointRegistry`，编译期不引用 `SLDataAPI.dll`。若未安装 SLDataAPI、关闭 `sl_data_api_bridge_enabled`，或桥接初始化失败，插件继续以独立模式运行，语音主路径不受影响。

## 从源码构建与测试

构建时通过 MSBuild 属性指向本地 SCP:SL 15.0 专用服务器 `Managed` 目录（严禁将游戏程序集提交至仓库）：

```bash
dotnet build EchoExpress/EchoExpress.csproj -c Release \
  -p:SCPSL_DIR="/path/to/SCPSL_Data/Managed"

dotnet test tests/EchoExpress.Tests/EchoExpress.Tests.csproj -c Release
```

若 `SCPSL_DIR` 下存在 `Northwood.SCPSL.dll`，构建脚本会自动定义 `SCPSL15` 编译常量以启用 SCP:SL 15.0 / LabAPI 2.0.0 适配逻辑。

仓库 CI（`.github/workflows/ci.yml`）会：

1. 确认未跟踪任何 Managed / 游戏 DLL；
2. 运行 `dotnet test`；
3. 通过 SteamCMD 下载 SCP:SL 专用服务器 `public-beta`，仅把 `Managed` 程序集用作编译引用；
4. 以 Release 构建 `EchoExpress.csproj`；
5. 上传独立发布制品 `EchoExpress.dll` 与 `SHA256SUMS.txt`。

## 开源协议

本项目基于 [Apache License 2.0](LICENSE) 开源。Copyright (C) 2026 DNT_OF (DNTOF)。
