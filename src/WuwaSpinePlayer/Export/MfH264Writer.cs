using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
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
///
/// Threading (learned the hard way — an STA/MTA mix deadlocks): Program.Main
/// is [STAThread], and any COM RCW created there marshals worker-thread calls
/// back to the STA — which never pumps while blocked on the queue, hanging
/// both sides. So ALL MF objects are created and called on the MTA worker;
/// the producer thread only hands over plain byte arrays. The flip+encode
/// tail then overlaps the next frame's pose/draw/read; a depth-2 queue
/// bounds staging memory (~2 frames BGRA) as backpressure.
/// </summary>
public sealed unsafe class MfH264Writer : IDisposable
{
    private readonly int _w, _h, _stride, _fps;
    private readonly SKImageInfo _info;
    private long _frameIndex; // worker-only
    private bool _finalized;

    // last-frame stage timings (ms), for mp4 — ReadPixels doubles as the GPU
    // sync point, so it absorbs the async render time of the frame. Flip/write
    // are written by the worker and lag one frame behind on the reader; fine
    // for per-run averages.
    public double LastReadMs, LastFlipMs, LastWriteMs;

    private readonly Task _worker;
    private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 2);
    private volatile Exception? _workerError;

    public MfH264Writer(string path, int w, int h, int fps, int bitrate)
    {
        _w = w; _h = h; _stride = w * 4; _fps = fps;
        _info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        var ready = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _worker = Task.Run(() =>
        {
            try
            {
                IMFSinkWriter writer;
                uint stream;
                InitOnMta(path, w, h, fps, bitrate, out writer, out stream);
                ready.SetResult(null);
                foreach (var rented in _queue.GetConsumingEnumerable())
                    EncodeFrame(writer, stream, rented);
                writer.Finalize(); // writes the moov atom — skipping corrupts the file
            }
            catch (Exception e)
            {
                _workerError = e;
                ready.TrySetResult(null); // ctor already succeeded; error rethrown per-frame/Dispose
                while (_queue.TryTake(out _)) { } // drain so producer's Add doesn't hang
            }
        });
        ready.Task.Wait(); // surface setup failures synchronously from the ctor
    }

    /// <summary>Encode one BGRA frame (must be exactly w×h as constructed).
    /// Blocks only when the worker is 2 frames behind (backpressure).</summary>
    public void WriteFrame(SKImage img)
    {
        ObjectDisposedException.ThrowIf(_finalized, this);
        if (_workerError != null) throw new AggregateException("MF 编码线程已失败", _workerError);

        byte[] rented = ArrayPool<byte>.Shared.Rent(_stride * _h);
        fixed (byte* src = rented)
        {
            var swr = Stopwatch.StartNew();
            img.ReadPixels(_info, (IntPtr)src, _stride);
            LastReadMs = swr.Elapsed.TotalMilliseconds;
        }
        _queue.Add(rented); // sample/buffer creation, flip, WriteSample all on the worker
    }

    /// <summary>Sink-writer setup — MTA worker thread only (see class comment).</summary>
    private static void InitOnMta(string path, int w, int h, int fps, int bitrate,
                                  out IMFSinkWriter writer, out uint stream)
    {
        PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
        PInvoke.MFCreateSinkWriterFromURL(path, null!, null!, out writer).ThrowOnFailure();

        PInvoke.MFCreateMediaType(out var outType).ThrowOnFailure();
        SetGuid(outType, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        SetGuid(outType, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);
        SetU32(outType, PInvoke.MF_MT_AVG_BITRATE, (uint)bitrate);
        SetU32(outType, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetU64(outType, PInvoke.MF_MT_FRAME_SIZE, Pack((uint)w, (uint)h));
        SetU64(outType, PInvoke.MF_MT_FRAME_RATE, Pack((uint)fps, 1));
        SetU64(outType, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        writer.AddStream(outType, out stream);

        PInvoke.MFCreateMediaType(out var inType).ThrowOnFailure();
        SetGuid(inType, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        SetGuid(inType, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_RGB32);
        SetU32(inType, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetU64(inType, PInvoke.MF_MT_FRAME_SIZE, Pack((uint)w, (uint)h));
        SetU64(inType, PInvoke.MF_MT_FRAME_RATE, Pack((uint)fps, 1));
        SetU64(inType, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        writer.SetInputMediaType(stream, inType, null!);

        writer.BeginWriting();
    }

    private void EncodeFrame(IMFSinkWriter writer, uint stream, byte[] rented)
    {
        PInvoke.MFCreateSample(out var sample).ThrowOnFailure();
        PInvoke.MFCreateMemoryBuffer((uint)(_stride * _h), out var buffer).ThrowOnFailure();

        var swf = Stopwatch.StartNew();
        fixed (byte* src = rented)
        {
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
        }
        buffer.SetCurrentLength((uint)(_stride * _h));
        sample.AddBuffer(buffer);
        sample.SetSampleTime(_frameIndex * 10_000_000L / _fps);
        sample.SetSampleDuration(10_000_000L / _fps);
        var sww = Stopwatch.StartNew();
        writer.WriteSample(stream, sample);
        LastFlipMs = swf.Elapsed.TotalMilliseconds;
        LastWriteMs = sww.Elapsed.TotalMilliseconds;
        _frameIndex++;
        ArrayPool<byte>.Shared.Return(rented);
    }

    public void Dispose()
    {
        if (_finalized) return;
        _finalized = true;
        _queue.CompleteAdding();
        _worker.Wait(); // drain + moov atom (or worker-fault exit)
        PInvoke.MFShutdown();
        if (_workerError != null) throw new AggregateException("MF 编码线程已失败", _workerError);
    }

    private static ulong Pack(uint hi, uint lo) => ((ulong)hi << 32) | lo;
    private static void SetGuid(IMFMediaType mt, Guid key, Guid val) => mt.SetGUID(&key, &val);
    private static void SetU32(IMFMediaType mt, Guid key, uint val) => mt.SetUINT32(&key, val);
    private static void SetU64(IMFMediaType mt, Guid key, ulong val) => mt.SetUINT64(&key, val);
}
