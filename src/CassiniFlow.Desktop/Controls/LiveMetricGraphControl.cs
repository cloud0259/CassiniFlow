using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CassiniFlow.Desktop.Theme;

namespace CassiniFlow.Desktop.Controls;

/// <summary>
/// Graphe vectoriel temps réel réutilisable pour le Focus Assistant (ligne de pic) et le Seeing Monitor (ligne de seuil).
/// Compatible avec le thème Vision Nocturne.
/// </summary>
public sealed class LiveMetricGraphControl : Control
{
    public static readonly StyledProperty<double[]?> ValuesProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, double[]?>(nameof(Values));

    public static readonly StyledProperty<double> CurrentValueProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, double>(nameof(CurrentValue), 0.0);

    public static readonly StyledProperty<double> ReferenceLineValueProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, double>(nameof(ReferenceLineValue), 0.0);

    public static readonly StyledProperty<bool> IsThresholdModeProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, bool>(nameof(IsThresholdMode), false);

    public static readonly StyledProperty<bool> IsTriggerActiveProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, bool>(nameof(IsTriggerActive), false);

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<LiveMetricGraphControl, string?>(nameof(Label));

    public double[]? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public double CurrentValue
    {
        get => GetValue(CurrentValueProperty);
        set => SetValue(CurrentValueProperty, value);
    }

    public double ReferenceLineValue
    {
        get => GetValue(ReferenceLineValueProperty);
        set => SetValue(ReferenceLineValueProperty, value);
    }

    public bool IsThresholdMode
    {
        get => GetValue(IsThresholdModeProperty);
        set => SetValue(IsThresholdModeProperty, value);
    }

    public bool IsTriggerActive
    {
        get => GetValue(IsTriggerActiveProperty);
        set => SetValue(IsTriggerActiveProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    static LiveMetricGraphControl()
    {
        AffectsRender<LiveMetricGraphControl>(
            ValuesProperty,
            CurrentValueProperty,
            ReferenceLineValueProperty,
            IsThresholdModeProperty,
            IsTriggerActiveProperty,
            LabelProperty);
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

        // Grille horizontale légère
        var gridPen = new Pen(new SolidColorBrush(isNightVision ? Color.FromArgb(40, 220, 38, 38) : Color.FromArgb(35, 148, 163, 184)), 1);
        context.DrawLine(gridPen, new Point(padX, padTop + plotH * 0.5), new Point(padX + plotW, padTop + plotH * 0.5));

        double[]? vals = Values;
        if (vals is { Length: >= 2 })
        {
            double minV = double.MaxValue;
            double maxV = double.MinValue;
            for (int i = 0; i < vals.Length; i++)
            {
                double v = vals[i];
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
            if (ReferenceLineValue > 0)
            {
                if (ReferenceLineValue < minV) minV = ReferenceLineValue;
                if (ReferenceLineValue > maxV) maxV = ReferenceLineValue;
            }
            if (maxV - minV < 1e-6)
            {
                minV = Math.Max(0, minV - 1.0);
                maxV = minV + 2.0;
            }

            double range = maxV - minV;
            double bottomY = padTop + plotH;

            Color lineColor = isNightVision
                ? Color.FromRgb(248, 113, 113)
                : (IsThresholdMode ? Color.FromRgb(16, 185, 129) : Color.FromRgb(56, 189, 248));
            Color fillColor = Color.FromArgb(45, lineColor.R, lineColor.G, lineColor.B);

            var fillGeo = new StreamGeometry();
            var lineGeo = new StreamGeometry();
            using (var fctx = fillGeo.Open())
            using (var lctx = lineGeo.Open())
            {
                for (int i = 0; i < vals.Length; i++)
                {
                    double x = padX + (i / (double)(vals.Length - 1)) * plotW;
                    double y = bottomY - Math.Clamp((vals[i] - minV) / range, 0.0, 1.0) * plotH;
                    var pt = new Point(x, y);
                    if (i == 0)
                    {
                        fctx.BeginFigure(new Point(x, bottomY), isFilled: true);
                        fctx.LineTo(pt);
                        lctx.BeginFigure(pt, isFilled: false);
                    }
                    else
                    {
                        fctx.LineTo(pt);
                        lctx.LineTo(pt);
                    }
                }
                fctx.LineTo(new Point(padX + plotW, bottomY));
                fctx.EndFigure(isClosed: true);
                lctx.EndFigure(isClosed: false);
            }

            context.DrawGeometry(new SolidColorBrush(fillColor), null, fillGeo);
            context.DrawGeometry(null, new Pen(new SolidColorBrush(lineColor), 1.6), lineGeo);

            if (ReferenceLineValue > 0)
            {
                double refY = bottomY - Math.Clamp((ReferenceLineValue - minV) / range, 0.0, 1.0) * plotH;
                Color refColor = isNightVision
                    ? (IsTriggerActive ? Color.FromRgb(252, 165, 165) : Color.FromRgb(185, 28, 28))
                    : (IsThresholdMode
                        ? (IsTriggerActive ? Color.FromRgb(34, 197, 94) : Color.FromRgb(239, 68, 68))
                        : Color.FromRgb(251, 191, 36));
                var refPen = new Pen(new SolidColorBrush(refColor), 1.3) { DashStyle = DashStyle.Dash };
                context.DrawLine(refPen, new Point(padX, refY), new Point(padX + plotW, refY));
            }
        }

        if (!string.IsNullOrEmpty(Label))
        {
            var labelFt = new FormattedText(Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, textBrush);
            context.DrawText(labelFt, new Point(padX, 2));
        }

        var valFt = new FormattedText($"{CurrentValue:F1}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, textBrush);
        context.DrawText(valFt, new Point(Math.Max(padX, w - padX - valFt.Width), 2));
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
