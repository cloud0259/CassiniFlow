using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CassiniFlow.Desktop.Theme;

namespace CassiniFlow.Desktop.Controls;

/// <summary>
/// Graphique vectoriel temps réel affichant les courbes de dérive cumulée ΔX et ΔY en pixels.
/// Compatible thème Vision Nocturne.
/// </summary>
public sealed class LiveDriftGraphControl : Control
{
    public static readonly StyledProperty<double[]?> HistoryXProperty =
        AvaloniaProperty.Register<LiveDriftGraphControl, double[]?>(nameof(HistoryX));

    public static readonly StyledProperty<double[]?> HistoryYProperty =
        AvaloniaProperty.Register<LiveDriftGraphControl, double[]?>(nameof(HistoryY));

    public static readonly StyledProperty<double> CurrentDxProperty =
        AvaloniaProperty.Register<LiveDriftGraphControl, double>(nameof(CurrentDx), 0.0);

    public static readonly StyledProperty<double> CurrentDyProperty =
        AvaloniaProperty.Register<LiveDriftGraphControl, double>(nameof(CurrentDy), 0.0);

    public static readonly StyledProperty<string?> StatsTextProperty =
        AvaloniaProperty.Register<LiveDriftGraphControl, string?>(nameof(StatsText));

    public double[]? HistoryX
    {
        get => GetValue(HistoryXProperty);
        set => SetValue(HistoryXProperty, value);
    }

    public double[]? HistoryY
    {
        get => GetValue(HistoryYProperty);
        set => SetValue(HistoryYProperty, value);
    }

    public double CurrentDx
    {
        get => GetValue(CurrentDxProperty);
        set => SetValue(CurrentDxProperty, value);
    }

    public double CurrentDy
    {
        get => GetValue(CurrentDyProperty);
        set => SetValue(CurrentDyProperty, value);
    }

    public string? StatsText
    {
        get => GetValue(StatsTextProperty);
        set => SetValue(StatsTextProperty, value);
    }

    static LiveDriftGraphControl()
    {
        AffectsRender<LiveDriftGraphControl>(
            HistoryXProperty,
            HistoryYProperty,
            CurrentDxProperty,
            CurrentDyProperty,
            StatsTextProperty);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 8 || h <= 8) return;

        bool isNightVision = Avalonia.Application.Current?.ActualThemeVariant == ThemeService.NightVisionVariant;
        IBrush bgBrush = ResolveBrush("AppConsoleLogBg", isNightVision ? Color.FromRgb(5, 0, 0) : Color.FromRgb(11, 15, 25));
        IBrush borderBrush = ResolveBrush("AppBorderBrush", isNightVision ? Color.FromRgb(74, 16, 16) : Color.FromRgb(42, 55, 74));
        IBrush textBrush = ResolveBrush("AppTextPrimary", isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(241, 245, 249));

        var rect = new Rect(0, 0, w, h);
        context.FillRectangle(bgBrush, rect, 4f);
        context.DrawRectangle(new Pen(borderBrush, 1), rect, 4f);

        const double padX = 6;
        const double padTop = 16;
        const double padBottom = 6;
        double plotW = Math.Max(10, w - padX * 2);
        double plotH = Math.Max(10, h - padTop - padBottom);
        double zeroY = padTop + plotH * 0.5;

        var zeroPen = new Pen(new SolidColorBrush(isNightVision ? Color.FromArgb(75, 220, 38, 38) : Color.FromArgb(75, 148, 163, 184)), 1)
        {
            DashStyle = DashStyle.Dash
        };
        context.DrawLine(zeroPen, new Point(padX, zeroY), new Point(padX + plotW, zeroY));

        double[]? hx = HistoryX;
        double[]? hy = HistoryY;
        int len = Math.Min(hx?.Length ?? 0, hy?.Length ?? 0);
        if (len >= 2 && hx is not null && hy is not null)
        {
            double maxAbs = 2.0;
            for (int i = 0; i < len; i++)
            {
                double ax = Math.Abs(hx[i]);
                double ay = Math.Abs(hy[i]);
                if (ax > maxAbs) maxAbs = ax;
                if (ay > maxAbs) maxAbs = ay;
            }

            DrawSeries(context, hx, len, maxAbs, padX, zeroY, plotW, plotH,
                isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(56, 189, 248));
            DrawSeries(context, hy, len, maxAbs, padX, zeroY, plotW, plotH,
                isNightVision ? Color.FromRgb(185, 28, 28) : Color.FromRgb(251, 191, 36));
        }

        Color dxColor = isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(56, 189, 248);
        Color dyColor = isNightVision ? Color.FromRgb(185, 28, 28) : Color.FromRgb(251, 191, 36);

        var dxFt = new FormattedText($"ΔX {CurrentDx:+0.0;-0.0;0.0} px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, new SolidColorBrush(dxColor));
        var dyFt = new FormattedText($"ΔY {CurrentDy:+0.0;-0.0;0.0} px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, new SolidColorBrush(dyColor));
        context.DrawText(dxFt, new Point(padX, 2));
        context.DrawText(dyFt, new Point(padX + dxFt.Width + 10, 2));

        if (!string.IsNullOrEmpty(StatsText))
        {
            var stFt = new FormattedText(StatsText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, textBrush);
            context.DrawText(stFt, new Point(Math.Max(padX, w - padX - stFt.Width), 2));
        }
    }

    private static void DrawSeries(
        DrawingContext context,
        double[] values,
        int len,
        double maxAbs,
        double padX,
        double zeroY,
        double plotW,
        double plotH,
        Color color)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            double halfH = plotH * 0.48;
            for (int i = 0; i < len; i++)
            {
                double x = padX + (i / (double)(len - 1)) * plotW;
                double y = zeroY - Math.Clamp(values[i] / maxAbs, -1.0, 1.0) * halfH;
                var pt = new Point(x, y);
                if (i == 0) ctx.BeginFigure(pt, isFilled: false);
                else ctx.LineTo(pt);
            }
            ctx.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(color), 1.5), geo);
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
