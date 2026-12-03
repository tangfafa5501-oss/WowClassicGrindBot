//#define SAVE_ADDON_IMAGE
//#define SAVE_SCREEN_IMAGE
//#define SAVE_RAW_FRAME
//#define SAVE_MINIMAP_IMAGE

using Game;

using Microsoft.Extensions.Logging;

using SharpGen.Runtime;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using SharedLib;

using WinAPI;

using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

using static WinAPI.NativeMethods;

namespace Core;

/// <summary>
/// Windows Graphics Capture based screen capture implementation.
/// Supports capturing WoW window even when it's behind other windows.
/// Requires Windows 10 version 2004 (build 19041) or later for borderless capture.
/// </summary>
public sealed partial class WowScreenWGC : IWowScreen, IAddonDataProvider, IGpuTextureProvider
{
    private readonly ILogger<WowScreenWGC> logger;
    private readonly WowProcess process;
    private const int Bgra32Size = ScreenCaptureHelper.Bgra32Size;

    public event Action? OnChanged;

    public bool Enabled { get => true; set { } }
    public bool EnablePostProcess { get => true; set { } }
    public bool MinimapEnabled { get; set; }

    public Rectangle ScreenRect => screenRect;
    private Rectangle screenRect;

    public Image<Bgra32> ScreenImage { get; private set; }
    private readonly Lock screenImageLock = new();

    private readonly SixLabors.ImageSharp.Configuration ContiguousJpegConfiguration
        = new(new JpegConfigurationModule()) { PreferContiguousImageBuffers = true };

    public const int MiniMapSize = 200;
    public Rectangle MiniMapRect { get; private set; }
    public Image<Bgra32> MiniMapImage { get; init; }

    public MinimapSettings MinimapSettings =>
        Data.Length > 2
        ? new(Data[16], Data[17])
        : new(9013, 220016); //debug only

    // D3D11 resources
    private static readonly FeatureLevel[] s_featureLevels =
    [
        FeatureLevel.Level_12_1,
        FeatureLevel.Level_12_0,
        FeatureLevel.Level_11_0,
    ];

    // Cached reflection for borderless capture (IsBorderRequired not in SDK 19041)
    private static readonly PropertyInfo? s_borderRequiredProp = typeof(GraphicsCaptureSession)
        .GetProperty("IsBorderRequired", BindingFlags.Public | BindingFlags.Instance);

    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext deviceContext;

    // WGC resources
    private readonly IDirect3DDevice winrtDevice;
    private GraphicsCaptureItem? captureItem;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? captureSession;
    private IntPtr capturedHwnd;
    private long lastRebindAttemptTick;

    private bool deviceRemoved;

    // Double-buffer: WGC writes async, Update() reads
    private readonly Lock frameLock = new();
    private readonly Lock updateLock = new();
    private ID3D11Texture2D? writeStagingTexture;
    private ID3D11Texture2D? readStagingTexture;
    private SizeInt32 stagingTextureSize;
    private SizeInt32 latestFrameSize;
    private bool hasNewFrame;
    private bool processingFrame;

    // IGpuTextureProvider -- Default-usage copy for GPU compute shader
    private ID3D11Texture2D? gpuTextureCopy;
    private SizeInt32 gpuTextureSize;

    ID3D11Device IGpuTextureProvider.Device => device;
    ID3D11DeviceContext IGpuTextureProvider.DeviceContext => deviceContext;

    ID3D11Texture2D? IGpuTextureProvider.GetCapturedTexture()
    {
        using (frameLock.EnterScope())
        {
            return gpuTextureCopy;
        }
    }

    // Client area offset (WGC captures full window including title bar)
    private Point clientOffset;

    // IAddonDataProvider
    private readonly Lock addonImageLock = new();
    private SixLabors.ImageSharp.Size addonSize;
    private DataFrame[] frames = null!;
    private Image<Bgra32> addonImage = null!;
    private long lastAddonResyncTick;

    public int[] Data { get; private set; } = [];
    public StringBuilder TextBuilder { get; } = new(3);

