using System.Windows;
using System.Windows.Controls;
using LabelPrintCounter.Core.Export;

namespace LabelPrintCounter.App.Views;

/// <summary>导出字段/工作表选择对话框；选择由调用方保存到设置，下次导出沿用。</summary>
public partial class ExportOptionsWindow : Window
{
    private readonly List<(string Key, CheckBox Box)> _boxes = new();
    private readonly Func<IReadOnlyList<string>, string?>? _validate;
    private readonly string _baseHint;

    public IReadOnlyList<string> SelectedKeys { get; private set; } = Array.Empty<string>();

    public ExportOptionsWindow(
        string title,
        string description,
        IReadOnlyList<ExportFieldOption> options,
        IReadOnlyList<ExportPreset> presets,
        IReadOnlyList<string> initialKeys,
        Func<IReadOnlyList<string>, string?>? validate = null,
        string? hint = null)
    {
        InitializeComponent();
        _validate = validate;
        _baseHint = string.IsNullOrWhiteSpace(hint)
            ? "勾选的数据才会写入导出文件；选择会自动记住，下次导出沿用。主要看标签名称和数量时，保持“仅标签名称和数量（推荐）”即可。"
            : hint;
        TitleText.Text = title;
        DescriptionText.Text = description;
        HintText.Text = _baseHint;
        HintText.ToolTip = _baseHint;

        BuildPresets(presets);
        BuildGroups(options);

        var initial = new HashSet<string>(initialKeys ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var matched = false;
        foreach (var (key, box) in _boxes)
        {
            if (initial.Contains(key))
            {
                box.IsChecked = true;
                matched = true;
            }
        }

        if (!matched && presets.Count > 0)
        {
            ApplyPreset(presets[0].Keys);
        }

        UpdateSelectionHint();
    }

    public static IReadOnlyList<string>? Show(
        Window? owner,
        string title,
        string description,
        IReadOnlyList<ExportFieldOption> options,
        IReadOnlyList<ExportPreset> presets,
        IReadOnlyList<string> initialKeys,
        Func<IReadOnlyList<string>, string?>? validate = null,
        string? hint = null)
    {
        var window = new ExportOptionsWindow(title, description, options, presets, initialKeys, validate, hint)
        {
            WindowStartupLocation = owner is { IsVisible: true, IsLoaded: true }
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
        };
        if (owner is { IsVisible: true, IsLoaded: true })
        {
            window.Owner = owner;
        }

        return window.ShowDialog() == true ? window.SelectedKeys : null;
    }

    private void BuildPresets(IReadOnlyList<ExportPreset> presets)
    {
        foreach (var preset in presets)
        {
            var button = new Button
            {
                Content = preset.Name,
                Style = (Style)FindResource("SecondaryButton"),
                Margin = new Thickness(0, 0, 8, 6),
                ToolTip = string.IsNullOrWhiteSpace(preset.Description) ? preset.Name : preset.Description,
                Tag = preset,
            };
            button.Click += (_, _) =>
            {
                if (button.Tag is ExportPreset selected)
                {
                    ApplyPreset(selected.Keys);
                }
            };
            PresetPanel.Children.Add(button);
        }
    }

    private void BuildGroups(IReadOnlyList<ExportFieldOption> options)
    {
        foreach (var group in ExportFieldCatalog.Groups(options))
        {
            var title = new TextBlock
            {
                Text = group.Title,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 6),
            };
            GroupsPanel.Children.Add(title);

            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var option in group.Options)
            {
                var box = new CheckBox
                {
                    Content = option.Header,
                    Tag = option.Key,
                    Margin = new Thickness(0, 0, 18, 8),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = string.IsNullOrWhiteSpace(option.Hint) ? option.Header : option.Hint,
                };
                box.Checked += (_, _) => UpdateSelectionHint();
                box.Unchecked += (_, _) => UpdateSelectionHint();
                _boxes.Add((option.Key, box));
                wrap.Children.Add(box);
            }

            GroupsPanel.Children.Add(wrap);
        }
    }

    private void ApplyPreset(IReadOnlyList<string> keys)
    {
        var selected = new HashSet<string>(keys ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, box) in _boxes)
        {
            box.IsChecked = selected.Contains(key);
        }

        UpdateSelectionHint();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _boxes)
        {
            box.IsChecked = true;
        }

        UpdateSelectionHint();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _boxes)
        {
            box.IsChecked = false;
        }

        UpdateSelectionHint();
    }

    private void UpdateSelectionHint()
    {
        var count = _boxes.Count(pair => pair.Box.IsChecked == true);
        HintText.Text = $"{_baseHint}  当前已选 {count} 项。";
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var selected = _boxes
            .Where(pair => pair.Box.IsChecked == true)
            .Select(pair => pair.Key)
            .ToList();
        if (selected.Count == 0)
        {
            ViewMessage.Show(this, "请至少勾选一项要导出的数据。", "导出设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var error = _validate?.Invoke(selected);
        if (!string.IsNullOrWhiteSpace(error))
        {
            ViewMessage.Show(this, error, "导出设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedKeys = selected;
        DialogResult = true;
    }
}
