using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using System.Globalization;

namespace RadiationDetector;

internal enum ChartMetric { Cpm, Cps, Dose }

public sealed partial class TrendChart : Canvas
{
    private readonly Queue<Reading> history = new();
    private readonly SolidColorBrush label = new(Color.FromArgb(255, 151, 171, 193));
    private readonly SolidColorBrush grid = new(Color.FromArgb(255, 47, 62, 79));
    private int minutes = 1;
    private ChartMetric metric;

    public TrendChart()
    {
        SizeChanged += (_, _) => Draw();
    }

    internal void Add(Reading reading)
    {
        history.Enqueue(reading);
        while (reading.Elapsed - history.Peek().Elapsed > TimeSpan.FromMinutes(15))
            history.Dequeue();
        Draw();
    }

    internal void Clear()
    {
        history.Clear();
        Children.Clear();
        AutomationProperties.SetName(this, "No chart data");
    }

    internal void Configure(ChartMetric unit, int span)
    {
        metric = unit;
        minutes = span;
        Draw();
    }

    private void Label(string text, double x, double y, double align)
    {
        var block = new TextBlock { Text = text, Foreground = label, FontSize = 12 };
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        SetLeft(block, x - align * block.DesiredSize.Width);
        SetTop(block, y - block.DesiredSize.Height / 2);
        Children.Add(block);
    }

    private void Draw()
    {
        Children.Clear();
        if (history.Count == 0 || ActualWidth < 100 || ActualHeight < 60) return;

        double left = metric == ChartMetric.Dose ? 72 : 52, top = 10, right = ActualWidth - 9, bottom = ActualHeight - 32;
        double seconds = 60 * minutes;
        var end = history.Last().Elapsed;
        var visible = history.Where(r => (end - r.Elapsed).TotalSeconds <= seconds).ToArray();
        double Value(Reading r) => metric switch
        {
            ChartMetric.Dose => (double)r.DoseRate!.Value,
            ChartMetric.Cps => r.Cps,
            _ => r.Cpm
        };
        string unit = metric switch { ChartMetric.Dose => "µSv/h", ChartMetric.Cps => "CPS", _ => "CPM" };
        string format = metric == ChartMetric.Dose ? "0.000#" : "0";
        string Format(double value) => value.ToString(format, CultureInfo.CurrentCulture);
        double tick = metric == ChartMetric.Dose ? 0.001 : 1;
        double step = Math.Max(1, Math.Ceiling(visible.Max(Value) / (4 * tick))) * tick;
        if (step > 10) step = Math.Ceiling(step / 5) * 5;

        for (int i = 0; i <= 4; i++)
        {
            double y = bottom - i * (bottom - top) / 4;
            Label(Format(i * step), left - 14, y, 1);
            Children.Add(new Line { X1 = left, X2 = right, Y1 = y, Y2 = y, Stroke = grid });
        }

        int divisions = minutes == 1 ? 4 : 5;
        for (int i = 0; i <= divisions; i++)
        {
            string caption = i == 0 ? "Now" : minutes == 1 ? $"−{15 * i}s" : $"−{minutes * i / divisions}m";
            Label(caption, right - i * (right - left) / divisions, bottom + 22,
                i == 0 ? 1 : i == divisions ? 0 : 0.5);
        }

        var color = metric switch
        {
            ChartMetric.Dose => Color.FromArgb(255, 248, 203, 135),
            ChartMetric.Cps => Color.FromArgb(255, 132, 190, 255),
            _ => Color.FromArgb(255, 101, 229, 191)
        };
        var stroke = new SolidColorBrush(color);
        var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fill.GradientStops.Add(new GradientStop { Color = Color.FromArgb(70, color.R, color.G, color.B) });
        fill.GradientStops.Add(new GradientStop { Offset = 1, Color = Color.FromArgb(4, color.R, color.G, color.B) });

        var area = new Polygon { Fill = fill };
        var line = new Polyline { Stroke = stroke, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
        foreach (var r in visible)
        {
            double x = right - (end - r.Elapsed).TotalSeconds / seconds * (right - left);
            double y = bottom - Value(r) * (bottom - top) / (4 * step);
            if (line.Points.Count == 0) area.Points.Add(new Point(x, bottom));
            line.Points.Add(new Point(x, y));
            area.Points.Add(new Point(x, y));
        }
        area.Points.Add(new Point(right, bottom));
        Children.Add(area);
        Children.Add(line);

        var last = line.Points[^1];
        var dot = new Ellipse { Width = 10, Height = 10, Fill = stroke, Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1.5 };
        SetLeft(dot, last.X - 5);
        SetTop(dot, last.Y - 5);
        Children.Add(dot);
        AutomationProperties.SetName(this, $"{minutes} minute {unit} chart, minimum {Format(visible.Min(Value))}, maximum {Format(visible.Max(Value))}");
    }
}
