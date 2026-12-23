# 架构说明（Architecture）

## 总览

标签打印记数是一个单机 WPF 桌面应用，采用三层项目结构：

```
LabelPrintCounter.App (WPF UI / 托盘 / 设置 / 单实例 / 启动授权 / 打包启动)
        │
        ├── LabelPrintCounter.Core (状态机、数量规则、打印日志策略、模板匹配、统计、导出模型)
        │
        └── LabelPrintCounter.Windows (SQLite 持久化、WinSpool 采集、PrintService 事件日志、WPS 桥接、Office 窗口读取、清理/备份/启动辅助)
```

运行时数据保存在本机 SQLite；监控由 `PrintMonitorService` 在后台循环执行，WPF 界面通过仓储查询展示。**v1.8.9 起正常启动会在单实例、读写数据库之前请求 Windows 管理员授权（UAC）**；同账户同意后以管理员运行并自动启用/试读打印操作日志；取消后仍以当前权限监控队列。`--export-diagnostics` 诊断导出不主动请求授权。

## 核心数据流

1. **启动授权**：`AdministratorStartup` 在主程序 `App.OnStartup` 最前面判断/请求 `runas`；同账户同意由管理员进程接管，另一管理员凭据仅启用固定日志通道后退出，取消则继续当前权限。随后才检查旧版实例、获取单实例锁、解析 `--data-dir`、初始化数据库与自启项。
2. **打印队列采集**：`WinSpoolPrinterCollector` 枚举打印机与任务（JobId、文档、用户、页数、状态、提交时间、DEVMODE 份数）；`FastJobPagePeakTracker` 对本地活动打印机做 15ms 峰值采样。
3. **打印日志采集**：`PrintLogPolicy` 强制标准 Operational/Admin 通道与 307/805/372 角色、采集常开；`PrintServiceEventLogSource` 自动启用 Operational、试读并严格读取；`PrintMonitorService.Events` 处理 307 完成、805 份数、310 删除、802 正在删除、308/309 暂停恢复、372 失败。
4. **模板/品类解析**：`OfficeContextTracker` 获取 Excel/WPS 当前工作簿与选中子表；`OfficeTemplateMatcher` 结合任务提交时间、批次序号与页数映射到标签模板；`CategoryRule` 规则匹配品类。
5. **状态机与数量**：`JobStateMachine`、`JobFinalizationResolver` 与 `PageCountResolver` 根据队列/事件证据判定 Completed、CompletedAfterRecovery、Cancelled、Failed、PartiallyPrinted、PendingConfirmation 等状态并登记数量；`copies` 与 `template_expected_pages` 落库。
6. **持久化**：仓储写入 `print_jobs`、`print_events`、`audit_log`、`printers`、`category_rules`、`settings`。SQLite WAL + `synchronous=NORMAL`；历史/统计查询在后台线程执行。
7. **事件日志归属（v1.8.12）**：307/310 找不到活动任务时，`FindRecentTerminalJobForEventAsync` 只接受同打印机+JobId、终态、且事件时间位于 `[FirstSeen-2s, DisappearedAt+2min]` 的任务，按原始消失时间距事件最近选择；文档名仅在 2 秒内并列时作次要判据。首次启动 `EventLinkRepairService` 修复历史错挂：仅移动晚于旧任务原始消失+2 分钟的事件，目标须生命周期覆盖且原始消失距事件 ≤120 秒；原始 307 页数取 `ErrorDescription` 的“页数 N”；旧任务按原始生命周期事件恢复（创建备注“份数 N”还原份数），目标任务重算；通过设置标记 `maintenance.event-link-repair.v1` 只执行一次，不删数据、不改表结构、幂等。
8. **界面/导出**：实时任务、历史、异常、统计、修改记录与设置页读取数据；导出 CSV/Excel 支持当前筛选范围与汇总方式（不受分页影响）。v1.8.11 起导出前由 `ExportOptionsWindow` 选择字段/工作表：`ExportFieldCatalog` 定义各导出的字段、分组与预设（默认“标签名称+登记数量”），`PrintExportService` 按所选字段输出 CSV/XLSX；未指定字段的旧调用保持完整字段兼容。字段选择持久化在 `AppSettings`（`ExportJobFields/ExportEventFields/ExportLabelFields/ExportCategoryFields/ExportPrinterFields/ExportStatisticsSheets`）。统计 Excel 默认仅标签汇总两列，可选概览/品类/打印机工作表与标签字段；`SimpleXlsxWriter` 提供表头样式、冻结首行、自动筛选、列宽自适应与整数千分位。

