# 标签打印记数（LabelPrintCounter）

Windows 桌面打印任务登记与统计工具：持续监控本机 Windows 打印队列，自动登记打印任务（文档名、打印机、用户、页数、状态、登记数量），支持品名/模板识别、手工修正与审核、异常记录、统计分析、可选字段的 CSV/Excel 导出（默认仅标签名称与数量），以及可选的业务数据清理与自动备份。

> Windows desktop application for print shops: monitors the local Windows print queue, records print jobs, resolves label templates from Excel/WPS, supports manual review, audit logs, statistics, CSV/Excel export and optional data retention with backups.
>
> 本项目由 **深圳市顺嘉印刷有限公司** 开源。应用内的公司名称、图标、标语与业务品牌归公司所有；代码以 MIT 许可开源（见下方“许可与品牌”）。

当前版本：**v1.8.11**（2026-12-22）。主要变化见 [CHANGELOG.md](CHANGELOG.md)。

> **v1.8.11 导出可选字段**：历史/异常/统计/标签/品类/打印机导出前先选字段与工作表；默认历史仅“**标签名称 + 登记数量**”、统计 Excel 仅“标签/文档汇总”两列，JobId、打印机、用户等不再默认导出；可切“完整（全部字段）”或逐项勾选，选择自动记住。Excel 默认单表精简（冻结首行、自动筛选、数量千分位）。

> **v1.8.10 默认清理策略**：业务数据默认保留 **30 天**（原 180 天）；历史记录/统计分析、异常记录、审核/修改记录默认**全部勾选**，自动清理业务数据与清理前备份默认开启。旧设置首次升级一次性迁移（保留天数若为旧默认 180 则改 30，其它自定义天数保留；迁移后用户调整不再被覆盖）。升级会清理早于 30 天的终态业务数据（先备份，保留最近 5 份）；如需长期保留，请在升级前备份并在升级后调大天数/取消范围。

## 主要功能

- **实时任务**：监控打印队列与打印机状态，按状态机识别排队、打印、暂停、缺纸/离线、取消、失败、完成、补打等情况。
- **自动管理员授权与打印日志**：正常启动时请求 Windows UAC；同账户同意后以管理员模式运行，自动启用并试读 `Microsoft-Windows-PrintService/Operational`，读取 307（完成）、805（渲染/份数）、372（失败，Admin）。取消授权后仍以当前权限监控队列；日志不可读时明确提示。日志被关闭且具备管理员权限时每分钟尝试恢复。**不会自动启用记录文档名的隐私策略。**
- **Excel / WPS 模板识别**：读取真实 Excel 窗口或 WPS 加载项上报的活动工作簿与选中子表，把任务归到具体标签模板；支持多子表批次映射；缺项/重复/超过 256 项时回退活动表，避免错误关联。
- **历史与异常**：按品名、打印机、品类、状态、日期筛选，支持分页、修正/确认、修改记录和导出。
- **统计分析**：今日/范围卡片、标签/文档汇总、品类/打印机汇总，支持打印机多选筛选；汇总/分组使用 64 位数量，包含估算/待复核/部分打印/补打口径。
- **导出可选字段（v1.8.11）**：历史/异常/统计/标签汇总/品类/打印机导出前打开“导出设置”；预设“仅标签名称和数量（推荐）/常用字段/完整（全部字段）”+逐项勾选；默认历史仅标签名称+登记数量、统计 Excel 仅标签/文档名+登记数量；JobId、打印机、用户、页数/份数等默认不导出；导出字段选择自动保存并在下次沿用；统计 Excel 可选概览/标签/品类/打印机工作表及标签字段；Excel 单表精简、冻结首行、自动筛选、列宽自适应、整数千分位，CSV 保留 BOM 与防公式注入。
- **自动清理与业务数据保留**：日志/缓存默认保留 7 天；业务数据默认保留 **30 天**，历史/统计分析、异常/审核记录默认全部纳入自动清理（启动/每 6 小时），清理前默认 SQLite 在线备份（保留最近 5 份）；可在设置中取消范围/调整天数；保存设置只立即清理日志/缓存，不立即删除业务数据。旧设置首次升级一次性迁移为上述默认。
- **可靠运行**：单实例；关闭到托盘前首次询问“继续监控 / 退出”；再次双击可恢复窗口；开机自启；单文件或文件夹两种分发方式。
- **计数准确性**：读取队列 DEVMODE `dmCopies`（上限 32767），关联 PrintService 805 的 `Copies` 与 307 完成事件；805 份数按正确字段解析并跨重启配对；份数/模板每份页数持久化；取消/失败/部分打印不按份数放大；不再仅凭进度百分比推断完成。
- **高负荷降载**：有活动任务时主循环约 80ms，本地活动打印机另做 15ms 峰值采样；写库/打印机状态/Office/WPS 采样/日志按场景节流；历史/统计主要查询移出 UI 线程；默认运行统计日志与“清除运行缓存”。
- **升级与旧版隔离**：启动新版时若检测到旧版本仍在运行，会提示先等打印结束、从托盘退出旧版，避免提权后强杀进程或误用旧窗口；旧数据目录继续沿用，迁移前建议完整备份。
- **数据迁移**：v1.8.9 首次启动将数据库升级到 `user_version=3`（新增 `copies`、`template_expected_pages`）；v1.8.10 首次启动一次性迁移清理默认值（业务范围全开、保留 30 天、自动清理与清理前备份开启；旧默认 180 天改 30，其它自定义天数保留）。升级前请备份完整数据目录（db + `-wal` + `-shm`），回退时整套恢复。

