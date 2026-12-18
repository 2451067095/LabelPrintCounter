using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Services;

/// <summary>把核心引擎的通知转成 UI 事件；托盘和窗口订阅该事件。</summary>
public sealed class UiNotifier : INotifier
{
    public event Action<NotificationMessage>? NotificationReceived;

    public Task NotifyAsync(NotificationMessage message, CancellationToken cancellationToken)
    {
        NotificationReceived?.Invoke(message);
        return Task.CompletedTask;
    }
}
