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

    public GpuRaster()
    {
        var iidFactory = typeof(IDXGIFactory1).GUID;
        PInvoke.CreateDXGIFactory1(iidFactory, out var factoryObj).ThrowOnFailure();
        ((IDXGIFactory1)factoryObj).EnumAdapters1(0, out var adapter).ThrowOnFailure();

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
}
