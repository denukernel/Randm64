using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Sm64DecompLevelViewer;

internal sealed class SequencerEffectDialog : Window
{
    private readonly StackPanel _fields = new();
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };

    internal SequencerEffectDialog(Window owner, string title, string description)
    {
        if (owner.IsVisible) Owner = owner;
        Title = title;
        Width = 440;
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(45, 45, 48));
        Foreground = Brushes.White;

        var content = new DockPanel { Margin = new Thickness(16) };
        var instructions = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(instructions, Dock.Top);
        DockPanel.SetDock(_actions, Dock.Bottom);
        content.Children.Add(instructions);
        content.Children.Add(_actions);
        content.Children.Add(new ScrollViewer { Content = _fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = content;
    }

    internal ComboBox AddChoice(string label, string[] choices, int index = 0) =>
        AddField(label, new ComboBox { ItemsSource = choices, SelectedIndex = index, Foreground = Brushes.Black });

    internal CheckBox AddToggle(string label, bool enabled)
    {
        var input = new CheckBox { Content = label, IsChecked = enabled, Foreground = Brushes.White,
            Margin = new Thickness(0, 5, 0, 0) };
        _fields.Children.Add(input);
        return input;
    }

    internal Slider AddAmount(string label, int min, int max, int value, string units = "")
    {
        var input = new Slider { Minimum = min, Maximum = max, Value = value,
            IsSnapToTickEnabled = true, TickFrequency = 1, AutoToolTipPlacement = System.Windows.Controls.Primitives.AutoToolTipPlacement.TopLeft };
        AutomationProperties.SetName(input, label);
        var amount = new TextBlock { MinWidth = 68, TextAlignment = TextAlignment.Right };
        amount.SetBinding(TextBlock.TextProperty, new Binding(nameof(Slider.Value))
            { Source = input, StringFormat = "{0:0}" + units });
        var row = new DockPanel();
        DockPanel.SetDock(amount, Dock.Right);
        row.Children.Add(amount);
        row.Children.Add(input);
        AddField(label, row);
        return input;
    }

    internal TextBox AddText(string label, string text) =>
        AddField(label, new TextBox { Text = text, Foreground = Brushes.Black });

    internal T AddField<T>(string label, T input) where T : FrameworkElement
    {
        if (label.Length > 0)
        {
            AutomationProperties.SetName(input, label);
            _fields.Children.Add(new Label { Content = label, Target = input, Foreground = Brushes.White,
                Padding = new Thickness(0, 6, 0, 3) });
        }
        _fields.Children.Add(input);
        return input;
    }

    internal Button AddButton(string text, Action? click = null)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(6, 0, 0, 0), Foreground = Brushes.Black };
        if (click != null) button.Click += (_, _) => click();
        _actions.Children.Add(button);
        return button;
    }

    internal Button AddApplyAndCancel()
    {
        var apply = AddButton("Apply", () => DialogResult = true);
        apply.IsDefault = true;
        AddButton("Cancel", () => DialogResult = false).IsCancel = true;
        return apply;
    }
}
