using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.App.Controls;

public sealed class MapSegment
{
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Tooltip { get; init; } = "";
    public long Sectors { get; init; } = 1;
    public object? Tag { get; init; }
    public PartitionInfo? Partition { get; init; }
    public double UsedFraction { get; init; }
    public Brush Fill { get; init; } = Brushes.Transparent;
    public Brush Accent { get; init; } = Brushes.Transparent;
    public Brush Border { get; init; } = Brushes.Gray;
    public bool DashedBorder { get; init; }
}

/// <summary>
/// Desenha o disco como uma barra horizontal de partições e espaços livres. As larguras seguem os
/// tamanhos, mas cada segmento tem pelo menos a largura do próprio rótulo para que partições
/// pequenas (EFI, MSR, Recuperação) continuem legíveis.
/// </summary>
public sealed class DiskMapControl : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IReadOnlyList<MapSegment>), typeof(DiskMapControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedSegmentProperty = DependencyProperty.Register(
        nameof(SelectedSegment), typeof(MapSegment), typeof(DiskMapControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarHeightProperty = DependencyProperty.Register(
        nameof(BarHeight), typeof(double), typeof(DiskMapControl),
        new FrameworkPropertyMetadata(72.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private const double Gap = 3;
    private const double TextInset = 8;
    private const double TitleSize = 11;
    private const double DetailSize = 9.5;

    private static readonly Brush FallbackTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)));
    private static readonly Brush FallbackDetailBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0x57, 0x68)));
    private static readonly Brush FallbackUsedOverlayBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)));
    private static readonly Typeface TitleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface DetailTypeface = new("Segoe UI");
    private double[] _lastWidths = Array.Empty<double>();

    private Brush ThemeBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public IReadOnlyList<MapSegment>? Segments
    {
        get => (IReadOnlyList<MapSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public MapSegment? SelectedSegment
    {
        get => (MapSegment?)GetValue(SelectedSegmentProperty);
        set => SetValue(SelectedSegmentProperty, value);
    }

    public double BarHeight
    {
        get => (double)GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public event EventHandler<MapSegment>? SegmentClicked;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 400 : Math.Min(400, availableSize.Width);
        double height = double.IsInfinity(availableSize.Height) ? BarHeight : Math.Min(BarHeight, availableSize.Height);
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var segments = Segments;
        double width = ActualWidth;
        double height = ActualHeight;
        if (segments is null || segments.Count == 0 || width <= 0 || height <= 0) return;

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var titleBrush = ThemeBrush("MapText", FallbackTextBrush);
        var detailBrush = ThemeBrush("MapDetailText", FallbackDetailBrush);
        var usedOverlayBrush = ThemeBrush("MapUsedOverlay", FallbackUsedOverlayBrush);
        var minimums = segments
            .Select(s => Math.Max(Measure(s.Title, TitleTypeface, TitleSize, pixelsPerDip, titleBrush), Measure(s.Detail, DetailTypeface, DetailSize, pixelsPerDip, detailBrush)) + 2 * TextInset + Gap)
            .ToArray();
        var widths = ComputeWidths(segments, minimums, width);
        _lastWidths = widths;

        double x = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var rect = new Rect(x + Gap / 2, 0.5, Math.Max(0, widths[i] - Gap), height - 1);
            var borderPen = new Pen(segment.Border, 1.2);
            if (segment.DashedBorder) borderPen.DashStyle = new DashStyle(new[] { 4.0, 3.0 }, 0);
            borderPen.Freeze();
            dc.DrawRectangle(segment.Fill, borderPen, rect);

            // Uma faixa fina na base com a cor de destaque ajuda a diferenciar tipos de partição.
            // A fração usada é mostrada como uma faixa mais clara sobre a faixa de destaque.
            if (segment.Partition is not null)
            {
                var stripe = new Rect(rect.X, rect.Y + rect.Height - 4, rect.Width, 4);
                dc.DrawRectangle(segment.Accent, null, stripe);
                if (segment.UsedFraction > 0)
                {
                    double usedWidth = Math.Max(0, rect.Width * Math.Min(1, segment.UsedFraction));
                    var usedMark = new Rect(rect.X, rect.Y + rect.Height - 4, usedWidth, 4);
                    dc.DrawRectangle(usedOverlayBrush, null, usedMark);
                }
            }

            DrawLabel(dc, rect, segment.Title, segment.Detail, pixelsPerDip, titleBrush, detailBrush);
            if (ReferenceEquals(segment, SelectedSegment))
            {
                var accent = TryFindResource("Accent") as Brush ?? Brushes.DodgerBlue;
                dc.DrawRectangle(null, new Pen(accent, 3), new Rect(rect.X + 1.5, rect.Y + 1.5, Math.Max(0, rect.Width - 3), Math.Max(0, rect.Height - 3)));
            }
            x += widths[i];
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (SegmentAt(e.GetPosition(this).X) is { } segment) SegmentClicked?.Invoke(this, segment);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (SegmentAt(e.GetPosition(this).X) is not { } segment) return;
        if (!Equals(ToolTip, segment.Tooltip) && !string.IsNullOrEmpty(segment.Tooltip)) ToolTip = segment.Tooltip;
    }

    private MapSegment? SegmentAt(double x)
    {
        var segments = Segments;
        if (segments is null || _lastWidths.Length != segments.Count) return null;
        double start = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            if (x >= start && x < start + _lastWidths[i]) return segments[i];
            start += _lastWidths[i];
        }
        return null;
    }

    internal static double[] ComputeWidths(IReadOnlyList<MapSegment> segments, double[] minimums, double totalWidth)
    {
        int count = segments.Count;
        double minimumTotal = minimums.Sum();
        if (minimumTotal >= totalWidth)
        {
            double scale = totalWidth / minimumTotal;
            return minimums.Select(m => m * scale).ToArray();
        }

        double totalSectors = segments.Sum(s => (double)Math.Max(1, s.Sectors));
        var widths = new double[count];
        for (int i = 0; i < count; i++)
        {
            double proportional = totalWidth * Math.Max(1, segments[i].Sectors) / totalSectors;
            widths[i] = Math.Max(minimums[i], proportional);
        }

        for (int pass = 0; pass < 10; pass++)
        {
            double excess = widths.Sum() - totalWidth;
            if (excess <= 0.5) break;
            double slack = 0;
            for (int i = 0; i < count; i++) slack += widths[i] - minimums[i];
            if (slack <= 0) break;
            for (int i = 0; i < count; i++)
            {
                double room = widths[i] - minimums[i];
                if (room > 0) widths[i] = Math.Max(minimums[i], widths[i] - (excess * room / slack));
            }
        }
        return widths;
    }

    private static double Measure(string text, Typeface typeface, double size, double pixelsPerDip, Brush brush)
        => new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush, pixelsPerDip).WidthIncludingTrailingWhitespace;

    private static void DrawLabel(DrawingContext dc, Rect rect, string title, string detail, double pixelsPerDip, Brush titleBrush, Brush detailBrush)
    {
        if (rect.Width < (2 * TextInset) + 4) return;
        dc.PushClip(new RectangleGeometry(rect));
        double maxWidth = Math.Max(1, rect.Width - 2 * TextInset);
        var titleText = new FormattedText(title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TitleTypeface, TitleSize, titleBrush, pixelsPerDip)
        {
            MaxTextWidth = maxWidth, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
        };
        var detailText = new FormattedText(detail, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, DetailTypeface, DetailSize, detailBrush, pixelsPerDip)
        {
            MaxTextWidth = maxWidth, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(titleText, new Point(rect.X + TextInset, rect.Y + 3));
        dc.DrawText(detailText, new Point(rect.X + TextInset, rect.Y + rect.Height - 18.5));
        dc.Pop();
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
