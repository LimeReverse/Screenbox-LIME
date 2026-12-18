using System;
using System.Numerics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Display;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Screenbox.Controls;

public sealed class VideoViewInitializedEventArgs : EventArgs
{
    public string[] SwapChainOptions { get; }

    public VideoViewInitializedEventArgs(string[] swapChainOptions) => SwapChainOptions = swapChainOptions;
}

public partial class VideoView : SwapChainPanel
{
    // Maximum 2D texture width and height for Direct3D 11 Feature Level 11_0 and 11_1
    // (D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION = 16384, defined in d3d11.h and the Direct3D 11
    // hardware resource limits specification). Swap chain composition buffers are 2D textures
    // and cannot exceed this limit.
    private const int MaxTextureDimension = 16384;

    // Upper cap for native-resolution swap chain oversampling so zooming in small/pinned
    // windows stays crisp up to 4K without unbounded VRAM allocation on 8K+ streams.
    private const int MaxOversampledDimension = 3840;
    private static readonly TimeSpan OversampleDebounceDelay = TimeSpan.FromMilliseconds(180);

    private ID3D11Device? _d3d11Device;
    private ID3D11DeviceContext? _d3d11Context;
    private IDXGISwapChain1? _swapChain;
    private DisplayInformation? _displayInformation;
    private DispatcherQueueTimer? _oversampleTimer;

    private bool _loaded;
    private bool _isRecreating;
    private bool _isOversampleActive;
    private uint _naturalVideoWidth;
    private uint _naturalVideoHeight;
    private double _lastBaseScaleX = 1.0;
    private double _lastBaseScaleY = 1.0;
    private int _lastAppliedSwapChainWidth;
    private int _lastAppliedSwapChainHeight;
    private float _lastAppliedMatrixM11;
    private float _lastAppliedMatrixM22;
    private static readonly Guid SWAPCHAIN_WIDTH = new("f1b59347-1643-411a-ad6b-c780177a06b6");
    private static readonly Guid SWAPCHAIN_HEIGHT = new("6ea976a0-9d60-4bb7-a5a9-7dd1187fc9bd");

    /// <summary>
    /// Gets the current GPU viewport zoom factor (<c>1.0</c> = 100%).
    /// </summary>
    public double ZoomFactor { get; private set; } = 1.0;

    /// <summary>
    /// Gets the current horizontal viewport pan offset in DIPs.
    /// </summary>
    public double PanX { get; private set; }

    /// <summary>
    /// Gets the current vertical viewport pan offset in DIPs.
    /// </summary>
    public double PanY { get; private set; }

    public event EventHandler<VideoViewInitializedEventArgs>? Initialized;

    public static readonly DependencyProperty MediaPlayerProperty = DependencyProperty.Register(
        nameof(MediaPlayer), typeof(MediaPlayer), typeof(VideoView), new PropertyMetadata(null));

    public MediaPlayer? MediaPlayer
    {
        get => (MediaPlayer?)GetValue(MediaPlayerProperty);
        set => SetValue(MediaPlayerProperty, value);
    }

    public VideoView()
    {
        Loaded += (s, e) =>
        {
            AttachDisplayInformation();
            ApplyViewportTransform();
        };
        SizeChanged += (s, e) =>
        {
            if (_loaded)
            {
                if (_isOversampleActive)
                {
                    // Drop back to standard 1x swap chain sizing during active window resize so
                    // MatrixTransform stays constant (1/baseScale) and never races LibVLC ResizeBuffers.
                    _isOversampleActive = false;
                    TryExecuteUpdate(UpdateSize);
                    TryExecuteUpdate(UpdateScale);
                }
                else
                {
                    TryExecuteUpdate(UpdateSize);
                }

                if (ZoomFactor > 1.0)
                {
                    ScheduleOversampleRefresh();
                }
            }
            else
            {
                CreateSwapChain();
            }
        };
        CompositionScaleChanged += (s, e) =>
        {
            if (_loaded)
            {
                TryExecuteUpdate(UpdateSize);
                TryExecuteUpdate(UpdateScale);
            }
            else
            {
                CreateSwapChain();
            }
        };
        Unloaded += (s, e) =>
        {
            DisposeOversampleTimer();
            _isOversampleActive = false;
            DetachDisplayInformation();
            DestroySwapChain();
        };
    }

