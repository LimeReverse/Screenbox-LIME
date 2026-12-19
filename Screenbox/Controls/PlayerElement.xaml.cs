using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.WinUI;
using Screenbox.Core.Messages;
using Screenbox.Core.ViewModels;
using Screenbox.Dialogs;
using Screenbox.Helpers;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

// The User Control item template is documented at https://go.microsoft.com/fwlink/?LinkId=234236

namespace Screenbox.Controls;

public sealed partial class PlayerElement : UserControl,
    IRecipient<LoginDialogRequestMessage>,
    IRecipient<QuestionDialogRequestMessage>
{
    public static readonly DependencyProperty ButtonMarginProperty = DependencyProperty.Register(
        nameof(ButtonMargin),
        typeof(Thickness),
        typeof(PlayerElement),
        new PropertyMetadata(default(Thickness)));

    public Thickness ButtonMargin
    {
        get => (Thickness)GetValue(ButtonMarginProperty);
        set => SetValue(ButtonMarginProperty, value);
    }

    private const double MinZoomFactor = 1.0;
    private const double MaxZoomFactor = 5.0;
    private const double WheelZoomStepFactor = 1.15;
    private const double KeyboardZoomStepFactor = 1.25;
    private const double MiddleClickDragThreshold = 3.0;
    private const double ZoomSnapToMinThreshold = 1.005;
    private const double MinSwapChainLongEdge = 1920.0;
    private const double MaxSwapChainLongEdge = 3840.0;
    private const double PanelSizeChangeTolerance = 0.5;
    private static readonly TimeSpan ZoomIndicatorDuration = TimeSpan.FromMilliseconds(1200);
    private static readonly long MiddleTapSuppressionTicks = (long)(Stopwatch.Frequency * 0.25);

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _zoomIndicatorTimer;
    private readonly GestureRecognizer _gestureRecognizer;
    private readonly RectangleGeometry _viewportClipGeometry = new();
    private bool _isUnloaded;
    private bool _shouldSuppressNextClick;
    private uint? _trackedPointerId;
    private uint? _middlePointerId;
    private Point _middlePressPosition;
    private Point _middleLastPosition;
    private bool _middleMovedBeyondThreshold;
    private long _suppressMiddleTapUntilTicks;
    private Size _viewportSize;
    private Size _panelSize;
    private Size _naturalVideoSize;
    private double _zoomFactor = MinZoomFactor;
    private double _translateX;
    private double _translateY;

    public event RoutedEventHandler? Click;

    internal PlayerElementViewModel ViewModel => (PlayerElementViewModel)DataContext;

    public PlayerElement()
    {
        this.InitializeComponent();
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _zoomIndicatorTimer = _dispatcherQueue.CreateTimer();
        DataContext = Ioc.Default.GetRequiredService<PlayerElementViewModel>();

        _gestureRecognizer = new GestureRecognizer
        {
            GestureSettings = GestureSettings.Hold | GestureSettings.HoldWithMouse,
        };

        _gestureRecognizer.Holding += GestureRecognizer_OnHolding;
        ViewModel.ClearViewRequested += ViewModel_OnResetZoomRequested;
        ViewModel.ResetZoomRequested += ViewModel_OnResetZoomRequested;
        ViewModel.NaturalVideoSizeChanged += ViewModel_OnNaturalVideoSizeChanged;
        VlcVideoView.DpiScaleChanged += VlcVideoView_OnDpiScaleChanged;
        VideoViewportClip.Clip = _viewportClipGeometry;

        WeakReferenceMessenger.Default.Register<LoginDialogRequestMessage>(this);
        WeakReferenceMessenger.Default.Register<QuestionDialogRequestMessage>(this);
    }

    /// <summary>
    /// Zooms the video in around the center of the viewport.
    /// </summary>
    public void ZoomIn()
    {
        ZoomAroundCenter(_zoomFactor * KeyboardZoomStepFactor);
    }

    /// <summary>
    /// Zooms the video out around the center of the viewport.
    /// </summary>
    public void ZoomOut()
    {
        ZoomAroundCenter(_zoomFactor / KeyboardZoomStepFactor);
    }

    /// <summary>
    /// Resets the video viewport zoom and pan transform to 100%.
    /// </summary>
    /// <param name="showIndicator"><see langword="true"/> to briefly display the zoom badge; otherwise, <see langword="false"/>.</param>
    public void ResetZoom(bool showIndicator = true)
    {
        bool wasZoomed = _zoomFactor > MinZoomFactor;
        _zoomFactor = MinZoomFactor;
        ApplyCenteredFitTransform();

        if (showIndicator)
        {
            ShowZoomIndicator(MinZoomFactor);
        }
        else if (wasZoomed)
        {
            HideZoomIndicator();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        ViewModel.ClearViewRequested -= ViewModel_OnResetZoomRequested;
        ViewModel.ResetZoomRequested -= ViewModel_OnResetZoomRequested;
        ViewModel.NaturalVideoSizeChanged -= ViewModel_OnNaturalVideoSizeChanged;
        VlcVideoView.DpiScaleChanged -= VlcVideoView_OnDpiScaleChanged;
        _zoomIndicatorTimer.Stop();
        ClearMiddleButtonState(suppressTap: false);

        if (_gestureRecognizer is not null)
        {
            _gestureRecognizer.CompleteGesture();
            _gestureRecognizer.GestureSettings = GestureSettings.None;
            _gestureRecognizer.Holding -= GestureRecognizer_OnHolding;
        }
    }

    private void ViewModel_OnResetZoomRequested(object? sender, EventArgs e)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            ResetZoom(showIndicator: false);
        });
    }

    private void ViewModel_OnNaturalVideoSizeChanged(object? sender, Size videoSize)
    {
        if (_dispatcherQueue.HasThreadAccess)
        {
            ApplyNaturalVideoSize(videoSize);
            return;
        }

        _dispatcherQueue.TryEnqueue(() => ApplyNaturalVideoSize(videoSize));
    }

    private void ApplyNaturalVideoSize(Size videoSize)
    {
        if (_isUnloaded) return;

        bool hasOldCenter = TryGetNormalizedViewportCenter(
            GetViewportWidth(),
            GetViewportHeight(),
            GetPanelWidth(),
            GetPanelHeight(),
            out double uCenter,
            out double vCenter);

        _naturalVideoSize = videoSize;
        UpdateVideoPanelSize();
        ReapplyViewportTransform(hasOldCenter && _zoomFactor > MinZoomFactor, uCenter, vCenter);
    }

    private void VlcVideoView_OnDpiScaleChanged(object? sender, EventArgs e)
    {
        if (_isUnloaded) return;

        bool hasOldCenter = TryGetNormalizedViewportCenter(
            GetViewportWidth(),
            GetViewportHeight(),
            GetPanelWidth(),
            GetPanelHeight(),
            out double uCenter,
            out double vCenter);

        UpdateVideoPanelSize();
        ReapplyViewportTransform(hasOldCenter && _zoomFactor > MinZoomFactor, uCenter, vCenter);
    }

    private void VideoViewportClip_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool hasOldCenter = TryGetNormalizedViewportCenter(
            GetViewportWidth(),
            GetViewportHeight(),
            GetPanelWidth(),
            GetPanelHeight(),
            out double uCenter,
            out double vCenter);

        _viewportSize = e.NewSize;
        UpdateViewportClip();
        ViewModel.UpdatePlayerViewSize(e.NewSize);
        UpdateVideoPanelSize();
        ReapplyViewportTransform(hasOldCenter && _zoomFactor > MinZoomFactor, uCenter, vCenter);
    }

    private void VlcVideoView_OnInitialized(object sender, VideoViewInitializedEventArgs e)
    {
        ViewModel.Initialize(e.SwapChainOptions);
    }

    private void VideoViewButton_OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_middlePointerId is not null || IsMiddleTapSuppressed())
        {
            e.Handled = true;
            return;
        }

        if (!IsEnabled) return;
        if (_shouldSuppressNextClick)
        {
            _shouldSuppressNextClick = false;
            return;
        }

        ViewModel.OnClick();
        Click?.Invoke(sender, e);
    }

    private void VideoViewButton_OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_middlePointerId is not null || IsMiddleTapSuppressed())
        {
            e.Handled = true;
            return;
        }

        if (!IsEnabled) return;
        ViewModel.OnClick();
        Click?.Invoke(sender, e);
    }

    private void VideoViewButton_OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_middlePointerId == e.Pointer.PointerId)
        {
            EndMiddleButtonInteraction(e.Pointer);
            e.Handled = IsEnabled;
            return;
        }

        CompleteGestureRecognizerGesture();
        VideoViewButton.ReleasePointerCapture(e.Pointer);
        e.Handled = IsEnabled;
    }

    private void VideoViewButton_OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_middlePointerId == e.Pointer.PointerId)
        {
            ClearMiddleButtonState(suppressTap: true);
        }
    }

    private void VideoViewButton_OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        if (_middlePointerId == e.Pointer.PointerId)
        {
            PointerPoint viewportPoint = e.GetCurrentPoint(VideoViewportClip);
            if (!viewportPoint.Properties.IsMiddleButtonPressed)
            {
                EndMiddleButtonInteraction(e.Pointer);
                return;
            }

            Point currentPosition = viewportPoint.Position;
            if (!_middleMovedBeyondThreshold &&
                (Math.Abs(currentPosition.X - _middlePressPosition.X) > MiddleClickDragThreshold ||
                 Math.Abs(currentPosition.Y - _middlePressPosition.Y) > MiddleClickDragThreshold))
            {
                _middleMovedBeyondThreshold = true;
            }

            if (_zoomFactor > MinZoomFactor)
            {
                double dx = currentPosition.X - _middleLastPosition.X;
                double dy = currentPosition.Y - _middleLastPosition.Y;
                if (dx != 0.0 || dy != 0.0)
                {
                    ApplyViewportTransform(_zoomFactor, _translateX + dx, _translateY + dy, showIndicator: false);
                }
            }

            _middleLastPosition = currentPosition;
            e.Handled = true;
            return;
        }

        if (ViewModel.IsHolding || _trackedPointerId != e.Pointer.PointerId || !_gestureRecognizer.IsActive)
            return;

        try
        {
            _gestureRecognizer.ProcessMoveEvents(e.GetIntermediatePoints(this));
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            CompleteGestureRecognizerGesture();
        }
    }

    private void VideoViewButton_OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        PointerPoint viewportPoint = e.GetCurrentPoint(VideoViewportClip);
        if (viewportPoint.Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed)
        {
            if (_gestureRecognizer.IsActive)
            {
                CompleteGestureRecognizerGesture();
            }

            _middlePointerId = e.Pointer.PointerId;
            _middlePressPosition = viewportPoint.Position;
            _middleLastPosition = viewportPoint.Position;
            _middleMovedBeyondThreshold = false;
            VideoViewButton.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        if (_middlePointerId is not null)
        {
            e.Handled = true;
            return;
        }

        // Clear any pending middle-click tap suppression so a normal left-click immediately
        // after a middle-click or middle-drag works on the first click.
        _suppressMiddleTapUntilTicks = 0;

        if (_gestureRecognizer.IsActive)
            CompleteGestureRecognizerGesture();

        try
        {
            _gestureRecognizer.ProcessDownEvent(e.GetCurrentPoint(this));
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            CompleteGestureRecognizerGesture();
            return;
        }

        _trackedPointerId = e.Pointer.PointerId;
        VideoViewButton.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void VideoViewButton_OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_middlePointerId == e.Pointer.PointerId)
        {
            bool shouldReset = IsEnabled && !_middleMovedBeyondThreshold;
            EndMiddleButtonInteraction(e.Pointer);

            if (shouldReset)
            {
                ResetZoom(showIndicator: true);
            }

            e.Handled = IsEnabled;
            return;
        }

        // Skip if no down event was processed, and recover gracefully if the
        // recognizer cannot process the event (e.g. non-chronological timestamps).
        if (IsEnabled && _trackedPointerId == e.Pointer.PointerId && _gestureRecognizer.IsActive)
        {
            try
            {
                _gestureRecognizer.ProcessUpEvent(e.GetCurrentPoint(this));
            }
            catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
            {
                CompleteGestureRecognizerGesture();
            }
        }

        if (_trackedPointerId == e.Pointer.PointerId)
        {
            _trackedPointerId = null;
        }

        VideoViewButton.ReleasePointerCapture(e.Pointer);
        e.Handled = IsEnabled;
    }

    private void VideoViewButton_OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        PointerPoint pointer = e.GetCurrentPoint(VideoViewportClip);
        PointerPointProperties properties = pointer.Properties;

        if (!properties.IsHorizontalMouseWheel)
        {
            bool isControlDown = IsControlKeyDown(e);
            bool shouldZoom = ViewModel.IsScrollToZoomEnabled ? !isControlDown : isControlDown;
            if (shouldZoom)
            {
                double steps = properties.MouseWheelDelta / 120.0;
                if (steps != 0.0)
                {
                    double factor = Math.Pow(WheelZoomStepFactor, steps);
                    ZoomAt(_zoomFactor * factor, pointer.Position);
                }

                e.Handled = true;
                return;
            }
        }

        ViewModel.ProcessPointerWheelInput(properties.MouseWheelDelta, properties.IsHorizontalMouseWheel);
        ViewModel.OnManipulationCompleted();
        e.Handled = true;
    }

    private void VideoViewButton_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (_middlePointerId is not null || IsMiddleTapSuppressed())
        {
            e.Handled = true;
            return;
        }

        if (!IsEnabled) return;

        ViewModel.ProcessSlideGesture(e.Delta.Translation, e.Cumulative.Translation);
    }

    private void VideoViewButton_OnManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (_middlePointerId is not null || IsMiddleTapSuppressed())
        {
            e.Handled = true;
            return;
        }

        if (!IsEnabled) return;

        ViewModel.ProcessSwipeGesture(e.Cumulative.Translation);
        ViewModel.OnManipulationCompleted();
    }

    private void ZoomAroundCenter(double targetZoom)
    {
        double width = GetViewportWidth();
        double height = GetViewportHeight();
        ZoomAt(targetZoom, new Point(width * 0.5, height * 0.5));
    }

    private void ZoomAt(double targetZoom, Point anchor)
    {
        if (!double.IsFinite(targetZoom))
        {
            return;
        }

        double oldZoom = _zoomFactor;
        if (targetZoom < oldZoom && targetZoom < ZoomSnapToMinThreshold)
        {
            targetZoom = MinZoomFactor;
        }

        double newZoom = Math.Clamp(targetZoom, MinZoomFactor, MaxZoomFactor);
        if (newZoom <= MinZoomFactor)
        {
            ApplyViewportTransform(MinZoomFactor, 0.0, 0.0, showIndicator: true);
            return;
        }

        double ratio = newZoom / oldZoom;
        double newTranslateX = anchor.X - ((anchor.X - _translateX) * ratio);
        double newTranslateY = anchor.Y - ((anchor.Y - _translateY) * ratio);
        ApplyViewportTransform(newZoom, newTranslateX, newTranslateY, showIndicator: true);
    }

    private void UpdateVideoPanelSize()
    {
        double targetDipW;
        double targetDipH;

        if (double.IsFinite(_naturalVideoSize.Width) && double.IsFinite(_naturalVideoSize.Height) &&
            _naturalVideoSize.Width > 0.0 && _naturalVideoSize.Height > 0.0)
        {
            double dpiScale = VlcVideoView.DpiScale;
            if (!double.IsFinite(dpiScale) || dpiScale <= 0.0)
            {
                dpiScale = 1.0;
            }

            double longEdge = Math.Max(_naturalVideoSize.Width, _naturalVideoSize.Height);
            double clampedLongEdge = Math.Clamp(longEdge, MinSwapChainLongEdge, MaxSwapChainLongEdge);
            double scaleToTarget = clampedLongEdge / longEdge;
            double targetPhysW = Math.Max(1.0, Math.Round(_naturalVideoSize.Width * scaleToTarget));
            double targetPhysH = Math.Max(1.0, Math.Round(_naturalVideoSize.Height * scaleToTarget));
            targetDipW = targetPhysW / dpiScale;
            targetDipH = targetPhysH / dpiScale;
        }
        else
        {
            targetDipW = GetViewportWidth();
            targetDipH = GetViewportHeight();
            if (targetDipW <= 0.0 || targetDipH <= 0.0)
            {
                return;
            }
        }

        if (double.IsNaN(VlcVideoView.Width) || double.IsNaN(VlcVideoView.Height) ||
            Math.Abs(VlcVideoView.Width - targetDipW) > PanelSizeChangeTolerance ||
            Math.Abs(VlcVideoView.Height - targetDipH) > PanelSizeChangeTolerance)
        {
            VlcVideoView.Width = targetDipW;
            VlcVideoView.Height = targetDipH;
        }

        _panelSize = new Size(VlcVideoView.Width, VlcVideoView.Height);
    }

    private void ApplyCenteredFitTransform()
    {
        ApplyViewportTransform(MinZoomFactor, 0.0, 0.0, showIndicator: false);
    }

    private void ReapplyViewportTransform(bool preserveCenter, double uCenter, double vCenter)
    {
        double viewportW = GetViewportWidth();
        double viewportH = GetViewportHeight();
        double panelW = GetPanelWidth();
        double panelH = GetPanelHeight();

        if (viewportW <= 0.0 || viewportH <= 0.0 || panelW <= 0.0 || panelH <= 0.0)
        {
            return;
        }

        if (preserveCenter && _zoomFactor > MinZoomFactor)
        {
            double fitScale = Math.Min(viewportW / panelW, viewportH / panelH);
            double scaledW = panelW * fitScale * _zoomFactor;
            double scaledH = panelH * fitScale * _zoomFactor;
            double tx = (viewportW * 0.5) - (uCenter * scaledW);
            double ty = (viewportH * 0.5) - (vCenter * scaledH);
            ApplyViewportTransform(_zoomFactor, tx, ty, showIndicator: false);
            return;
        }

        ApplyViewportTransform(_zoomFactor, 0.0, 0.0, showIndicator: false);
    }

    private void ApplyViewportTransform(double zoom, double translateX, double translateY, bool showIndicator)
    {
        double clampedZoom = Math.Clamp(zoom, MinZoomFactor, MaxZoomFactor);
        _zoomFactor = clampedZoom;

        double viewportW = GetViewportWidth();
        double viewportH = GetViewportHeight();
        double panelW = GetPanelWidth();
        double panelH = GetPanelHeight();

        if (viewportW > 0.0 && viewportH > 0.0 && panelW > 0.0 && panelH > 0.0)
        {
            double fitScale = Math.Min(viewportW / panelW, viewportH / panelH);
            double compositeScale = fitScale * clampedZoom;
            double scaledW = panelW * compositeScale;
            double scaledH = panelH * compositeScale;

            double clampedTx = scaledW <= viewportW
                ? (viewportW - scaledW) * 0.5
                : Math.Clamp(translateX, viewportW - scaledW, 0.0);
            double clampedTy = scaledH <= viewportH
                ? (viewportH - scaledH) * 0.5
                : Math.Clamp(translateY, viewportH - scaledH, 0.0);

            _translateX = clampedTx;
            _translateY = clampedTy;
            VlcVideoView.SetViewportTransform(compositeScale, clampedTx, clampedTy, clampedZoom);
        }
        else
        {
            _translateX = 0.0;
            _translateY = 0.0;
            VlcVideoView.SetViewportTransform(clampedZoom, 0.0, 0.0, clampedZoom);
        }

        UpdateViewportClip();

        if (showIndicator)
        {
            ShowZoomIndicator(clampedZoom);
        }
    }

    private bool TryGetNormalizedViewportCenter(
        double viewportW,
        double viewportH,
        double panelW,
        double panelH,
        out double uCenter,
        out double vCenter)
    {
        if (viewportW <= 0.0 || viewportH <= 0.0 || panelW <= 0.0 || panelH <= 0.0)
        {
            uCenter = 0.5;
            vCenter = 0.5;
            return false;
        }

        double fitScale = Math.Min(viewportW / panelW, viewportH / panelH);
        double scaledW = panelW * fitScale * _zoomFactor;
        double scaledH = panelH * fitScale * _zoomFactor;
        if (scaledW <= 0.0 || scaledH <= 0.0)
        {
            uCenter = 0.5;
            vCenter = 0.5;
            return false;
        }

        uCenter = ((viewportW * 0.5) - _translateX) / scaledW;
        vCenter = ((viewportH * 0.5) - _translateY) / scaledH;
        return double.IsFinite(uCenter) && double.IsFinite(vCenter);
    }

    private void UpdateViewportClip()
    {
        _viewportClipGeometry.Rect = new Rect(0, 0, GetViewportWidth(), GetViewportHeight());
        if (!ReferenceEquals(VideoViewportClip.Clip, _viewportClipGeometry))
        {
            VideoViewportClip.Clip = _viewportClipGeometry;
        }
    }

    private double GetPanelWidth()
    {
        if (double.IsFinite(_panelSize.Width) && _panelSize.Width > 0)
        {
            return _panelSize.Width;
        }

        if (double.IsFinite(VlcVideoView.Width) && VlcVideoView.Width > 0)
        {
            return VlcVideoView.Width;
        }

        return double.IsFinite(VlcVideoView.ActualWidth) && VlcVideoView.ActualWidth > 0
            ? VlcVideoView.ActualWidth
            : 0.0;
    }

    private double GetPanelHeight()
    {
        if (double.IsFinite(_panelSize.Height) && _panelSize.Height > 0)
        {
            return _panelSize.Height;
        }

        if (double.IsFinite(VlcVideoView.Height) && VlcVideoView.Height > 0)
        {
            return VlcVideoView.Height;
        }

        return double.IsFinite(VlcVideoView.ActualHeight) && VlcVideoView.ActualHeight > 0
            ? VlcVideoView.ActualHeight
            : 0.0;
    }

    private double GetViewportWidth()
    {
        if (double.IsFinite(_viewportSize.Width) && _viewportSize.Width > 0)
        {
            return _viewportSize.Width;
        }

        return double.IsFinite(VideoViewportClip.ActualWidth) && VideoViewportClip.ActualWidth > 0
            ? VideoViewportClip.ActualWidth
            : 0.0;
    }

    private double GetViewportHeight()
    {
        if (double.IsFinite(_viewportSize.Height) && _viewportSize.Height > 0)
        {
            return _viewportSize.Height;
        }

        return double.IsFinite(VideoViewportClip.ActualHeight) && VideoViewportClip.ActualHeight > 0
            ? VideoViewportClip.ActualHeight
            : 0.0;
    }

    private void ShowZoomIndicator(double zoom)
    {
        ZoomIndicatorText.Text = string.Create(CultureInfo.CurrentCulture, $"{Math.Round(zoom * 100.0):0}%");
        ZoomIndicatorBorder.Visibility = Visibility.Visible;
        _zoomIndicatorTimer.Debounce(HideZoomIndicator, ZoomIndicatorDuration);
    }

    private void HideZoomIndicator()
    {
        _zoomIndicatorTimer.Stop();
        ZoomIndicatorBorder.Visibility = Visibility.Collapsed;
    }

    private void EndMiddleButtonInteraction(Pointer pointer)
    {
        ClearMiddleButtonState(suppressTap: true);
        VideoViewButton.ReleasePointerCapture(pointer);
    }

    private void ClearMiddleButtonState(bool suppressTap)
    {
        _middlePointerId = null;
        _middleMovedBeyondThreshold = false;
        _suppressMiddleTapUntilTicks = suppressTap
            ? Stopwatch.GetTimestamp() + MiddleTapSuppressionTicks
            : 0;
    }

    private bool IsMiddleTapSuppressed()
    {
        return _suppressMiddleTapUntilTicks != 0 && Stopwatch.GetTimestamp() <= _suppressMiddleTapUntilTicks;
    }

    private static bool IsControlKeyDown(PointerRoutedEventArgs e)
    {
        return e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) || KeyboardAcceleratorHelper.IsControlKeyDown;
    }

    private void GestureRecognizer_OnHolding(GestureRecognizer sender, HoldingEventArgs args)
    {
        if (args.PointerDeviceType is not (Windows.Devices.Input.PointerDeviceType.Touch or Windows.Devices.Input.PointerDeviceType.Pen)
            && args.HoldingState is HoldingState.Completed or HoldingState.Canceled)
            _shouldSuppressNextClick = true;
        ViewModel.ProcessHoldingGesture(args.HoldingState);
    }

    private void CompleteGestureRecognizerGesture()
    {
        _trackedPointerId = null;
        _gestureRecognizer.CompleteGesture();
    }

    public void Receive(LoginDialogRequestMessage message)
    {
        message.Reply(_dispatcherQueue.EnqueueAsync(() =>
            VlcLoginDialog.GetCredentialsAsync(
                message.Title,
                message.Text,
                message.DefaultUsername,
                message.AskStoreCredential,
                message.CancellationToken)));
    }

    public void Receive(QuestionDialogRequestMessage message)
    {
        message.Reply(_dispatcherQueue.EnqueueAsync(() => ShowQuestionDialogAsync(message)));
    }

    private static async Task<QuestionDialogResult> ShowQuestionDialogAsync(QuestionDialogRequestMessage message)
    {
        message.CancellationToken.ThrowIfCancellationRequested();

        ContentDialog questionDialog = new()
        {
            Title = message.Title,
            Content = message.Text,
            CloseButtonText = message.CancelText,
            PrimaryButtonText = message.PrimaryActionText,
            SecondaryButtonText = message.SecondaryActionText,
            DefaultButton = ContentDialogButton.None
        };

        ContentDialogResult result = await questionDialog.ShowAsync().AsTask(message.CancellationToken);
        return result switch
        {
            ContentDialogResult.Primary => QuestionDialogResult.Primary,
            ContentDialogResult.Secondary => QuestionDialogResult.Secondary,
            _ => QuestionDialogResult.None
        };
    }
}
