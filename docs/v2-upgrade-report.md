# 运维助手（inspection-widget）v2.0.0 企业级重构与轮次 3 终极收口整改报告

> 说明：本报告全部测试数据与路径均为合成示例，不含任何真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、轮次 3 闭环根治清单（7P0 + 6P1 + 3P2）

- **P0-01**：统一不可变 `CaptureRequest` / `CaptureOperationRequest`（构造期固化 `DeviceId`/`RoundId`/`TargetCaptureId`/`ExpectedRevision`/`TargetRecordSnapshot`）；重截 A 等选窗期间改点 B 立即取消 A 目标防串台；保存失败重试复用不可变请求绝不退回另存 `A-1.png`；取消勾选后新建自动归档同设备同轮旧 `Active` 记录。
- **P0-02**：`LegacyExternalPaths` 从 `SavedPaths` 与 `InspectionFolderNavigator.ResolveFolders` 彻底剥离；`CaptureRecord` 新增 `RoundId`；`ResetRound`/跨日/重载同步刷新协调器并触发 `StateInvalidated`；写入进度前填全 `FileIdentity` 并在图片落位前预检 JSON ≤ 1 MiB。
- **P0-03**：统一 `AppConfig.EnsureStableIds` / `SettingsDraft` / `InspectionPlan.SyncDeviceIdsFromBindings` 唯一稳定 ID；焦点区「下一台预告」与保存后「自动推进」共用 `InspectionPlan.ResolveNextUnvisitedIndex` 游标；`CopyCredentialEntry` 先查忙状态再写剪贴板，`WindowsPasteSimulator.TryPasteWithGuard` 复核前台 HWND 与 `GetClipboardSequenceNumber()`。
- **P0-04**：所有进度写盘与事务操作统一固定锁序（规范根目录锁 + 共享元数据锁），并按根目录哈希隔离元数据目录；`InspectionSessionController` 严格区分首次不存在与损坏/读取失败，`StrictExternalStateLoader` 绝不静默返回 `null`；旧会话 `UnmarkDevice("A")` 锁内复读修订合并，绝不抹掉新会话完成的 `B`。
- **P0-05**：彻底删除 `MainForm.BeginSave` 事务失败后绕回普通 `ScreenshotSaver` 的后门；`CaptureTransactionJournal` 持久化 `FrozenItems` 冻结清单且永不裁剪，保存其他设备 B 绝不解除 A 的冻结；`CaptureTransactionRecovery` 拒删非受管目录/非规范命名的自报临时/备份路径；日志强化结构校验且不忽略写失败；`.iw-withdrawn` 在 Windows 上设置当前用户专属 ACL；原位恢复校验受保护撤回索引、子目录、原卷、PNG 解码与落位后身份/SHA-256；后台保存仅读写独立克隆快照，仅在事务提交成功后回 UI 线程发布 `InspectionPlan`。
- **P0-06**：`FileIdentityHelper` 路径/最终路径/卷/文件 ID/硬链接数/重解析点读取失败一律 fail-closed（直接以 `OPEN_REPARSE_POINT` 区分不存在与无权限）；`CaptureTransactionStore` 严禁忽略 `TryInspectPath` 失败或以 `FileIdentity=null` 返回成功。
- **P0-07**：`DailyZipPreview` 固化 `(CaptureId, Revision, Sha256)` 清单；`DailyZipExporter` 锁内重载逐项强一致核对，任一项重截/撤回/修订变化或冻结立即中止导出（严禁静默缩水）；`ValidateOutputPath` 解析父目录最终规范路径；全程 64 KiB 流式读写校验并支持取消；全部异常统一捕获；替换发布失败保旧包完好。
- **P1-01 ~ P1-06 / P2-01 ~ P2-03**：单列切换去掉 `innerWidth >= neededW` 限制、焦点卡测高统一并改用显式 `_focusWarningVisible` 布尔；`StoragePage` 显式赋值 `Visible` 且提示文字变化递增 `_contentVersion`；`SettingsForm`/`ConfigTransferForm` 支持动态 `DpiChanged`；异步保存锁定编辑与关闭且后台不读窗体生命周期标志，导出前复用异步保存；`Waiting` 立即收起旧回看条、`Esc` 优先取消 `Waiting`、`Ctrl+Z` 强绑定 `(CaptureId, Revision)`；接入 `PressMs`/`HoverMs`/`StripOutMs` 缓出动效、`SettingsForm` 导航按钮接入 `VectorIcons.Draw`、全界面应用 `UiTheme.Effective*` 6 个高对比度系统色；`MainForm` 文本测量缓存按字体族/样式/字号加键并设 512 上限；`CaptureTransactionStore` 收敛 `TryEnterLockedTransaction`、`SettingsForm` 收敛 `BuildFromSnapshot`；`.github/workflows/build.yml` 升级为 0 `CS2002`、0 警告及精确测试名集合差集校验。

## 二、验证分级说明

| 类别 | 执行位置 | 覆盖范围与结果 |
|---|---|---|
| **组件测试（纯逻辑与集成）** | 本机 macOS Mono (`bash ./build.sh`) + Windows CI | **508 条**全绿（0 失败、0 SKIP），含 `R2` 与 `R3` 专项套件及 4 阶段真实 `SIGKILL` 子进程强杀双重启冻结保持实验 |
| **Windows 实窗测试（WinForms UI）** | GitHub Actions `windows-latest` (`--windows-ui`) | **44 条**全绿（`SettingsUiTests` 24 条 + `MainFormUiTests` 20 条，按完整测试名集合精确计算差集，禁止重名） |
| **CI 产物校验** | GitHub Actions `windows-latest` | Release 0 `CS2002` / 0 警告、`FileVersion=2.0.0.0` / `ProductVersion=2.0.0`、内嵌 `requireAdministrator` + `PerMonitorV2`、`SHA256` 校验 |
| **全仓零残留门禁** | 本机 Git | `git grep -nEi` 目标残留词清单退出码 1、0 命中 |
| **物理真机待验项** | 用户 Windows 10/11 实机 | 物理双屏混合 DPI 拖动清晰度、系统高对比度/减少动画观感、管理员受保护业务窗口抓图长时稳定性 |
