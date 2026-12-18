# 标签打印记数（LabelPrintCounter）

Windows 桌面打印任务登记与统计工具：持续监控本机 Windows 打印队列，自动登记打印任务（文档名、打印机、用户、页数、状态、登记数量），支持品名/模板识别、手工修正与审核、异常记录、统计分析、CSV/Excel 导出，以及可选的业务数据清理与自动备份。

> Windows desktop application for print shops: monitors the local Windows print queue, records print jobs, resolves label templates from Excel/WPS, supports manual review, audit logs, statistics, CSV/Excel export and optional data retention with backups.
>
> 本项目由 **深圳市顺嘉印刷有限公司** 开源。应用内的公司名称、图标、标语与业务品牌归公司所有；代码以 MIT 许可开源（见下方“许可与品牌”）。

## 主要功能

- **实时任务**：监控打印队列与打印机状态，按状态机识别排队、打印、暂停、缺纸/离线、取消、失败、完成、补打等情况。
- **事件日志兜底**：可选启用 Windows PrintService 操作日志，补录轮询间隙中消失的任务（启用通常需要管理员权限）。
- **Excel / WPS 模板识别**：读取真实 Excel 窗口或 WPS 加载项上报的活动工作簿与选中子表，把任务归到具体标签模板；支持多子表批次映射。未安装 Office/WPS 时不影响基础打印队列监控。
- **历史与异常**：按品名、打印机、品类、状态、日期筛选，支持分页、修正/确认、修改记录和导出。
- **统计分析**：今日/范围卡片、标签/文档汇总、品类/打印机汇总，支持打印机多选筛选（电脑全部设备 + 历史设备，可搜索的下拉选择面板）和 CSV/Excel 导出。
- **可选数据保留**：默认不清理业务数据；可按需清理过期终态历史、异常事件、审核记录，支持日志/缓存与业务数据独立自动清理、保存前预览确认、清理前 SQLite 在线备份（保留最近 5 份）和持久清理记录。
- **可靠运行**：单实例；关闭到托盘前首次询问“继续监控 / 退出”；再次双击可恢复窗口；开机自启（登录后静默到托盘）；单文件或文件夹两种分发方式。
- **多份打印数量**：有活动打印任务时自适应加快队列轮询；对本地活动打印机做 15ms 高频页数峰值采样，主轮询漏尾页时在终态判定前补齐；读取队列 DEVMODE 的 `dmCopies`，并关联 PrintService 805（RenderJobDiag）的 `Copies` 与 307 完成事件（307 只报单份页数）；份数未展开时按“每份页数 × 份数”计算，已展开时不重复相乘，大份数展开场景有阈值防止误乘；由份数推断/补足的数量标记为估算，便于人工复核。
- **升级与旧版隔离**：启动新版时自动关闭仍在运行的旧版实例，避免旧版单实例唤醒导致“打开新版却显示旧版窗口”；新版使用独立代际的单实例名称，同版本再次启动仍正常唤醒；旧数据由单文件启动器继续沿用。

## 环境要求

- **运行**：Windows 11 x64，或 Windows 10 22H2 x64（.NET 10 支持范围）。当前发布目标为自包含 **.NET 10**，目标机无需安装 .NET 运行时。
- **构建**：.NET 10 SDK（Windows），Windows PowerShell 5.1 或 PowerShell 7。
- **可选**：Microsoft Excel 2016+、WPS Office（用于模板识别）；启用 PrintService 操作日志需要管理员权限。
- **打印队列**：依赖 Windows 打印后台处理程序（Spooler）；不替代打印驱动或打印服务器。

## 快速开始

```powershell
# 还原、构建、运行测试
dotnet build LabelPrintCounter.sln -c Release --disable-build-servers -m:1
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build

# 运行（调试构建）
dotnet run --project src\LabelPrintCounter.App\LabelPrintCounter.App.csproj -c Release

# 发布文件夹版（自包含）
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Runtime win-x64 -Configuration Release

# 再生成单文件启动器（约 70 MB，内嵌主程序与原生 DLL）
powershell -ExecutionPolicy Bypass -File scripts\build-single-launcher.ps1

# 只构建、不压缩
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -SkipZip
```

说明：

