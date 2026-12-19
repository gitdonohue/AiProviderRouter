using AiProviderRouter.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace AiProviderRouter.App.Controls;

/// <summary>
/// Lightweight request-volume chart drawn with XAML shapes (no charting dependency).
/// Each bar is one minute; failed requests appear as a danger-colored segment on top.
/// </summary>
public sealed class MiniBarChart : Grid
{
    private readonly Canvas _canvas = new();
    private IReadOnlyList<ChartBar> _bars = Array.Empty<ChartBar>();

    public MiniBarChart()
    {
        Children.Add(_canvas);
        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();
    }

    public void SetData(IReadOnlyList<ChartBar> bars)
    {
        _bars = bars ?? Array.Empty<ChartBar>();
        Redraw();
    }

    private void Redraw()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 60 || height < 60)
        {
            return;
        }

        _canvas.Width = width;
        _canvas.Height = height;
        _canvas.Children.Clear();

        var theme = ActualTheme;
        var gridBrush = ThemeHelper.GetBrush(theme, "ChartGridBrush");
        var accentBrush = ThemeHelper.GetBrush(theme, "AccentBrush");
        var dangerBrush = ThemeHelper.GetBrush(theme, "DangerBrush");
        var labelBrush = ThemeHelper.GetBrush(theme, "TertiaryTextBrush");

        const double leftPad = 32;
        const double rightPad = 6;
        const double topPad = 8;
        const double bottomPad = 26;
        var plotWidth = width - leftPad - rightPad;
        var plotHeight = height - topPad - bottomPad;

        var bars = _bars;
        var maxRequests = bars.Count > 0 ? bars.Max(b => b.Requests) : 0;
        var maxScale = maxRequests <= 4 ? 4 : (int)Math.Ceiling(maxRequests / 2.0) * 2;

        // Horizontal grid lines + y-axis labels (0, half, max).
        for (var i = 0; i <= 2; i++)
        {
            var value = maxScale * i / 2.0;
            var y = topPad + plotHeight - plotHeight * (value / maxScale);
            var line = new Line
            {
                X1 = leftPad,
                X2 = width - rightPad,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                StrokeDashArray = i == 0 ? new DoubleCollection() : new DoubleCollection { 3, 3 },
            };
            _canvas.Children.Add(line);

            var label = new TextBlock
            {
                Text = ((int)Math.Round(value)).ToString(),
                Foreground = labelBrush,
                FontSize = 11,
                Width = leftPad - 8,
                TextAlignment = TextAlignment.Right,
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 8);
            _canvas.Children.Add(label);
        }

        if (bars.Count == 0)
        {
            AddEmptyLabel(leftPad, topPad, plotWidth, plotHeight, labelBrush);
            return;
        }

        var slotWidth = plotWidth / bars.Count;
        var barWidth = Math.Clamp(slotWidth * 0.56, 3, 18);
        var anyRequests = false;

        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            if (bar.Requests <= 0)
            {
                continue;
            }

            anyRequests = true;
            var totalHeight = Math.Max(2, plotHeight * Math.Min(1.0, (double)bar.Requests / maxScale));
            var x = leftPad + i * slotWidth + (slotWidth - barWidth) / 2;
            var y = topPad + plotHeight - totalHeight;

            var column = new Rectangle
            {
                Width = barWidth,
                Height = totalHeight,
                RadiusX = Math.Min(3, barWidth / 2),
                RadiusY = Math.Min(3, barWidth / 2),
                Fill = accentBrush,
            };
            Canvas.SetLeft(column, x);
            Canvas.SetTop(column, topPad + plotHeight - totalHeight);
            ToolTipService.SetToolTip(column, BuildTooltip(bar));
            _canvas.Children.Add(column);

            if (bar.Errors > 0)
            {
                var errorHeight = Math.Min(totalHeight, Math.Max(2, plotHeight * Math.Min(1.0, (double)bar.Errors / maxScale)));
                var errors = new Rectangle
                {
                    Width = barWidth,
                    Height = errorHeight,
                    RadiusX = Math.Min(3, barWidth / 2),
                    RadiusY = Math.Min(3, barWidth / 2),
                    Fill = dangerBrush,
                };
                Canvas.SetLeft(errors, x);
                Canvas.SetTop(errors, y);
                ToolTipService.SetToolTip(errors, BuildTooltip(bar));
                _canvas.Children.Add(errors);
            }
        }

        if (!anyRequests)
        {
            AddEmptyLabel(leftPad, topPad, plotWidth, plotHeight, labelBrush);
        }

        // X-axis time labels, roughly every 10 minutes.
        var labelIndices = bars.Count >= 25
            ? new[] { 0, bars.Count / 3, bars.Count * 2 / 3, bars.Count - 1 }
            : new[] { 0, bars.Count / 2, bars.Count - 1 };
        var seen = new HashSet<int>();
        foreach (var index in labelIndices.Distinct())
        {
            if (index < 0 || index >= bars.Count || !seen.Add(index))
            {
                continue;
            }

            var centerX = leftPad + (index + 0.5) * slotWidth;
            var label = new TextBlock
            {
                Text = bars[index].StartLocal.ToString("HH:mm"),
                Foreground = labelBrush,
                FontSize = 11,
                Width = 44,
                TextAlignment = TextAlignment.Center,
            };
            Canvas.SetLeft(label, Math.Clamp(centerX - 22, 0, width - 44));
            Canvas.SetTop(label, topPad + plotHeight + 8);
            _canvas.Children.Add(label);
        }
    }

    private void AddEmptyLabel(double leftPad, double topPad, double plotWidth, double plotHeight, Brush labelBrush)
    {
        var empty = new TextBlock
        {
            Text = "No requests in the last 30 minutes",
            Foreground = labelBrush,
            FontSize = 13,
            Width = plotWidth,
            TextAlignment = TextAlignment.Center,
        };
        Canvas.SetLeft(empty, leftPad);
        Canvas.SetTop(empty, topPad + plotHeight / 2 - 10);
        _canvas.Children.Add(empty);
    }

    private static string BuildTooltip(ChartBar bar)
    {
        var label = bar.StartLocal.ToString("HH:mm");
        var text = $"{label} · {bar.Requests} {(bar.Requests == 1 ? "request" : "requests")}";
        if (bar.Errors > 0)
        {
            text += $" · {bar.Errors} failed";
        }

        return text;
    }
}