    public WowScreenWGC(ILogger<WowScreenWGC> logger, WowProcess process, DataFrame[] frames)
    {
        this.logger = logger;
        this.process = process;

        GetRectangle(out screenRect);
        clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);
        ScreenImage = new(ContiguousJpegConfiguration, screenRect.Width, screenRect.Height);

        MiniMapRect = new(0, 0, MiniMapSize, MiniMapSize);
        MiniMapImage = new(ContiguousJpegConfiguration, MiniMapSize, MiniMapSize);

        // Create D3D11 device
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            s_featureLevels,
            out device!);

        deviceContext = device.ImmediateContext;

        using (ID3D11Multithread multithread = device.QueryInterface<ID3D11Multithread>())
        {
            multithread.SetMultithreadProtected(true);
        }

        // Create WinRT device for WGC
        winrtDevice = GraphicsCaptureInterop.CreateDirect3DDeviceFromD3D11(device)
            ?? throw new InvalidOperationException("Failed to create WinRT Direct3D device");

        InitFrames(frames);
        InitializeCapture();

        LogWgcInitialized(logger, screenRect, clientOffset.X, clientOffset.Y, GraphicsCaptureInterop.IsBorderlessSupported);
    }

    private void InitializeCapture()
    {
        IntPtr targetHwnd = process.MainWindowHandle;
        // Create capture item for WoW window
        captureItem = GraphicsCaptureInterop.CreateCaptureItemForWindow(targetHwnd)
            ?? throw new InvalidOperationException(
                $"Failed to create GraphicsCaptureItem for window handle {targetHwnd}");
        capturedHwnd = targetHwnd;

        // Subscribe to size changes
        captureItem.Closed += OnCaptureItemClosed;

        // Create frame pool with room for 2 frames
        framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            captureItem.Size);

        framePool.FrameArrived += OnFrameArrived;

        // Create capture session
        captureSession = framePool.CreateCaptureSession(captureItem);

        TryConfigureCaptureSession(captureSession);

        captureSession.StartCapture();
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        logger.LogWarning("Capture item closed - WoW window may have been closed; will auto-rebind when WoW returns");
        capturedHwnd = IntPtr.Zero;
        StopCapture();
    }

    private int frameCount;
    private int successfulFrameCount;

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        frameCount++;

        using Direct3D11CaptureFrame? frame = sender.TryGetNextFrame();
        if (frame == null)
        {
            logger.LogWarning("OnFrameArrived: TryGetNextFrame returned null (frame #{FrameCount})", frameCount);
            return;
        }

        // Get the surface and convert to D3D11 texture
        IDirect3DSurface surface = frame.Surface;
        IntPtr dxgiSurfacePtr = GraphicsCaptureInterop.GetDXGISurface(surface, out int hresult);

        if (dxgiSurfacePtr == IntPtr.Zero)
        {
            logger.LogWarning("OnFrameArrived: GetDXGISurface returned Zero, HRESULT=0x{Hr:X8} (frame #{FrameCount})",
                hresult, frameCount);
            return;
        }

        try
        {
            using IDXGISurface dxgiSurface = new(dxgiSurfacePtr);
            using ID3D11Texture2D frameTexture = dxgiSurface.QueryInterface<ID3D11Texture2D>();

            using (frameLock.EnterScope())
            {
                Texture2DDescription srcDesc = frameTexture.Description;
                SizeInt32 contentSize = new()
                {
                    Width = Math.Min(frame.ContentSize.Width, (int)srcDesc.Width),
                    Height = Math.Min(frame.ContentSize.Height, (int)srcDesc.Height)
                };

                // Recreate staging textures only when frame texture size changes.
                // Never dispose readStagingTexture while Update() holds it mapped!
                if (writeStagingTexture == null ||
                    stagingTextureSize.Width != (int)srcDesc.Width ||
                    stagingTextureSize.Height != (int)srcDesc.Height)
                {
                    if (processingFrame)
                        return;

                    writeStagingTexture?.Dispose();
                    readStagingTexture?.Dispose();

                    Texture2DDescription desc = srcDesc;
                    desc.Usage = ResourceUsage.Staging;
                    desc.BindFlags = BindFlags.None;
                    desc.CPUAccessFlags = CpuAccessFlags.Read;
                    desc.MiscFlags = ResourceOptionFlags.None;

                    writeStagingTexture = device.CreateTexture2D(desc);
                    readStagingTexture = device.CreateTexture2D(desc);
                    stagingTextureSize = new SizeInt32 { Width = (int)srcDesc.Width, Height = (int)srcDesc.Height };
                    hasNewFrame = false;
                }

                deviceContext.CopyResource(writeStagingTexture, frameTexture);

                // Copy client area only to GPU texture for compute shader
                // (WGC captures full window including title bar; match CPU path)
                // Clamp to frame content bounds to avoid out-of-bounds copy
                // during window resize or DPI changes
                int gpuCopyWidth = Math.Min(screenRect.Width, contentSize.Width - clientOffset.X);
                int gpuCopyHeight = Math.Min(screenRect.Height, contentSize.Height - clientOffset.Y);

                if (gpuCopyWidth > 0 && gpuCopyHeight > 0)
                {
                    if (gpuTextureCopy == null ||
                        gpuTextureSize.Width != gpuCopyWidth ||
                        gpuTextureSize.Height != gpuCopyHeight)
                    {
                        Texture2DDescription gpuDesc = srcDesc;
                        gpuDesc.Width = (uint)gpuCopyWidth;
                        gpuDesc.Height = (uint)gpuCopyHeight;
                        gpuDesc.Usage = ResourceUsage.Default;
                        gpuDesc.BindFlags = BindFlags.ShaderResource;
                        gpuDesc.CPUAccessFlags = CpuAccessFlags.None;
                        gpuDesc.MiscFlags = ResourceOptionFlags.None;

                        ID3D11Texture2D? oldGpuTexture = gpuTextureCopy;
                        gpuTextureCopy = device.CreateTexture2D(gpuDesc);
                        gpuTextureSize = new SizeInt32
                        {
                            Width = gpuCopyWidth,
                            Height = gpuCopyHeight
                        };
                        oldGpuTexture?.Dispose();
                    }

                    Box clientBox = new(
                        clientOffset.X, clientOffset.Y, 0,
                        clientOffset.X + gpuCopyWidth,
                        clientOffset.Y + gpuCopyHeight, 1);
                    deviceContext.CopySubresourceRegion(
                        gpuTextureCopy, 0, 0, 0, 0,
                        frameTexture, 0, clientBox);
                }

                // Only swap if Update() isn't actively reading from readStagingTexture.
                // If processingFrame is true, we just overwrote writeStagingTexture in place
                // and the next Update() call will pick up the latest frame after swap.
                if (!processingFrame)
                {
                    (writeStagingTexture, readStagingTexture) = (readStagingTexture, writeStagingTexture);
                    latestFrameSize = contentSize;
                    hasNewFrame = true;
                }

                successfulFrameCount++;
            }

            if (successfulFrameCount == 1)
            {
                LogFirstFrameCaptured(logger, latestFrameSize.Width, latestFrameSize.Height, dxgiSurfacePtr);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OnFrameArrived: Error processing captured frame #{FrameCount}", frameCount);
        }
    }

    /// <summary>
    /// Configures capture session: disables cursor capture (available since SDK 19041)
    /// and attempts borderless capture via reflection (build 20348+).
    /// </summary>
    private void TryConfigureCaptureSession(GraphicsCaptureSession session)
    {
        session.IsCursorCaptureEnabled = false;

        if (!GraphicsCaptureInterop.IsBorderlessSupported)
            return;

        try
        {
            s_borderRequiredProp?.SetValue(session, false);
            logger.LogDebug("Borderless capture enabled via reflection");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not enable borderless capture - yellow border may appear");
        }
    }

    public void Dispose()
    {
        StopCapture();

        winrtDevice?.Dispose();
        gpuTextureCopy?.Dispose();
        writeStagingTexture?.Dispose();
        readStagingTexture?.Dispose();
        deviceContext?.Dispose();
        device?.Dispose();
    }

    private void StopCapture()
    {
        try { captureSession?.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "Error disposing capture session"); }
        captureSession = null;

        try { framePool?.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "Error disposing frame pool"); }
        framePool = null;

        if (captureItem != null)
        {
            captureItem.Closed -= OnCaptureItemClosed;
            captureItem = null;
        }
    }

    public void InitFrames(DataFrame[] frames)
    {
        this.frames = frames;
        Data = new int[frames.Length];

        addonSize = new();
        for (int i = 0; i < frames.Length; i++)
        {
            addonSize.Width = Math.Max(addonSize.Width, frames[i].X);
            addonSize.Height = Math.Max(addonSize.Height, frames[i].Y);
        }
        addonSize.Width++;
        addonSize.Height++;

        addonImage = new(ContiguousJpegConfiguration, addonSize.Width, addonSize.Height);

        LogDataFrames(logger, frames.Length, addonSize);
    }

    [SkipLocalsInit]
    public void Update()
    {
        if (deviceRemoved)
            return;

        using (updateLock.EnterScope())
        {
            UpdateCore();
        }
    }

    [SkipLocalsInit]
    private void UpdateCore()
    {
        // Auto-rebind WGC capture whenever WoW restarts with a new PID/HWND or capture closed
        IntPtr currentHwnd = process.MainWindowHandle;
        if (currentHwnd != IntPtr.Zero && (captureSession == null || currentHwnd != capturedHwnd))
        {
            long nowTick = Environment.TickCount64;
            if (nowTick - lastRebindAttemptTick >= 1500)
            {
                lastRebindAttemptTick = nowTick;
                try
                {
                    StopCapture();
                    InitializeCapture();
                    clientOffset = NativeMethods.GetClientAreaOffset(currentHwnd);
                    logger.LogWarning("WGC auto-rebound to new WoW window handle {Hwnd} (PID {Pid})", currentHwnd, process.Id);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "WGC rebind attempt deferred for hwnd {Hwnd}", currentHwnd);
                }
            }
            return;
        }

        // Get latest window rect
        GetRectangle(out Rectangle newRect);

        // Handle window resize safely (reallocate ScreenImage to prevent CopyRegion ArgumentOutOfRangeException)
        if (newRect.Width > 0 && newRect.Height > 0 &&
            (newRect.Width != screenRect.Width || newRect.Height != screenRect.Height))
        {
            screenRect = newRect;
            clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);
            using (screenImageLock.EnterScope())
            {
                if (ScreenImage.Width != screenRect.Width || ScreenImage.Height != screenRect.Height)
                {
                    Image<Bgra32> oldImage = ScreenImage;
                    ScreenImage = new(ContiguousJpegConfiguration, screenRect.Width, screenRect.Height);
                    oldImage.Dispose();
                }
            }
            RecreateFramePool();
            return;
        }

        ID3D11Texture2D? frameToProcess;
        SizeInt32 frameSize;

        using (frameLock.EnterScope())
        {
            if (!hasNewFrame || readStagingTexture == null)
                return;

            processingFrame = true;
            frameToProcess = readStagingTexture;
            Texture2DDescription texDesc = frameToProcess.Description;
            frameSize = new SizeInt32
            {
                Width = Math.Min(latestFrameSize.Width, (int)texDesc.Width),
                Height = Math.Min(latestFrameSize.Height, (int)texDesc.Height)
            };
            hasNewFrame = false;
        }

        if (frameSize.Width <= 0 || frameSize.Height <= 0)
        {
            using (frameLock.EnterScope()) { processingFrame = false; }
            return;
        }

        try
        {
            MappedSubresource resource = deviceContext.Map(frameToProcess, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int rowPitch = (int)resource.RowPitch;
                if (rowPitch <= 0 || rowPitch < frameSize.Width * Bgra32Size)
                    return;

                ReadOnlySpan<byte> fullFrame = resource.AsSpan(frameSize.Height * rowPitch);

#if SAVE_RAW_FRAME
                SaveRawFrame(fullFrame, rowPitch, frameSize);
#endif

                if (frames.Length > 2)
                    UpdateAddonImage(fullFrame, rowPitch, frameSize);

                if (Enabled)
                    UpdateScreenImage(fullFrame, rowPitch, frameSize);

                if (MinimapEnabled)
                    UpdateMinimapImage(fullFrame, rowPitch, frameSize);
            }
            finally
            {
                deviceContext.Unmap(frameToProcess, 0);
            }
        }
        catch (SharpGenException) when (CheckDeviceRemoved())
        {
            // Device lost — silently stop capturing
        }
        finally
        {
            using (frameLock.EnterScope())
            {
                processingFrame = false;
            }
        }
    }