## 环境要求

- **运行**：Windows 11 x64，或 Windows 10 22H2 x64（.NET 10 支持范围）。当前发布目标为自包含 **.NET 10**，目标机无需安装 .NET 运行时；单文件启动器基于 Windows 自带 .NET Framework 4.8。
- **构建**：.NET 10 SDK（Windows），Windows PowerShell 5.1 或 PowerShell 7；可选 Node.js（仅用于 WPS 上下文模拟测试）。
- **可选**：Microsoft Excel 2016+、WPS Office（用于模板识别）；打印操作日志由程序自动尝试启用，需要管理员授权。
- **打印队列**：依赖 Windows 打印后台处理程序（Spooler）；不替代打印驱动或打印服务器。

## 快速开始

```powershell
# 还原、构建、运行测试
dotnet build LabelPrintCounter.sln -c Release --disable-build-servers -m:1
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build

# WPS 多表上下文模拟（Node.js）
node tests\wps-context-check.cjs

# 真实日志只读探针（可选；读取本机 PrintService 两通道，不修改系统日志）
$env:LPC_TEST_READ_LOGS = "1"
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build -- LocalReadOnlyProbeWhenRequested
Remove-Item Env:\LPC_TEST_READ_LOGS

# 运行（调试构建）
dotnet run --project src\LabelPrintCounter.App\LabelPrintCounter.App.csproj -c Release

# 发布文件夹版（自包含）
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Runtime win-x64 -Configuration Release

# 再生成单文件启动器（约 70 MB，内嵌主程序与原生 DLL）
powershell -ExecutionPolicy Bypass -File scripts\build-single-launcher.ps1
```

说明：