## 主要模块

- **启动授权与日志策略**：`AdministratorStartup`、`PrintLogPolicy`、`PrintServiceEventLogSource`、`PrintMonitorService.Events`；授权/试读/恢复/805 配对及水位持久化见 README 与 SECURITY。
- **状态机/监控**：`PrintMonitorService` 负责轮询、任务匹配、事件应用、终态判定、补打关联、重启恢复、僵尸任务归档、通知。
- **多份打印**：有活动任务时主循环目标约 80ms；本地活动打印机 15ms 峰值；`ReadJobCopies` 读取 `dmCopies`（1–32767）；不把“已观测进度”按份数放大；完成时以“份数 × 每份页数”为估算下限；805 份数按 JobId/打印机/30 分钟窗口匹配，待匹配项与水位一起持久化。
- **计数规则**：不再仅凭 80%/90% 进度推断完成；取消/失败/部分打印不乘份数；完成证据来自 Printed/Complete 标志或 307；307 页数低于峰值时保留峰值；目标补齐按 `copies × max(1, expectedPages)` 并标估算/待复核；无完成信号时保留实测并待确认。人工修正优先。
- **高频尾页采样**：`FastJobPagePeakTracker` 对本地/非网络打印机每 15ms 采样“总页数/已打印/份数”峰值（不写库），按“打印机+任务号+提交时间”精确索引；主流程在快照、活动更新与终态判定前补齐；时间戳不一致时不借用其他任务的峰值。
- **事件日志水位与失败回放**：严格查询（`TolerateQueryErrors=false`）；进度只在事件处理或水位变化时写库，写库失败不提前推进水位；同一事件源键唯一，重放幂等；日志被清空时按时间窗口回读；805 待匹配信息随水位保存。
- **单实例与升级**：单实例 Mutex/唤醒事件带 `.v2` 代际后缀；v1.8.9 检测到旧版本进程时提示先等打印结束、从托盘退出旧版（不强制终止）；同版本再次启动仍唤醒已有窗口；单文件启动器使用“版本+构建标识”缓存目录。
- **模板识别**：Excel 通过原生窗口对象模型读取活动工作簿/选中子表，原生失败时 UIA 兜底；WPS 通过本机回环桥接与 JS 加载项上报（1 秒心跳 + 变化/打印事件），多子表缺项/重复/超过 256 项时回退活动表。
- **统计**：按首次发现时间范围与打印机/品类/模板汇总；64 位合计；数据来自 `print_jobs` live 查询，无单独统计缓存；历史/统计读库移出 UI 线程；历史一次最多显示 2000 行。
- **清理与备份**：`DataCleanupService` 事务化清理终态历史/异常/审核；`CacheCleanupService` 清理日志归档、旧解压缓存与诊断临时目录；`AppServices` 负责预览、SQLite 在线备份、留痕、缓存清理与 WAL checkpoint（活动任务时跳过压缩）。v1.8.10 默认业务范围全开、保留 30 天、自动清理与清理前备份开启；`SettingsService` 以 `CleanupDefaultsVersion` 做一次性迁移（旧默认 180→30，自定义天数保留，迁移后不覆盖）。
- **运行统计与缓存**：`OperationalStatsLogger` 每分钟写 `logs\stats-YYYYMMDD.log`；`LogCacheMetrics` 统计日志/DB/WAL/诊断临时大小；设置页提供“清除运行缓存（保留业务数据）”。
- **单文件启动器**：独立的 .NET Framework 4.8 启动器内嵌主程序与 6 个原生 DLL（`asInvoker`），解压到 `%LOCALAPPDATA%\LabelPrintCounter\app\<版本-构建标识>` 或程序旁运行目录后启动；不递归删除含 `data`/未知文件的旧目录；主程序自行请求 UAC。
- **开机自启**：优先 HKCU Run；受策略/安全软件限制时退回启动目录快捷方式/脚本；取消自启需注册表与启动目录均清理成功才报成功；单文件版启动项指向解压后的主程序并带 `--minimized`。

## 数据库表（概要，user_version=3）

