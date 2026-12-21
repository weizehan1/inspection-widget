# 运维助手（inspection-widget）v2.0.0 企业级重构与轮次 2 整改报告

> 说明：本报告全部测试数据与路径均为合成示例，不含任何真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、已接入 UI 的端到端功能

1. **原位重截、撤回备份与原位恢复闭环（P0-01）**：
   - `CaptureRequest` 携带不可变 `DeviceId`、`Date`、`RoundId`、`TargetCaptureId`、`ExpectedRevision`、`OperationType`；
   - 新建截图与重截统一走 `CaptureCoordinator` + `CaptureTransactionStore`（原位重截复用原相对路径并更新原文件内容，不增加 `-1` 顺延编号）；
   - 「查看已点过」列表与设备右键菜单提供「查看原图」「原位重截」「撤销已点（仅取消勾选）」「撤回并移入备份区…（需输入完整文件名二次确认）」「从撤回备份恢复」；仅在文件、归属凭证与进度快照全部提交后提示成功。
2. **v1 → v2 进度无损迁移（P0-02）**：
   - 启动加载 `InspectionSessionController` 自动检测 v1 快照：先原子备份 v1 原件至同目录（备份失败立即进入只读保护模式），再迁移至 `SchemaVersion=2` 写入并回读核验；
   - 完整保留 `DeviceId`、最新记录、历史、撤回索引、隔离外来路径、轮次与修订；损坏文件一律只读保护，绝不静默覆盖。
3. **设备关联配置界面与连续巡检焦点任务区（P0-03）**：
   - 为设备、快捷网址、凭据分配稳定 ID，全链路贯穿 `AppConfigCloner`、`SettingsDraft`、`SettingsSaveCoordinator`、`ConfigStore` 与 `ConfigTransfer`（排除凭据模式自动剥离 `LinkedCredentialId`）；
   - `SettingsForm` 设备页内置「设备关联配置」分区（快捷网址下拉、凭据下拉、「解绑」与实时失效绑定警告）；
   - `MainForm` 内置「当前焦点任务区（连续巡检流）」：自动聚焦当前未点设备与下一台预览，集成关联网址一键打开、关联凭据显式复制/粘贴按钮（绝不自动向未知焦点发送凭据）、「开始截屏」、「上一台 / 跳过 / 下一台」与键盘流（`Enter`/`Space`/`↑`/`↓`/`Esc`/`Ctrl+Z`）；截图成功后自动推进焦点并按稳定 `DeviceId` 追踪。
4. **跨进程互斥、事务拆分与故障恢复（P0-04 / P0-05 / P2-01）**：
   - 拆分 `CaptureDirectoryLock`（进程内门 + 跨平台 OS 文件锁 `FileShare.None` / POSIX `Lock(0,1)` + Windows 命名 `Mutex`，超时拒写、`AbandonedMutexException` 先触发恢复）、`CaptureTransactionJournal`（路径校验、损坏冻结、原子写盘）与 `CaptureTransactionRecovery`（基于物理句柄身份与 SHA-256 精确判定阶段，落位后崩溃绝不误报回滚，双次恢复幂等）；
   - `CaptureCoordinator` 在锁内重读最新索引并严格校验 `TargetCaptureId`、状态与 `ExpectedRevision`，防止并发与过期重放产生双活动记录。
5. **受保护归属校验 fail-closed（P0-06）**：
   - `OwnedFileVerifier` 强制要求非空保护器（生产默认 DPAPI，严禁静默降级），每次锁内读取最新索引（无陈旧缓存）；
   - `PlatformFileIdentityInspector` 在 Windows 通过 `CreateFileW(OPEN_REPARSE_POINT)`、`GetFileInformationByHandle`、`GetFinalPathNameByHandleW` 校验规范最终路径、卷序列号、文件索引 ID、硬链接数（`>1` 拒绝）与重解析点，属性读取异常一律 fail-closed 拒绝。
