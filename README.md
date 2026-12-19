# EchoExpress

面向 **SCP: Secret Laboratory (LabAPI)** 的独立语音流转发、按玩家分轨录音、说话人时间轴与服务端按需混音插件。

- 项目地址：<https://github.com/DNTOF/EchoExpress>
- 开源协议：[Apache-2.0](LICENSE)

## 核心特性

- **完全独立运行（单 DLL）**：零强依赖外部业务插件，开箱即用。
- **实时语音流转发**：内置独立 WebSocket 语音转发服务（48kHz / float32 / 单声道），支持独立访问令牌鉴权（`AccessToken`）或显式匿名模式。
- **按玩家分轨录音与说话人时间轴**：按回合录制每个说话人的独立 WAV 音轨，生成 `speakers.json` 时间轴索引并原子打包归档。
- **服务端确定性按需混音**：支持按玩家 / 音轨筛选并在服务端流式混音输出，内置软限幅防削波与目录配额监控。
- **面向第三方插件的公开 C# API 与事件**：直接引用 `EchoExpress.dll` 即可查询语音状态、读取录音目录与混音流，或订阅实时语音帧与回合录音事件。
- **可选 SLDataAPI 反射桥接**：若同进程安装了 SLDataAPI 且配置开启 `sl_data_api_bridge_enabled`，会自动通过内置反射适配器注册只读与控制端点；未安装 SLDataAPI 时自动以纯独立模式运行。

## 安装与部署

1. 将编译产出的 `EchoExpress.dll`（以及服务器尚未提供时的 `Newtonsoft.Json.dll`）放入 LabAPI 插件目录（如 `LabAPI/plugins/global/`）。
2. 启动服务器生成默认配置文件，按需调整监听端口、鉴权令牌、录音目录与配额阈值。

## 公开 C# API 与事件（第三方 LabAPI 插件集成）

其他 LabAPI 插件只需在编译期引用 `EchoExpress.dll`（`<Private>false</Private>`），即可通过 `EchoExpress.Api.EchoExpressApi` 访问运行时快照、录音目录或订阅事件：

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

## 可选 SLDataAPI 桥接

EchoExpress 不依附于 SLDataAPI。当服务器同时加载 SLDataAPI 且配置启用桥接时，内置反射桥接会自动以插件 ID `echoexpress` 注册以下适配能力：

- 状态回调与只读查询路由：`status`、`catalog`、`usage`
- 动作控制路由：`usage_refresh`、`recording_toggle`

若未安装 SLDataAPI，桥接层自动降级为 `BridgeMode.Standalone`，不产生任何异常或额外依赖。

## 从源码构建与测试

构建时通过 MSBuild 属性指向本地 SCP:SL 专用服务器 `Managed` 目录与 LabAPI 依赖目录（严禁将游戏程序集提交至仓库）：

```bash
dotnet build EchoExpress/EchoExpress.csproj -c Release \
  -p:SCPSL_DIR="/path/to/SCPSL_Data/Managed" \
  -p:LABAPI_DIR="/path/to/LabAPI"

dotnet test tests/EchoExpress.Tests/EchoExpress.Tests.csproj -c Release
```

## 开源协议

本项目基于 [Apache License 2.0](LICENSE) 开源。
