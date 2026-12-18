using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Windows.Office;

namespace LabelPrintCounter.Tests;

public sealed class OfficeTemplateMatcherTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ResolveTemplateName_PrefersSnapshotBeforeSubmission_NotSheetSwitchedAfterPrint()
    {
        var snapshots = new[]
        {
            Snapshot(0.0, "test.xlsx", "模板A"),
            Snapshot(0.5, "test.xlsx", "模板A"),
            Snapshot(1.0, "test.xlsx", "模板B"),
            Snapshot(2.0, "other.xlsx", "其他模板"),
        };
        var request = Request(
            documentName: "Microsoft Excel - test.xlsx",
            submittedAtUtc: BaseTime.AddMilliseconds(800),
            firstSeenUtc: BaseTime.AddSeconds(2));

        var result = OfficeTemplateMatcher.ResolveTemplateName(request, snapshots);

        Assert.Equal("模板A", result);
    }

    [Fact]
    public void ResolveTemplateName_UsesLatestSnapshotBeforeSubmission()
    {
        var snapshots = new[]
        {
            Snapshot(0.0, "test.xlsx", "模板A"),
            Snapshot(0.5, "test.xlsx", "模板A"),
            Snapshot(1.0, "test.xlsx", "模板B"),
            Snapshot(1.5, "test.xlsx", "模板B"),
        };
        var request = Request(
            documentName: "test.xlsx",
            submittedAtUtc: BaseTime.AddMilliseconds(1200),
            firstSeenUtc: BaseTime.AddSeconds(2));

        var result = OfficeTemplateMatcher.ResolveTemplateName(request, snapshots);

        Assert.Equal("模板B", result);
    }

    [Fact]
    public void ResolveTemplateName_UsesAfterSnapshot_WhenTrackerStartsLate()
    {
        var snapshots = new[]
        {
            Snapshot(0.6, "test.xlsx", "模板B"),
        };
        var request = Request(
            documentName: "test.xlsx",
            submittedAtUtc: BaseTime,
            firstSeenUtc: BaseTime.AddSeconds(1));

        var result = OfficeTemplateMatcher.ResolveTemplateName(request, snapshots);

        Assert.Equal("模板B", result);
    }

    [Fact]
    public void ResolveTemplateName_IgnoresUnrelatedWorkbookAndGenericDocumentName()
    {
        var snapshots = new[]
        {
            Snapshot(0.0, "test.xlsx", "模板A"),
        };

        Assert.Null(OfficeTemplateMatcher.ResolveTemplateName(
            Request("other.xlsx", BaseTime.AddSeconds(1), BaseTime.AddSeconds(2)), snapshots));
        Assert.Null(OfficeTemplateMatcher.ResolveTemplateName(
            Request("打印文档", BaseTime.AddSeconds(1), BaseTime.AddSeconds(2)), snapshots));
    }

    [Fact]
    public void ResolveTemplateName_UsesBoundedFallback_AndRejectsStaleContext()
    {
        var near = new[] { Snapshot(-20, "test.xlsx", "模板A") };
        var stale = new[] { Snapshot(-60, "test.xlsx", "模板A") };
        var request = Request("test.xlsx", BaseTime, BaseTime);

        Assert.Equal("模板A", OfficeTemplateMatcher.ResolveTemplateName(request, near));
        Assert.Null(OfficeTemplateMatcher.ResolveTemplateName(request, stale));
    }

    [Fact]
    public void Resolve_MultiSelectedSheets_MapsBatchOrdinalInSheetOrder_AndCarriesPageCount()
    {
        var snapshot = new OfficeContextSnapshot(
            BaseTime,
            "示例模板.xlsx",
            @"D:\Labels\示例模板.xlsx",
            "产品B",
            "Excel.NativeWindow",
            new[]
            {
                new OfficeSheetInfo("产品C", 1),
                new OfficeSheetInfo("产品B", 2),
            });
        var snapshots = new[] { snapshot };

        var first = OfficeTemplateMatcher.Resolve(
            Request("示例模板.xlsx", BaseTime, BaseTime.AddSeconds(1), batchOrdinal: 0),
            snapshots);
        var second = OfficeTemplateMatcher.Resolve(
            Request("示例模板.xlsx", BaseTime, BaseTime.AddSeconds(1), batchOrdinal: 1),
            snapshots);
        var repeated = OfficeTemplateMatcher.Resolve(
            Request("示例模板.xlsx", BaseTime, BaseTime.AddSeconds(1), batchOrdinal: 2),
            snapshots);

        Assert.NotNull(first);
        Assert.Equal("产品C", first!.TemplateName);
        Assert.Equal(1, first.ExpectedPages);
        Assert.Equal(2, first.SelectedSheetCount);
        Assert.NotNull(second);
        Assert.Equal("产品B", second!.TemplateName);
        Assert.Equal(2, second.ExpectedPages);
        Assert.Equal("产品C", repeated!.TemplateName);
        Assert.Equal("产品C", OfficeTemplateMatcher.ResolveTemplateName(
            Request("示例模板.xlsx", BaseTime, BaseTime.AddSeconds(1), batchOrdinal: 0),
            snapshots));
    }

    [Fact]
    public void Resolve_LegacySnapshotWithoutSelectedSheets_FallsBackToActiveSheetWithoutExpectedPages()
    {
        var snapshots = new[] { Snapshot(0.0, "test.xlsx", "模板A") };

        var resolution = OfficeTemplateMatcher.Resolve(
            Request("test.xlsx", BaseTime, BaseTime.AddSeconds(1)),
            snapshots);

        Assert.NotNull(resolution);
        Assert.Equal("模板A", resolution!.TemplateName);
        Assert.Null(resolution.ExpectedPages);
        Assert.Equal(1, resolution.SelectedSheetCount);
    }

    [Theory]
    [InlineData("test.xlsx", "test")]
    [InlineData("test", "test")]
    [InlineData("  TEST.XLSM  ", "test")]
    [InlineData("Microsoft Excel - 示例标签模板.xlsm.xlsx", "示例标签模板.xlsm")]
    [InlineData("WPS 表格 - 示例标签模板.xlsm.xlsx", "示例标签模板.xlsm")]
    [InlineData(@"C:\打印\示例标签模板.xlsm.xlsx", "示例标签模板.xlsm")]
    [InlineData("test.xlsx - WPS Office", "test")]
    public void NormalizeWorkbookReference_StripsProgramNamePathAndExtension(string input, string expected)
    {
        Assert.Equal(expected, OfficeTemplateMatcher.NormalizeWorkbookReference(input));
    }

    [Fact]
    public void NormalizeWorkbookReference_ReturnsEmptyForBlank()
    {
        Assert.Equal(string.Empty, OfficeTemplateMatcher.NormalizeWorkbookReference(null));
        Assert.Equal(string.Empty, OfficeTemplateMatcher.NormalizeWorkbookReference("   "));
    }

    private static OfficeContextSnapshot Snapshot(double offsetSeconds, string workbook, string sheet)
    {
        return new OfficeContextSnapshot(
            BaseTime.AddSeconds(offsetSeconds),
            workbook,
            @"D:\Labels\" + workbook,
            sheet,
            "KET.Application");
    }

    private static JobTemplateResolutionRequest Request(
        string documentName,
        DateTime? submittedAtUtc,
        DateTime firstSeenUtc,
        int batchOrdinal = 0)
    {
        return new JobTemplateResolutionRequest(
            documentName,
            "测试打印机",
            "tester",
            submittedAtUtc,
            firstSeenUtc,
            batchOrdinal);
    }
}
