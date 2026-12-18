namespace LabelPrintCounter.App.Views;

public interface IRefreshableView
{
    /// <summary>切换到该页面时调用。</summary>
    Task ActivateAsync();

    /// <summary>刷新按钮或实时轮询定时器调用。</summary>
    Task RefreshAsync();
}
