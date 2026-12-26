using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>Small helpers the blocks' settings panels build their controls with. UI thread.</summary>
internal static class Ui
{
    /// <summary>A block's settings panel: a title, then the rest stacked below it. Sits under the game's own settings
    /// on the Control page, which scrolls it.</summary>
    public static StackPanel Page(string title)
    {
        var page = new StackPanel { Spacing = 10, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        page.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Margin = new Thickness(0, 0, 0, 4) });
        page.Children.Add(Text(title.ToUpperInvariant(), 18, FontWeight.Bold));
        return page;
    }

    /// <summary>One drone on one line: "Welder A   Welding Light Armor Block on Base - 40%   cargo 40%   fuel 78%".</summary>
    public static string Line(DroneStatus d) =>
        $"{Short(d.GridName, 24)}   {Short(d.Line, 90)}   cargo {d.CargoPercent:0}%{Fuel(d.FuelPercent, "   fuel ")}";

    private static string Fuel(double percent, string label) => double.IsNaN(percent) ? "" : $"{label}{percent:0}%";

    private static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 3)] + "...";

    public static TextBlock Text(string text, double size, FontWeight weight = FontWeight.Normal, bool wrap = false, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = Brushes.White,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = margin ?? default,
    };

    /// <summary>An option button. Its label is plain text: the game's style for these shows the content as text, so a
    /// TextBlock there reads "Avalonia.Controls.TextBlock" (seen in game).</summary>
    public static RadioButton Radio(string group, string label, bool isChecked) =>
        new() { GroupName = group, Content = label, IsChecked = isChecked, FontSize = 14, Foreground = Brushes.White };

    /// <summary>An option button in a frame that lights up while it is the one picked: the game's style doesn't make that
    /// plain enough by itself (seen in game).</summary>
    public static Border Highlighted(RadioButton rb)
    {
        var box = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), BorderThickness = new Thickness(1), Child = rb };
        void Show()
        {
            bool on = rb.IsChecked == true;
            box.Background = on ? new SolidColorBrush(Color.FromArgb(70, 64, 192, 255)) : Brushes.Transparent;
            box.BorderBrush = on ? new SolidColorBrush(Color.FromRgb(64, 192, 255)) : Brushes.Transparent;
            rb.FontWeight = on ? FontWeight.Bold : FontWeight.Normal;
        }
        rb.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleButton.IsCheckedProperty)
                Show();
        };
        Show();
        return box;
    }

    /// <summary>A tick box, labelled with plain text like <see cref="Radio"/>.</summary>
    public static CheckBox Check(string label, bool isChecked) =>
        new() { Content = label, IsChecked = isChecked, FontSize = 14, Foreground = Brushes.White };

    public static TextBlock Section(string title) => Text(title.ToUpperInvariant(), 13, FontWeight.Bold, margin: new Thickness(0, 10, 0, 0));

    public static StackPanel Row(Control a, Control b)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        row.Children.Add(a);
        row.Children.Add(b);
        return row;
    }

    public static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.AddRange(buttons);
        return row;
    }

    public static Slider Slider(double min, double max, double value) =>
        new() { Minimum = min, Maximum = max, Value = value, Width = 320, VerticalAlignment = VerticalAlignment.Center };

    /// <param name="feature">The feature the click runs under, so an error in it can't reach the game.</param>
    public static Button Button(string label, Feature feature, Action onClick)
    {
        var b = new Button { Content = Text(label, 15, FontWeight.SemiBold), Padding = new Thickness(18, 8), MinWidth = 150 };
        b.Click += (_, _) => feature.Run(onClick);
        return b;
    }

    public static double Snap(double v, double step) => Math.Round(v / step) * step;
}