    /// <summary>
    /// Applies a GPU-composited viewport zoom and pan transform via DirectComposition.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="UIElement.Scale"/> and <see cref="UIElement.Translation"/> rather than
    /// <see cref="IDXGISwapChain2.MatrixTransform"/> so that zoom and pan update at native
    /// display refresh rate identically whether video playback is playing or paused.
    /// </remarks>
    /// <param name="zoom">The zoom factor; values less than or equal to <c>1.0</c> reset zoom and pan.</param>
    /// <param name="panX">The horizontal translation offset in DIPs.</param>
    /// <param name="panY">The vertical translation offset in DIPs.</param>
    public void SetViewportTransform(double zoom, double panX, double panY)
    {
        if (!double.IsFinite(zoom) || zoom <= 1.0)
        {
            ZoomFactor = 1.0;
            PanX = 0.0;
            PanY = 0.0;
        }
        else
        {
            ZoomFactor = zoom;
            PanX = double.IsFinite(panX) ? panX : 0.0;
            PanY = double.IsFinite(panY) ? panY : 0.0;
        }

        ApplyViewportTransform();

        if (ZoomFactor > 1.0)
        {
            if (!_isOversampleActive)
            {
                ScheduleOversampleRefresh();
            }
        }
        else
        {
            StopOversampleTimer();
            if (_isOversampleActive)
            {
                _isOversampleActive = false;
                if (_loaded)
                {
                    TryExecuteUpdate(UpdateSize);
                    TryExecuteUpdate(UpdateScale);
                }
            }
        }
    }

    /// <summary>
    /// Resets the viewport zoom and pan transform to default (<c>1.0</c>, <c>(0, 0)</c>).
    /// </summary>
    public void ResetViewportTransform()
    {
        SetViewportTransform(1.0, 0.0, 0.0);
    }

    /// <summary>
    /// Updates the natural video dimensions so the DXGI swap chain can maintain a native-resolution
    /// floor (capped at <c>3840</c>px) when zoomed in small or pinned windows.
    /// </summary>
    /// <param name="width">The natural video width in pixels, or <c>0</c> when no video is active.</param>
    /// <param name="height">The natural video height in pixels, or <c>0</c> when no video is active.</param>
    public void SetNaturalVideoSize(uint width, uint height)
    {
        if (_naturalVideoWidth == width && _naturalVideoHeight == height)
        {
            return;
        }

        _naturalVideoWidth = width;
        _naturalVideoHeight = height;

        if (!_loaded)
        {
            return;
        }

        if (width == 0 || height == 0)
        {
            StopOversampleTimer();
            if (_isOversampleActive)
            {
                _isOversampleActive = false;
                TryExecuteUpdate(UpdateSize);
                TryExecuteUpdate(UpdateScale);
            }
        }
        else if (ZoomFactor > 1.0)
        {
            ScheduleOversampleRefresh();
        }
    }

    private void ScheduleOversampleRefresh()
    {
        if (!_loaded || ZoomFactor <= 1.0 || _naturalVideoWidth == 0 || _naturalVideoHeight == 0)
        {
            return;
        }

        if (_oversampleTimer is null)
        {
            DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
            if (queue is null)
            {
                return;
            }

            _oversampleTimer = queue.CreateTimer();
            _oversampleTimer.Interval = OversampleDebounceDelay;
            _oversampleTimer.IsRepeating = false;
            _oversampleTimer.Tick += OversampleTimer_OnTick;
        }

        _oversampleTimer.Stop();
        _oversampleTimer.Start();
    }

    private void StopOversampleTimer()
    {
        _oversampleTimer?.Stop();
    }

    private void DisposeOversampleTimer()
    {
        if (_oversampleTimer is null)
        {
            return;
        }

        _oversampleTimer.Stop();
        _oversampleTimer.Tick -= OversampleTimer_OnTick;
        _oversampleTimer = null;
    }

    private void OversampleTimer_OnTick(DispatcherQueueTimer sender, object args)
    {
        if (!_loaded || ZoomFactor <= 1.0)
        {
            return;
        }

        _isOversampleActive = true;
        TryExecuteUpdate(UpdateSize);
        TryExecuteUpdate(UpdateScale);
    }

    private void ApplyViewportTransform()
    {
        CenterPoint = Vector3.Zero;
        float scale = (float)ZoomFactor;
        Scale = new Vector3(scale, scale, 1.0f);
        Translation = new Vector3((float)PanX, (float)PanY, 0.0f);
    }

    private void AttachDisplayInformation()
    {
        if (_displayInformation is not null)
        {
            return;
        }

        try
        {
            _displayInformation = DisplayInformation.GetForCurrentView();
            _displayInformation.DpiChanged += DisplayInformation_OnDpiChanged;
        }
        catch (Exception)
        {
            _displayInformation = null;
        }
    }

    private void DetachDisplayInformation()
    {
        if (_displayInformation is null)
        {
            return;
        }

        _displayInformation.DpiChanged -= DisplayInformation_OnDpiChanged;
        _displayInformation = null;
    }

