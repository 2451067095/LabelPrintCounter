# 架构说明（Architecture）

## 总览

标签打印记数是一个单机 WPF 桌面应用，采用三层项目结构：

```
LabelPrintCounter.App (WPF UI / 托盘 / 设置 / 单实例 / 打包启动)
        │
        ├── LabelPrintCounter.Core (状态机、数量规则、模板匹配、统计、导出模型)
        │
        └── LabelPrintCounter.Windows (SQLite 持久化、WinSpool 采集、PrintService 事件日志、WPS 桥接、Office 窗口读取、清理/备份服务)
```

运行时数据保存在本机 SQLite；监控由 `PrintMonitorService` 在后台循环执行，WPF 界面通过仓储查询展示。默认以当前用户运行，管理员权限仅用于启用 PrintService 操作日志或需要 HKLM 的策略写入。

## 核心数据流

1. **打印队列采集**：`WinSpoolPrinterCollector` 枚举打印机与任务（JobId、文档、用户、页数、状态、提交时间）。
2. **事件日志补录**：`PrintServiceEventLogSource` 读取 PrintService Operational/Admin 事件，用于补录轮询间隙中消失的任务、307 修订、失败原因等。
3. **模板/品类解析**：`OfficeContextTracker` 获取 Excel/WPS 当前工作簿与选中子表；`OfficeTemplateMatcher` 结合任务提交时间、批次序号与页数映射到标签模板；`CategoryRule` 规则匹配品类。
4. **状态机与数量**：`JobStateMachine` 与数量规则根据队列/事件证据判定 Completed、Cancelled、Failed、PartiallyPrinted、需要确认等状态，登记数量（优先真实页数，其次估算/待确认）。
5. **持久化**：仓储写入 `print_jobs`、`print_events`、`audit_log`、`printers`、`category_rules`、`settings`。
6. **界面/导出**：实时任务、历史、异常、统计、修改记录与设置页读取数据；导出 CSV/Excel 支持当前筛选范围与汇总方式（不受分页影响）。

## 主要模块

- **状态机/监控**：`PrintMonitorService` 负责轮询、任务匹配、事件应用、终态判定、补打关联、重启恢复、通知。
- **多份打印与轮询**：队列有活动任务时宿主将轮询间隔自适应缩短（最低约 60ms），以捕获 WPS 等应用快速展开/结束的多份作业页数；采集器从 `JOB_INFO_2.pDevMode` 读取 DEVMODE `dmCopies`（异常回退 1）；数量解析在份数未展开时按份数×页数估算，已展开时不重复相乘，推断数量按估算/待复核处理。
- **事件日志份数**：启用 PrintService Operational 日志时，805（RenderJobDiag）的 `Copies` 与 307（DocumentPrinted，只记录单份页数）按 JobId+时间关联；修订/补录任务时应用份数，清理旧待确认说明。JobId 会复用，因此关联限制时间窗口并优先同打印机。
- **高频尾页采样**：`FastJobPagePeakTracker` 对本地活动打印机每 15ms 采样页数/已打印/DEVMODE 份数峰值（不写库），通过 `IJobPagePeakSource` 在快照与终态判定前补齐；大份数展开场景有阈值防止“页数×份数”重复放大，尾页≥90% 按份数补足为估算。
- **单实例与升级**：单实例 Mutex/唤醒事件带 `.v2` 代际后缀；启动时枚举同产品进程，自动关闭文件版本低于当前版本的旧实例，避免旧版单实例拦截新版；同版本复用唤醒逻辑。
- **模板识别**：Excel 通过原生窗口对象模型读取活动工作簿/选中子表；WPS 通过本机回环桥接与 JS 加载项上报（不读取单元格内容）。
- **统计**：按首次发现时间范围与打印机/品类/模板汇总；数据来自 `print_jobs` live 查询，无单独统计缓存。
- **清理与备份**：`DataCleanupService` 按可选范围清理早于保留期的终态历史/异常/审核，事务化执行；`CacheCleanupService` 清理按日轮转日志与旧解压缓存。`AppServices` 组合清理选项、预览、SQLite 在线备份、日志留痕。
- **单实例与托盘**：命名 Mutex 保证单实例；命名事件用于二次启动唤醒并恢复窗口；首次关闭询问托盘/退出并记住选择；关闭后进程继续监控。
- **单文件启动器**：独立的 .NET Framework 4.8 启动器内嵌主程序与 6 个原生 DLL，解压到 LocalAppData 或程序旁运行目录后启动；自动识别/沿用旧运行目录 data，不删除含 data 的旧目录。