- 单文件版是自解压启动器：首次启动解压到 `%LOCALAPPDATA%\LabelPrintCounter\app\<版本-构建标识>\`，不可写时回退到 exe 旁的 `LabelPrintCounter-runtime\<版本-构建标识>\`，再启动真正的主程序；缓存目录带构建标识，同版本重新构建不会复用旧程序。启动器与主程序清单均为 `asInvoker`，由主程序自行请求 UAC。
- 发布脚本保留可选 `-Sign` 参数，但本仓库**不包含代码签名脚本、证书或私钥**。需要签名时请自行提供 `scripts\sign.ps1` 或使用其他签名工具；不要将私钥、PFX/P12 或证书密码提交到仓库。
- 便携模式：在 exe 同目录放置 `data\` 或传入 `--data-dir=<目录>`；单文件启动器会自动沿用旧运行目录中的最近数据目录。
- 正常启动请求管理员授权；`--export-diagnostics <zip>` 导出命令不会主动请求 UAC。
- 开机自启项在单文件版中指向解压后的主程序路径并带 `--minimized`；若手动清理运行目录，从单文件 exe 再启动一次即可重新准备运行文件。

## 启动授权与打印日志

- 主程序在取得单实例锁、读取数据库、同步开机自启之前请求 UAC；同账户同意后由管理员进程接管，不再二次弹窗；已有管理员令牌时不再弹窗。
- 取消 UAC：继续以当前权限监控队列并尝试读取日志；不可读时会提示。取消后高份数且无完成标志的批次可能登记偏保守（等完成事件/标记或人工确认）。
- 输入另一管理员凭据：管理员进程只启用并验证固定打印日志通道后退出；员工进程验证自己能否读取；不会以他人身份打开业务数据、写 HKCU 自启项或切换 WPS 用户。
- 设置页“以管理员身份重新启动”保留用于取消授权后手动提权；跨管理员账户的手动按钮不属于自动授权保护路径，建议正常启动走自动授权。
- 自动采集固定使用两个标准 PrintService 通道；307 完成、805 渲染/份数、372 失败；保留其他自定义事件 ID。采集常开，旧版关闭开关/自定义通道名会被标准策略覆盖。
- 启动时自动检查/启用 Operational 并**重新读取配置 + 试读**（空日志也可成功）；失败会提示并保留队列监控。运行中检测到被禁用且为管理员时每分钟恢复一次；受组策略/权限/驱动限制时以提示为准。
- 805 的份数在标准提供程序中位于第 8 个字段（第 2 个字段是 GdiJobSize），且不含打印机名；优先命名字段，位置回退只认第 8 字段。无打印机名时只在 30 分钟窗口内唯一候选时配对；不跨打印机借用份数。
- 待匹配的 805 份数与事件水位一起持久化，重启后可继续与迟到 307 配对；307 迟到用于核对，不重复增加登记数、不覆盖人工修正。
- 设置页显示管理员权限、操作日志最近成功轮询、上次事件时间、本次运行 307/805/372 计数；`logs\stats-YYYYMMDD.log` 记录 `readOkUtc`、`evt307`、`evt805`、`evt372`。

## 计数口径（v1.8.8+）

| 场景 | 处理 |
| --- | --- |
| 人工修正 | 保留数量/来源/置信度，自动逻辑不覆盖 |
| 取消 / 失败 / 部分打印 | 取已观测峰值与事件页数较大者；**不乘份数、不按计划份数补齐** |
| 只看到部分页数后消失 | 保留实测值，列为部分打印；进度比例本身不证明完成 |
| 已报完成（Printed/Complete 且最后观察无异常）或 307 完成 | 综合峰值、总页数、307 页数；以“份数 × 每份页数”为估算下限补齐，标估算/待复核 |
| 活动任务 | 已打印峰值不乘份数；无进度时可显示总页数临时估计 |
| 无完成信号批次 | 不再仅凭 80%/90% 进度推断完成；可能登记较少，等待完成证据或人工确认 |

- 旧版“80% 进度自动判完成/补足”“90% 只看 copies”规则已取消。
- 份数、每份页数落库；历史数据不会自动重算；旧库升级默认 `copies=1`、每份页数未知。
- “登记张数”包含估算/待复核/部分打印/补打，不能直接等同于现场合格品数；事件数、登记张数、实际合格品数需分开看。

## 数据、隐私与安全

- 数据默认保存在 `%LOCALAPPDATA%\LabelPrintCounter\`；便携回退时在程序目录 `data\`。主要文件：`labelprintcounter.db`、`logs\app.log`、`logs\stats-YYYYMMDD.log`、`logs\maintenance.log`、`backups\`、导出目录。
- 程序**不发送外网遥测**。仅当用户主动使用 WPS/Office 等本机软件时，才通过本机 COM/回环桥接通信；WPS 桥接不传输数据库内容。
- 打印操作日志是 Windows 本机事件日志；程序自动启用的是 `Operational` 通道，不自动修改“记录文档名”的隐私策略。事件日志可能包含文档名、用户名、打印机等，读取后仅保存在本机数据库/日志中。
- 数据库、导出、备份与日志可能包含文档名、用户名、打印机名、主机名等业务信息。部署方应告知员工、限制目录访问权限，并按制度设置保留期与备份。v1.8.10 默认业务数据保留 30 天（清理前备份保留 5 份）；如需长期统计/审计，请升级后调大保留天数或取消对应范围。
- 清理业务数据前默认先在线备份；备份文件同样含业务数据，**未加密**，需纳入访问控制。
- 默认运行统计 `logs\stats-YYYYMMDD.log`（每分钟一行）包含轮询/写库计数、活动任务、WPS/Office 上下文、CPU/内存与日志/DB 大小；纳入日志保留期、诊断包与缓存清除。数据目录若在 OneDrive 等同步盘，SQLite 高频写入可能被拖慢，诊断页会提示。
- 详细说明见 [SECURITY.md](SECURITY.md) 与 [PRIVACY.md](PRIVACY.md)。

### WPS 模板识别桥接

- 桥接仅监听 `127.0.0.1` 的回环地址，由桌面程序在需要时启动；WPS 加载项（本仓库 `src/LabelPrintCounter.Windows/WpsBridge/Addin`）向本机端口上报当前工作簿/子表，默认 1 秒心跳 + 上下文变化/打印事件上报。
- 桥接校验 `Origin`：只接受无 Origin（本机进程）、`null`/`file://`/WPS 自定义协议、回环地址及 WPS/金山相关域；外部网页 `Origin` 会被拒绝，响应不使用通配符 CORS。
- 桥接没有用户级认证，**本机其他进程**（同一用户或管理员）仍可访问；请勿把本机端口暴露到公网或不可信局域网。该机制仅用于模板识别，不传输打印历史或数据库内容。
- 安装/更新 WPS 加载项会写入当前用户的 WPS JS 加载项目录与 `publish.xml`；如企业策略限制，请以管理员身份运行或让 IT 预配置；完全重启 WPS 后生效。

