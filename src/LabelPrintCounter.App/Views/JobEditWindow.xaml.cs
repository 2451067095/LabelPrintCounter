using System.Windows;
using LabelPrintCounter.App.Services;
using LabelPrintCounter.App.ViewModels;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Views;

public partial class JobEditWindow : Window
{
    private readonly AppServices _services;
    private readonly PrintJobRecord _record;

    public JobEditWindow(PrintJobRecord record, AppServices services)
    {
        _services = services;
        _record = record;
        InitializeComponent();

        var terminalStates = new[]
        {
            JobLifecycleState.Completed,
            JobLifecycleState.CompletedAfterRecovery,
            JobLifecycleState.Cancelled,
            JobLifecycleState.PartiallyPrinted,
            JobLifecycleState.Failed,
            JobLifecycleState.NotPrinted,
            JobLifecycleState.PendingConfirmation,
        };
        var choices = new List<StatusChoice>();
        if (!terminalStates.Contains(record.Status))
        {
            choices.Add(new StatusChoice { Value = record.Status, Label = DisplayText.State(record.Status) });
        }

        choices.AddRange(terminalStates.Select(state => new StatusChoice
        {
            Value = state,
            Label = DisplayText.State(state),
        }));
        StatusCombo.ItemsSource = choices;
        StatusCombo.SelectedItem = choices.FirstOrDefault(choice => choice.Value == record.Status) ?? choices[0];
        StatusCombo.IsEnabled = record.IsTerminal;

        CategoryBox.Text = record.Category;
        TemplateNameBox.Text = record.TemplateName;
        QuantityBox.Text = record.RegisteredQuantity.ToString();
        ConfirmQuantityCheck.IsChecked = record.QuantityConfidence != QuantityConfidence.Confirmed || record.NeedsReview;
        ErrorBox.Text = record.ErrorMessage;
        NotesBox.Text = record.Notes;
        OperatorBox.Text = Environment.UserName;

        var started = DateTime.SpecifyKind(record.FirstSeenUtc, DateTimeKind.Utc).ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss");
        var ended = record.EndedAtUtc.HasValue
            ? DateTime.SpecifyKind(record.EndedAtUtc.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "—";
        var templateText = string.IsNullOrWhiteSpace(record.TemplateName) ? "（未识别）" : record.TemplateName;
        SummaryText.Text =
            $"标签模板：{templateText}　文档：{DisplayDocument(record.DocumentName)}\n" +
            $"打印机：{record.PrinterName}　JobId：{record.JobId}\n" +
            $"用户：{(string.IsNullOrWhiteSpace(record.UserName) ? "—" : record.UserName)}　开始：{started}　结束：{ended}\n" +
            $"当前状态：{DisplayText.State(record.Status)}　总页数：{record.TotalPages}　已打印页数：{record.PagesPrintedPeak}\n" +
            $"当前登记：{record.RegisteredQuantity}（{DisplayText.QuantityConfidenceLabel(record.QuantityConfidence)}，" +
            $"{DisplayText.QuantitySourceLabel(record.QuantitySource)}）　品类来源：{DisplayText.CategorySourceLabel(record.CategorySource)}";
    }

    private static string DisplayDocument(string documentName) =>
        string.IsNullOrWhiteSpace(documentName) ? "（未命名文档）" : documentName;

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var category = CategoryBox.Text.Trim();
        if (category.Length == 0)
        {
            MessageBox.Show(this, "品类不能为空。", "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
            CategoryBox.Focus();
            return;
        }

        if (!int.TryParse(QuantityBox.Text.Trim(), out var quantity) || quantity < 0)
        {
            MessageBox.Show(this, "登记数量必须是不小于 0 的整数。", "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
            QuantityBox.Focus();
            return;
        }

        var operatorName = OperatorBox.Text.Trim();
        if (operatorName.Length == 0)
        {
            MessageBox.Show(this, "修改人不能为空。", "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
            OperatorBox.Focus();
            return;
        }

        var selectedState = (StatusCombo.SelectedItem as StatusChoice)?.Value;
        if (!selectedState.HasValue || !JobStateMachine.IsTerminal(selectedState.Value))
        {
            MessageBox.Show(this, "只能把任务状态改为已结束状态（完成、取消、失败、未打印、部分打印、待确认）。",
                "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirmQuantity = ConfirmQuantityCheck.IsChecked == true;
        var templateName = TemplateNameBox.Text.Trim();
        var errorText = ErrorBox.Text.Trim();
        var notes = NotesBox.Text.Trim();

        try
        {
            var current = await _services.Jobs.GetByIdAsync(_record.Id, CancellationToken.None);
            if (current is null || !current.IsTerminal)
            {
                MessageBox.Show(this, "该任务已不存在或仍在进行中，无法保存修正。", "标签打印记数",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
                return;
            }

            var now = DateTime.UtcNow;
            var audits = new List<AuditLogRecord>();

            if (!string.Equals(current.Category, category, StringComparison.Ordinal))
            {
                AddAudit(audits, current, "品类", current.Category, category, operatorName, now);
                current.Category = category;
                current.CategorySource = CategorySource.Manual;
            }

            if (current.Status != selectedState.Value)
            {
                AddAudit(audits, current, "任务状态", DisplayText.State(current.Status),
                    DisplayText.State(selectedState.Value), operatorName, now);
                current.Status = selectedState.Value;
                current.IsTerminal = true;
                current.EndedAtUtc ??= now;
                current.DisappearedAtUtc ??= now;
            }

            if (!string.Equals(current.TemplateName, templateName, StringComparison.Ordinal))
            {
                AddAudit(audits, current, "标签模板", current.TemplateName, templateName, operatorName, now);
                current.TemplateName = templateName;
            }

            var quantityChanged = current.RegisteredQuantity != quantity;
            if (quantityChanged || confirmQuantity)
            {
                if (quantityChanged)
                {
                    AddAudit(audits, current, "登记数量", current.RegisteredQuantity.ToString(), quantity.ToString(),
                        operatorName, now);
                    current.RegisteredQuantity = quantity;
                }

                if (confirmQuantity)
                {
                    var oldConfidence = current.QuantityConfidence;
                    var oldNeedsReview = current.NeedsReview;
                    current.QuantitySource = QuantitySource.Manual;
                    current.QuantityConfidence = QuantityConfidence.Confirmed;
                    current.NeedsReview = false;
                    if (oldConfidence != QuantityConfidence.Confirmed)
                    {
                        AddAudit(audits, current, "数量确认",
                            DisplayText.QuantityConfidenceLabel(oldConfidence),
                            DisplayText.QuantityConfidenceLabel(QuantityConfidence.Confirmed), operatorName, now);
                    }

                    if (oldNeedsReview)
                    {
                        AddAudit(audits, current, "需人工确认", "是", "否", operatorName, now);
                    }
                }
                else if (quantityChanged)
                {
                    var oldConfidence = current.QuantityConfidence;
                    var oldNeedsReview = current.NeedsReview;
                    current.QuantitySource = QuantitySource.Manual;
                    current.QuantityConfidence = QuantityConfidence.Estimated;
                    current.NeedsReview = true;
                    if (oldConfidence != QuantityConfidence.Estimated)
                    {
                        AddAudit(audits, current, "数量确认",
                            DisplayText.QuantityConfidenceLabel(oldConfidence),
                            DisplayText.QuantityConfidenceLabel(QuantityConfidence.Estimated), operatorName, now);
                    }

                    if (!oldNeedsReview)
                    {
                        AddAudit(audits, current, "需人工确认", "否", "是", operatorName, now);
                    }
                }
            }

            if (!string.Equals(current.ErrorMessage, errorText, StringComparison.Ordinal))
            {
                AddAudit(audits, current, "异常原因/说明", current.ErrorMessage, errorText, operatorName, now);
                current.ErrorMessage = errorText;
            }

            if (!string.Equals(current.Notes, notes, StringComparison.Ordinal))
            {
                AddAudit(audits, current, "备注", current.Notes, notes, operatorName, now);
                current.Notes = notes;
            }

            if (audits.Count == 0)
            {
                MessageBox.Show(this, "没有修改任何内容。", "标签打印记数", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            current.LastUpdatedUtc = now;
            await _services.Jobs.UpdateAsync(current, CancellationToken.None);
            await _services.Audit.AddRangeAsync(audits, CancellationToken.None);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Logger.Error("保存手工修正失败", ex);
            MessageBox.Show(this, "保存失败：" + ex.Message, "标签打印记数",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void AddAudit(
        List<AuditLogRecord> audits,
        PrintJobRecord job,
        string field,
        string oldValue,
        string newValue,
        string operatorName,
        DateTime now)
    {
        audits.Add(new AuditLogRecord
        {
            JobDbId = job.Id,
            JobKey = job.JobKey,
            Action = "手工修正",
            FieldName = field,
            OldValue = oldValue ?? string.Empty,
            NewValue = newValue ?? string.Empty,
            OperatorName = operatorName,
            OperatedAtUtc = now,
            Notes = "通过“修正/确认”对话框",
        });
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
