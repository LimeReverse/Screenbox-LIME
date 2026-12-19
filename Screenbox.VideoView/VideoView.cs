using System;
using System.Numerics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Display;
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

    private ID3D11Device? _d3d11Device;
    private ID3D11DeviceContext? _d3d11Context;
    private IDXGISwapChain1? _swapChain;
    private DisplayInformation? _displayInformation;

    private bool _loaded;
    private bool _isRecreating;
    private double _lastBaseScaleX = 1.0;
    private double _lastBaseScaleY = 1.0;
    private int _lastAppliedSwapChainWidth;
    private int _lastAppliedSwapChainHeight;
    private double _lastAppliedMatrixScaleX;
    private double _lastAppliedMatrixScaleY;
    private double _lastNotifiedDpiScale;
    private static readonly Guid SWAPCHAIN_WIDTH = new("f1b59347-1643-411a-ad6b-c780177a06b6");
    private static readonly Guid SWAPCHAIN_HEIGHT = new("6ea976a0-9d60-4bb7-a5a9-7dd1187fc9bd");

    /// <summary>
    /// Gets the current logical viewport zoom factor (<c>1.0</c> = 100%).
    /// </summary>
    public double ZoomFactor { get; private set; } = 1.0;

    /// <summary>
    /// Gets the total DirectComposition scale factor currently applied to the swap chain panel
    /// (<c>fitScale * ZoomFactor</c>).
    /// </summary>
    public double CompositeScale { get; private set; } = 1.0;

    /// <summary>
    /// Gets the current horizontal viewport translation offset in DIPs.
    /// </summary>
    public double PanX { get; private set; }

    /// <summary>
    /// Gets the current vertical viewport translation offset in DIPs.
    /// </summary>
    public double PanY { get; private set; }

    /// <summary>
    /// Gets the current display DPI scale factor (raw pixels per view pixel).
    /// </summary>
    public double DpiScale
    {
        get
        {
            double displayScale = TryGetDisplayScale();
            if (displayScale > 0)
            {
                return displayScale;
            }

            return double.IsFinite(_lastBaseScaleX) && _lastBaseScaleX > 0 ? _lastBaseScaleX : 1.0;
        }
    }

    public event EventHandler<VideoViewInitializedEventArgs>? Initialized;

    /// <summary>
    /// Occurs when the display DPI scale factor changes for the view hosting this control.
    /// </summary>
    public event EventHandler? DpiScaleChanged;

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
            NotifyDpiScaleIfChanged();
        };
        SizeChanged += (s, e) =>
        {
            if (_loaded)
            {
                TryExecuteUpdate(UpdateSize);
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
                TryExecuteUpdate(UpdateScale);
                TryExecuteUpdate(UpdateSize);
            }
            else
            {
                CreateSwapChain();
            }

            NotifyDpiScaleIfChanged();
        };
        Unloaded += (s, e) =>
        {
            DetachDisplayInformation();
            DestroySwapChain();
        };
    }

    /// <summary>
    /// Applies a GPU-composited viewport zoom and pan transform via DirectComposition.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="UIElement.Scale"/> and <see cref="UIElement.Translation"/> rather than
    /// <see cref="IDXGISwapChain2.MatrixTransform"/> so that zoom, pan, and viewport fit updates
    /// run at native display refresh rate identically whether video playback is playing or paused,
    /// without resizing the underlying DXGI swap chain.
    /// </remarks>
    /// <param name="zoom">The zoom factor; values less than or equal to <c>1.0</c> reset zoom and pan.</param>
    /// <param name="panX">The horizontal translation offset in DIPs.</param>
    /// <param name="panY">The vertical translation offset in DIPs.</param>
    public void SetViewportTransform(double zoom, double panX, double panY)
    {
        if (!double.IsFinite(zoom) || zoom <= 1.0)
        {
            SetViewportTransform(1.0, 0.0, 0.0, 1.0);
            return;
        }

        SetViewportTransform(zoom, panX, panY, zoom);
    }

    /// <summary>
    /// Applies a GPU-composited viewport scale and translation transform via DirectComposition
    /// while keeping the logical user zoom factor tracked separately from viewport fit scaling.
    /// </summary>
    /// <param name="compositeScale">The total DirectComposition scale factor (<c>fitScale * zoomFactor</c>).</param>
    /// <param name="translateX">The horizontal translation offset in DIPs.</param>
    /// <param name="translateY">The vertical translation offset in DIPs.</param>
    /// <param name="zoomFactor">The logical user zoom factor (<c>1.0</c> = 100%).</param>
    public void SetViewportTransform(double compositeScale, double translateX, double translateY, double zoomFactor)
    {
        CompositeScale = double.IsFinite(compositeScale) && compositeScale > 0.0 ? compositeScale : 1.0;
        ZoomFactor = double.IsFinite(zoomFactor) && zoomFactor >= 1.0 ? zoomFactor : 1.0;
        PanX = double.IsFinite(translateX) ? translateX : 0.0;
        PanY = double.IsFinite(translateY) ? translateY : 0.0;

        ApplyViewportTransform();
    }

    /// <summary>
    /// Resets the viewport zoom and pan transform to default (<c>1.0</c>, <c>(0, 0)</c>).
    /// </summary>
    public void ResetViewportTransform()
    {
        SetViewportTransform(1.0, 0.0, 0.0, 1.0);
    }

    private void ApplyViewportTransform()
    {
        CenterPoint = Vector3.Zero;
        float scale = (float)CompositeScale;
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
            TryExecuteUpdate(UpdateScale);
        }

        NotifyDpiScaleIfChanged();

        if (_loaded)
        {
            TryExecuteUpdate(UpdateSize);
        }
    }

    private void NotifyDpiScaleIfChanged()
    {
        double currentDpi = DpiScale;
        if (!double.IsFinite(currentDpi) || currentDpi <= 0.0)
        {
            return;
        }

        if (Math.Abs(currentDpi - _lastNotifiedDpiScale) < 1e-4)
        {
            return;
        }

        bool hadPrevious = _lastNotifiedDpiScale > 0.0;
        _lastNotifiedDpiScale = currentDpi;
        if (hadPrevious)
        {
            DpiScaleChanged?.Invoke(this, EventArgs.Empty);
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
        if (!double.IsFinite(ActualWidth) || !double.IsFinite(ActualHeight) ||
            ActualWidth <= 0 || ActualHeight <= 0 ||
            !TryGetBaseCompositionScale(out double scaleX, out double scaleY))
        {
            return;
        }

        uint width = (uint)Math.Clamp(Math.Round(ActualWidth * scaleX), 1.0, MaxTextureDimension);
        uint height = (uint)Math.Clamp(Math.Round(ActualHeight * scaleY), 1.0, MaxTextureDimension);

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

        if (!double.IsFinite(ActualWidth) || !double.IsFinite(ActualHeight) ||
            ActualWidth <= 0 || ActualHeight <= 0 ||
            !TryGetBaseCompositionScale(out double scaleX, out double scaleY))
        {
            return;
        }

        int w = (int)Math.Clamp(Math.Round(ActualWidth * scaleX), 1.0, MaxTextureDimension);
        int h = (int)Math.Clamp(Math.Round(ActualHeight * scaleY), 1.0, MaxTextureDimension);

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

        if (!TryGetBaseCompositionScale(out double scaleX, out double scaleY))
        {
            return;
        }

        if (Math.Abs(scaleX - _lastAppliedMatrixScaleX) < 1e-4 &&
            Math.Abs(scaleY - _lastAppliedMatrixScaleY) < 1e-4)
        {
            return;
        }

        // Keep DXGI MatrixTransform strictly locked to display DPI (1 / baseScale) and never
        // resize the swap chain dynamically during zoom/pan so LibVLC's async render thread
        // never stalls on ResizeBuffers or races MatrixTransform.
        using var swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        if (swapChain2 is not null)
        {
            var matrix = new Matrix3x2(
                1.0f / (float)scaleX, 0.0f,
                0.0f, 1.0f / (float)scaleY,
                0.0f, 0.0f
            );
            swapChain2.MatrixTransform = matrix;
            _lastAppliedMatrixScaleX = scaleX;
            _lastAppliedMatrixScaleY = scaleY;
        }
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

        if ((ZoomFactor > 1.0 || Math.Abs(CompositeScale - 1.0) > 1e-4) &&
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
        _lastAppliedMatrixScaleX = 0;
        _lastAppliedMatrixScaleY = 0;
    }

    private static bool IsGraphicsException(Exception ex)
    {
        return ex is SharpGenException or COMException or OutOfMemoryException;
    }
}
