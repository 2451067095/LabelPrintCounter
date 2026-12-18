using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.Core.Engine;

/// <summary>基于文档名“包含关键词”的默认品类识别器。</summary>
public sealed class KeywordCategoryClassifier : ICategoryClassifier
{
    public CategoryClassification Classify(
        string? documentName,
        IReadOnlyList<CategoryRule> rules,
        string defaultCategory)
    {
        var doc = documentName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(doc) || rules.Count == 0)
        {
            return new CategoryClassification(defaultCategory, false, null);
        }

        foreach (var rule in rules
                     .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Keyword) && !string.IsNullOrWhiteSpace(r.Category))
                     .OrderBy(r => r.Priority)
                     .ThenBy(r => r.Id))
        {
            if (doc.Contains(rule.Keyword.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new CategoryClassification(rule.Category.Trim(), true, rule.Id);
            }
        }

        return new CategoryClassification(defaultCategory, false, null);
    }
}
