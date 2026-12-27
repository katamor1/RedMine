global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Media;
global using static Planning.Desktop.View;
global using static Planning.Desktop.Labels;
global using static Planning.Examples.Samples;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Globalization;
using Path = System.Windows.Shapes.Path;

namespace Planning.Desktop;

internal static class View
{
    internal const string Ink = "#162F40", Muted = "#586E7D", Line = "#DFE7EC", CanvasColor = "#F4F7F9",
        Teal = "#007A71", Wash = "#E5F5F1", White = "#FFFFFF", Coral = "#BE4438",
        Rose = "#FDECEA", Ochre = "#975610", Sand = "#FFF2D9", Blue = "#375EAA", Sky = "#EAF0FC";
    private static readonly Dictionary<string, Brush> BrushesByName = [];
    internal static Brush ColorOf(string hex)
    {
        if (BrushesByName.TryGetValue(hex, out var brush)) return brush;
        brush = (Brush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return BrushesByName[hex] = brush;
    }

    internal static T Id<T>(T control, string key) where T : FrameworkElement
    {
        AutomationProperties.SetAutomationId(control, key);
        return control;
    }

    internal static T Pad<T>(T element, double l = 0, double t = 0, double r = 0, double b = 0) where T : FrameworkElement
    {
        element.Margin = new(l, t, r, b);
        return element;
    }
    internal static TextBlock Txt(string text, double size = 14, string color = Ink, bool bold = false, bool wrap = false) =>
        new()
        {
            Text = text,
            FontSize = size,
            Foreground = ColorOf(color),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap
        };

    internal static TextBlock Center(string value, double size = 13, string fg = Muted, bool bold = false)
    {
        var t = Txt(value, size, fg, bold); t.TextAlignment = TextAlignment.Center; return t;
    }
    internal static string DateText(DateOnly? d) => d?.ToString("M/d", CultureInfo.InvariantCulture) ?? "—";
    internal static string H(decimal? n) => n is decimal x ? $"{x:0.##}h" : "—";
    internal static Border Box(UIElement? child = null, string color = White, int corner = 10,
        int x = 0, int y = 0, string? outline = null) => new()
        {
            Child = child,
            Background = ColorOf(color),
            CornerRadius = new(corner),
            Padding = new(x, y, x, y),
            BorderThickness = new(outline == null ? 0 : 1),
            BorderBrush = ColorOf(outline ?? color)
        };
    internal static Border Card(UIElement content, int x = 20, int y = 18) => Box(content, White, 11, x, y, Line);
    internal static Border Rule() => new() { Height = 1, Background = ColorOf(Line) };
    internal static Border Dot(string color, double width = 8) => new()
    {
        Width = width,
        Height = width,
        Background = ColorOf(color),
        CornerRadius = new(99),
        VerticalAlignment = VerticalAlignment.Center
    };
    internal static Border Chip(string text, string color = Teal, string fill = Wash)
    {
        var badge = Box(Txt(text, 12, color, true), fill, 5, 9, 4);
        badge.VerticalAlignment = VerticalAlignment.Center;
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        return badge;
    }
    internal static StackPanel Col(params UIElement[] parts) => Stack(Orientation.Vertical, parts);
    internal static StackPanel Flow(params UIElement[] parts) => Stack(Orientation.Horizontal, parts);
    private static StackPanel Stack(Orientation axis, UIElement[] parts)
    {
        var stack = new StackPanel { Orientation = axis };
        foreach (var item in parts) stack.Children.Add(item);
        return stack;
    }

    internal static Grid Row(string sizes, params UIElement[] parts)
    {
        var grid = new Grid();
        foreach (var s in sizes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var length = s == "auto" ? GridLength.Auto : s.EndsWith('*') ?
                new GridLength(s.Length == 1 ? 1 : double.Parse(s[..^1], CultureInfo.InvariantCulture), GridUnitType.Star) :
                new GridLength(double.Parse(s, CultureInfo.InvariantCulture));
            grid.ColumnDefinitions.Add(new() { Width = length });
        }
        for (int i = 0; i < parts.Length; i++) Put(grid, parts[i], i);
        return grid;
    }
    internal static void Put(Grid g, UIElement item, int column, int span = 1)
    {
        Grid.SetColumn(item, column); Grid.SetColumnSpan(item, span); g.Children.Add(item);
    }

    internal static Button Press(UIElement content, Action click, string bg = White, string? stroke = null, int px = 0, int py = 0, int corner = 6)
    {
        var btn = new Button
        {
            Content = content,
            Tag = new CornerRadius(corner),
            Background = ColorOf(bg),
            BorderBrush = ColorOf(stroke ?? bg),
            BorderThickness = new(stroke == null ? 0 : 1),
            Padding = new(px, py, px, py),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        btn.Click += (_, _) => click();
        return btn;
    }
    internal static Button Btn(string caption, Action click, bool primary = false, string? icon = null)
    {
        var color = primary ? White : Ink;
        var label = Txt(caption, 13, color, true);
        var content = icon == null ? (UIElement)label : Flow(Pad(Icon(icon, color, 15), r: 8), label);
        var btn = Press(content, click, primary ? Teal : White, primary ? null : "#CFDBE2", 14, 8);
        btn.HorizontalContentAlignment = HorizontalAlignment.Center;
        btn.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(btn, caption);
        return btn;
    }
    internal static Button ActionText(string caption, Action click)
    {
        var btn = Press(Txt(caption, 13, Teal, true), click, "Transparent", null, 5, 5);
        btn.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(btn, caption);
        return btn;
    }
    internal static ComboBox Choice(IEnumerable<string> values, int selected, Action<int> change)
    {
        var cb = new ComboBox { ItemsSource = values.ToArray(), SelectedIndex = selected, FontSize = 13 };
        cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) change(cb.SelectedIndex); };
        return cb;
    }
    internal static TextBox Input(string text, double width = 96) =>
        new() { Text = text, Width = width, FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };

