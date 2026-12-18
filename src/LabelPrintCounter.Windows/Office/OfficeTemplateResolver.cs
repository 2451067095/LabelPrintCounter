using LabelPrintCounter.Core.Abstractions;

namespace LabelPrintCounter.Windows.Office;

/// <summary>基于 OfficeContextTracker 采样历史的模板解析器；不执行 COM 调用。</summary>
public sealed class OfficeTemplateResolver : ILabelTemplateResolver
{
    private readonly OfficeContextTracker _tracker;

    public OfficeTemplateResolver(OfficeContextTracker tracker)
    {
        _tracker = tracker;
    }

    public Task<string?> ResolveAsync(JobTemplateResolutionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var templateName = OfficeTemplateMatcher.ResolveTemplateName(request, _tracker.GetSnapshots());
        return Task.FromResult(templateName);
    }

    public Task<JobTemplateResolution?> ResolveDetailedAsync(
        JobTemplateResolutionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolution = OfficeTemplateMatcher.Resolve(request, _tracker.GetSnapshots());
        return Task.FromResult(resolution);
    }
}