## 项目结构

```
src/
  LabelPrintCounter.Core/      领域模型、状态机、数量规则、打印日志策略、统计与导出核心逻辑
  LabelPrintCounter.Windows/   SQLite 持久化、WinSpool 采集、PrintService 事件日志、Office/WPS 识别、清理/备份/启动授权
  LabelPrintCounter.App/       WPF 界面、托盘、设置、单实例、运行统计、缓存清除、发布启动
tests/
  LabelPrintCounter.Tests/     单元与集成测试（xUnit；141 项）
  LabelPrintCounter.TestRunner/ 自包含测试运行器（用于受限环境）
  wps-context-check.cjs        WPS 多表上下文模拟（Node.js）
scripts/                       构建、发布、单文件启动器
docs/                          架构与测试说明
```

## 测试

```powershell
dotnet build LabelPrintCounter.sln -c Release --disable-build-servers -m:1
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build
node tests\wps-context-check.cjs
```

当前共 **141** 项自动化测试，覆盖状态机与计数规则（取消/失败不乘份数、完成证据、805 份数、跨重启配对、尾页/峰值、人工修正、64 位汇总）、**导出字段选择/预设/精简 CSV/XLSX/统计标签单表/导出偏好持久化**、清理默认值与一次性迁移（旧 180 天→30 天、自定义保留、迁移后不覆盖）、打印日志策略/自动启用/试读/恢复、SQLite v1→v2→v3 迁移、历史/统计后台查询、5 万行汇总与分组、僵尸任务/短暂掉线恢复、WPS 多表回退与桥接、清理/备份/缓存、单文件启动器与自启动保护等。另有 WPS 模拟 5 项与真实日志只读探针（默认跳过，设置 `LPC_TEST_READ_LOGS=1` 启用）。详见 [docs/TESTING.md](docs/TESTING.md)。测试仅使用合成数据，不包含真实客户、产品或员工信息。

