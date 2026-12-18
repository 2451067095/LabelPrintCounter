using System.Windows;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class AuditWindow : Window
{
    private readonly PrintJobRecord _record;
    private readonly AppServices _services;
    private List<AuditRow> _auditRows = new();
    private List<AuditEventRow> _eventRows = new();

    public AuditWindow(PrintJobRecord record, AppServices services)
    {
        _record = record;
        _services = services;
        InitializeComponent();
        SummaryText.Text =
            $"文档：{(string.IsNullOrWhiteSpace(record.DocumentName) ? "（未命名文档）" : record.DocumentName)}　" +
            $"打印机：{record.PrinterName}　JobId：{record.JobId}　状态：{DisplayText.State(record.Status)}　" +
            $"登记数量：{record.RegisteredQuantity}（{DisplayText.QuantityConfidenceLabel(record.QuantityConfidence)}）";
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var audits = await _services.Audit.GetByJobAsync(_record.Id, CancellationToken.None);
            var events = await _services.Events.GetByJobAsync(_record.Id, CancellationToken.None);
            _auditRows = audits.Select(audit => new AuditRow(audit)).ToList();
            _eventRows = events.Select(evt => new AuditEventRow(evt)).ToList();
            AuditPager.Configure(_auditRows.Count, resetPage: true);
            RenderAuditPage();
            EventsPager.Configure(_eventRows.Count, resetPage: true);
            RenderEventPage();
            StatusText.Text = $"手工修改记录 {audits.Count} 条，任务事件 {events.Count} 条。";
        }
        catch (Exception ex)
        {
            _services.Logger.Error("加载修改记录失败", ex);
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    private void RenderAuditPage()
    {
        AuditGrid.ItemsSource = AuditPager.Slice(_auditRows);
    }

    private void RenderEventPage()
    {
        EventsGrid.ItemsSource = EventsPager.Slice(_eventRows);
    }

    private void AuditPager_PageChanged(object? sender, EventArgs e)
    {
        RenderAuditPage();
    }

    private void EventsPager_PageChanged(object? sender, EventArgs e)
    {
        RenderEventPage();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
