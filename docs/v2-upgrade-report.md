# 运维助手（inspection-widget）v2.0.0 企业级重构与轮次 4 终审收口整改报告

> 说明：本报告全部测试数据与路径均为合成示例，不含任何真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、轮次 4 精准收口清单（8 项根治闭环）

- **P0-04（双阶段发布 + 统一进度锁）**：`MainForm.BeginSave` / 撤回 / 恢复改为在锁内复读权威磁盘并合并落盘后返回权威快照，UI 线程统一通过 `InspectionPlan.ApplyAuthoritativeSnapshot` 直接对齐（绝对不再二次自增 `Revision`）；`CaptureDirectoryLock.TryAcquireAll` 以固定字典序锁定规范根目录与共享 `progress.json` 目录；`InspectionSessionController` 全部写盘统一在克隆副本上先落盘再原子发布，并校验 `Date`/`RoundId`/`Revision`/`LastOperationId`/内容差异，彻底杜绝旧会话覆盖新进度或写回旧轮。
- **P0-03（首次绑定归属延续 + 粘贴保护空值拦截）**：`SettingsDraft.SeedKnownDeviceIds` 与 `InspectionPlan.SyncDeviceIdsFromBindings` 保护已有截图记录的稳定 `DeviceId`（解绑/首次绑定/改名均不换发破坏归属账本的新 ID）；`WindowsPasteSimulator.TryPasteWithGuard` 在 `expectedForegroundHwnd == IntPtr.Zero` 或 `expectedClipboardSeq == 0` 时一律 fail-closed 中止自动发送。
- **P0-02（写前 1 MiB 精确预检 + 跨日隔离 + 重载清理）**：`PreflightFullSnapshotSize` 在图片落位前按真实最终快照结构（最终路径、勾选列表、归档旧记录、`LatestCaptureByDevice`、操作号与保守上界 `FileIdentity`）拦截超限请求，杜绝超限仍落 PNG；`CaptureCoordinator.TryReloadExternalState` 跨日后不再回流昨日记录；`RetryLoadProgress` 遇缺文件或昨日进度时同步清空 `CaptureCoordinator` 并触发 `StateInvalidated`。
- **P0-01（焦点重截绑定 + 失败保留原请求）**：焦点区「重新截屏」按钮与 `Enter`/`Space` 对已点设备统一调用 `BeginRecaptureForDevice`（固定目标 `CaptureId` 与 `ExpectedRevision`）；抓图或保存失败保留原不可变重截请求供重试（仅在显式取消、切换其他设备或重置时清除）。
- **P0-05（冻结预览一致 + 独立撤回索引 + 原子计划发布）**：`CaptureCoordinator.LoadRecords` 与 `DailyZipExporter.PreviewExport` 始终叠加持久化 `FrozenItems` 清单（`after-progress` 强杀后保存 B 预览仅列 B）；`CaptureTransactionJournal` 新增独立持久化 `WithdrawnItems` 索引（不受 128 条日志滑动窗口裁剪影响，130+ 次新提交后仍可恢复旧撤回）；回滚日志写入失败均不再丢弃；移除未用 `_saver` 字段；后台线程不再直接读取 UI 共享 `Plan`；`UnmarkDevice` 与 `ResetRound` 先在克隆副本落盘成功后再原子更新内存。
- **P0-07（POSIX 规范路径软链接解析）**：`PlatformFileIdentityInspector` 非 Windows 分支通过 `libc realpath`（UTF-8 字节安全调用）解析最终规范路径（`TryResolveDirectoryFinalPath`、`TryInspectPath`、`TryInspectOpenStream`、`IsPathWithinRoot`），根目录或输出父目录解析失败直接 fail-closed，阻断软链接别名写回源目录。
- **P1/P2 全部尾项**：P1-01 焦点卡测高统一为 `M(14) + M(12)`；P1-02 移除 `SettingsForm` 重复 `DpiChanged` 订阅，主窗 DPI 变更同步 `ReviewStrip.UpdateMetrics`，`DailyZipPreviewDialog` 接入窗口缩放；P1-03 `SettingsForm` 导出改后台异步、`DailyZipPreviewDialog` 改路径防抖仅校验路径合法性、慢盘测试提至 2000ms 并补千台资源有界测试；P1-05 `ReviewStrip` 到期/关闭/选窗收起统一走 `Dismiss(true)` 触发 100ms 退场动效且按钮改用 `UiTheme.Effective*`；P2-02 应用隐私设置改走 `PrivacyMode` 属性并配合 `ThumbnailCache` 代次计数器立刻清缓存与拦截在途回填。
- **轮次 4 回归套件**：新增 `tests/Round4CounterexampleTests.cs` 固化全部 6 大反例（`R4-01` ~ `R4-06`），已注册至 `tests/Program.cs`。

## 二、验证分级说明（实事求是边界）

| 类别 | 执行位置 | 覆盖范围与结果 |
|---|---|---|
| **组件测试（纯逻辑与集成）** | 本机 macOS Mono (`bash ./build.sh`) + Windows CI | **515 条**全绿（0 失败、0 SKIP），含 `R2`、`R3`、`R4` 反例套件、4 阶段真实 `SIGKILL` 强杀双重启冻结保持、POSIX 软链接别名越界与隐私在途回填拦截 |
| **Windows 实窗测试（WinForms UI）** | GitHub Actions `windows-latest` (`--windows-ui`) | **44 条**（`SettingsUiTests` 24 条 + `MainFormUiTests` 20 条，含 2000ms 慢盘异步保存与 100ms 退场动效收起），按完整测试名集合精确计算差集 |
| **CI 产物校验** | GitHub Actions `windows-latest` | Release 0 `CS2002` / 0 警告、`FileVersion=2.0.0.0` / `ProductVersion=2.0.0`、内嵌 `requireAdministrator` + `PerMonitorV2`、EXE `SHA256` 核对 |
| **全仓零残留门禁** | 本机 Git | 目标残留词清单 `git grep -nEi` 退出码 1、0 命中 |
| **物理真机待验项** | 用户 Windows 10/11 实机 | 物理双屏混合 DPI 拖动清晰度、系统高对比度/减少动画观感、管理员受保护业务窗口抓图与真实剪贴板长时稳定性 |
