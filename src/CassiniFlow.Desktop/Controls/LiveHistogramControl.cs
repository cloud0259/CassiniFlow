using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using CassiniFlow.Desktop.Theme;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Desktop.Controls;

/// <summary>
/// Contrôle vectoriel Avalonia affichant l'histogramme RVB / Luminance en temps réel (échelle linéaire ou logarithmique)
/// avec curseurs interactifs BlackPoint, Midtone (Gamma) et WhitePoint, compatible thème Vision Nocturne.
/// </summary>
public sealed class LiveHistogramControl : Control
{
    public static readonly StyledProperty<LiveHistogramData?> HistogramDataProperty =
        AvaloniaProperty.Register<LiveHistogramControl, LiveHistogramData?>(nameof(HistogramData));

    public static readonly StyledProperty<bool> IsLogScaleProperty =
        AvaloniaProperty.Register<LiveHistogramControl, bool>(nameof(IsLogScale), false);

    public static readonly StyledProperty<int> BlackPointProperty =
        AvaloniaProperty.Register<LiveHistogramControl, int>(nameof(BlackPoint), 0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> WhitePointProperty =
        AvaloniaProperty.Register<LiveHistogramControl, int>(nameof(WhitePoint), 255, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> DisplayGammaProperty =
        AvaloniaProperty.Register<LiveHistogramControl, double>(nameof(DisplayGamma), 1.0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> HighlightOverExposedProperty =
        AvaloniaProperty.Register<LiveHistogramControl, bool>(nameof(HighlightOverExposed), false);

    public LiveHistogramData? HistogramData
    {
        get => GetValue(HistogramDataProperty);
        set => SetValue(HistogramDataProperty, value);
    }

    public bool IsLogScale
    {
        get => GetValue(IsLogScaleProperty);
        set => SetValue(IsLogScaleProperty, value);
    }

    public int BlackPoint
    {
        get => GetValue(BlackPointProperty);
        set => SetValue(BlackPointProperty, value);
    }

    public int WhitePoint
    {
        get => GetValue(WhitePointProperty);
        set => SetValue(WhitePointProperty, value);
    }

    public double DisplayGamma
    {
        get => GetValue(DisplayGammaProperty);
        set => SetValue(DisplayGammaProperty, value);
    }

    public bool HighlightOverExposed
    {
        get => GetValue(HighlightOverExposedProperty);
        set => SetValue(HighlightOverExposedProperty, value);
    }

    private enum DragTarget
    {
        None,
        Black,
        Mid,
        White
    }

    private DragTarget _dragTarget = DragTarget.None;

    static LiveHistogramControl()
    {
        AffectsRender<LiveHistogramControl>(
            HistogramDataProperty,
            IsLogScaleProperty,
            BlackPointProperty,
            WhitePointProperty,
            DisplayGammaProperty,
            HighlightOverExposedProperty);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 8 || h <= 8) return;

        bool isNightVision = Avalonia.Application.Current?.ActualThemeVariant == ThemeService.NightVisionVariant;
        IBrush bgBrush = ResolveBrush("AppConsoleLogBg", isNightVision ? Color.FromRgb(5, 0, 0) : Color.FromRgb(11, 15, 25));
        IBrush borderBrush = ResolveBrush("AppBorderBrush", isNightVision ? Color.FromRgb(74, 16, 16) : Color.FromRgb(42, 55, 74));

        var rect = new Rect(0, 0, w, h);
        context.FillRectangle(bgBrush, rect, 4f);
        context.DrawRectangle(new Pen(borderBrush, 1), rect, 4f);

        const double padX = 6;
        const double padTop = 6;
        const double padBottom = 12;
        double plotW = Math.Max(10, w - padX * 2);
        double plotH = Math.Max(10, h - padTop - padBottom);

        // Lignes guides verticales 25 %, 50 %, 75 %
        var guidePen = new Pen(new SolidColorBrush(isNightVision ? Color.FromArgb(45, 220, 38, 38) : Color.FromArgb(38, 148, 163, 184)), 1);
        for (int q = 1; q <= 3; q++)
        {
            double gx = padX + plotW * (q * 0.25);
            context.DrawLine(guidePen, new Point(gx, padTop), new Point(gx, padTop + plotH));
        }

        var hist = HistogramData;
        if (hist is { TotalPixels: > 0 })
        {
            double maxRaw = Math.Max(1, hist.MaxColorBinCount);
            double normDenom = IsLogScale ? Math.Log10(1.0 + maxRaw) : maxRaw;
            if (normDenom <= 0) normDenom = 1.0;

            DrawLuminanceArea(context, hist.Luminance, normDenom, IsLogScale, padX, padTop, plotW, plotH,
                isNightVision ? Color.FromArgb(65, 248, 113, 113) : Color.FromArgb(55, 226, 232, 240));

            if (hist.IsColor && !isNightVision)
            {
                DrawChannelCurve(context, hist.Red, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(220, 239, 68, 68), 1.3);
                DrawChannelCurve(context, hist.Green, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(220, 34, 197, 94), 1.3);
                DrawChannelCurve(context, hist.Blue, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(220, 59, 130, 246), 1.3);
            }
            else if (hist.IsColor && isNightVision)
            {
                // Paliers monochromes rouges en mode Vision Nocturne
                DrawChannelCurve(context, hist.Red, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(230, 248, 113, 113), 1.3);
                DrawChannelCurve(context, hist.Green, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(180, 220, 38, 38), 1.1);
                DrawChannelCurve(context, hist.Blue, normDenom, IsLogScale, padX, padTop, plotW, plotH, Color.FromArgb(140, 153, 27, 27), 1.0);
            }
            else
            {
                DrawChannelCurve(context, hist.Luminance, normDenom, IsLogScale, padX, padTop, plotW, plotH,
                    isNightVision ? Color.FromRgb(248, 113, 113) : Color.FromRgb(226, 232, 240), 1.5);
            }

            if (HighlightOverExposed && hist.SaturatedPercent > 0.0)
            {
                double sx = padX + plotW;
                var satPen = new Pen(new SolidColorBrush(Color.FromRgb(239, 68, 68)), 2.5);
                context.DrawLine(satPen, new Point(sx - 1, padTop), new Point(sx - 1, padTop + plotH));
            }
        }
        else
        {
            var ft = new FormattedText(
                "0 — 255",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                10,
                ResolveBrush("AppTextDimmed", Color.FromRgb(100, 116, 139)));
            context.DrawText(ft, new Point((w - ft.Width) * 0.5, padTop + (plotH - ft.Height) * 0.5));
        }

        // Marqueurs Black / Mid / White
        int bp = Math.Clamp(BlackPoint, 0, 250);
        int wp = Math.Clamp(WhitePoint, Math.Max(bp + 5, 15), 255);
        double midNorm = GammaToMidRatio(DisplayGamma);

        double bx = padX + (bp / 255.0) * plotW;
        double wx = padX + (wp / 255.0) * plotW;
        double mx = bx + (wx - bx) * midNorm;

        DrawMarker(context, bx, padTop, plotH, isNightVision ? Color.FromRgb(185, 28, 28) : Color.FromRgb(148, 163, 184), filled: true);
        DrawMarker(context, mx, padTop, plotH, isNightVision ? Color.FromRgb(248, 113, 113) : Color.FromRgb(251, 191, 36), filled: false);
        DrawMarker(context, wx, padTop, plotH, isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(248, 250, 252), filled: true);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        double w = Bounds.Width;
        const double padX = 6;
        double plotW = Math.Max(10, w - padX * 2);

        int bp = Math.Clamp(BlackPoint, 0, 250);
        int wp = Math.Clamp(WhitePoint, Math.Max(bp + 5, 15), 255);
        double bx = padX + (bp / 255.0) * plotW;
        double wx = padX + (wp / 255.0) * plotW;
        double mx = bx + (wx - bx) * GammaToMidRatio(DisplayGamma);

        double x = e.GetPosition(this).X;
        double dB = Math.Abs(x - bx);
        double dM = Math.Abs(x - mx);
        double dW = Math.Abs(x - wx);

        _dragTarget = dB <= dM && dB <= dW
            ? DragTarget.Black
            : (dW <= dM ? DragTarget.White : DragTarget.Mid);

        e.Pointer.Capture(this);
        UpdateDrag(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragTarget == DragTarget.None) return;
        UpdateDrag(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragTarget != DragTarget.None)
        {
            _dragTarget = DragTarget.None;
            e.Pointer.Capture(null);
        }
    }

    private void UpdateDrag(double x)
    {
        const double padX = 6;
        double plotW = Math.Max(10, Bounds.Width - padX * 2);
        double norm = Math.Clamp((x - padX) / plotW, 0.0, 1.0);
        int bin = (int)Math.Round(norm * 255.0);

        switch (_dragTarget)
        {
            case DragTarget.Black:
                BlackPoint = Math.Clamp(bin, 0, Math.Max(0, WhitePoint - 5));
                break;
            case DragTarget.White:
                WhitePoint = Math.Clamp(bin, Math.Min(255, BlackPoint + 5), 255);
                break;
            case DragTarget.Mid:
                double span = Math.Max(5, WhitePoint - BlackPoint);
                double ratio = Math.Clamp((bin - BlackPoint) / span, 0.12, 0.88);
                DisplayGamma = Math.Round(MidRatioToGamma(ratio), 2);
                break;
        }
    }

    private static double GammaToMidRatio(double gamma)
    {
        double g = Math.Clamp(gamma, 0.3, 2.5);
        // DisplayTransferFunction: out = in^(1/g); pour out=0.5 -> in = 0.5^g
        return Math.Clamp(Math.Pow(0.5, g), 0.12, 0.88);
    }

    private static double MidRatioToGamma(double ratio)
    {
        double r = Math.Clamp(ratio, 0.12, 0.88);
        return Math.Clamp(Math.Log(r) / Math.Log(0.5), 0.3, 2.5);
    }

    private static void DrawLuminanceArea(
        DrawingContext context,
        int[] bins,
        double normDenom,
        bool isLog,
        double padX,
        double padTop,
        double plotW,
        double plotH,
        Color fillColor)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            double bottomY = padTop + plotH;
            ctx.BeginFigure(new Point(padX, bottomY), isFilled: true);
            for (int i = 0; i < LiveHistogramData.BinCount; i++)
            {
                double x = padX + (i / 255.0) * plotW;
                double v = isLog ? Math.Log10(1.0 + bins[i]) : bins[i];
                double y = bottomY - Math.Clamp(v / normDenom, 0.0, 1.0) * plotH;
                ctx.LineTo(new Point(x, y));
            }
            ctx.LineTo(new Point(padX + plotW, bottomY));
            ctx.EndFigure(isClosed: true);
        }

        context.DrawGeometry(new SolidColorBrush(fillColor), null, geo);
    }

