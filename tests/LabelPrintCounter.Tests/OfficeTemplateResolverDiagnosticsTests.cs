using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Windows.Office;

namespace LabelPrintCounter.Tests;

public sealed class OfficeTemplateResolverDiagnosticsTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 21, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ResolveDetailedAsync_LogsResolvedTemplateAndRecentContext()
    {
        using var tracker = new OfficeContextTracker();
        tracker.RecordExternalContext(Snapshot(BaseTime.AddSeconds(-1), "示例标签测试.xlsx", "示例标签"));
        var messages = new List<string>();
        var resolver = new OfficeTemplateResolver(tracker, messages.Add);
        var request = new JobTemplateResolutionRequest(
            "示例标签测试.xlsx", "Microsoft Print to PDF", "tester", BaseTime, BaseTime.AddSeconds(1));

        var resolution = await resolver.ResolveDetailedAsync(request, CancellationToken.None);

        Assert.NotNull(resolution);
        Assert.Equal("示例标签", resolution!.TemplateName);
        var log = Assert.Single(messages);
        Assert.Contains("模板识别", log);
        Assert.Contains("示例标签测试.xlsx", log);
        Assert.Contains("示例标签", log);
    }

    [Fact]
    public async Task ResolveDetailedAsync_LogsMissWithRecentSnapshotForDiagnostics()
    {
        using var tracker = new OfficeContextTracker();
        tracker.RecordExternalContext(Snapshot(BaseTime.AddSeconds(-1), "other.xlsx", "其他模板"));
        var messages = new List<string>();
        var resolver = new OfficeTemplateResolver(tracker, messages.Add);
        var request = new JobTemplateResolutionRequest(
            "示例模板.xlsx", "示例打印机", "tester", BaseTime, BaseTime.AddSeconds(1));

        var resolution = await resolver.ResolveDetailedAsync(request, CancellationToken.None);

        Assert.Null(resolution);
        var log = Assert.Single(messages);
        Assert.Contains("模板识别未命中", log);
        Assert.Contains("示例模板.xlsx", log);
        Assert.Contains("other.xlsx/其他模板", log);
    }

    [Fact]
    public async Task ResolveDetailedAsync_DoesNotSpamRepeatedMisses_ButLogsWhenTemplateAppears()
    {
        using var tracker = new OfficeContextTracker();
        var messages = new List<string>();
        var resolver = new OfficeTemplateResolver(tracker, messages.Add);
        var request = new JobTemplateResolutionRequest(
            "示例模板.xlsx", "示例打印机", "tester", BaseTime, BaseTime.AddSeconds(1));

        Assert.Null(await resolver.ResolveDetailedAsync(request, CancellationToken.None));
        Assert.Null(await resolver.ResolveDetailedAsync(request, CancellationToken.None));
        Assert.Null(await resolver.ResolveDetailedAsync(request, CancellationToken.None));
        Assert.Single(messages);
        Assert.Contains("未命中", messages[0]);

        tracker.RecordExternalContext(Snapshot(BaseTime.AddSeconds(0.5), "示例模板.xlsx", "示例模板"));
        var resolved = await resolver.ResolveDetailedAsync(request, CancellationToken.None);
        Assert.Equal("示例模板", resolved?.TemplateName);
        Assert.Equal(2, messages.Count);
        Assert.Contains("→ 模板「示例模板」", messages[1]);

        // 同一结果再次解析不重复写日志。
        await resolver.ResolveDetailedAsync(request, CancellationToken.None);
        Assert.Equal(2, messages.Count);
    }

    private static OfficeContextSnapshot Snapshot(DateTime observedAtUtc, string workbook, string sheet)
    {
        return new OfficeContextSnapshot(
            observedAtUtc,
            workbook,
            string.Empty,
            sheet,
            "WPS-Bridge",
            new[] { new OfficeSheetInfo(sheet, 0) });
    }
}
