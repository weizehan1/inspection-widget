# 运维助手（inspection-widget）v2.0.0 企业级重构报告

> 说明：本报告全部测试数据与路径均为合成示例，不含任何真实企业/客户 IP、主机名、账号密码或本机隐私路径。

## 一、提交结构（5 个原子 Commit）

1. `chore`: 修复 `CS2002` 重复源文件编译警告；彻底移除旧版剪贴板文件导入功能（零残留核验退出码 1）；补充 U 盘增量同步专项测试。
2. `feat(layout)`: 新增 `src/Presentation/Layout/`（`WindowMetrics`、`TextMetrics`、`PlanCardLayout`、`DeviceRowLayout`、`ISelfScaledLayout`），消除父窗隐藏时读取子控件 `Visible` 的缺陷，统一高度计算与定位单一数据源；扩展 `UiTheme.GetFonts` 窗口级隔离；更新 `MainDialogs` / `ConfigTransferForm` 动态按钮适配。
3. `perf(settings)`: `DeviceNameValidator` 与 `DeviceEditorControl` 升级为 O(n) 两遍 `OrdinalIgnoreCase` 哈希计数查重（1000 台 P95 ≤ 5ms）；新增 `SettingsPresenter` 懒加载与冻结快照；「存储与显示」页重构为单滚动扁平化 `StoragePage` + 两遍滚动条扣减缓存 `StorageLayout` + 80ms 预览防抖；切换导航仅在离开设备页且存在未提交更改时触发校验。
4. `feat(capture)`: 新增 `CaptureRecord`、`CorrectionCommand`、`ProgressMigration`（v1→v2 先备份再迁移、旧图归属标未知、外来路径隔离）、`OwnedFileVerifier`（DPAPI 加密归属索引、路径穿越/ADS/联接点拒绝、SHA-256 防篡改）、`CaptureTransactionStore`（同卷临时刷盘 + 复解码 + `Prepared`/`ImageApplied`/`Committed` 事务恢复协议 + 撤回备份区）、`CaptureCoordinator`（无界面协调器）；前端接入 `ThumbnailCache`（LRU ≤ 8 张不锁盘）、8 秒非抢焦点 `ReviewStrip`、面板焦点 `Ctrl+Z` 一键重截与「查看已点过」右键菜单操作。
5. `feat(workflow)`: 扩展 `AppConfig` 可选设备级引用模型（`DeviceBindingEntry`、`ReduceMotion`）；新增零依赖流式合规打包导出器 `DailyZipExporter`（仅打包已核验有效 PNG，自动排除撤回区/配置/日志/暂存/外来）；新增 `VectorIcons`（16/20 网格抗锯齿绘制与高对比度/减少动画探测）与单窗口 16ms `AnimationScheduler`（空闲自动停表、减少动效直达终态）；扩展 Windows UI 自动化测试与文档。

## 二、核心技术指标与验证矩阵

| 模块 | 验收项 | 状态 |
| --- | --- | --- |
| 编译与兼容性 | Windows 10/11 · .NET Framework 4.8 · WinForms · 单 EXE · 离线可用 · Mono C# 7.2 | 已通过 |
| CS2002 警告 | `src/InspectionWidget.csproj` 与 `tests/InspectionWidget.Tests.csproj` 显式目录映射 | 0 条 CS2002 |
| 零残留清理 | 精确 `git grep -nEi` 检出数为 0（退出码 1）；保留凭据热键模拟粘贴与「从 U盘同步」 | 已通过 |
| 防裁切矩阵 | `{96, 120, 144, 168, 192}` DPI × `{100, 125, 150, 175, 200}%` 25 组 + 负例检出 | 已通过 |
| 设置页性能 | 1000 台设备两遍哈希查重 P95 ≤ 5ms；`StoragePage` 零嵌套 `TableLayoutPanel` | 已通过 |
| 事务与归属 | `after-prepared` 自动清理、`after-image-applied` 冻结待核对、篡改检出、撤回恢复 | 已通过 |
| 合规 ZIP | 标准 PKZIP STORE + UTF-8 文件名 + CRC32，自动排除 `.iw-withdrawn`/`config.json`/`*.log` | 已通过 |
| 动效引擎 | 单窗口 16ms `Stopwatch` 缓出插值、空闲停表、减少动效直达终态 | 已通过 |

## 三、测试覆盖统计

- **纯逻辑与集成测试**：489+ 条（含 25 组 DPI×缩放防裁切矩阵、负例、1000 台性能基准、事务故障注入、合规 ZIP、动效与矢量图标测试）。
- **Windows UI 实机自动化测试**（GitHub Actions `windows-latest` `--windows-ui`）：38 条（`SettingsUiTests` 21 条 + `MainFormUiTests` 17 条），0 SKIP、0 FAIL。

## 四、后续可选演进（未阻塞本版交付）

- 结合用户反馈逐步将设备关联引用选择器与常驻焦点任务卡片开放为设置页可视化编辑界面。
- 为「查看已点过」列表增加批量导出合规清单与撤回备份一键清理过期项。
