using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CassiniFlow.Desktop.Localization;
using CassiniFlow.Desktop.ViewModels;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Desktop.Controls;

/// <summary>
/// Zero-lag frame viewer control.
/// Render() only draws the pre-blitted WriteableBitmap and vector overlays while preserving exact video aspect ratio
/// and mapping coordinates accurately between downscaled 4K previews and full-resolution video space.
/// </summary>
public sealed class AstroViewerControl : Control
{
    public static readonly StyledProperty<bool> IsLiveViewerProperty =
        AvaloniaProperty.Register<AstroViewerControl, bool>(nameof(IsLiveViewer));

    public bool IsLiveViewer
    {
        get => GetValue(IsLiveViewerProperty);
        set => SetValue(IsLiveViewerProperty, value);
    }

    private WriteableBitmap? _bitmap;
    private WriteableBitmap? _beforeBitmap;
    private AstroFrame? _renderedFrame;
    private AstroFrame? _beforeFrame;
    private DetectionResult? _renderedDetection;
    private MainWindowViewModel? _subscribedVm;
    private double _previewScale = 1.0;
    private Rect _lastImageDestRect;
    private bool _isDragging;
    private bool _isDraggingSplit;
    private bool _isDrawingLiveRoi;
    private Point _liveRoiDragStart;
    private Point _liveRoiDragCurrent;
    private double _splitRatio = 0.5;
    private string _leftLabel = string.Empty;
    private string _rightLabel = string.Empty;

    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14171d"));
    private static readonly IBrush BorderBrushColor = new SolidColorBrush(Color.Parse("#2b313d"));
    private static readonly IBrush TextMutedBrush = new SolidColorBrush(Color.Parse("#8b95a7"));
    private static readonly Pen CropPen = new(new SolidColorBrush(Color.Parse("#22c55e")), 1.6, new DashStyle([5, 4], 0));
    private static readonly Pen CrossPen = new(new SolidColorBrush(Color.Parse("#22c55e")), 1.4);
    private static readonly Pen AoiPen = new(new SolidColorBrush(Color.Parse("#eab308")), 1.5, new DashStyle([6, 4], 0));
    private static readonly Pen AfbPen = new(new SolidColorBrush(Color.Parse("#06b6d4")), 2.0);
    private static readonly Pen FrameBorderPen = new(BorderBrushColor, 1.0);
    private static readonly Pen ActiveApPen = new(new SolidColorBrush(Color.Parse("#10b981")), 1.2);
    private static readonly Pen PrunedApPen = new(new SolidColorBrush(Color.FromArgb(50, 239, 68, 68)), 1.0);
    private static readonly Pen AnchorPen = new(new SolidColorBrush(Color.Parse("#fbbf24")), 1.8);