    private void DisplayInformation_OnDpiChanged(DisplayInformation sender, object args)
    {
        if (_loaded)
        {
            TryExecuteUpdate(UpdateSize);
            TryExecuteUpdate(UpdateScale);
        }
    }

    private void TryExecuteUpdate(Action updateAction)
    {
        try
        {
            updateAction();
        }
        catch (Exception ex) when (ex is ObjectDisposedException || IsGraphicsException(ex))
        {
            RecoverSwapChain();
        }
    }

    private void RecoverSwapChain()
    {
        if (_isRecreating)
        {
            return;
        }

        _isRecreating = true;
        try
        {
            DestroySwapChain();
            CreateSwapChain();
        }
        finally
        {
            _isRecreating = false;
        }
    }

    private void CreateSwapChain()
    {
        if (!TryGetTargetSwapChainSize(out int targetWidth, out int targetHeight, out _, out _, out _))
        {
            return;
        }

        uint width = (uint)targetWidth;
        uint height = (uint)targetHeight;

        DestroySwapChain();

        // Attempt hardware device creation first; fall back to WARP (software rasterizer)
        // if hardware initialization fails (e.g. out of video memory, driver crash, or device removed).
        if (!TryInitializeSwapChain(DriverType.Hardware, width, height) &&
            !TryInitializeSwapChain(DriverType.Warp, width, height))
        {
            DestroySwapChain();
        }
    }

    private bool TryInitializeSwapChain(DriverType driverType, uint width, uint height)
    {
        try
        {
            Result result = D3D11.D3D11CreateDevice(
                null,
                driverType,
                DeviceCreationFlags.BgraSupport,
                null!,
                out _d3d11Device,
                out _d3d11Context);

            if (!result.Success || _d3d11Device is null || _d3d11Context is null)
            {
                CleanUpDevice();
                return false;
            }

            using var dxgiDevice = _d3d11Device.QueryInterface<IDXGIDevice1>();
            dxgiDevice.GetAdapter(out IDXGIAdapter adapter);
            using (adapter)
            {
                using var dxgiFactory = adapter.GetParent<IDXGIFactory2>();

                SwapChainDescription1 scd = new()
                {
                    Width = width,
                    Height = height,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 2,
                    SwapEffect = SwapEffect.FlipSequential,
                    Scaling = Scaling.Stretch,
                    AlphaMode = AlphaMode.Unspecified
                };

                _swapChain = dxgiFactory.CreateSwapChainForComposition(_d3d11Device, scd);
            }

            dxgiDevice.MaximumFrameLatency = 1;

            this.SetSwapChain(_swapChain.NativePointer);

            _loaded = true;
            UpdateScale();
            UpdateSize();
            ApplyViewportTransform();

            string[] options =
            [
                $"--winrt-d3dcontext=0x{_d3d11Context.NativePointer:x}",
                $"--winrt-swapchain=0x{_swapChain.NativePointer:x}"
            ];

            Initialized?.Invoke(this, new VideoViewInitializedEventArgs(options));
            return true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException || IsGraphicsException(ex))
        {
            DestroySwapChain();
            return false;
        }
    }

    private unsafe void UpdateSize()
    {
        if (!_loaded || _swapChain is null)
        {
            return;
        }

        if (!TryGetTargetSwapChainSize(out int w, out int h, out _, out _, out _))
        {
            return;
        }

        if (w == _lastAppliedSwapChainWidth && h == _lastAppliedSwapChainHeight)
        {
            return;
        }

        _swapChain.SetPrivateData(SWAPCHAIN_WIDTH, sizeof(int), new IntPtr(&w));
        _swapChain.SetPrivateData(SWAPCHAIN_HEIGHT, sizeof(int), new IntPtr(&h));
        _lastAppliedSwapChainWidth = w;
        _lastAppliedSwapChainHeight = h;
    }

    private void UpdateScale()
    {
        if (!_loaded || _swapChain is null)
        {
            return;
        }

        if (!TryGetTargetSwapChainSize(out int width, out int height, out double baseScaleX, out double baseScaleY, out bool isOversampled))
        {
            return;
        }

        // At 1x oversample (normal viewing/resizing), keep MatrixTransform strictly locked
        // to 1/baseScale so it remains invariant across ActualWidth/ActualHeight changes.
        float m11 = isOversampled ? (float)(ActualWidth / width) : 1.0f / (float)baseScaleX;
        float m22 = isOversampled ? (float)(ActualHeight / height) : 1.0f / (float)baseScaleY;
        if (!float.IsFinite(m11) || !float.IsFinite(m22) || m11 <= 0.0f || m22 <= 0.0f)
        {
            return;
        }

        if (Math.Abs(m11 - _lastAppliedMatrixM11) < 1e-5f &&
            Math.Abs(m22 - _lastAppliedMatrixM22) < 1e-5f)
        {
            return;
        }

        using var swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        if (swapChain2 is not null)
        {
            var matrix = new Matrix3x2(
                m11, 0.0f,
                0.0f, m22,
                0.0f, 0.0f
            );
            swapChain2.MatrixTransform = matrix;
            _lastAppliedMatrixM11 = m11;
            _lastAppliedMatrixM22 = m22;
        }
    }