#if SAVE_RAW_FRAME
    private bool rawFrameSaved;
    private void SaveRawFrame(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (rawFrameSaved)
            return;

        try
        {
            using Image<Bgra32> rawImage = new(frameSize.Width, frameSize.Height);
            if (rawImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            {
                Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
                ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, 0, 0, dest, frameSize.Width, frameSize.Height);

                rawImage.SaveAsJpeg("raw_frame_wgc.jpg");
                logger.LogInformation("Saved raw frame: {Width}x{Height}", frameSize.Width, frameSize.Height);
            }

            rawFrameSaved = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to save raw frame");
        }
    }
#endif

    private bool CheckDeviceRemoved()
    {
        try
        {
            if (device.DeviceRemovedReason.Success)
                return false;
        }
        catch { }

        deviceRemoved = true;
        logger.LogError("GPU device removed (DXGI_ERROR_DEVICE_REMOVED). Screen capture disabled. Restart the bot to recover.");
        return true;
    }

    private void RecreateFramePool()
    {
        if (captureItem == null || framePool == null)
            return;

        try
        {
            SizeInt32 size = captureItem.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                size = new()
                {
                    Width = screenRect.Width + (clientOffset.X * 2),
                    Height = screenRect.Height + clientOffset.Y + clientOffset.X
                };
            }

            framePool.Recreate(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                size);

            // Refresh client area geometry immediately on resize (e.g. maximized <-> windowed)
            // so DataToColor sentinel scanning never reads stale titlebar/border offsets.
            GetRectangle(out screenRect);
            clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);
            lastAddonResyncTick = 0;

            LogFramePoolRecreated(logger, size.Width, size.Height);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to recreate frame pool");
        }
    }

    [SkipLocalsInit]
    private void UpdateAddonImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        using (addonImageLock.EnterScope())
        {
            // Check whether current calibrated DataFrame sentinel pixels still align with live window size/titlebar.
            // If user maximizes/resizes WoW (e.g., 1417x827 -> 2560x1494), auto-resync directly from raw BGRA32!
            bool sentinelsOk = false;
            if (frames.Length > 2 && RegionFitsInFrame(clientOffset.X, clientOffset.Y, addonSize.Width, addonSize.Height, frameSize))
            {
                DataFrame f0 = frames[0];
                DataFrame fLast = frames[^1];
                int o0 = (clientOffset.Y + f0.Y) * rowPitch + (clientOffset.X + f0.X) * Bgra32Size;
                int oL = (clientOffset.Y + fLast.Y) * rowPitch + (clientOffset.X + fLast.X) * Bgra32Size;
                sentinelsOk =
                    fullFrame[o0] == 0 && fullFrame[o0 + 1] == 0 && fullFrame[o0 + 2] == 0 &&
                    fullFrame[oL] == 129 && fullFrame[oL + 1] == 132 && fullFrame[oL + 2] == 30;
                // Also detect 1px black separator misalignment on cell 4 (mapId) when player coords (cell 1 & 2) are active!
                if (sentinelsOk && frames.Length > 5)
                {
                    DataFrame f1 = frames[1];
                    DataFrame f2 = frames[2];
                    DataFrame f4 = frames[4];
                    int o1 = (clientOffset.Y + f1.Y) * rowPitch + (clientOffset.X + f1.X) * Bgra32Size;
                    int o2 = (clientOffset.Y + f2.Y) * rowPitch + (clientOffset.X + f2.X) * Bgra32Size;
                    int o4 = (clientOffset.Y + f4.Y) * rowPitch + (clientOffset.X + f4.X) * Bgra32Size;
                    bool hasCoords = (fullFrame[o1] | fullFrame[o1 + 1] | fullFrame[o1 + 2]) != 0 &&
                                     (fullFrame[o2] | fullFrame[o2 + 1] | fullFrame[o2 + 2]) != 0;
                    bool mapZero = (fullFrame[o4] | fullFrame[o4 + 1] | fullFrame[o4 + 2]) == 0;
                    if (hasCoords && mapZero)
                    {
                        sentinelsOk = false;
                    }
                }
            }

            if (!sentinelsOk)
            {
                long nowTick = Environment.TickCount64;
                if (nowTick - lastAddonResyncTick >= 500)
                {
                    lastAddonResyncTick = nowTick;
                    TryAutoResyncDataFrames(fullFrame, rowPitch, frameSize);
                }
            }

            if (!addonImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
                return;

            // WGC captures full window including title bar/borders, offset to client area
            if (!RegionFitsInFrame(clientOffset.X, clientOffset.Y, addonSize.Width, addonSize.Height, frameSize))
                return;

            Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
            ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, clientOffset.X, clientOffset.Y, dest, addonSize.Width, addonSize.Height);

#if SAVE_ADDON_IMAGE
            addonImage.SaveAsJpeg("addon_wgc.jpg");
#endif
        }
    }

    private void TryAutoResyncDataFrames(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        int n = frames.Length;
        if (n <= 2)
            return;

        // Always refresh clientOffset before scanning in case window border/titlebar changed.
        GetRectangle(out screenRect);
        clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);

        int clientW = frameSize.Width - clientOffset.X;
        int maxRelY = Math.Min(80, frameSize.Height - clientOffset.Y - 1);
        int maxRelX = Math.Min(Math.Max(260, (int)(clientW * 0.90)), clientW - 1);
        if (maxRelY < 1 || maxRelX < 100)
            return;

        // Locate exact DataToColor last-cell sentinel RGB(30, 132, 129) -> BGRA(129, 132, 30)
        int minY = int.MaxValue, maxY = -1;
        int bestRow = -1, bestMinX = -1, bestMaxX = -1, bestRunW = 0;

        for (int ry = 0; ry <= maxRelY; ry++)
        {
            int rowBase = (clientOffset.Y + ry) * rowPitch + clientOffset.X * Bgra32Size;
            int runStart = -1;
            for (int rx = 40; rx <= maxRelX; rx++)
            {
                int o = rowBase + rx * Bgra32Size;
                bool isLast = fullFrame[o] == 129 && fullFrame[o + 1] == 132 && fullFrame[o + 2] == 30;
                if (isLast)
                {
                    if (runStart < 0) runStart = rx;
                }
                else if (runStart >= 0)
                {
                    int w = rx - runStart;
                    if (w >= 2 && w <= 18)
                    {
                        if (ry < minY) minY = ry;
                        if (ry > maxY) maxY = ry;
                        if (w >= bestRunW)
                        {
                            bestRunW = w;
                            bestRow = ry;
                            bestMinX = runStart;
                            bestMaxX = rx - 1;
                        }
                    }
                    runStart = -1;
                }
            }
        }

        if (bestRow < 0 || bestRunW < 2)
            return;

        int cy = (minY + maxY) / 2;
        double cxLast = (bestMinX + bestMaxX) / 2.0;
        int cyBase = (clientOffset.Y + cy) * rowPitch + clientOffset.X * Bgra32Size;

        // Verify sentinel on chosen middle row cy
        int cxLastInt = (int)Math.Round(cxLast);
        int oCheckLast = cyBase + cxLastInt * Bgra32Size;
        if (fullFrame[oCheckLast] != 129 || fullFrame[oCheckLast + 1] != 132 || fullFrame[oCheckLast + 2] != 30)
        {
            cy = bestRow;
            cyBase = (clientOffset.Y + cy) * rowPitch + clientOffset.X * Bgra32Size;
        }

        // Find cell 0 black run (0,0,0) of width >= max(2, bestRunW - 1), then cell 1 start immediately after it
        int blackRun = 0;
        int x1Start = -1;
        int minBlackW = Math.Max(2, bestRunW - 1);
        for (int rx = 0; rx <= Math.Min(48, maxRelX); rx++)
        {
            int o = cyBase + rx * Bgra32Size;
            bool isBlack = fullFrame[o] == 0 && fullFrame[o + 1] == 0 && fullFrame[o + 2] == 0;
            if (isBlack)
            {
                blackRun++;
            }
            else if (blackRun >= minBlackW)
            {
                x1Start = rx;
                break;
            }
            else
            {
                blackRun = 0;
            }
        }

        if (x1Start < 2)
            return;

        // Measure actual cell-1 pixel run [x1Start..x1End] so pitch uses exact cell-1 center (never shifted onto 1px black gaps
        // or 1px anti-aliased border artifacts that shift cx0 to 1 and break middle cell alignment!).
        int minCell1W = Math.Max(2, bestRunW - 2);
        int x1End = x1Start;
        while (x1Start <= Math.Min(48, maxRelX))
        {
            int o1s = cyBase + x1Start * Bgra32Size;
            byte b1 = fullFrame[o1s], g1 = fullFrame[o1s + 1], r1 = fullFrame[o1s + 2];
            x1End = x1Start;
            while (x1End + 1 <= Math.Min(x1Start + 18, maxRelX))
            {
                int on = cyBase + (x1End + 1) * Bgra32Size;
                if (fullFrame[on] == b1 && fullFrame[on + 1] == g1 && fullFrame[on + 2] == r1)
                    x1End++;
                else
                    break;
            }
            if ((b1 | g1 | r1) != 0 && (x1End - x1Start + 1) >= minCell1W)
                break;
            x1Start = x1End + 1;
        }
        if ((x1End - x1Start + 1) < minCell1W)
            return;

        double cx1 = (x1Start + x1End) / 2.0;
        double pitch = (cxLast - cx1) / (n - 2);
        if (pitch < 2.0 || pitch > 18.0)
            return;

        // Sanity check: pitch must be close to the sentinel cell width (bestRunW), preventing false 1px-edge lock!
        if (Math.Abs(pitch - bestRunW) > Math.Max(2.5, bestRunW * 0.45))
            return;

        double cx0 = cx1 - pitch;
        int x0Int = Math.Max(0, (int)Math.Round(cx0));
        int o0 = cyBase + x0Int * Bgra32Size;
        if (fullFrame[o0] != 0 || fullFrame[o0 + 1] != 0 || fullFrame[o0 + 2] != 0)
            return;

        DataFrame[] newFrames = new DataFrame[n];
        int maxXNeeded = 0;
        for (int i = 0; i < n; i++)
        {
            int fx = Math.Clamp((int)Math.Round(cx0 + i * pitch), 0, maxRelX);
            // Guard against 1-pixel black inter-cell separator at non-integer UI scale (e.g. 1470x858):
            if (i >= 1 && i < n - 1 && fx > 0 && fx < maxRelX)
            {
                int ofx = cyBase + fx * Bgra32Size;
                bool curBlk = (fullFrame[ofx] | fullFrame[ofx + 1] | fullFrame[ofx + 2]) == 0;
                if (curBlk)
                {
                    int ofL = cyBase + (fx - 1) * Bgra32Size;
                    int ofR = cyBase + (fx + 1) * Bgra32Size;
                    bool lNonBlk = (fullFrame[ofL] | fullFrame[ofL + 1] | fullFrame[ofL + 2]) != 0;
                    bool rNonBlk = (fullFrame[ofR] | fullFrame[ofR + 1] | fullFrame[ofR + 2]) != 0;
                    if (lNonBlk && rNonBlk)
                    {
                        fx = fx + 1;
                    }
                }
            }
            newFrames[i] = new DataFrame(i, fx, cy);
            if (fx > maxXNeeded) maxXNeeded = fx;
        }

        int newW = maxXNeeded + 1;
        int newH = cy + 1;
        if (!RegionFitsInFrame(clientOffset.X, clientOffset.Y, newW, newH, frameSize))
            return;

        Image<Bgra32> oldImg = addonImage;
        addonSize = new(newW, newH);
        addonImage = new(ContiguousJpegConfiguration, newW, newH);
        frames = newFrames;
        oldImg.Dispose();

        logger.LogInformation(
            "WowScreenWGC: Auto-resynced {Count} DataFrames for {W}x{H} (y={Y}, x0={X0}, xLast={XLast}, pitch={Pitch:F3})",
            n, screenRect.Width, screenRect.Height, cy, x0Int, cxLastInt, pitch);
    }

    [SkipLocalsInit]
    private void UpdateScreenImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        using (screenImageLock.EnterScope())
        {
            if (ScreenImage.Width != screenRect.Width || ScreenImage.Height != screenRect.Height)
                return;

            if (!ScreenImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
                return;

            // Copy client area (offset past title bar/borders)
            if (!RegionFitsInFrame(clientOffset.X, clientOffset.Y, screenRect.Width, screenRect.Height, frameSize))
                return;

            Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
            ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, clientOffset.X, clientOffset.Y, dest, screenRect.Width, screenRect.Height);

#if SAVE_SCREEN_IMAGE
            ScreenImage.SaveAsJpeg("screen_wgc.jpg");
#endif
        }
    }

    [SkipLocalsInit]
    private void UpdateMinimapImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (!MiniMapImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            return;

        // Minimap is at top-right of client area
        int minimapX = clientOffset.X + screenRect.Width - MiniMapSize;
        int minimapY = clientOffset.Y;

        if (!RegionFitsInFrame(minimapX, minimapY, MiniMapRect.Width, MiniMapRect.Height, frameSize))
            return;

        Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
        ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, minimapX, minimapY, dest, MiniMapRect.Width, MiniMapRect.Height);

