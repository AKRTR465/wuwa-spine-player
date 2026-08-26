using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D12;
using Windows.Win32.Graphics.Dxgi;
using SkiaSharp;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// Headless GPU raster: D3D12 device + DIRECT command queue + Skia Ganesh
/// D3D backend (GRContext.CreateDirect3D). No window/swapchain — frames
/// render into SKSurface render targets and read back via SKImage.ReadPixels
/// (zero-readback D3D-surface encoding is a separate future optimization).
/// Caller catches ctor failure and falls back to the CPU raster.
/// Single-threaded use only (the export loop is).
/// </summary>
public sealed unsafe class GpuRaster : IDisposable
{
    private readonly nint _devicePtr, _queuePtr, _adapterPtr;
    public GRContext Context { get; }
    public string AdapterName { get; }

    public GpuRaster()
    {
        var adapter = PickAdapter();
        AdapterName = adapter.GetDesc1().Description.ToString() ?? "";

        var iidDev = typeof(ID3D12Device).GUID;
        PInvoke.D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
                                  iidDev, out var devObj).ThrowOnFailure();

        var desc = new D3D12_COMMAND_QUEUE_DESC
        { Type = D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_DIRECT };
        var iidQueue = typeof(ID3D12CommandQueue).GUID;
        ((ID3D12Device)devObj).CreateCommandQueue(&desc, &iidQueue, out var queueObj);

        _adapterPtr = Marshal.GetComInterfaceForObject(adapter, typeof(IDXGIAdapter1));
        _devicePtr = Marshal.GetComInterfaceForObject(devObj, typeof(ID3D12Device));
        _queuePtr = Marshal.GetComInterfaceForObject(queueObj, typeof(ID3D12CommandQueue));
        // Skia's GrD3DGpu::Make rejects a null adapter — pass all three.
        var backend = new GRD3DBackendContext { Adapter = _adapterPtr, Device = _devicePtr, Queue = _queuePtr };
        Context = GRContext.CreateDirect3D(backend)
            ?? throw new InvalidOperationException("GRContext.CreateDirect3D returned null");
    }

    public void Dispose()
    {
        Context.Dispose(); // Skia must die before the device pointers
        if (_queuePtr != 0) Marshal.Release(_queuePtr);
        if (_devicePtr != 0) Marshal.Release(_devicePtr);
        if (_adapterPtr != 0) Marshal.Release(_adapterPtr);
    }

    /// <summary>Null (with a warning) instead of throwing when no usable GPU.</summary>
    public static GpuRaster? TryCreate()
    {
        try { return new GpuRaster(); }
        catch (Exception e) { Console.Error.WriteLine($"GPU 不可用，回退 CPU：{e.Message}"); return null; }
    }

    /// <summary>
    /// Ganesh's default resource budget (256MB) is smaller than heavy recipes'
    /// atlas set (5 spines can exceed 300MB) — once exceeded, every frame
    /// evicts and re-uploads textures: measured 0.5s/frame submit cost on
    /// Brant_qte vs 28ms with a fitting budget (2026-08-27). The budget is a
    /// cap, not an allocation, so size it off the actual texture set with a
    /// generous margin (lazy layer images, render targets), clamped sane.
    /// </summary>
    public void SetCacheBudgetFrom(long textureBytes)
        => Context.SetResourceCacheLimit(BudgetFrom(textureBytes));

    /// <summary>Budget formula shared with the GUI stage lease context —
    /// see SetCacheBudgetFrom for why.</summary>
    public static long BudgetFrom(long textureBytes)
        => Math.Clamp(textureBytes * 2 + (256L << 20), 512L << 20, 4L << 30);

    /// <summary>
    /// Prefer the high-performance (discrete) adapter via DXGI 1.6
    /// EnumAdapterByGpuPreference — plain EnumAdapters1(0) returns the iGPU
    /// driving the desktop on hybrid laptops. Falls back to adapter 0.
    /// </summary>
    private static IDXGIAdapter1 PickAdapter()
    {
        var iidAdapter = typeof(IDXGIAdapter1).GUID;
        try
        {
            var iidF6 = typeof(IDXGIFactory6).GUID;
            if (PInvoke.CreateDXGIFactory1(iidF6, out var f6Obj).Succeeded)
            {
                ((IDXGIFactory6)f6Obj).EnumAdapterByGpuPreference(0,
                    DXGI_GPU_PREFERENCE.DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE,
                    iidAdapter, out var adapterObj); // void — throws on failure
                return (IDXGIAdapter1)adapterObj;
            }
        }
        catch { /* factory6 unavailable (< Win10 1803) or enum failed — fall through */ }
        var iidF1 = typeof(IDXGIFactory1).GUID;
        PInvoke.CreateDXGIFactory1(iidF1, out var f1Obj).ThrowOnFailure();
        ((IDXGIFactory1)f1Obj).EnumAdapters1(0, out var fallback).ThrowOnFailure();
        return fallback;
    }
}