| 表 | 作用 | 关键字段/关系 |
| --- | --- | --- |
| `print_jobs` | 任务主记录 | `job_key` 唯一、`printer_name_norm`、`first_seen_utc`、`last_updated_utc`、`ended_at_utc`、`status`、`is_terminal`、页数/登记数量、`copies`、`template_expected_pages`、`category`、`reprint_of_job_id` |
| `print_events` | 异常/生命周期事件 | `job_db_id`（任务不存在时 SET NULL）、事件类型/时间、错误描述、来源、`source_event_key` 唯一 |
| `audit_log` | 人工修正/确认记录 | `job_db_id`（历史任务删除时级联删除）、字段旧值/新值、操作者、时间、备注 |
| `printers` | 监控发现的打印机快照 | 名称、端口、状态；仅发现记录，不存任务 |
| `category_rules` | 品类规则 | 品类、关键词、优先级、启用 |
| `settings` | 设置 JSON | `app.settings`、`eventlog.watermarks`（含待匹配 805 份数）等键值 |

迁移：`DatabaseInitializer` 在事务内补 `template_name`（v2）、`copies`/`template_expected_pages`（v3）并设置 `user_version`；旧库首次启动自动迁移。SQLite 启用外键、WAL、busy timeout、`synchronous=NORMAL`、临时/缓存调优与统计/补打复合索引。历史任务删除会级联删除审核记录，异常事件保留并解除任务关联；进行中任务及其事件/审核不参与清理。**v1.8.8 起旧记录不会自动重算**；升级前建议完整备份。

## 数据保留与备份

- 业务清理选项：终态历史任务、异常记录、审核记录；**v1.8.10 默认全勾选**；业务保留天数 1–3650（**默认 30**）；旧设置首次加载一次性迁移。
- 保留判断：任务取 `MAX(COALESCE(ended_at, last_updated, first_seen), last_updated)` 早于截止；近期修正任务因此保留。
- 自动清理：日志/缓存与业务数据为独立开关（启动/每 6 小时）；v1.8.10 默认两者均开启，业务数据默认 30 天；保存设置只清日志/缓存，不立即删除业务数据；`stats-*.log` 与诊断临时目录也纳入缓存清理。
- 手动清理：先预览数量与截止时间，确认后执行；进行中任务保护。
- 备份：默认清理业务数据前用 SQLite 在线备份到 `backups\cleanup-*.db`（保留 5 份）；备份失败取消业务清理。
- 留痕：`logs\maintenance.log` 记录模式、操作者、保留期、删除数量、备份路径与错误；`app.log` 记录摘要与错误详情。

## WPS 回环桥接

- `WpsBridgeServer` 仅绑定 `127.0.0.1`；加载项向 `/office-context` 发送 GET（图片信标）或 POST（JSON 上下文）；默认 1 秒心跳 + 上下文变化/打印事件才上报。
- 服务器校验 `Origin`（无 Origin、`null`/`file://`/WPS 自定义协议、回环、WPS/金山域），拒绝其他网页 Origin（403）；CORS 仅回显允许来源；限制请求头/体大小与超时；`selectedSheets` 重复/缺项/超 256 项/不含活动表时回退活动表。
- 加载项安装器将 `main.js` 写入当前用户 WPS JS 加载项目录并维护 `publish.xml`（保留其他加载项）；安装/更新失败时继续使用现有可用加载项并记录日志；更新需完全重启 WPS。
- 这不是强认证接口：仅用于本机模板上下文，不传输数据库或历史；详见 SECURITY.md。

## 单实例、关闭与升级

- 启动授权完成后才检查旧版/单实例：旧版本运行中提示从托盘退出（不强制关闭）；同版本复用唤醒逻辑；旧实例正在退出时短暂重试接管互斥量。
- 首次关闭弹窗选择托盘/退出并记住；设置页可修改；会话注销/系统关机不弹窗，直接退出。
- 单文件启动器扫描 `LabelPrintCounter-runtime\*\data` 等旧位置，沿用最近数据库；清理旧版本时跳过含 `data`、未知文件或被占用目录，并延后到启动主程序之后；版本目录含构建标识。
- 数据库升级 v2→v3 后，回退需使用升级前完整备份与旧版本；不要混用不同时间点的 `db` 与 `-wal/-shm`。

## 打包

- 文件夹版：`dotnet publish` 自包含（win-x64），exe + 6 个原生 DLL；适用所有支持环境。
- 单文件版：启动器内嵌上述文件，首次解压后运行；不依赖 `%TEMP%\.net`。
- 发布脚本支持 zip 重试；不包含签名证书/私钥；CI 仅构建与测试；真实日志探针默认跳过。
