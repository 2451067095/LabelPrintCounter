using System.Windows;

namespace LabelPrintCounter.App.Views;

internal static class ViewMessage
{
    internal static MessageBoxResult Show(Window? owner, string text, string title,
        MessageBoxButton buttons, MessageBoxImage image) =>
        owner is { IsVisible: true, IsLoaded: true }
            ? MessageBox.Show(owner, text, title, buttons, image)
            : MessageBox.Show(text, title, buttons, image);
}