6. **「打包今日截图」UI 与原子 ZIP 导出（P0-07）**：
   - 主面板底部提供「打包今日截图」入口及 `DailyZipPreviewDialog` 预览对话框（显示纳入数、排除数、排除原因明细、禁止落入源根目录的输出路径校验与取消按钮）；
   - 导出在目录锁内单次读取已核验字节快照，同份字节同时计算 CRC32 与写入临时 ZIP，经独立 `VerifyZipArchive` 读取器逐条复核后再原子发布（Windows `File.Replace`，严禁先删后写）。
7. **布局、异步设置、视觉动效与版本统一（P1-01 ~ P1-05 / P1-08 / P2-02）**：
   - 单双列按钮高度测量与实际排版共用 `MeasureButtonGridLayout`，消除长中文单列切换后的高度错位；文本测量按缩放因子缓存；
   - `SettingsForm` 异步应用接入 `SettingsPresenter.FreezeSnapshot`（UI 线程冻结纯数据快照，后台执行校验/锁/备份/写盘，回 UI 线程核对代次）；`StoragePage` 先判缓存命中再测文本；
   - `StoragePage` 显式提供「回看条隐私模式（隐藏缩略图）」与「减少动效」开关；`ReviewStrip` 按 `(CaptureId, Revision, Generation)` 绑定回调并修复缩略图缓存键，父窗隐藏时暂停倒计时，取消/失败清除重截上下文，`Ctrl+Z` 识别嵌套编辑焦点并在跨日后失效；
   - 全面接入 `VectorIcons`（含新增 `Close` 矢量图标替代字符符号）与单窗口 16ms `AnimationScheduler`（进度条 180ms、导航强调条 120ms、回看条 8px 滑入 140ms）；调深 `WeakTextColor` 至 `#5F645F`（白底 ≥ 6.0:1、浅灰底 ≥ 5.07:1）与 `ControlBorderColor`（白底 ≥ 3.0:1），高对比度模式自动切换系统色；
   - `AssemblyInfo.cs`、关于页与 CI 校验统一为 `2.0.0`（`2.0.0.0`）。

## 二、CI 已实测项（自动化构建与测试）

- **本机 Mono 构建与纯逻辑/集成测试**（`bash ./build.sh`）：0 错误、0 `CS2002`、0 `[SKIP]`，**500 条**全部通过（含 `R2-P0-01` ~ `R2-P0-07` 与 `R2-P1-05/P1-08/P2-02` 专项套件，涵盖双子进程并发重截、跨进程锁超时、子进程 `Process.Kill()` 强杀崩溃恢复、损坏日志/索引冻结、硬链接/重解析点/属性异常 fail-closed、ZIP 原子发布与坏 CRC32 检出、WCAG 对比度及全图标非空像素断言）。
- **GitHub Actions `windows-latest` 全量测试**（`--windows-ui`）：分别校验逻辑总数门禁（≥ 500）、Windows UI 独立差集门禁（`total - logic ≥ 44`，含 `SettingsUiTests` 24 条 + `MainFormUiTests` 20 条）、必跑套件清单、`FileVersion=2.0.0.0` / `ProductVersion=2.0.0` 与内嵌清单校验，零 SKIP、零 FAIL。
- **全仓零残留核验**：仓库根目录 `git grep -nEi` 目标词清单返回退出码 1、0 命中。

## 三、待实机真屏验证项

- 真实多显示器混合 DPI（例如 100% 副屏 ↔ 200% 4K 主屏）来回拖动窗体时的物理像素清晰度与 `PerMonitorV2` 系统渲染观感；
- 真实 Windows 10/11 环境下开启系统「高对比度主题」与「减少动画」辅助功能后的实际配色与动画直达观感；
- 真实巡检目标软件窗口（受保护窗口、管理员权限窗口、多屏副屏应用）下的 `PrintWindow`/`BitBlt` 抓取、原位重截与撤回恢复长时使用稳定性。
