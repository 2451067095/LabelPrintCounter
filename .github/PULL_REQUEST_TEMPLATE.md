## 改动内容

<!-- 简要说明改了什么、为什么。关联 Issue 请写 Closes #123。 -->

## 验证

- [ ] `dotnet build LabelPrintCounter.sln -c Release --disable-build-servers -m:1` 通过（0 警告）
- [ ] `dotnet run --project tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj -c Release --no-build` 全部通过
- [ ] `node tests\wps-context-check.cjs` 通过（涉及 WPS 桥接/加载项时）
- [ ] 涉及 UI 的改动已在 1440×900 与 1920×1080 或对应 DPI 检查；描述手工步骤：
- [ ] 涉及清理/备份/单实例/WPS 桥接/启动授权/打印日志/计数规则的改动已补充测试或说明手工验证

## 风险与回滚

<!-- 可能影响哪些用户/数据？如何回滚？ -->

## 隐私与安全

- [ ] 未提交真实客户/产品/员工/打印机/IP、数据库、日志、备份、证书私钥或 `.env`
- [ ] 未在公开 PR 中披露未修复安全漏洞；安全相关请按 SECURITY.md 私密报告
- [ ] 新依赖已确认许可并更新 THIRD-PARTY-NOTICES.md（如有）
