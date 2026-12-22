namespace LabelPrintCounter.Core.Export;

/// <summary>导出列定义：Key 为稳定标识，Header 为导出表头，Group 用于导出设置对话框分组。</summary>
public sealed record ExportFieldOption(string Key, string Header, string Group, string Hint = "");

/// <summary>导出预设：Keys 为该预设勾选的字段（统计导出中可同时包含工作表键与标签字段键）。</summary>
public sealed record ExportPreset(string Name, IReadOnlyList<string> Keys, string Description = "");

public sealed record ExportFieldGroup(string Title, IReadOnlyList<ExportFieldOption> Options);

/// <summary>
/// 历史记录、异常事件、统计导出的可选字段与预设。默认预设服务“主要看标签名称和数量”的场景；
/// 用户可在导出对话框勾选任意字段，选择会记住。服务层在未指定字段时仍沿用旧版“完整导出”以保持兼容。
/// </summary>
public static class ExportFieldCatalog
{
    public const string SheetPrefix = "sheet:";
    public const string SheetOverview = SheetPrefix + "overview";
    public const string SheetLabel = SheetPrefix + "label";
    public const string SheetCategory = SheetPrefix + "category";
    public const string SheetPrinter = SheetPrefix + "printer";

    public static readonly IReadOnlyList<ExportFieldOption> JobOptions = new[]
    {
        new ExportFieldOption("label", "标签名称", "标签与数量", "优先使用标签模板；模板为空时使用文档名"),
        new ExportFieldOption("template", "标签模板", "标签与数量", "Excel/WPS 当前工作表名或人工修正的模板名"),
        new ExportFieldOption("document", "文档名", "标签与数量", "打印队列中的文档名称"),
        new ExportFieldOption("category", "品类", "标签与数量", "按品类规则自动分类或人工修正的品类"),
        new ExportFieldOption("quantity", "登记数量", "标签与数量", "软件登记数量；含估算/待复核口径，不等于现场合格品数"),
        new ExportFieldOption("status", "任务状态", "标签与数量", "已完成/部分打印/待确认等"),
        new ExportFieldOption("firstSeen", "开始时间", "标签与数量"),
        new ExportFieldOption("endedAt", "结束时间", "标签与数量"),
        new ExportFieldOption("totalPages", "总页数", "页数与份数"),
        new ExportFieldOption("pagesPrinted", "已打印页数", "页数与份数", "已观测峰值"),
        new ExportFieldOption("copies", "份数", "页数与份数", "DEVMODE/805 报告的份数"),
        new ExportFieldOption("expectedPages", "每份页数", "页数与份数", "模板每份预计页数；未知为 0"),
        new ExportFieldOption("quantityConfidence", "数量确认", "页数与份数"),
        new ExportFieldOption("quantitySource", "数量来源", "页数与份数"),
        new ExportFieldOption("needsReview", "需人工确认", "页数与份数"),
        new ExportFieldOption("printer", "打印机", "任务与打印机"),
        new ExportFieldOption("user", "用户", "任务与打印机"),
        new ExportFieldOption("machine", "机器名", "任务与打印机"),
        new ExportFieldOption("jobId", "JobId", "任务与打印机", "打印队列任务编号；同一编号可能复用"),
        new ExportFieldOption("source", "来源", "任务与打印机", "队列轮询/事件日志补录等"),
        new ExportFieldOption("isReprint", "是否补打", "任务与打印机"),
        new ExportFieldOption("reprintOf", "关联原任务记录ID", "任务与打印机"),
        new ExportFieldOption("error", "异常说明", "任务与打印机"),
        new ExportFieldOption("notes", "备注", "任务与打印机"),
    };

    public static readonly IReadOnlyList<string> JobLegacyKeys = new[]
    {
        "category", "document", "template", "printer", "user", "jobId", "totalPages", "pagesPrinted",
        "quantity", "quantityConfidence", "quantitySource", "status", "isReprint", "reprintOf",
        "needsReview", "firstSeen", "endedAt", "error", "source", "notes",
    };

    public static readonly IReadOnlyList<string> JobDefaultKeys = new[] { "label", "quantity" };

    public static readonly IReadOnlyList<ExportPreset> JobPresets = new[]
    {
        new ExportPreset("仅标签名称和数量（推荐）", new[] { "label", "quantity" }, "只导出标签名称与登记数量，适合打印核对"),
        new ExportPreset("常用字段", new[] { "label", "document", "category", "quantity", "status", "endedAt" }, "标签、文档、品类、数量、状态与结束时间"),
        new ExportPreset("完整（全部字段）", JobOptions.Select(o => o.Key).ToArray(), "包含 JobId、打印机、用户、页数/份数、异常说明等全部字段"),
    };