## 已知限制

- 仅支持 Windows 桌面；不提供 Web/服务端版本。
- **单批 >32767 份 / 一次 5 万份**：DEVMODE 与标准 805 的 Copies 均为有符号 16 位；单次提交 5 万份无法仅靠日志还原，请拆批（建议每批 10000–20000）或按展开页数核对。5 万张/天通常来自多个任务，本版对多任务高负荷场景有效。
- 真实员工机上的管理员授权、取消/跨管理员凭据、开机自启弹窗、原本关闭操作日志的自动开启与实体打印仍需按现场环境验证；本仓库不包含真实生产数据。
- Windows 未产生、保留期已过或启用前缺失的事件无法补回；805/372 仅在系统实际产生时计数。
- 取消 UAC 或跨管理员凭据时，员工进程可能无权读取 Operational，日志校验受限并会提示；需确认账户权限或同账户管理员授权。
- 网络打印任务没有 15ms 峰值采样；Excel 32 位/许可弹窗、WPS 多表选择顺序、批次映射仍有边界。
- “登记张数”口径含估算/待复核/部分打印/补打，不等于现场合格品数。
- 自动管理员授权使每次启动（含开机自启）都可能弹 UAC；如不希望每次授权，需 IT 统一策略或使用同账户管理员环境。
- 不提供自动更新器；升级时替换程序文件并保留数据目录，升级前完整备份。
- v1.8.10 默认保留 30 天业务数据（清理前备份保留 5 份）；升级前请确认是否需要保留更早历史/统计，需要时升级后立即调大天数或取消范围（首次启动会按迁移后的默认执行自动清理）。
- 导出字段选择只影响导出文件，不改变界面列与统计口径；历史记录为逐任务明细（同一标签多次任务多行），按标签合计请使用统计/标签汇总导出；标签名称优先模板、模板为空回退文档名。
- Excel/WPS 模板识别依赖本机 Office/WPS 版本与权限；本仓库不打包 Office/WPS。

## 文档

- [CHANGELOG.md](CHANGELOG.md)：版本变更摘要。
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)：组件、数据流、数据库、授权/日志、模板识别、清理/备份与单实例设计。
- [docs/TESTING.md](docs/TESTING.md)：自动化与手工验证范围。
- [SECURITY.md](SECURITY.md)：安全模型、漏洞报告与已知限制。
- [PRIVACY.md](PRIVACY.md)：本机数据与个人信息处理说明。
- [CONTRIBUTING.md](CONTRIBUTING.md)：贡献流程与测试要求。
- [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)：第三方组件与许可。

## 许可与品牌

- 代码以 **MIT License** 开源，Copyright © 2026 深圳市顺嘉印刷有限公司；见 [LICENSE](LICENSE)。
- 应用内展示的公司名称、LOGO、标语“买标签找顺嘉，品质服务有保障”及“标签打印记数”产品名称属于公司品牌，不在 MIT 许可授予的商标权范围内；再分发或二次开发时请遵守适用法律与公司品牌政策。
- 第三方组件许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 贡献

欢迎提交 Issue 与 Pull Request。请先阅读 [CONTRIBUTING.md](CONTRIBUTING.md)；**不要**在 Issue、日志、截图或测试数据中提交真实客户名称、员工信息、打印机/IP、数据库文件或签名私钥。
