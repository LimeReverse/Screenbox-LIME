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
    private static readonly TimeSpan ZoomIndicatorDuration = TimeSpan.FromMilliseconds(1200);
    private static readonly long MiddleTapSuppressionTicks = (long)(Stopwatch.Frequency * 0.25);

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _zoomIndicatorTimer;
    private readonly GestureRecognizer _gestureRecognizer;
    private readonly RectangleGeometry _viewportClipGeometry = new();
    private bool _shouldSuppressNextClick;
    private uint? _trackedPointerId;
    private uint? _middlePointerId;
    private Point _middlePressPosition;
    private Point _middleLastPosition;
    private bool _middleMovedBeyondThreshold;
    private long _suppressMiddleTapUntilTicks;
    private Size _viewportSize;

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

        WeakReferenceMessenger.Default.Register<LoginDialogRequestMessage>(this);
        WeakReferenceMessenger.Default.Register<QuestionDialogRequestMessage>(this);
    }

    /// <summary>
    /// Zooms the video in around the center of the viewport.
    /// </summary>
    public void ZoomIn()
    {
        ZoomAroundCenter(VlcVideoView.ZoomFactor * KeyboardZoomStepFactor);
    }

    /// <summary>
    /// Zooms the video out around the center of the viewport.
    /// </summary>
    public void ZoomOut()
    {
        ZoomAroundCenter(VlcVideoView.ZoomFactor / KeyboardZoomStepFactor);
    }

    /// <summary>
    /// Resets the video viewport zoom and pan transform to 100%.
    /// </summary>
    /// <param name="showIndicator"><see langword="true"/> to briefly display the zoom badge; otherwise, <see langword="false"/>.</param>
    public void ResetZoom(bool showIndicator = true)
    {
        bool wasZoomed = VlcVideoView.ZoomFactor > MinZoomFactor || VlcVideoView.PanX != 0.0 || VlcVideoView.PanY != 0.0;
        VlcVideoView.ResetViewportTransform();
        UpdateViewportClip(isZoomed: false);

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
        WeakReferenceMessenger.Default.UnregisterAll(this);
        ViewModel.ClearViewRequested -= ViewModel_OnResetZoomRequested;
        ViewModel.ResetZoomRequested -= ViewModel_OnResetZoomRequested;
        ViewModel.NaturalVideoSizeChanged -= ViewModel_OnNaturalVideoSizeChanged;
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
        _dispatcherQueue.TryEnqueue(() => ResetZoom(showIndicator: false));
    }

    private void ViewModel_OnNaturalVideoSizeChanged(object? sender, Size size)
    {
        uint width = double.IsFinite(size.Width) && size.Width > 0.0 ? (uint)Math.Round(size.Width) : 0u;
        uint height = double.IsFinite(size.Height) && size.Height > 0.0 ? (uint)Math.Round(size.Height) : 0u;
        _dispatcherQueue.TryEnqueue(() => VlcVideoView.SetNaturalVideoSize(width, height));
    }

    private void VideoViewportClip_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Size oldSize = _viewportSize;
        Size newSize = e.NewSize;
        _viewportSize = newSize;

        if (VlcVideoView.ZoomFactor > MinZoomFactor)
        {
            double width = double.IsFinite(newSize.Width) && newSize.Width > 0 ? newSize.Width : 0.0;
            double height = double.IsFinite(newSize.Height) && newSize.Height > 0 ? newSize.Height : 0.0;
            double panX = oldSize.Width > 0 && width > 0 ? VlcVideoView.PanX * (width / oldSize.Width) : VlcVideoView.PanX;
            double panY = oldSize.Height > 0 && height > 0 ? VlcVideoView.PanY * (height / oldSize.Height) : VlcVideoView.PanY;
            ApplyViewportTransform(VlcVideoView.ZoomFactor, panX, panY, showIndicator: false);
        }
    }

    private void VlcVideoView_OnInitialized(object sender, VideoViewInitializedEventArgs e)
    {
        ViewModel.Initialize(e.SwapChainOptions);
    }

    private void VlcVideoView_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewModel.UpdatePlayerViewSize(e.NewSize);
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

            if (VlcVideoView.ZoomFactor > MinZoomFactor)
            {
                double dx = currentPosition.X - _middleLastPosition.X;
                double dy = currentPosition.Y - _middleLastPosition.Y;
                if (dx != 0.0 || dy != 0.0)
                {
                    ApplyViewportTransform(VlcVideoView.ZoomFactor, VlcVideoView.PanX + dx, VlcVideoView.PanY + dy, showIndicator: false);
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
                    ZoomAt(VlcVideoView.ZoomFactor * factor, pointer.Position);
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

        double oldZoom = VlcVideoView.ZoomFactor;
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
        double newPanX = anchor.X - ((anchor.X - VlcVideoView.PanX) * ratio);
        double newPanY = anchor.Y - ((anchor.Y - VlcVideoView.PanY) * ratio);
        ApplyViewportTransform(newZoom, newPanX, newPanY, showIndicator: true);
    }

    private void ApplyViewportTransform(double zoom, double panX, double panY, bool showIndicator)
    {
        double clampedZoom = Math.Clamp(zoom, MinZoomFactor, MaxZoomFactor);
        double clampedPanX = 0.0;
        double clampedPanY = 0.0;

        if (clampedZoom > MinZoomFactor)
        {
            double width = GetViewportWidth();
            double height = GetViewportHeight();
            double minPanX = width * (1.0 - clampedZoom);
            double minPanY = height * (1.0 - clampedZoom);
            clampedPanX = Math.Clamp(panX, minPanX, 0.0);
            clampedPanY = Math.Clamp(panY, minPanY, 0.0);
        }

        VlcVideoView.SetViewportTransform(clampedZoom, clampedPanX, clampedPanY);
        UpdateViewportClip(clampedZoom > MinZoomFactor);

        if (showIndicator)
        {
            ShowZoomIndicator(clampedZoom);
        }
    }

    private void UpdateViewportClip(bool isZoomed)
    {
        if (isZoomed)
        {
            _viewportClipGeometry.Rect = new Rect(0, 0, GetViewportWidth(), GetViewportHeight());
            if (!ReferenceEquals(VideoViewportClip.Clip, _viewportClipGeometry))
            {
                VideoViewportClip.Clip = _viewportClipGeometry;
            }
        }
        else if (VideoViewportClip.Clip is not null)
        {
            VideoViewportClip.Clip = null;
        }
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