    public static readonly IReadOnlyList<ExportFieldOption> EventOptions = new[]
    {
        new ExportFieldOption("time", "事件时间", "事件信息"),
        new ExportFieldOption("document", "文档名", "事件信息"),
        new ExportFieldOption("eventType", "事件类型", "事件信息"),
        new ExportFieldOption("error", "错误描述", "事件信息"),
        new ExportFieldOption("pages", "页数", "事件信息"),
        new ExportFieldOption("printer", "打印机", "事件信息"),
        new ExportFieldOption("jobId", "JobId", "事件信息"),
        new ExportFieldOption("source", "来源", "事件信息"),
        new ExportFieldOption("notes", "备注", "事件信息"),
        new ExportFieldOption("anomaly", "是否异常", "事件信息"),
    };

    public static readonly IReadOnlyList<string> EventLegacyKeys = new[]
    {
        "time", "printer", "document", "jobId", "eventType", "error", "pages", "source", "notes", "anomaly",
    };

    public static readonly IReadOnlyList<string> EventDefaultKeys = new[]
    {
        "time", "document", "eventType", "error", "pages",
    };

    public static readonly IReadOnlyList<ExportPreset> EventPresets = new[]
    {
        new ExportPreset("常用字段（推荐）", EventDefaultKeys, "事件时间、文档、类型、错误描述与页数"),
        new ExportPreset("完整（全部字段）", EventOptions.Select(o => o.Key).ToArray(), "包含打印机、JobId、来源、备注等全部字段"),
    };

    public static readonly IReadOnlyList<ExportFieldOption> LabelOptions = new[]
    {
        new ExportFieldOption("label", "标签/文档名", "标签汇总", "按标签模板/文档名汇总的名称"),
        new ExportFieldOption("quantity", "登记数量", "标签汇总", "该标签/文档在当前范围的登记数量合计"),
        new ExportFieldOption("jobCount", "任务数", "标签汇总"),
        new ExportFieldOption("completed", "完成数", "标签汇总"),
        new ExportFieldOption("abnormal", "异常数", "标签汇总"),
        new ExportFieldOption("totalPages", "总页数", "标签汇总"),
        new ExportFieldOption("lastPrinted", "最近打印时间", "标签汇总"),
    };

    public static readonly IReadOnlyList<string> LabelLegacyKeys = new[]
    {
        "label", "jobCount", "quantity", "totalPages", "completed", "abnormal", "lastPrinted",
    };

    public static readonly IReadOnlyList<string> LabelDefaultKeys = new[] { "label", "quantity" };

    public static readonly IReadOnlyList<ExportPreset> LabelPresets = new[]
    {
        new ExportPreset("仅标签名称和数量（推荐）", new[] { "label", "quantity" }, "只汇总标签名称与登记数量，最简洁"),
        new ExportPreset("常用字段", new[] { "label", "quantity", "jobCount", "completed", "abnormal", "lastPrinted" }, "名称、数量、任务数、完成/异常数与最近时间"),
        new ExportPreset("完整（全部字段）", LabelOptions.Select(o => o.Key).ToArray(), "包含总页数等全部汇总字段"),
    };

    public static readonly IReadOnlyList<ExportFieldOption> CategoryOptions = new[]
    {
        new ExportFieldOption("category", "品类", "品类统计"),
        new ExportFieldOption("quantity", "登记数量", "品类统计"),
        new ExportFieldOption("jobCount", "任务数", "品类统计"),
        new ExportFieldOption("totalPages", "总页数", "品类统计"),
        new ExportFieldOption("completed", "完成数", "品类统计"),
    };

    public static readonly IReadOnlyList<string> CategoryLegacyKeys = new[]
    {
        "category", "jobCount", "quantity", "totalPages", "completed",
    };

    public static readonly IReadOnlyList<string> CategoryDefaultKeys = new[] { "category", "quantity" };

    public static readonly IReadOnlyList<ExportPreset> CategoryPresets = new[]
    {
        new ExportPreset("精简（推荐）", CategoryDefaultKeys, "品类与登记数量"),
        new ExportPreset("完整（全部字段）", CategoryOptions.Select(o => o.Key).ToArray(), "包含任务数、总页数与完成数"),
    };

    public static readonly IReadOnlyList<ExportFieldOption> PrinterOptions = new[]
    {
        new ExportFieldOption("printer", "打印机", "打印机统计"),
        new ExportFieldOption("quantity", "登记数量", "打印机统计"),
        new ExportFieldOption("jobCount", "任务数", "打印机统计"),
        new ExportFieldOption("completed", "完成数", "打印机统计"),
        new ExportFieldOption("cancelled", "取消数", "打印机统计"),
        new ExportFieldOption("failed", "失败数", "打印机统计"),
        new ExportFieldOption("notPrinted", "未打印数", "打印机统计"),
        new ExportFieldOption("partial", "部分打印数", "打印机统计"),
        new ExportFieldOption("pending", "待确认数", "打印机统计"),
    };

    public static readonly IReadOnlyList<string> PrinterLegacyKeys = new[]
    {
        "printer", "jobCount", "quantity", "completed", "cancelled", "failed", "notPrinted", "partial", "pending",
    };

    public static readonly IReadOnlyList<string> PrinterDefaultKeys = new[] { "printer", "quantity" };