## 数据库表（概要）

| 表 | 作用 | 关键字段/关系 |
| --- | --- | --- |
| `print_jobs` | 任务主记录 | `job_key` 唯一、`printer_name_norm`、`first_seen_utc`、`last_updated_utc`、`ended_at_utc`、`status`、`is_terminal`、页数/登记数量、`category`、`reprint_of_job_id` |
| `print_events` | 异常/生命周期事件 | `job_db_id`（任务不存在时 SET NULL）、事件类型/时间、错误描述、来源 |
| `audit_log` | 人工修正/确认记录 | `job_db_id`（历史任务删除时级联删除）、字段旧值/新值、操作者、时间、备注 |
| `printers` | 监控发现的打印机快照 | 名称、端口、状态；仅发现记录，不存任务 |
| `category_rules` | 品类规则 | 品类、关键词、优先级、启用 |
| `settings` | 设置 JSON | `app.settings` 等键值 |

SQLite 启用外键、WAL 与 busy timeout；历史任务删除会级联删除审核记录，异常事件保留并解除任务关联；进行中任务及其事件/审核不参与清理。数据库迁移由 `DatabaseInitializer` 按版本幂等执行。

## 数据保留与备份

- 业务清理选项：终态历史任务、异常记录、审核记录；默认全不勾选；业务保留天数 1–3650（默认 180）。
- 保留判断：任务取 `MAX(COALESCE(ended_at, last_updated, first_seen), last_updated)` 早于截止；近期修正任务因此保留。
- 自动清理：日志/缓存与业务数据为独立开关（启动/每 6 小时）；保存设置只清日志/缓存，不立即删除业务数据。
- 手动清理：先预览数量与截止时间，确认后执行；进行中任务保护。
- 备份：默认清理业务数据前用 SQLite 在线备份到 `backups\cleanup-*.db`（保留 5 份）；备份失败取消业务清理。
- 留痕：`logs\maintenance.log` 记录模式、操作者、保留期、删除数量、备份路径与错误；`app.log` 记录摘要与错误详情。

## WPS 回环桥接

- `WpsBridgeServer` 仅绑定 `127.0.0.1`；加载项向 `/office-context` 发送 GET（图片信标）或 POST（JSON 上下文）。
- 服务器校验 `Origin`（无 Origin、`null`/`file://`/WPS 自定义协议、回环、WPS/金山域），拒绝其他网页 Origin（403）；CORS 仅回显允许来源；限制请求头/体大小与超时。
- 加载项安装器将 `main.js` 写入当前用户 WPS JS 加载项目录并维护 `publish.xml`（保留其他加载项）；更新/安装失败时继续使用现有可用加载项并记录日志。
- 这不是强认证接口：仅用于本机模板上下文，不传输数据库或历史；详见 SECURITY.md。

## 单实例、关闭与升级

- 命名 Mutex + 唤醒事件；二次启动先尝试唤醒旧实例；如旧实例正在退出，短时间重试接管互斥量，避免“两边都没实例”。
- 首次关闭弹窗选择托盘/退出并记住；设置页可修改；会话注销/系统关机不弹窗，直接退出。
- 单文件启动器扫描 `LabelPrintCounter-runtime\*\data` 等旧位置，沿用最近数据库；清理旧版本时跳过含 `data` 或被占用目录，并延后到启动主程序之后。

## 打包

- 文件夹版：`dotnet publish` 自包含（win-x64），exe + 6 个原生 DLL；适用所有支持环境。
- 单文件版：启动器内嵌上述文件，首次解压后运行；不依赖 `%TEMP%\.net`。
- 发布脚本支持 zip 重试；不包含签名证书/私钥；CI 仅构建与测试。
