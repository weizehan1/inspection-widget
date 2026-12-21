# 运维助手（inspection-widget）v2.0.0 企业级重构与轮次 5 收口整改报告

> 说明：本报告测试数据与路径均为合成示例，不含真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、轮次 4–5 定向收口摘要

- **P0-04（双阶段发布 + 重试保存冲突拒写 + 写图前轮次校验）**：`MainForm.BeginSave` / 撤回 / 恢复在锁内复读权威磁盘并合并落盘后返回快照，UI 通过 `InspectionPlan.ApplyAuthoritativeSnapshot` 直接对齐（不再二次自增 `Revision`）；`SaveProgress` / `RetrySaveProgress` 在统一目录锁内比对 `Date`/`RoundId`/`Revision`/`LastOperationId`/内容，遇轮次或修订冲突一律拒绝覆写并提示重载；`CaptureCoordinator.TryReloadExternalState` 与 `PreflightFullSnapshotSize` 在写图落位前即拦截日期/轮次不符请求，避免生成孤儿 PNG；预检缺失磁盘文件时改用线程安全缓存快照，不再直接读取 UI 共享 `Plan`。
- **P0-05A（统一换根重建 + 启动恢复 + 未终结事务双重阻断）**：`MainForm` 抽出单一入口 `RebindCaptureServicesForRoot`，由启动初始化、`OnFirstShown` 首次选根、设置换根与配置重读四处统一调用：按新规范根目录重建归属校验器/事务存储/协调器，安全迁移历史 `roots/default` 中经核验确属新根的记录（空根启动不再创建 `roots/default`），立即执行 `RecoverOnStartup` 并叠加持久化冻结清单，且同步 `PrivacyMode` 属性与进度重载；`DailyZipExporter` 在预览与导出锁内改用 `HasPendingOrFrozenFor`，同时阻断冻结项与未终结事务（`Prepared`/`ImageApplied`/`OwnershipRegistered`/`ProgressCommitted`）。
- **P0-03（首次绑定归属延续 + 粘贴保护空值拦截）**：`SettingsDraft.SeedKnownDeviceIds` 与 `InspectionPlan.SyncDeviceIdsFromBindings` 保护已有截图记录的稳定 `DeviceId`；`WindowsPasteSimulator.TryPasteWithGuard` 在 `expectedForegroundHwnd == IntPtr.Zero` 或 `expectedClipboardSeq == 0` 时中止自动发送。
- **P0-02（写前 1 MiB 精确预检 + 跨日隔离 + 重载清理）**：`PreflightFullSnapshotSize` 在图片落位前按最终快照结构拦截超限请求；`CaptureCoordinator.TryReloadExternalState` 跨日后不再回流昨日记录；缺失进度文件重载与重置统一调用 `ClearLastCorrectable`。
- **P0-01（焦点重截绑定 + 失败保留原请求）**：焦点区「重新截屏」与快捷键对已点设备统一调用 `BeginRecaptureForDevice`（固定目标 `CaptureId` 与 `ExpectedRevision`），失败保留原不可变请求。
- **P0-07（POSIX 规范路径软链接解析）**：`PlatformFileIdentityInspector` 非 Windows 分支经 `libc realpath` 解析最终规范路径，解析失败 fail-closed，阻断软链接别名写回源目录。
- **P1/P2 收尾（缩放、高对比度与异步边界）**：`DailyZipPreviewDialog` 实现 `ISelfScaledLayout` 单次精确缩放，避免 `UiTheme.ScaleLayout` 双重放大导致 200% DPI 下按钮越界；`ReviewStrip` 高对比度模式改用 `UiTheme.Effective*` 前景/描边/图标色并支持 100ms 退场动效；`SettingsForm` 导出改后台异步、`DailyZipPreviewDialog` 路径变更仅防抖校验合法性；`ThumbnailCache` 配合 `PrivacyMode` 代次清理拦截在途回填。
- **反例回归套件**：保留 `R2`、`R3`、`R4` 套件并新增 `tests/Round5CounterexampleTests.cs` 覆盖轮次冲突/同轮锁超时重试保存、写图前轮次拦截、首次选根重启归属保持、切换至未恢复崩溃根与 200% 缩放无重叠检查。

## 二、验证分级边界

| 类别 | 执行位置 | 范围与说明 |
|---|---|---|
| **组件测试（逻辑与集成）** | 本机 macOS Mono (`bash ./build.sh`) + Windows CI | 见最新 CI 日志精确计数（含 `R2`–`R5` 回归套件、强杀恢复、软链接别名拦截与隐私在途回填测试） |
| **Windows 实窗测试（WinForms UI）** | GitHub Actions `windows-latest` (`--windows-ui`) | 见最新 CI 日志精确集合差集（覆盖 `SettingsUiTests` 与 `MainFormUiTests` 已实现用例，不等同于人工遍历全部界面） |
| **CI 产物校验** | GitHub Actions `windows-latest` | Release 0 `CS2002` / 0 警告、`FileVersion=2.0.0.0` / `ProductVersion=2.0.0`、内嵌 `requireAdministrator` + `PerMonitorV2` 与 `SHA256` |
| **零残留门禁** | 本机 Git | 约定禁用词 `git grep -nEi` 退出码 1、0 命中 |
| **物理真机待观察项** | 用户 Windows 10/11 实机 | 双屏混合 DPI 实时拖动清晰度、系统高对比度/减少动效真实观感、管理员受保护窗口抓图与真实剪贴板长时稳定性 |
