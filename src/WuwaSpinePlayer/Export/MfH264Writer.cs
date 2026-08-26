using System.Buffers;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;
using SkiaSharp;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// H.264 MP4 writer over Media Foundation Sink Writer (mfreadwrite.dll,
/// CsWin32-generated interop). Input frames are 32bpp BGRA top-down rows
/// (Skia Bgra8888/Premul surface layout); they are flipped into MF's
/// bottom-up RGB32 during the buffer copy, so no negative-stride support is
/// required from the encoder MFT. Timestamps follow cgplayer.html encodeMp4
/// (L798-826): sample time = i*1e6/fps µs, fixed per-frame duration.
/// </summary>
public sealed unsafe class MfH264Writer : IDisposable
{
    private readonly IMFSinkWriter _writer;
    private readonly uint _stream;
    private readonly int _w, _h, _stride, _fps;
    private readonly SKImageInfo _info;
    private long _frameIndex;
    private bool _finalized;

    // last-frame stage timings (ms), for mp4 --diag — ReadPixels doubles as the
    // GPU sync point, so it absorbs the async render time of the frame
    public double LastReadMs, LastFlipMs, LastWriteMs;

    public MfH264Writer(string path, int w, int h, int fps, int bitrate)
    {
        _w = w; _h = h; _stride = w * 4; _fps = fps;
        _info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
        PInvoke.MFCreateSinkWriterFromURL(path, null!, null!, out _writer).ThrowOnFailure();

        PInvoke.MFCreateMediaType(out var outType).ThrowOnFailure();
        SetGuid(outType, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        SetGuid(outType, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);
        SetU32(outType, PInvoke.MF_MT_AVG_BITRATE, (uint)bitrate);
        SetU32(outType, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetU64(outType, PInvoke.MF_MT_FRAME_SIZE, Pack((uint)w, (uint)h));
        SetU64(outType, PInvoke.MF_MT_FRAME_RATE, Pack((uint)fps, 1));
        SetU64(outType, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        _writer.AddStream(outType, out _stream);

        PInvoke.MFCreateMediaType(out var inType).ThrowOnFailure();
        SetGuid(inType, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        SetGuid(inType, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_RGB32);
        SetU32(inType, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetU64(inType, PInvoke.MF_MT_FRAME_SIZE, Pack((uint)w, (uint)h));
        SetU64(inType, PInvoke.MF_MT_FRAME_RATE, Pack((uint)fps, 1));
        SetU64(inType, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        _writer.SetInputMediaType(_stream, inType, null!);

        _writer.BeginWriting();
    }

    /// <summary>Encode one BGRA frame (must be exactly w×h as constructed).</summary>
    public void WriteFrame(SKImage img)
    {
        PInvoke.MFCreateSample(out var sample).ThrowOnFailure();
        PInvoke.MFCreateMemoryBuffer((uint)(_stride * _h), out var buffer).ThrowOnFailure();

        byte[] rented = ArrayPool<byte>.Shared.Rent(_stride * _h);
        try
        {
            fixed (byte* src = rented)
            {
                var swr = System.Diagnostics.Stopwatch.StartNew();
                img.ReadPixels(_info, (IntPtr)src, _stride);
                LastReadMs = swr.Elapsed.TotalMilliseconds;
                var swf = System.Diagnostics.Stopwatch.StartNew();
                byte* dst;
                buffer.Lock(&dst, null, null);
                try
                {
                    // Skia rows are top-down; MF RGB32 defaults to bottom-up.
                    for (int y = 0; y < _h; y++)
                        Buffer.MemoryCopy(src + (long)y * _stride,
                                          dst + (long)(_h - 1 - y) * _stride, _stride, _stride);
                }
                finally { buffer.Unlock(); }
                LastFlipMs = swf.Elapsed.TotalMilliseconds;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }

        buffer.SetCurrentLength((uint)(_stride * _h));
        sample.AddBuffer(buffer);
        sample.SetSampleTime(_frameIndex * 10_000_000L / _fps);
        sample.SetSampleDuration(10_000_000L / _fps);
        var sww = System.Diagnostics.Stopwatch.StartNew();
        _writer.WriteSample(_stream, sample);
        LastWriteMs = sww.Elapsed.TotalMilliseconds;
        _frameIndex++;
    }

    public void Dispose()
    {
        if (!_finalized)
        {
            _finalized = true;
            _writer.Finalize(); // writes the moov atom — skipping this corrupts the file
        }
        PInvoke.MFShutdown();
    }

    private static ulong Pack(uint hi, uint lo) => ((ulong)hi << 32) | lo;
    private static void SetGuid(IMFMediaType mt, Guid key, Guid val) => mt.SetGUID(&key, &val);
    private static void SetU32(IMFMediaType mt, Guid key, uint val) => mt.SetUINT32(&key, val);
    private static void SetU64(IMFMediaType mt, Guid key, ulong val) => mt.SetUINT64(&key, val);
}