    public static readonly IReadOnlyList<ExportPreset> PrinterPresets = new[]
    {
        new ExportPreset("精简（推荐）", PrinterDefaultKeys, "打印机与登记数量"),
        new ExportPreset("完整（全部字段）", PrinterOptions.Select(o => o.Key).ToArray(), "包含任务数、完成/取消/失败等全部状态计数"),
    };

    public static readonly IReadOnlyList<ExportFieldOption> StatisticsSheetOptions = new[]
    {
        new ExportFieldOption(SheetOverview, "概览（统计范围/今日指标）", "工作表"),
        new ExportFieldOption(SheetLabel, "标签/文档汇总", "工作表", "标签名称与登记数量等汇总；可在下方勾选字段"),
        new ExportFieldOption(SheetCategory, "品类统计", "工作表"),
        new ExportFieldOption(SheetPrinter, "打印机统计", "工作表"),
    };

    public static readonly IReadOnlyList<string> StatisticsDefaultSheets = new[] { SheetLabel };
    public static readonly IReadOnlyList<string> StatisticsLegacySheets = new[] { "overview", "category", "printer", "label" };

    public static readonly IReadOnlyList<ExportPreset> StatisticsPresets = new[]
    {
        new ExportPreset("仅标签名称和数量（推荐）", new[] { SheetLabel, "label", "quantity" }, "只导出“标签/文档汇总”工作表，且仅含标签名称与登记数量两列"),
        new ExportPreset("常用统计", new[]
        {
            SheetLabel, "label", "quantity", "jobCount", "completed", "abnormal", "lastPrinted",
            SheetCategory, SheetPrinter,
        }, "标签汇总（常用字段）+ 品类统计 + 打印机统计（不含概览）"),
        new ExportPreset("完整统计（概览+标签+品类+打印机）", StatisticsSheetOptions.Select(o => o.Key)
            .Concat(LabelOptions.Select(o => o.Key)).ToArray(), "包含概览、标签汇总全部字段、品类统计、打印机统计"),
    };

    public static IReadOnlyList<ExportFieldGroup> Groups(IReadOnlyList<ExportFieldOption> options)
    {
        var groups = new List<ExportFieldGroup>();
        foreach (var option in options)
        {
            var group = groups.FirstOrDefault(g => string.Equals(g.Title, option.Group, StringComparison.Ordinal));
            if (group is null)
            {
                group = new ExportFieldGroup(option.Group, new List<ExportFieldOption>());
                groups.Add(group);
            }

            ((List<ExportFieldOption>)group.Options).Add(option);
        }

        return groups;
    }

    /// <summary>
    /// 校验并按 options 顺序返回勾选字段；未知键忽略。requested 为空时返回 fallback（保持旧版完整导出兼容）。
    /// </summary>
    public static IReadOnlyList<string> Resolve(
        IReadOnlyList<ExportFieldOption> options,
        IReadOnlyList<string>? requested,
        IReadOnlyList<string> fallback)
    {
        if (requested is null || requested.Count == 0)
        {
            return fallback;
        }

        var valid = new HashSet<string>(options.Select(o => o.Key), StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in requested)
        {
            if (!string.IsNullOrWhiteSpace(key) && valid.Contains(key))
            {
                selected.Add(key);
            }
        }

        var ordered = options.Where(o => selected.Contains(o.Key)).Select(o => o.Key).ToList();
        return ordered.Count > 0 ? ordered : fallback;
    }

    public static IReadOnlyList<string> Headers(IReadOnlyList<ExportFieldOption> options, IReadOnlyList<string> keys)
    {
        var map = options.ToDictionary(o => o.Key, o => o.Header, StringComparer.OrdinalIgnoreCase);
        return keys.Select(k => map.TryGetValue(k, out var header) ? header : k).ToList();
    }

    public static IReadOnlyList<string> ResolveStatisticsSheets(IReadOnlyList<string>? requested, IReadOnlyList<string> fallback)
    {
        if (requested is null || requested.Count == 0)
        {
            return fallback.Select(k => k.StartsWith(SheetPrefix, StringComparison.OrdinalIgnoreCase) ? k[SheetPrefix.Length..] : k).ToList();
        }

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in requested)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            selected.Add(key.StartsWith(SheetPrefix, StringComparison.OrdinalIgnoreCase) ? key[SheetPrefix.Length..] : key);
        }

        var ordered = new List<string>();
        foreach (var option in StatisticsSheetOptions)
        {
            var shortKey = option.Key[SheetPrefix.Length..];
            if (selected.Contains(shortKey))
            {
                ordered.Add(shortKey);
            }
        }

        return ordered.Count > 0 ? ordered : fallback;
    }

    public static IReadOnlyList<string> StatisticsLabelFields(IReadOnlyList<string>? selectedKeys, IReadOnlyList<string> fallback)
    {
        var keys = (selectedKeys ?? Array.Empty<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k) && !k.StartsWith(SheetPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Resolve(LabelOptions, keys, fallback);
    }
}
