using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BetterHardwareStats.Core.Output;
using VRCOSC.App.SDK.Modules.Attributes.Settings;
using SdkModule = VRCOSC.App.SDK.Modules.Module;

namespace BetterHardwareStats.Module;

// Lists remembered GPUs: editable name, copyable ID, the detected GPU it reads, and delete.
public sealed class RememberedGpusView : UserControl
{
    private const string NotMapped = "";
    private readonly BetterHardwareStatsModule _module;
    private readonly StackPanel _list = new();
    private bool _rebuilding;

    public RememberedGpusView(SdkModule module, ModuleSetting setting)
    {
        _module = (BetterHardwareStatsModule)module;
        var add = new Button
        {
            Content = "Add GPU",
            ToolTip = "Add an entry, then choose which detected GPU it reads.",
            Padding = new Thickness(12, 4, 12, 4),
            MinHeight = 30,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        add.Click += (_, _) => _module.AddRememberedGpu(null);
        Content = new StackPanel
        {
            MinWidth = 300,
            MaxWidth = 460,
            Margin = new Thickness(0, 4, 0, 4),
            ToolTip = setting.Description,
            Children = { _list, add },
        };
        Loaded += (_, _) => { _module.RememberedGpusChanged += QueueRebuild; Rebuild(); };
        Unloaded += (_, _) => _module.RememberedGpusChanged -= QueueRebuild;
    }

    // Changes come from this view's own handlers: rebuild after they return, not inside them.
    private void QueueRebuild() => Dispatcher.InvokeAsync(Rebuild);

    private void Rebuild()
    {
        // Clearing can commit a focused name box, which changes the list again: rebuild once more afterwards.
        if (!Dispatcher.CheckAccess() || _rebuilding) { Dispatcher.InvokeAsync(Rebuild); return; }
        _rebuilding = true;
        try { RebuildRows(); }
        finally { _rebuilding = false; }
    }

    private void RebuildRows()
    {
        _list.Children.Clear();
        var gpus = _module.RememberedGpuList;
        var labels = _module.RememberedGpuLabels;
        if (gpus.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = "No GPUs remembered yet. They are added automatically when two or more GPUs are present.",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                Margin = new Thickness(0, 0, 0, 6),
            });
        }
        foreach (var gpu in gpus) _list.Children.Add(Row(gpu, labels.GetValueOrDefault(gpu.Id, gpu.BaseName)));
    }

    private UIElement Row(RememberedGpu gpu, string label)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < 3; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Heading: the exact name its ChatBox variables use ("<label> Usage (%)" and so on).
        var heading = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumnSpan(heading, 2);
        grid.Children.Add(heading);

        // Name: empty goes back to the detected name.
        var name = new TextBox
        {
            Text = gpu.CustomName ?? "",
            MinHeight = 28,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = $"Custom name. Leave empty to use the detected name ({gpu.ShortDetectedName ?? RememberedGpu.UnnamedGpu}).",
        };
        var placeholder = new TextBlock
        {
            Text = gpu.ShortDetectedName ?? RememberedGpu.UnnamedGpu,
            Opacity = 0.5,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = string.IsNullOrEmpty(name.Text) ? Visibility.Visible : Visibility.Collapsed,
        };
        name.TextChanged += (_, _) => placeholder.Visibility = string.IsNullOrEmpty(name.Text) ? Visibility.Visible : Visibility.Collapsed;
        void CommitName()
        {
            var value = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text; // Exactly as entered.
            if (value != gpu.CustomName) _module.RenameRememberedGpu(gpu.Id, value);
        }
        name.LostKeyboardFocus += (_, _) => CommitName();
        name.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitName(); e.Handled = true; }
            if (e.Key == Key.Escape) { name.Text = gpu.CustomName ?? ""; e.Handled = true; }
        };
        var nameCell = new Grid { Children = { name, placeholder } };
        Grid.SetRow(nameCell, 1);
        grid.Children.Add(nameCell);

        var delete = new Button { Content = "Delete", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Forget this GPU and remove its variables from every clip." };
        delete.Click += (_, _) =>
        {
            var text = $"Delete \"{label}\"?\n\nIts ChatBox variables are removed from every clip that uses them. This cannot be undone.";
            const string caption = "Delete remembered GPU";
            var answer = Window.GetWindow(this) is { } owner
                ? MessageBox.Show(owner, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(text, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) _module.RemoveRememberedGpu(gpu.Id);
        };
        Grid.SetRow(delete, 1);
        Grid.SetColumn(delete, 1);
        grid.Children.Add(delete);

        // Mapping: which detected GPU this entry reads.
        var choices = new List<BetterHardwareStatsModule.SourceOption> { new("Not mapped", NotMapped) };
        var present = _module.PresentGpuList;
        var detectedLabels = RememberedGpus.Labels(present.Select(p => new RememberedGpu(p.StableKey, p.StableKey, p.Name, null)).ToList());
        choices.AddRange(present.Select(p => new BetterHardwareStatsModule.SourceOption(detectedLabels[p.StableKey], p.StableKey)));
        if (gpu.StableKey is { } key && choices.All(c => c.Value != key))
            choices.Add(new($"{gpu.ShortDetectedName ?? RememberedGpu.UnnamedGpu} (not detected)", key));
        var map = new ComboBox
        {
            ItemsSource = choices,
            DisplayMemberPath = nameof(BetterHardwareStatsModule.SourceOption.Title),
            SelectedValuePath = nameof(BetterHardwareStatsModule.SourceOption.Value),
            SelectedValue = gpu.StableKey ?? NotMapped,
            Margin = new Thickness(0, 4, 0, 0),
            MinHeight = 28,
            ToolTip = "The detected GPU this entry reads. Mapping a GPU here unmaps it from any other entry.",
        };
        map.SelectionChanged += (_, _) =>
        {
            if (map.SelectedValue is not string selected) return;
            var target = selected == NotMapped ? null : selected;
            if (target != gpu.StableKey) _module.RemapRememberedGpu(gpu.Id, target);
        };
        Grid.SetRow(map, 2);
        Grid.SetColumnSpan(map, 2);
        grid.Children.Add(map);
        return grid;
    }
}
