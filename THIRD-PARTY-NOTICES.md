# 第三方组件与许可声明 / Third-Party Notices

本项目在构建与运行时使用以下第三方组件。列出的许可证文本以各项目官方发布为准；本项目不修改这些组件的许可证，也不对其授予额外权利。

| 组件 | 用途 | 许可证 / 说明 |
| --- | --- | --- |
| .NET Runtime / Windows Desktop Runtime（含 WPF） | 运行时与桌面 UI | MIT License，Copyright © .NET Foundation and Contributors |
| Microsoft.Data.Sqlite 10.0.16 | SQLite ADO.NET 提供程序 | MIT License，Copyright © .NET Foundation and Contributors |
| SQLitePCLRaw 2.1.14（含 e_sqlite3 原生库） | Microsoft.Data.Sqlite 的 SQLite 绑定/原生库 | Apache License 2.0；SQLite 本身为 Public Domain |
| System.Diagnostics.Eventing.Reader（.NET 运行时自带） | 读取 Windows 事件日志 | MIT License |
| xUnit.net / xunit.runner.visualstudio | 自动化测试框架 | Apache License 2.0 |
| Microsoft.NET.Test.Sdk | 测试 SDK | MIT License |

说明：

- 本项目发布的自包含版本可能包含上述运行时的二进制文件；其许可声明随各自组件发布，本仓库仅以 NuGet 依赖声明。
- Microsoft Excel、WPS Office、Windows 打印后台处理程序等由用户本机安装，本项目**不打包、不重新分发**这些软件的二进制文件；使用它们需遵守各自许可协议。
- 仓库内的图标、公司名称、标语及产品名称属于深圳市顺嘉印刷有限公司品牌资产，不在代码 MIT 许可范围内。
- 若发现遗漏的第三方声明，请通过 Issue 联系维护者补充。

Last updated: 2026-12-22