    internal static FrameworkElement Icon(string key, string color = Ink, double side = 18)
    {
        var path = key switch
        {
            "overview" => "M3 3H10V10H3Z M14 3H21V10H14Z M3 14H10V21H3Z M14 14H21V21H14Z",
            "bars" => "M3 3V21H22 M7 6H14 M10 11H20 M7 16H16",
            "people" => "M14 8A4 4 0 1 1 6 8A4 4 0 0 1 14 8 M2 21V19Q2 15 10 15T18 19V21 M17 5Q22 8 17 11 M20 15Q23 16 23 20",
            "compare" => "M3 7H21L16 2 M21 17H3L8 22",
            "file" => "M14 2H5V22H20V8L14 2V8H20 M9 13H16 M9 17H15",
            "sync" => "M3 11A9 9 0 0 1 19 6L21 9M21 3V9H15 M21 13A9 9 0 0 1 5 18L3 15M3 21V15H9",
            "settings" => "M2 6H6 M10 6H22 M2 17H14 M18 17H22 M6 3H10V9H6Z M14 14H18V20H14Z",
            "open" => "M2 18V4H9L12 7H20V10 M2 20L5 10H23L20 20Z",
            "save" => "M3 3H17L21 7V21H3Z M7 3V10H16V3 M7 21V14H17V21",
            "next" => "M8 4L16 12L8 20",
            "arrow" => "M3 12H21 M14 5L21 12L14 19",
            "time" => "M12 2A10 10 0 1 1 12 22A10 10 0 1 1 12 2 M12 6V12L16 15",
            "warning" => "M12 2L23 21H1Z M12 9V14 M12 17V17.5",
            "copy" => "M8 8H21V22H8Z M16 4V2H3V16H4",
            "plus" => "M3 12H21 M12 3V21",
            "download" => "M12 2V16 M6 10L12 16L18 10 M3 15V21H21V15",
            "check" => "M3 12L9 18L21 5",
            "calendar" => "M3 5H21V21H3Z M3 10H21 M8 2V7 M16 2V7 M7 14H9 M14 14H16 M7 17H9",
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        var drawing = new Canvas { Width = 24, Height = 24 };
        drawing.Children.Add(new Path
        {
            Data = Geometry.Parse(path),
            Stroke = ColorOf(color),
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        });
        return new Viewbox { Width = side, Height = side, Child = drawing, VerticalAlignment = VerticalAlignment.Center };
    }

    internal static Border Strip(UIElement child, string bg = White, int y = 12) => Box(child, bg, 0, 18, y);
    internal static Border Heading(string sizes, params string[] headers) =>
        Strip(Row(sizes, headers.Select(h => Txt(h, 12, Muted, true)).ToArray()), "#F6F9FA", 10);
    internal static UIElement Legend(string color, string label) => Flow(Pad(Dot(color), r: 6), Pad(Txt(label, 12, Muted), r: 14));
    internal static Border Message(string message, bool warn = false) =>
        Box(Txt(message, 13, warn ? Ochre : Teal, false, true), warn ? Sand : Wash, 7, 14, 11);
}