    private static void DrawChannelCurve(
        DrawingContext context,
        int[] bins,
        double normDenom,
        bool isLog,
        double padX,
        double padTop,
        double plotW,
        double plotH,
        Color strokeColor,
        double thickness)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            double bottomY = padTop + plotH;
            for (int i = 0; i < LiveHistogramData.BinCount; i++)
            {
                double x = padX + (i / 255.0) * plotW;
                double v = isLog ? Math.Log10(1.0 + bins[i]) : bins[i];
                double y = bottomY - Math.Clamp(v / normDenom, 0.0, 1.0) * plotH;
                var pt = new Point(x, y);
                if (i == 0) ctx.BeginFigure(pt, isFilled: false);
                else ctx.LineTo(pt);
            }
            ctx.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(strokeColor), thickness), geo);
    }

    private static void DrawMarker(DrawingContext context, double x, double padTop, double plotH, Color color, bool filled)
    {
        var brush = new SolidColorBrush(color);
        var pen = new Pen(brush, 1.2) { DashStyle = filled ? null : DashStyle.Dash };
        double bottomY = padTop + plotH;
        context.DrawLine(pen, new Point(x, padTop), new Point(x, bottomY));

        var handleCenter = new Point(x, bottomY + 5);
        if (filled)
        {
            context.DrawEllipse(brush, null, handleCenter, 3.5, 3.5);
        }
        else
        {
            context.DrawEllipse(null, new Pen(brush, 1.4), handleCenter, 3.5, 3.5);
        }
    }

    private static IBrush ResolveBrush(string key, Color fallback)
    {
        if (Avalonia.Application.Current is { } app &&
            app.TryFindResource(key, app.ActualThemeVariant, out object? res) &&
            res is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }
}
