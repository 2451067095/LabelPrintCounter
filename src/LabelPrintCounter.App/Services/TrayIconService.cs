using System.Drawing;
using LabelPrintCounter.Core.Models;
using Forms = System.Windows.Forms;

namespace LabelPrintCounter.App.Services;

/// <summary>系统托盘图标、菜单和通知气泡。</summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Icon _icon;
    private readonly Forms.ToolStripMenuItem _pauseItem;

    public TrayIconService(Action showWindow, Action togglePause, Action exit, Func<bool> isPaused)
    {
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/app.ico"));
        if (resource is null)
        {
            throw new InvalidOperationException("找不到托盘图标资源。");
        }

        using var stream = resource.Stream;
        _icon = new Icon(stream, new Size(32, 32));
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon,
            Text = "标签打印记数（单击打开）",
            Visible = true,
        };
        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add("打开主界面", null, (_, _) => showWindow());
        _pauseItem = new Forms.ToolStripMenuItem("暂停监控", null, (_, _) => togglePause());
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => exit());
        _menu.Opening += (_, _) => _pauseItem.Text = isPaused() ? "继续监控" : "暂停监控";
        _notifyIcon.ContextMenuStrip = _menu;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                showWindow();
            }
        };
    }

    public void ShowBalloon(NotificationMessage message)
    {
        var icon = message.Severity switch
        {
            NotificationSeverity.Error => Forms.ToolTipIcon.Error,
            NotificationSeverity.Warning => Forms.ToolTipIcon.Warning,
            _ => Forms.ToolTipIcon.Info,
        };
        _notifyIcon.ShowBalloonTip(
            6000,
            Truncate(message.Title, 63),
            Truncate(message.Message, 250),
            icon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
