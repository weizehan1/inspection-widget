# 运维助手（inspection-widget）v2.0.0 企业级重构与轮次 6 封口整改报告

> 说明：本报告测试数据与路径均为合成示例，不含真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、轮次 4–6 定向收口摘要

- **P0-04（双阶段发布 + 重试保存冲突拒写 + 写图前轮次校验 + 预检无共享状态）**：`MainForm.BeginSave` / 撤回 / 恢复在锁内复读权威磁盘并合并落盘后返回快照，UI 通过 `InspectionPlan.ApplyAuthoritativeSnapshot` 直接对齐（不再二次自增 `Revision`）；`SaveProgress` / `RetrySaveProgress` 在统一目录锁内比对 `Date`/`RoundId`/`Revision`/`LastOperationId`/内容（含 `Ownership`、`DeviceName`、`OperationId`、`RelativePath`、`IsStaged`、`FileIdentity`、`LengthBytes`、`PreviousCaptureId`、`WithdrawnBackupRelativePath`、`RoundId` 及 `LatestCaptureByDevice`/`DeviceIds`），遇轮次、修订或内容冲突一律拒绝覆写、置位 `IsProgressConflict` 并提供「重新加载最新进度」入口；`CaptureCoordinator.TryReloadExternalState` 与 `PreflightFullSnapshotSize` 在写图落位前即拦截日期/轮次不符请求，避免生成孤儿 PNG；预检缺失磁盘文件时仅使用线程安全缓存快照，跨日且入参 `RoundId` 为空时显式拒绝，不再读取 UI 共享 `_plan.RoundId`。
- **P0-05A（统一换根重建 + 旧账本严格迁移顺序与持久阻断 + 未终结事务双重阻断）**：`MainForm` 抽出单一入口 `RebindCaptureServicesForRoot`，由启动初始化、`OnFirstShown` 首次选根、设置换根与配置重读四处统一调用：按新规范根目录重建归属校验器/事务存储/协调器，统一委托 `CaptureTransactionStore.MigrateLegacyDefaultArtifacts` 执行严格顺序迁移——锁内先完整读取并校验 `roots/default` 事务日志、将匹配目标根的条目迁入目标日志并完成目标根恢复冻结后，才允许迁入经核验的归属凭证（空根启动不再创建 `roots/default`）；旧日志独占占用、损坏或迁移中断时严禁迁走凭证，并在目标日志持久化 `legacyMigrationBlocked`（及源不可读标记）阻断预览与最终导出；故障解除后重启可幂等完成迁入、恢复冻结、迁移凭证并清除迁移阻断标记（`FrozenItems` 与 `NeedsReview` 永久保留）。`DailyZipExporter` 在预览与导出锁内同时校验 `IsLegacyMigrationBlocked` 与 `HasPendingOrFrozenFor`，阻断迁移未完成项、冻结项与未终结事务（`Prepared`/`ImageApplied`/`OwnershipRegistered`/`ProgressCommitted`）。
- **P0-03（首次绑定归属延续 + 粘贴保护空值拦截）**：`SettingsDraft.SeedKnownDeviceIds` 与 `InspectionPlan.SyncDeviceIdsFromBindings` 保护已有截图记录的稳定 `DeviceId`；`WindowsPasteSimulator.TryPasteWithGuard` 在 `expectedForegroundHwnd == IntPtr.Zero` 或 `expectedClipboardSeq == 0` 时中止自动发送。
- **P0-02（写前 1 MiB 精确预检 + 跨日隔离 + 重载清理）**：`PreflightFullSnapshotSize` 在图片落位前按最终快照结构拦截超限请求；`CaptureCoordinator.TryReloadExternalState` 跨日后不再回流昨日记录；缺失进度文件重载与重置统一调用 `ClearLastCorrectable`。
- **P0-01（焦点重截绑定 + 失败保留原请求）**：焦点区「重新截屏」与快捷键对已点设备统一调用 `BeginRecaptureForDevice`（固定目标 `CaptureId` 与 `ExpectedRevision`），失败保留原不可变请求。
- **P0-07（POSIX 规范路径软链接解析）**：`PlatformFileIdentityInspector` 非 Windows 分支经 `libc realpath` 解析最终规范路径，解析失败 fail-closed，阻断软链接别名写回源目录。
- **P1/P2 收尾（缩放、高对比度与异步边界）**：`DailyZipPreviewDialog` 实现 `ISelfScaledLayout` 单次精确缩放，避免 `UiTheme.ScaleLayout` 双重放大导致 200% DPI 下按钮越界（200% 缩放回归用例位于 `tests/MainFormUiTests.cs`）；`ReviewStrip` 高对比度模式改用 `UiTheme.Effective*` 前景/描边/图标色并支持 100ms 退场动效；`SettingsForm` 导出改后台异步、`DailyZipPreviewDialog` 路径变更仅防抖校验合法性；`ThumbnailCache` 配合 `PrivacyMode` 代次清理拦截在途回填。
- **反例回归套件**：保留 `R2`、`R3`、`R4`、`R5` 套件并新增 `tests/Round6CounterexampleTests.cs` 覆盖 `roots/default` 旧日志独占占用/损坏/中断迁入顺序与持久阻断恢复、跨日缺 `RoundId` 预检拒绝及同修订 `Ownership` 改写内容冲突检测。

## 二、验证分级边界

| 类别 | 执行位置 | 范围与说明 |
|---|---|---|
| **组件测试（逻辑与集成）** | 本机 macOS Mono (`bash ./build.sh`) + Windows CI | 见最新 CI 日志精确计数（含 `R2`–`R6` 回归套件、强杀恢复、旧账本迁移顺序/阻断、软链接别名拦截与隐私在途回填测试） |
| **Windows 实窗测试（WinForms UI）** | GitHub Actions `windows-latest` (`--windows-ui`) | 见最新 CI 日志精确集合差集（覆盖 `SettingsUiTests` 与 `MainFormUiTests` 已实现用例，不等同于人工遍历全部界面） |
| **CI 产物校验** | GitHub Actions `windows-latest` | Release 0 `CS2002` / 0 警告、`FileVersion=2.0.0.0` / `ProductVersion=2.0.0`、内嵌 `requireAdministrator` + `PerMonitorV2` 与 `SHA256` |
| **零残留门禁** | 本机 Git | 约定禁用词 `git grep -nEi` 退出码 1、0 命中 |
| **物理真机待观察项** | 用户 Windows 10/11 实机 | 双屏混合 DPI 实时拖动清晰度、系统高对比度/减少动效真实观感、管理员受保护窗口抓图与真实剪贴板长时稳定性 |