    private bool TryGetTargetSwapChainSize(
        out int width,
        out int height,
        out double baseScaleX,
        out double baseScaleY,
        out bool isOversampled)
    {
        if (!double.IsFinite(ActualWidth) || !double.IsFinite(ActualHeight) ||
            ActualWidth <= 0 || ActualHeight <= 0 ||
            !TryGetBaseCompositionScale(out baseScaleX, out baseScaleY))
        {
            width = 0;
            height = 0;
            baseScaleX = 0;
            baseScaleY = 0;
            isOversampled = false;
            return false;
        }

        double baseW = ActualWidth * baseScaleX;
        double baseH = ActualHeight * baseScaleY;
        double oversample = 1.0;

        if (_isOversampleActive && ZoomFactor > 1.0 &&
            _naturalVideoWidth > 0 && _naturalVideoHeight > 0 &&
            baseW > 0 && baseH > 0)
        {
            double neededScale = Math.Max(_naturalVideoWidth / baseW, _naturalVideoHeight / baseH);
            double maxAllowedScale = Math.Min(MaxOversampledDimension / baseW, MaxOversampledDimension / baseH);
            if (neededScale > 1.0 && maxAllowedScale > 1.0)
            {
                oversample = Math.Min(neededScale, maxAllowedScale);
            }
        }

        isOversampled = oversample > 1.0;
        width = (int)Math.Clamp(Math.Round(baseW * oversample), 1.0, MaxTextureDimension);
        height = (int)Math.Clamp(Math.Round(baseH * oversample), 1.0, MaxTextureDimension);
        return true;
    }

    private bool TryGetBaseCompositionScale(out double scaleX, out double scaleY)
    {
        // Prefer DisplayInformation.RawPixelsPerViewPixel directly because SwapChainPanel
        // can fire CompositionScaleChanged asynchronously with a stale zoom-folded scale
        // during rapid zoom or reset transitions. DpiChanged keeps this synchronized across
        // monitor DPI changes while keeping UpdateScale() race-free during zoom/pan.
        double displayScale = TryGetDisplayScale();
        if (displayScale > 0)
        {
            scaleX = displayScale;
            scaleY = displayScale;
            _lastBaseScaleX = displayScale;
            _lastBaseScaleY = displayScale;
            return true;
        }

        if (ZoomFactor > 1.0 &&
            double.IsFinite(_lastBaseScaleX) && double.IsFinite(_lastBaseScaleY) &&
            _lastBaseScaleX > 0 && _lastBaseScaleY > 0)
        {
            scaleX = _lastBaseScaleX;
            scaleY = _lastBaseScaleY;
            return true;
        }

        double rawX = CompositionScaleX;
        double rawY = CompositionScaleY;
        if (!double.IsFinite(rawX) || !double.IsFinite(rawY) || rawX <= 0 || rawY <= 0)
        {
            scaleX = 0;
            scaleY = 0;
            return false;
        }

        scaleX = rawX;
        scaleY = rawY;
        _lastBaseScaleX = rawX;
        _lastBaseScaleY = rawY;
        return true;
    }

    private double TryGetDisplayScale()
    {
        try
        {
            DisplayInformation info = _displayInformation ?? DisplayInformation.GetForCurrentView();
            double scale = info.RawPixelsPerViewPixel;
            return double.IsFinite(scale) && scale > 0 ? scale : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private void DestroySwapChain()
    {
        try
        {
            this.SetSwapChain(IntPtr.Zero);
        }
        catch (Exception ex) when (ex is ObjectDisposedException || IsGraphicsException(ex))
        {
            // Safe to ignore teardown failures after the graphics device is unavailable.
        }

        CleanUpDevice();
    }

    private void CleanUpDevice()
    {
        _swapChain?.Dispose();
        _d3d11Context?.Dispose();
        _d3d11Device?.Dispose();

        _swapChain = null;
        _d3d11Context = null;
        _d3d11Device = null;
        _loaded = false;
        _lastAppliedSwapChainWidth = 0;
        _lastAppliedSwapChainHeight = 0;
        _lastAppliedMatrixM11 = 0.0f;
        _lastAppliedMatrixM22 = 0.0f;
    }

    private static bool IsGraphicsException(Exception ex)
    {
        return ex is SharpGenException or COMException or OutOfMemoryException;
    }
}