#if SAVE_MINIMAP_IMAGE
        MiniMapImage.SaveAsJpeg("minimap_wgc.jpg");
#endif
    }

    private static bool RegionFitsInFrame(
        int srcX, int srcY, int width, int height, SizeInt32 frameSize)
        => srcX >= 0 && srcY >= 0
        && srcX + width <= frameSize.Width
        && srcY + height <= frameSize.Height;

    public void UpdateData()
    {
        using (addonImageLock.EnterScope())
        {
            if (frames.Length <= 2)
                return;

            IAddonDataProvider.InternalUpdate(addonImage, frames, Data);
        }
    }

    public void PostProcess()
    {
        OnChanged?.Invoke();
    }

    public void GetPosition(ref Point point)
    {
        NativeMethods.GetPosition(process.MainWindowHandle, ref point);
    }

    public void GetRectangle(out Rectangle rect)
    {
        NativeMethods.GetWindowRect(process.MainWindowHandle, out rect);
    }

    #region Logging

    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "WGC initialized - {ScreenRect} - ClientOffset: ({OffsetX}, {OffsetY}) - Borderless: {Borderless}")]
    static partial void LogWgcInitialized(ILogger logger, Rectangle screenRect, int offsetX, int offsetY, bool borderless);

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Information,
        Message = "OnFrameArrived: First successful frame captured! Size: {Width}x{Height}, SurfacePtr: 0x{Ptr:X}")]
    static partial void LogFirstFrameCaptured(ILogger logger, int width, int height, IntPtr ptr);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Debug,
        Message = "DataFrames {FrameCount} - Addon: {AddonSize}")]
    static partial void LogDataFrames(ILogger logger, int frameCount, SixLabors.ImageSharp.Size addonSize);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Debug,
        Message = "Frame pool recreated for size: {Width}x{Height}")]
    static partial void LogFramePoolRecreated(ILogger logger, int width, int height);

    #endregion
}