    public AstroViewerControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Cross);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Loc.LanguageChanged -= OnLanguageChanged;
        UnsubscribeFromVm();
        _bitmap?.Dispose();
        _bitmap = null;
        _beforeBitmap?.Dispose();
        _beforeBitmap = null;
    }

    private void OnLanguageChanged()
    {
        InvalidateVisual();
    }

    private void UnsubscribeFromVm()
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.PreviewReady -= OnPreviewReady;
            _subscribedVm.LiveSplitPreviewReady -= OnLiveSplitPreviewReady;
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.IsAlignmentGridVisible)
            or nameof(MainWindowViewModel.CurrentAlignmentGrid)
            or nameof(MainWindowViewModel.ShowOverlayBoxes)
            or nameof(MainWindowViewModel.PreviewCroppedOutput)
            or nameof(MainWindowViewModel.IsWorkflowPreProcessingOnly)
            or nameof(MainWindowViewModel.WorkflowMode)
            or nameof(MainWindowViewModel.LiveSelectedViewModeIndex)
            or nameof(MainWindowViewModel.LiveReticuleModeIndex)
            or nameof(MainWindowViewModel.IsLiveRoiDrawMode)
            or nameof(MainWindowViewModel.LiveCollimationMeasurement))
        {
            InvalidateVisual();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UnsubscribeFromVm();
        if (DataContext is MainWindowViewModel vm)
        {
            _subscribedVm = vm;
            if (IsLiveViewer)
            {
                vm.LiveSplitPreviewReady += OnLiveSplitPreviewReady;
            }
            else
            {
                vm.PreviewReady += OnPreviewReady;
            }
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsLiveViewerProperty && DataContext is MainWindowViewModel vm)
        {
            UnsubscribeFromVm();
            _subscribedVm = vm;
            if (IsLiveViewer)
            {
                vm.LiveSplitPreviewReady += OnLiveSplitPreviewReady;
            }
            else
            {
                vm.PreviewReady += OnPreviewReady;
            }
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void OnPreviewReady(AstroFrame? frame, DetectionResult? detection, double previewScale)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            ApplyPreviewOnUiThread(frame, detection, previewScale);
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => ApplyPreviewOnUiThread(frame, detection, previewScale),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void ApplyPreviewOnUiThread(AstroFrame? frame, DetectionResult? detection, double previewScale)
    {
        _renderedFrame = frame;
        _beforeFrame = null;
        _renderedDetection = detection;
        _previewScale = previewScale > 0 ? previewScale : 1.0;
        if (frame is not null && DataContext is MainWindowViewModel vm)
        {
            bool showRed = vm.IsFileWorkflowMode && vm.ShowDetectedPixelsRed;
            EnsureBitmapAndBlit(ref _bitmap, frame, detection?.Threshold8BitUsed ?? 40, showRed);
        }
        InvalidateVisual();
    }

    private void OnLiveSplitPreviewReady(AstroFrame? primary, AstroFrame? before, string? leftLabel, string? rightLabel)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            ApplyLiveSplitOnUiThread(primary, before, leftLabel, rightLabel);
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => ApplyLiveSplitOnUiThread(primary, before, leftLabel, rightLabel),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void ApplyLiveSplitOnUiThread(AstroFrame? primary, AstroFrame? before, string? leftLabel, string? rightLabel)
    {
        _renderedFrame = primary;
        _beforeFrame = before;
        _renderedDetection = null;
        _previewScale = 1.0;
        _leftLabel = leftLabel ?? string.Empty;
        _rightLabel = rightLabel ?? string.Empty;

        if (primary is not null)
        {
            EnsureBitmapAndBlit(ref _bitmap, primary, 40, false);
        }
        if (before is not null)
        {
            EnsureBitmapAndBlit(ref _beforeBitmap, before, 40, false);
        }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (DataContext is not MainWindowViewModel vm || _renderedFrame is null)
            return;

        var pt = e.GetPosition(this);
        var pointerPoint = e.GetCurrentPoint(this);

        // Mode Live Stacking : dessin ROI à la souris ou Split-Screen interactif
        if (vm.IsWorkflowLiveStacking)
        {
            if (vm.IsLiveRoiDrawMode && pointerPoint.Properties.IsLeftButtonPressed && _lastImageDestRect.Contains(pt))
            {
                _isDrawingLiveRoi = true;
                _liveRoiDragStart = pt;
                _liveRoiDragCurrent = pt;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_beforeFrame is not null && _beforeBitmap is not null &&
                pointerPoint.Properties.IsLeftButtonPressed && _lastImageDestRect.Contains(pt))
            {
                if (e.ClickCount == 2)
                {
                    _splitRatio = 0.5;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                _isDraggingSplit = true;
                e.Pointer.Capture(this);
                _splitRatio = Math.Clamp((pt.X - _lastImageDestRect.X) / _lastImageDestRect.Width, 0.02, 0.98);
                InvalidateVisual();
                e.Handled = true;
            }
            return;
        }

        if (!vm.IsFileWorkflowMode)
            return;

        // Si la grille d'alignement est visible et qu'on n'est pas en mode pré-traitement seul :
        // clic gauche pour placer un AP, clic droit pour en retirer un
        if (!vm.IsWorkflowPreProcessingOnly && vm.IsAlignmentGridVisible)
        {
            if (!_lastImageDestRect.Contains(pt))
                return;

            double displayScale = _lastImageDestRect.Width / _renderedFrame.Width;
            double localX = (pt.X - _lastImageDestRect.X) / displayScale;
            double localY = (pt.Y - _lastImageDestRect.Y) / displayScale;

            var (cropOffX, cropOffY) = GetGridCropOffset(vm, vm.CurrentAlignmentGrid);
            int gridX = (int)Math.Round(localX + cropOffX);
            int gridY = (int)Math.Round(localY + cropOffY);

            if (pointerPoint.Properties.IsLeftButtonPressed)
            {
                vm.AddManualAlignmentPoint(gridX, gridY);
                InvalidateVisual();
            }
            else if (pointerPoint.Properties.IsRightButtonPressed)
            {
                vm.RemoveManualAlignmentPoint(gridX, gridY);
                InvalidateVisual();
            }

            return; // Le cadre de crop ne bouge jamais lors de l'interaction avec les points d'alignement
        }

        // Si la grille d'alignement n'est pas active et que le mode Surface (AFB) est sélectionné
        if (vm.SelectedStabilisationModeIndex == 2)
        {
            _isDragging = true;
            UpdateTargetFromPointer(pt);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var pt = e.GetPosition(this);

        if (_isDrawingLiveRoi)
        {
            _liveRoiDragCurrent = new Point(
                Math.Clamp(pt.X, _lastImageDestRect.X, _lastImageDestRect.Right),
                Math.Clamp(pt.Y, _lastImageDestRect.Y, _lastImageDestRect.Bottom));
            InvalidateVisual();
            return;
        }

        if (_isDraggingSplit && _lastImageDestRect.Width > 10)
        {
            _splitRatio = Math.Clamp((pt.X - _lastImageDestRect.X) / _lastImageDestRect.Width, 0.02, 0.98);
            InvalidateVisual();
            return;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            if (_renderedFrame is not null && _lastImageDestRect.Contains(pt) && _lastImageDestRect.Width > 2 && _lastImageDestRect.Height > 2)
            {
                int imgX = (int)Math.Clamp(Math.Floor((pt.X - _lastImageDestRect.X) / _lastImageDestRect.Width * _renderedFrame.Width), 0, _renderedFrame.Width - 1);
                int imgY = (int)Math.Clamp(Math.Floor((pt.Y - _lastImageDestRect.Y) / _lastImageDestRect.Height * _renderedFrame.Height), 0, _renderedFrame.Height - 1);
                vm.UpdateHoverPixelReadout(LiveDisplayFxProcessor.SamplePixelReadout(_renderedFrame, imgX, imgY));
            }
            else
            {
                vm.ClearHoverPixelReadout();
            }

            if (vm.IsWorkflowLiveStacking)
            {
                if (vm.IsLiveRoiDrawMode)
                {
                    Cursor = new Cursor(StandardCursorType.Cross);
                }
                else if (_beforeFrame is not null && _beforeBitmap is not null && _lastImageDestRect.Contains(pt))
                {
                    double splitX = _lastImageDestRect.X + _lastImageDestRect.Width * _splitRatio;
                    Cursor = Math.Abs(pt.X - splitX) <= 12
                        ? new Cursor(StandardCursorType.SizeWestEast)
                        : Cursor.Default;
                }
                else
                {
                    Cursor = Cursor.Default;
                }
            }
            else
            {
                Cursor = (vm.IsFileWorkflowMode && !vm.IsWorkflowPreProcessingOnly && vm.IsAlignmentGridVisible)
                    ? new Cursor(StandardCursorType.Cross)
                    : Cursor.Default;
            }
        }

        if (_isDragging)
        {
            UpdateTargetFromPointer(pt);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _isDragging = false;
        if (_isDrawingLiveRoi)
        {
            _isDrawingLiveRoi = false;
            e.Pointer.Capture(null);

            if (DataContext is MainWindowViewModel vm && _renderedFrame is not null &&
                _lastImageDestRect.Width > 4 && _lastImageDestRect.Height > 4)
            {
                double x0 = Math.Min(_liveRoiDragStart.X, _liveRoiDragCurrent.X);
                double y0 = Math.Min(_liveRoiDragStart.Y, _liveRoiDragCurrent.Y);
                double x1 = Math.Max(_liveRoiDragStart.X, _liveRoiDragCurrent.X);
                double y1 = Math.Max(_liveRoiDragStart.Y, _liveRoiDragCurrent.Y);

                int imgX = (int)Math.Round((x0 - _lastImageDestRect.X) / _lastImageDestRect.Width * _renderedFrame.Width);
                int imgY = (int)Math.Round((y0 - _lastImageDestRect.Y) / _lastImageDestRect.Height * _renderedFrame.Height);
                int imgW = (int)Math.Round((x1 - x0) / _lastImageDestRect.Width * _renderedFrame.Width);
                int imgH = (int)Math.Round((y1 - y0) / _lastImageDestRect.Height * _renderedFrame.Height);
                if (imgW >= 32 && imgH >= 32)
                {
                    vm.ApplyLiveMouseRoi(imgX, imgY, imgW, imgH);
                }
            }
            InvalidateVisual();
        }
        if (_isDraggingSplit)
        {
            _isDraggingSplit = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (DataContext is MainWindowViewModel vm)
        {
            vm.ClearHoverPixelReadout();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDragging = false;
        _isDraggingSplit = false;
        _isDrawingLiveRoi = false;
    }

    private void UpdateTargetFromPointer(Point pt)
    {
        if (DataContext is not MainWindowViewModel vm || _renderedFrame is null) return;
        if (_lastImageDestRect.Width <= 10 || _lastImageDestRect.Height <= 10) return;

        double relX = Math.Clamp((pt.X - _lastImageDestRect.X) / _lastImageDestRect.Width, 0.02, 0.98);
        double relY = Math.Clamp((pt.Y - _lastImageDestRect.Y) / _lastImageDestRect.Height, 0.02, 0.98);

        int fullW = vm.SelectedSourceFile?.Width ?? _renderedFrame.Width;
        int fullH = vm.SelectedSourceFile?.Height ?? _renderedFrame.Height;

        int imgX = (int)Math.Round(relX * fullW);
        int imgY = (int)Math.Round(relY * fullH);

        vm.SetAnchorOrCropTarget(imgX, imgY);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        context.FillRectangle(BgBrush, bounds);

        if (DataContext is not MainWindowViewModel vm || _renderedFrame is null || _bitmap is null)
        {
            DrawEmptyPlaceholder(context, bounds);
            return;
        }

        var (destRect, displayScale, fullToScreenScale) = CalculateLayout(bounds, _renderedFrame.Width, _renderedFrame.Height);
        _lastImageDestRect = destRect;

        if (vm.IsWorkflowLiveStacking && _beforeFrame is not null && _beforeBitmap is not null)
        {
            double splitX = destRect.X + destRect.Width * _splitRatio;
            var leftRect = new Rect(destRect.X, destRect.Y, Math.Max(0, splitX - destRect.X), destRect.Height);
            var rightRect = new Rect(splitX, destRect.Y, Math.Max(0, destRect.Right - splitX), destRect.Height);

            using (context.PushClip(leftRect))
            {
                context.DrawImage(_beforeBitmap, new Rect(0, 0, _beforeBitmap.PixelSize.Width, _beforeBitmap.PixelSize.Height), destRect);
            }
            using (context.PushClip(rightRect))
            {
                context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), destRect);
            }

            context.DrawRectangle(null, FrameBorderPen, destRect);
            DrawSplitDivider(context, destRect, splitX);
            if (vm.LiveReticuleModeIndex > 0)
            {
                DrawLiveReticuleOverlay(context, vm, destRect);
            }
            if (_isDrawingLiveRoi)
            {
                DrawLiveRoiSelectionBox(context, destRect);
            }
            return;
        }

        context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), destRect);
        context.DrawRectangle(null, FrameBorderPen, destRect);

        if (vm.IsWorkflowLiveStacking)
        {
            if (vm.LiveReticuleModeIndex > 0)
            {
                DrawLiveReticuleOverlay(context, vm, destRect);
            }
            if (_isDrawingLiveRoi)
            {
                DrawLiveRoiSelectionBox(context, destRect);
            }
        }

        DrawOverlays(context, vm, destRect, displayScale, fullToScreenScale);
    }

    private void DrawLiveRoiSelectionBox(DrawingContext context, Rect destRect)
    {
        double x = Math.Clamp(Math.Min(_liveRoiDragStart.X, _liveRoiDragCurrent.X), destRect.X, destRect.Right);
        double y = Math.Clamp(Math.Min(_liveRoiDragStart.Y, _liveRoiDragCurrent.Y), destRect.Y, destRect.Bottom);
        double w = Math.Max(2, Math.Min(destRect.Right, Math.Max(_liveRoiDragStart.X, _liveRoiDragCurrent.X)) - x);
        double h = Math.Max(2, Math.Min(destRect.Bottom, Math.Max(_liveRoiDragStart.Y, _liveRoiDragCurrent.Y)) - y);
        var roiRect = new Rect(x, y, w, h);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(30, 34, 197, 94)), CropPen, roiRect);

        if (_renderedFrame is not null && destRect.Width > 4 && destRect.Height > 4)
        {
            int rw = (int)Math.Round(w / destRect.Width * _renderedFrame.Width);
            int rh = (int)Math.Round(h / destRect.Height * _renderedFrame.Height);
            DrawSplitBadge(context, $"{rw}×{rh}", x, Math.Max(destRect.Y, y - 22), alignRight: false);
        }
    }

    private void DrawLiveReticuleOverlay(DrawingContext context, MainWindowViewModel vm, Rect destRect)
    {
        bool isNightVision = Avalonia.Application.Current?.ActualThemeVariant == CassiniFlow.Desktop.Theme.ThemeService.NightVisionVariant;
        Color retColor = isNightVision ? Color.FromArgb(200, 248, 113, 113) : Color.FromArgb(190, 56, 189, 248);
        var pen = new Pen(new SolidColorBrush(retColor), 1.1);
        var dashedPen = new Pen(new SolidColorBrush(Color.FromArgb(140, retColor.R, retColor.G, retColor.B)), 1.0, new DashStyle([5, 4], 0));

        double cx = destRect.X + destRect.Width * 0.5;
        double cy = destRect.Y + destRect.Height * 0.5;
        double minDim = Math.Min(destRect.Width, destRect.Height);

        var mode = (LiveReticuleMode)Math.Clamp(vm.LiveReticuleModeIndex, 0, 4);
        if (mode is LiveReticuleMode.Crosshair or LiveReticuleMode.MultiReticule)
        {
            const double gap = 10;
            context.DrawLine(pen, new Point(destRect.X, cy), new Point(cx - gap, cy));
            context.DrawLine(pen, new Point(cx + gap, cy), new Point(destRect.Right, cy));
            context.DrawLine(pen, new Point(cx, destRect.Y), new Point(cx, cy - gap));
            context.DrawLine(pen, new Point(cx, cy + gap), new Point(cx, destRect.Bottom));
        }

        if (mode is LiveReticuleMode.Circle or LiveReticuleMode.MultiReticule)
        {
            context.DrawEllipse(null, pen, new Point(cx, cy), minDim * 0.12, minDim * 0.12);
            context.DrawEllipse(null, pen, new Point(cx, cy), minDim * 0.25, minDim * 0.25);
            context.DrawEllipse(null, dashedPen, new Point(cx, cy), minDim * 0.40, minDim * 0.40);
        }

        if (mode == LiveReticuleMode.MultiReticule)
        {
            context.DrawLine(dashedPen, new Point(destRect.X + destRect.Width / 3.0, destRect.Y), new Point(destRect.X + destRect.Width / 3.0, destRect.Bottom));
            context.DrawLine(dashedPen, new Point(destRect.X + destRect.Width * 2.0 / 3.0, destRect.Y), new Point(destRect.X + destRect.Width * 2.0 / 3.0, destRect.Bottom));
            context.DrawLine(dashedPen, new Point(destRect.X, destRect.Y + destRect.Height / 3.0), new Point(destRect.Right, destRect.Y + destRect.Height / 3.0));
            context.DrawLine(dashedPen, new Point(destRect.X, destRect.Y + destRect.Height * 2.0 / 3.0), new Point(destRect.Right, destRect.Y + destRect.Height * 2.0 / 3.0));
        }

        if (mode == LiveReticuleMode.Collimation)
        {
            double targetCx = cx;
            double targetCy = cy;
            double innerCx = cx;
            double innerCy = cy;
            if (_renderedFrame is not null && vm.LiveCollimationMeasurement is { IsValid: true } col)
            {
                targetCx = destRect.X + (col.CenterX / _renderedFrame.Width) * destRect.Width;
                targetCy = destRect.Y + (col.CenterY / _renderedFrame.Height) * destRect.Height;
                innerCx = destRect.X + (col.InnerCenterX / _renderedFrame.Width) * destRect.Width;
                innerCy = destRect.Y + (col.InnerCenterY / _renderedFrame.Height) * destRect.Height;
            }

            for (int r = 1; r <= 4; r++)
            {
                double rad = minDim * (0.08 * r);
                context.DrawEllipse(null, r == 4 ? pen : dashedPen, new Point(targetCx, targetCy), rad, rad);
            }
            var innerPen = new Pen(new SolidColorBrush(isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(251, 191, 36)), 1.5);
            context.DrawLine(innerPen, new Point(innerCx - 8, innerCy), new Point(innerCx + 8, innerCy));
            context.DrawLine(innerPen, new Point(innerCx, innerCy - 8), new Point(innerCx, innerCy + 8));
        }
    }

    private void DrawSplitDivider(DrawingContext context, Rect destRect, double splitX)
    {
        var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)), 3.0);
        var linePen = new Pen(new SolidColorBrush(Color.FromArgb(240, 56, 189, 248)), 1.6);
        context.DrawLine(haloPen, new Point(splitX, destRect.Y), new Point(splitX, destRect.Bottom));
        context.DrawLine(linePen, new Point(splitX, destRect.Y), new Point(splitX, destRect.Bottom));

        double cy = destRect.Y + destRect.Height * 0.5;
        var handleFill = new SolidColorBrush(Color.FromArgb(220, 15, 23, 42));
        context.DrawEllipse(handleFill, linePen, new Point(splitX, cy), 13, 13);

        var culture = Loc.IsEnglish ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo("fr-FR");
        var arrows = new FormattedText("◀ ▶", culture, FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.White);
        context.DrawText(arrows, new Point(splitX - arrows.Width * 0.5, cy - arrows.Height * 0.5));

        if (!string.IsNullOrEmpty(_leftLabel) && splitX - destRect.X > 60)
        {
            DrawSplitBadge(context, _leftLabel, destRect.X + 8, destRect.Y + 8, alignRight: false);
        }
        if (!string.IsNullOrEmpty(_rightLabel) && destRect.Right - splitX > 80)
        {
            DrawSplitBadge(context, _rightLabel, destRect.Right - 8, destRect.Y + 8, alignRight: true);
        }
    }

    private static void DrawSplitBadge(DrawingContext context, string text, double anchorX, double y, bool alignRight)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 11, Brushes.White);
        double w = ft.Width + 12;
        double h = ft.Height + 6;
        double x = alignRight ? anchorX - w : anchorX;
        var bg = new SolidColorBrush(Color.FromArgb(190, 15, 23, 42));
        var border = new Pen(new SolidColorBrush(Color.FromArgb(120, 148, 163, 184)), 1.0);
        context.DrawRectangle(bg, border, new Rect(x, y, w, h), 4, 4);
        context.DrawText(ft, new Point(x + 6, y + 3));
    }

    private void DrawEmptyPlaceholder(DrawingContext context, Rect bounds)
    {
        bool isLive = (DataContext as MainWindowViewModel)?.IsWorkflowLiveStacking == true;
        string prompt = Loc.Get(isLive ? "LiveStacking.ViewerIdlePrompt" : "Viewer.NoVideoPrompt");
        var culture = Loc.IsEnglish ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo("fr-FR");

        var ft = new FormattedText(
            prompt,
            culture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            13,
            TextMutedBrush)
        {
            TextAlignment = TextAlignment.Center
        };

        double textX = Math.Max(10, (bounds.Width - ft.Width) / 2);
        double textY = Math.Max(10, (bounds.Height - ft.Height) / 2);
        context.DrawText(ft, new Point(textX, textY));
    }

    private (Rect DestRect, double DisplayScale, double FullToScreenScale) CalculateLayout(Rect bounds, int frameWidth, int frameHeight)
    {
        double availW = Math.Max(16, bounds.Width - 16);
        double availH = Math.Max(16, bounds.Height - 16);
        double displayScale = Math.Min(availW / frameWidth, availH / frameHeight);
        double drawW = frameWidth * displayScale;
        double drawH = frameHeight * displayScale;
        double offsetX = (bounds.Width - drawW) * 0.5;
        double offsetY = (bounds.Height - drawH) * 0.5;

        double fullToScreenScale = displayScale * _previewScale;
        return (new Rect(offsetX, offsetY, drawW, drawH), displayScale, fullToScreenScale);
    }

    private void DrawOverlays(
        DrawingContext context,
        MainWindowViewModel vm,
        Rect destRect,
        double displayScale,
        double fullToScreenScale)
    {
        if (!vm.IsWorkflowPreProcessingOnly && vm.IsAlignmentGridVisible && vm.CurrentAlignmentGrid is not null && vm.CurrentAlignmentGrid.Points.Count > 0)
        {
            DrawAlignmentGridOverlay(context, vm, vm.CurrentAlignmentGrid, destRect, displayScale, fullToScreenScale);
        }

        if (!vm.ShowOverlayBoxes || vm.PreviewCroppedOutput || _renderedDetection is null)
            return;

        switch (vm.SelectedStabilisationModeIndex)
        {
            case 1: // Object / Planetary
                DrawPlanetaryOverlay(context, vm, _renderedDetection, destRect, displayScale, fullToScreenScale);
                break;

            case 2: // Surface Feature (AFB)
                DrawSurfaceFeatureOverlay(context, vm, destRect, fullToScreenScale);
                break;

            default: // None / manual crop
                if (vm.EnableCropping)
                {
                    DrawDefaultCropOverlay(context, vm, destRect, fullToScreenScale);
                }
                break;
        }
    }

    private (double CropStartX, double CropStartY) GetCropBoxOriginInFullFrame(MainWindowViewModel vm, int fullWidth, int fullHeight)
    {
        double cw = vm.CropWidth;
        double ch = vm.CropHeight;
        if (vm.SelectedRotationIndex is 1 or 2) (cw, ch) = (ch, cw);

        double targetX, targetY;
        switch (vm.SelectedStabilisationModeIndex)
        {
            case 1: // Planetary / Object
                targetX = (vm.CentreObjectInFrame && _renderedDetection is not null)
                    ? _renderedDetection.CentroidX
                    : fullWidth / 2.0;
                targetY = (vm.CentreObjectInFrame && _renderedDetection is not null)
                    ? _renderedDetection.CentroidY
                    : fullHeight / 2.0;
                break;

            case 2: // Surface Feature (AFB)
                targetX = vm.TargetBoxX;
                targetY = vm.TargetBoxY;
                break;

            default:
                targetX = fullWidth / 2.0;
                targetY = fullHeight / 2.0;
                break;
        }

        double startX = targetX - (cw / 2.0) - vm.CropOffsetX;
        double startY = targetY - (ch / 2.0) - vm.CropOffsetY;
        return (startX, startY);
    }

    private (double CropOffsetX, double CropOffsetY) GetGridCropOffset(MainWindowViewModel vm, AlignmentGrid? grid)
    {
        if (_renderedFrame is null)
            return (0, 0);

        if (!vm.EnableCropping)
            return (0, 0);

        bool isCurrentCropped = vm.PreviewCroppedOutput;
        int gridW = grid?.FrameWidth ?? 0;
        int gridH = grid?.FrameHeight ?? 0;

        // Une grille est en coordonnées recadrées si sa dimension correspond à la zone de crop (en tenant compte de la rotation) ou n'est pas encore définie
        double expectedCropW = vm.CropWidth;
        double expectedCropH = vm.CropHeight;
        if (vm.SelectedRotationIndex is 1 or 2) (expectedCropW, expectedCropH) = (expectedCropH, expectedCropW);
        bool isGridInCropSpace = gridW <= 0 || (gridW <= expectedCropW + 2 && gridH <= expectedCropH + 2);

        if (isGridInCropSpace)
        {
            if (isCurrentCropped)
            {
                // Vue recadrée + Grille en coordonnées recadrées : pas de décalage
                return (0, 0);
            }
            else
            {
                // Vue plein cadre + Grille en coordonnées recadrées : on projette dans la boîte de crop
                var (startX, startY) = GetCropBoxOriginInFullFrame(vm, _renderedFrame.Width, _renderedFrame.Height);
                return (-startX, -startY);
            }
        }
        else
        {
            if (isCurrentCropped)
            {
                // Vue recadrée + Grille en plein cadre : translation vers l'origine du crop
                int fullW = vm.SelectedSourceFile?.Width ?? gridW;
                int fullH = vm.SelectedSourceFile?.Height ?? gridH;
                var (startX, startY) = GetCropBoxOriginInFullFrame(vm, fullW, fullH);
                return (startX, startY);
            }
            else
            {
                // Vue plein cadre + Grille en plein cadre : pas de décalage
                return (0, 0);
            }
        }
    }

    private void DrawAlignmentGridOverlay(
        DrawingContext context,
        MainWindowViewModel vm,
        AlignmentGrid grid,
        Rect destRect,
        double displayScale,
        double fullToScreenScale)
    {
        var (cropOffsetX, cropOffsetY) = GetGridCropOffset(vm, grid);

        foreach (var ap in grid.Points)
        {
            // Ne pas afficher les points élagués (ciel noir) pour éviter l'encombrement visuel
            if (!ap.IsActive)
                continue;

            double localX = ap.X - cropOffsetX;
            double localY = ap.Y - cropOffsetY;

            // Vérifier que le point se situe dans la zone de rendu active
            if (_renderedFrame is not null && (localX < 0 || localX > _renderedFrame.Width || localY < 0 || localY > _renderedFrame.Height))
                continue;

            double cx = destRect.X + (localX * displayScale);
            double cy = destRect.Y + (localY * displayScale);
            double halfSize = (ap.Size / 2.0) * displayScale;

            context.DrawRectangle(null, ActiveApPen, new Rect(cx - halfSize, cy - halfSize, halfSize * 2, halfSize * 2));
            context.DrawEllipse(ActiveApPen.Brush, null, new Point(cx, cy), 1.5, 1.5);
        }

        if (grid.AnchorPoint.X >= 0 && grid.AnchorPoint.Y >= 0)
        {
            double localAnchorX = grid.AnchorPoint.X - cropOffsetX;
            double localAnchorY = grid.AnchorPoint.Y - cropOffsetY;

            if (_renderedFrame is null || (localAnchorX >= 0 && localAnchorX <= _renderedFrame.Width && localAnchorY >= 0 && localAnchorY <= _renderedFrame.Height))
            {
                double ax = destRect.X + (localAnchorX * displayScale);
                double ay = destRect.Y + (localAnchorY * displayScale);
                context.DrawEllipse(null, AnchorPen, new Point(ax, ay), 6, 6);
                context.DrawEllipse(AnchorPen.Brush, null, new Point(ax, ay), 2, 2);
            }
        }
    }

    private static void DrawPlanetaryOverlay(
        DrawingContext context,
        MainWindowViewModel vm,
        DetectionResult detection,
        Rect destRect,
        double displayScale,
        double fullToScreenScale)
    {
        double cx = destRect.X + (detection.CentroidX * displayScale) - (vm.CropOffsetX * fullToScreenScale);
        double cy = destRect.Y + (detection.CentroidY * displayScale) - (vm.CropOffsetY * fullToScreenScale);

        if (vm.EnableCropping)
        {
            double cw = vm.CropWidth * fullToScreenScale;
            double ch = vm.CropHeight * fullToScreenScale;
            if (vm.SelectedRotationIndex is 1 or 2) (cw, ch) = (ch, cw);
            context.DrawRectangle(null, CropPen, new Rect(cx - cw / 2, cy - ch / 2, cw, ch));
        }

        context.DrawLine(CrossPen, new Point(cx - 10, cy), new Point(cx + 10, cy));
        context.DrawLine(CrossPen, new Point(cx, cy - 10), new Point(cx, cy + 10));
    }

    private static void DrawSurfaceFeatureOverlay(
        DrawingContext context,
        MainWindowViewModel vm,
        Rect destRect,
        double fullToScreenScale)
    {
        double bx = destRect.X + vm.TargetBoxX * fullToScreenScale;
        double by = destRect.Y + vm.TargetBoxY * fullToScreenScale;

        if (vm.EnableCropping)
        {
            double cw = vm.CropWidth * fullToScreenScale;
            double ch = vm.CropHeight * fullToScreenScale;
            context.DrawRectangle(null, CropPen, new Rect(bx - cw / 2, by - ch / 2, cw, ch));
        }

        double aoiW = 160 * fullToScreenScale;
        double aoiH = 160 * fullToScreenScale;
        context.DrawRectangle(null, AoiPen, new Rect(bx - aoiW / 2, by - aoiH / 2, aoiW, aoiH));

        double afbW = vm.AfbSize * fullToScreenScale;
        double afbH = vm.AfbSize * fullToScreenScale;
        context.DrawRectangle(null, AfbPen, new Rect(bx - afbW / 2, by - afbH / 2, afbW, afbH));
    }

    private static void DrawDefaultCropOverlay(
        DrawingContext context,
        MainWindowViewModel vm,
        Rect destRect,
        double fullToScreenScale)
    {
        double cx = destRect.X + destRect.Width * 0.5 - (vm.CropOffsetX * fullToScreenScale);
        double cy = destRect.Y + destRect.Height * 0.5 - (vm.CropOffsetY * fullToScreenScale);
        double cw = vm.CropWidth * fullToScreenScale;
        double ch = vm.CropHeight * fullToScreenScale;
        if (vm.SelectedRotationIndex is 1 or 2) (cw, ch) = (ch, cw);
        context.DrawRectangle(null, CropPen, new Rect(cx - cw / 2, cy - ch / 2, cw, ch));
    }

    private unsafe void EnsureBitmapAndBlit(ref WriteableBitmap? targetBitmap, AstroFrame frame, int threshold8Bit, bool highlightRed)
    {
        if (targetBitmap is null || targetBitmap.PixelSize.Width != frame.Width || targetBitmap.PixelSize.Height != frame.Height)
        {
            targetBitmap?.Dispose();
            targetBitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }

        using var fb = targetBitmap.Lock();
        byte* ptr = (byte*)fb.Address;
        int stride = fb.RowBytes;
        int w = frame.Width;
        int h = frame.Height;
        ushort thresh16 = (ushort)(threshold8Bit * 257);

        fixed (ushort* pData = frame.Data)
        {
            switch (frame.Channels)
            {
                case 1:
                    BlitMonochrome(pData, ptr, w, h, stride, thresh16, highlightRed);
                    break;
                case 3:
                default:
                    BlitColorRgb(pData, ptr, w, h, stride, thresh16, highlightRed);
                    break;
            }
        }
    }

    private static unsafe void BlitMonochrome(
        ushort* pData,
        byte* ptr,
        int w,
        int h,
        int stride,
        ushort thresh16,
        bool highlightRed)
    {
        for (int y = 0; y < h; y++)
        {
            byte* row = ptr + y * stride;
            int rowOffset = y * w;

            if (highlightRed)
            {
                for (int x = 0; x < w; x++)
                {
                    ushort v = pData[rowOffset + x];
                    byte g = (byte)(v >> 8);
                    int d = x * 4;
                    if (v >= thresh16)
                    {
                        row[d] = (byte)(g >> 2);
                        row[d + 1] = (byte)(g >> 2);
                        row[d + 2] = 255;
                        row[d + 3] = 255;
                    }
                    else
                    {
                        row[d] = g;
                        row[d + 1] = g;
                        row[d + 2] = g;
                        row[d + 3] = 255;
                    }
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    byte g = (byte)(pData[rowOffset + x] >> 8);
                    int d = x * 4;
                    row[d] = g;
                    row[d + 1] = g;
                    row[d + 2] = g;
                    row[d + 3] = 255;
                }
            }
        }
    }

    private static unsafe void BlitColorRgb(
        ushort* pData,
        byte* ptr,
        int w,
        int h,
        int stride,
        ushort thresh16,
        bool highlightRed)
    {
        for (int y = 0; y < h; y++)
        {
            byte* row = ptr + y * stride;
            int rowOffset = y * w;

            if (highlightRed)
            {
                for (int x = 0; x < w; x++)
                {
                    int s = (rowOffset + x) * 3;
                    ushort sr = pData[s], sg = pData[s + 1], sb = pData[s + 2];
                    byte r = (byte)(sr >> 8);
                    byte g = (byte)(sg >> 8);
                    byte b = (byte)(sb >> 8);

                    ushort maxSample = sr >= sg ? (sr >= sb ? sr : sb) : (sg >= sb ? sg : sb);
                    if (maxSample >= thresh16)
                    {
                        r = 255;
                        g = (byte)(g >> 2);
                        b = (byte)(b >> 2);
                    }

                    int d = x * 4;
                    row[d] = b;
                    row[d + 1] = g;
                    row[d + 2] = r;
                    row[d + 3] = 255;
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    int s = (rowOffset + x) * 3;
                    int d = x * 4;
                    row[d] = (byte)(pData[s + 2] >> 8);     // b
                    row[d + 1] = (byte)(pData[s + 1] >> 8); // g
                    row[d + 2] = (byte)(pData[s] >> 8);     // r
                    row[d + 3] = 255;
                }
            }
        }
    }
}