- 单文件版是自解压启动器（.NET Framework 4.8 编写，Win10 1903+/Win11 自带）：首次启动解压到 `%LOCALAPPDATA%\LabelPrintCounter\app\<版本>\`，不可写时回退到 exe 旁的 `LabelPrintCounter-runtime\<版本>\`。启动器会自动识别并沿用旧运行目录中的数据，不删除含 `data` 的旧目录。
- 发布脚本保留可选的 `-Sign` 参数，但本仓库**不包含代码签名脚本、证书或私钥**。需要签名时请自行提供 `scripts\sign.ps1` 或使用其他签名工具；不要将私钥、PFX/P12 或证书密码提交到仓库。
- 便携模式：在 exe 同目录放置 `data\` 或传入 `--data-dir=<目录>`。

## 数据、隐私与安全

- 数据默认保存在 `%LOCALAPPDATA%\LabelPrintCounter\`；便携回退时在程序目录 `data\`。主要文件：`labelprintcounter.db`、`logs\app.log`、`logs\maintenance.log`、`backups\`、导出目录。
- 程序**不发送外网遥测**。仅当用户主动使用 WPS/Office/浏览器等本机软件时，才可能访问相应本机服务；WPS 模板识别使用本机回环 HTTP 桥接（见下文）。
- 数据库与日志可能包含文档名、用户名、打印机名、主机名等业务信息。部署方应告知员工、限制目录访问权限，并根据自身制度设置保留期与备份。
- 清理业务数据前默认先在线备份；备份文件同样含业务数据，需纳入访问控制。**备份不是加密备份**，请自行保护数据目录。
- 详细说明见 [SECURITY.md](SECURITY.md) 与 [PRIVACY.md](PRIVACY.md)。

### WPS 模板识别桥接

- 桥接仅监听 `127.0.0.1` 的回环地址，由桌面程序在需要时启动；WPS 加载项（本仓库 `src/LabelPrintCounter.Windows/WpsBridge/Addin`）向本机端口上报当前工作簿/子表。
- 桥接校验 `Origin`：只接受无 Origin（本机进程）、`null`/`file://`/WPS 自定义协议、回环地址及 WPS/金山相关域；外部网页 `Origin` 会被拒绝，响应不再使用 `Access-Control-Allow-Origin: *`。
- 桥接没有用户级认证，**本机其他进程**（同一用户或管理员）仍可访问；请勿把本机端口暴露到公网或不可信局域网。该机制仅用于模板识别，不传输打印历史或数据库内容。
- 安装/更新 WPS 加载项会写入当前用户的 WPS JS 加载项目录与 `publish.xml`；如企业策略限制，请以管理员身份运行或让 IT 预配置。

## 项目结构

```
src/
  LabelPrintCounter.Core/      领域模型、状态机、模板匹配、统计与导出核心逻辑
  LabelPrintCounter.Windows/   SQLite 持久化、WinSpool 采集、PrintService 事件日志、WPS 桥接
  LabelPrintCounter.App/       WPF 界面、托盘、设置、单实例、发布启动
tests/
  LabelPrintCounter.Tests/     单元与集成测试（xUnit）
  LabelPrintCounter.TestRunner/ 自包含测试运行器（用于受限环境）
scripts/                       构建、发布、单文件启动器
docs/                          架构与测试说明
```

## 测试

```powershell
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build
```

当前共 **89** 项自动化测试，覆盖状态机与数量规则（含 DEVMODE/805 份数展开、防重复相乘、大份数阈值与尾页补采）、事件日志补录与 307/805 份数关联、模板匹配、统计/导出、SQLite 迁移与仓储、清理规则与备份、单文件启动器安装逻辑、WPS 桥接 Origin 校验与加载项安装等。详见 [docs/TESTING.md](docs/TESTING.md)。测试仅使用合成数据，不包含真实客户、产品或员工信息。

## 文档

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)：组件、数据流、数据库表、模板识别、清理/备份与单实例设计。
- [docs/TESTING.md](docs/TESTING.md)：自动化与手工验证范围。
- [SECURITY.md](SECURITY.md)：安全模型、漏洞报告与已知限制。
- [PRIVACY.md](PRIVACY.md)：本机数据与个人信息处理说明。
- [CONTRIBUTING.md](CONTRIBUTING.md)：贡献流程与测试要求。
- [CHANGELOG.md](CHANGELOG.md)：版本变更摘要。

## 已知限制

- 仅支持 Windows 桌面；不提供 Web/服务端版本。
- Excel/WPS 模板识别依赖本机 Office/WPS 版本与权限，某些受限环境可能只能回退到文档名；本仓库不打包 Office/WPS。
- 打印页数/副本数以 Windows 队列和驱动上报为准；驱动异常或“一页多标”等情况需要现场核对。
- 不提供自动更新器；升级时替换程序文件并保留数据目录。
- 项目名称与公司品牌属于深圳市顺嘉印刷有限公司；第三方依赖与商标归各自权利人所有。

## 许可与品牌

- 代码以 **MIT License** 开源，Copyright © 2026 深圳市顺嘉印刷有限公司；见 [LICENSE](LICENSE)。
- 应用内展示的公司名称、LOGO、标语“买标签找顺嘉，品质服务有保障”及“标签打印记数”产品名称属于公司品牌，不在 MIT 许可授予的商标权范围内；再分发或二次开发时请遵守适用法律与公司品牌政策。
- 第三方组件许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 贡献

欢迎提交 Issue 与 Pull Request。请先阅读 [CONTRIBUTING.md](CONTRIBUTING.md)；**不要**在 Issue、日志、截图或测试数据中提交真实客户名称、员工信息、打印机/IP、数据库文件或签名私钥。
