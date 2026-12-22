# 贡献指南（Contributing）

感谢对本项目的关注。提交 Issue/PR 前请阅读以下约定。

## 开发环境

- Windows 11 或 Windows 10 22H2 x64
- .NET 10 SDK（含 Windows Desktop 工作负载）
- 可选：WPS Office、Microsoft Excel 2016+（用于真实模板识别调试；自动化测试不需要真实 Office/WPS）
- 可选：Node.js（运行 `tests\wps-context-check.cjs` 的 WPS 多表模拟）

## 构建与测试

```powershell
dotnet build LabelPrintCounter.sln -c Release --disable-build-servers -m:1
dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build
node tests\wps-context-check.cjs
```

- 提交前确保构建 0 警告 0 错误、全部测试通过。
- GitHub Actions 工作流示例位于 [`docs/ci.yml.example`](docs/ci.yml.example)；出于发布权限原因，公开仓库暂未直接启用 `.github/workflows/ci.yml`，维护者可在具备 `workflow` 权限时复制启用。
- 测试使用临时目录与合成数据，不要引入真实客户/员工/打印机/工作簿名称。
- 涉及数据库/清理/备份/权限/启动授权/打印日志/计数规则/单实例/WPS 桥接的改动，请补充或更新对应测试，并在 PR 中说明手工验证步骤；启动授权与打印日志相关的真实 UAC/事件日志行为需说明是否手工验证；修改清理默认值/迁移时须覆盖旧设置迁移与“迁移后用户调整不被覆盖”。
- 涉及 UI 的改动请说明 DPI/分辨率（至少 1440×900 与 1920×1080）与键盘/焦点行为；不要破坏蓝底白字选中态与现有配色约定。

## 代码约定

- C# / WPF，`Nullable=enable`，保持现有文件组织与中文界面文案风格。
- 不引入新的重型依赖；如必须新增 NuGet 包，请在 PR 说明许可与用途，并更新 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 不要提交数据库（`*.db*`）、日志、导出文件、备份、构建产物（`bin/obj/dist`）、证书私钥（`*.pfx/*.p12/*.key/*.pem/*.snk`）或 `.env`；不要在测试中使用真实客户/员工/打印机名。
- 不要修改/删除签名脚本或证书信任说明并提交；签名材料不进入本仓库。
- 修改 WPS 桥接协议时请同步更新 `src/LabelPrintCounter.Windows/WpsBridge`、`tests/LabelPrintCounter.Tests/WpsBridgeTests.cs` 与安全说明，保持只监听回环、校验 Origin、限制请求体/超时的约束。
- 清理/备份逻辑必须保持：进行中任务及其事件/审核受保护；清历史级联审核、异常事件解除关联；备份失败取消业务清理（默认开启备份）；保存设置不立即删除业务数据。

## 提交 PR

1. Fork 并创建特性分支；保持改动聚焦。
2. 更新相关文档（README、docs、CHANGELOG）。
3. 填写 PR 模板：改了什么、为什么、如何测试、风险/回滚。
4. 确认未包含真实业务数据或个人信息；截图/日志请脱敏或使用合成数据。

## 安全问题

不要在公开 Issue/PR 中披露未修复漏洞或粘贴敏感数据；请按 [SECURITY.md](SECURITY.md) 私密报告。

## 许可

提交贡献即表示你同意以 MIT License 授权该贡献，并确认你有权提交相关代码/素材。公司名称、LOGO、标语与产品商标不属于 MIT 许可范围；请勿在贡献中引入未经授权的第三方商标或素材。
