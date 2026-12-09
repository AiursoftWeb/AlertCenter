# TODO: 支持 Root 安卓手机作为低成本语音拨号中心

## 背景

当前 `feat/voice-notification` 分支已接入腾讯云 VMS 语音通知（`TencentCloudVoiceSender : IVoiceSender`），但腾讯云语音号码需固定月租（约 50 元/月），对小体量团队成本偏高。

计划**保留现有 `IVoiceSender` 接口及腾讯云 VMS 实现作为可选项**，新增基于 **Root 安卓手机拨号客户端**（见独立仓库 `alertcenter-android-dialer`）的语音发送实现，使部署方可在配置文件中自由选择语音提供方。

## 待办清单

### 1. 配置与提供方选择（`VoiceSettings` / `appsettings.json`）

- [ ] 在 `VoiceSettings` 中新增 `Provider` 字段（如 `TencentCloud` / `AndroidDialer`，默认保持 `TencentCloud` 以兼容现有配置）。
- [ ] 在 `VoiceSettings` 下新增 `AndroidDialer` 配置节：
  - `DeviceToken`（通过环境变量 `Voice__AndroidDialer__DeviceToken` 注入，用于校验安卓端 WebSocket `Authorization: Bearer <token>`）。
  - `RingTimeoutSeconds`（响铃超时时间，默认 45 秒）。
  - `DispatchTimeoutSeconds`（单次拨号指令等待结果超时，默认 90 秒）。
  - `Clips`（可选映射，默认将 `NewIncident` / `Escalated` / `Reopened` 分别映射到固定音频键 `new_incident` / `escalated` / `reopened`）。
- [ ] 调整 `VoiceSettings.TryValidate` 按 `Provider` 分别校验对应必填项，并确保 `ResolveTemplateId` 在 `AndroidDialer` 模式下返回音频键（`new_incident` / `escalated` / `reopened`）。

### 2. 服务端 WebSocket 网关与 `AndroidDialerVoiceSender`

- [ ] 在 `Startup.cs` 中启用 WebSocket 支持并注册安卓拨号端接入路由（例如 `/ws/voice-dialer`）。
- [ ] 实现设备连接注册表（`AndroidDialerRegistry` / `AndroidDialerGateway`）：
  - 校验 `Authorization: Bearer <DeviceToken>` 与 `X-Device-Id`。
  - 维护在线设备状态（`deviceId`、连接时间、最近心跳时间、是否已 Root、可用音频列表、当前音频路由模式）。
  - 处理 `hello` / `ping` / `pong` / `call_status` 协议消息；支持并发请求串行化或按空闲设备分发。
- [ ] 新增 `AndroidDialerVoiceSender : IVoiceSender`，在 `Startup.cs` 根据 `Voice:Provider` 注册 `TencentCloudVoiceSender` 或 `AndroidDialerVoiceSender`（或通过路由型 `IVoiceSender` 按配置转发）：
  - 下发 `dial` 指令：`{ type: "dial", commandId, phoneNumber, clip, playTimes, ringTimeoutSec }`。
  - 在发送前遵循现有语义先持久化 `VoiceCallOutcome.Unknown`。
  - 根据安卓端回报的 `call_status.outcome` 精确映射：
    - `accepted` -> `VoiceCallOutcome.Accepted`
    - `rejected`（例如无在线设备、号码无效、未知音频键、设备权限不足）-> `VoiceCallOutcome.Rejected`（允许管理员手动重试）
    - `unknown` / 网络断开 / 超时 -> `VoiceCallOutcome.Unknown`（不自动/重复重试，避免重复打扰）

### 3. 界面、监控与文档

- [ ] 调整 `VoiceChannelAdapter.Definition` 及相关视图/本地化文案，使渠道名称与说明不写死“腾讯云”，可根据 `Voice:Provider` 展示（如腾讯云 VMS / Android 拨号中心）。
- [ ] 在推送管理页或系统状态页展示安卓拨号设备在线状态与最后心跳时间；设备离线时给出明确提示。
- [ ] 补充单元测试覆盖 `AndroidDialerVoiceSender` 的成功、显式拒绝（可重试）、超时/断连（状态未知不可重试）及部分号码失败场景。
- [ ] 更新 `README.md` 补充 `Voice:Provider = AndroidDialer` 的部署与配置说明。
