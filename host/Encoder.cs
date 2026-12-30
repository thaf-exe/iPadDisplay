using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace IPadDisplay;

sealed class EncoderUnavailableException() : IOException("The hardware video encoder on this graphics chip does not respond.");

/// Hardware H.264 through Media Foundation, on the same GPU that holds the captured desktop,
/// so pixels never touch system memory. One frame in, one frame out.
sealed unsafe class Encoder : IDisposable
{
    static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    static readonly Guid MaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    static readonly Guid BufferSize = new("0db96574-b6a4-4c8b-8106-3773de0310cd");
    static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    static readonly Guid MinQp = new("0ee22c6a-a37c-4568-b5f1-9d4c2b3ab886");
    static readonly Guid CodecApiId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    readonly IMFTransform _mft;
    readonly IMFMediaEventGenerator _events;
    readonly IMFDXGIDeviceManager _manager;
    readonly nint _codecApi;
    readonly Thread _pump;
    readonly SemaphoreSlim _needInput = new(0), _haveOutput = new(0);
    readonly bool _providesSamples;
    readonly int _outputSize;
    readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
    byte[] _avcc = new byte[1 << 20];

    public string Name { get; }
    public byte[] Sps { get; private set; } = [];
    public byte[] Pps { get; private set; } = [];

    public Encoder(ID3D11Device device, long adapterLuid, int width, int height, int mbps)
    {
        (_mft, Name) = Create(adapterLuid);
        using (var attrs = _mft.Attributes)
        {
            attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
            attrs.Set(SinkWriterAttributeKeys.LowLatency, 1u);
        }

        _manager = MediaFactory.MFCreateDXGIDeviceManager();
        _manager.ResetDevice(device);
        _mft.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_manager.NativePointer);

        var iid = CodecApiId;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_mft.NativePointer, in iid, out _codecApi));
        uint bps = (uint)mbps * 1_000_000;
        // Intel spends whatever it is allowed; at half the rate text looks the same and the iPad works less.
        uint mean = Name.Contains("NVIDIA") ? bps : bps / 2;
        // Constant bit rate bounds how long any one frame takes to send. Intel's version also pads quiet
        // frames up to that rate, so there use a variable rate with the same ceiling.
        Set(RateControl, Name.Contains("NVIDIA") ? 0u : 1u);
        Set(MeanBitRate, mean);
        Set(MaxBitRate, bps);
        Set(BufferSize, bps / 30);           // about two frames of slack; larger frames are felt as a hitch
        Set(LowLatency, true);
        Set(GopSize, 1u << 24);              // key frames only on request; TCP never loses one
        // Without a floor the encoder polishes still pictures with 1 MB frames that look no better
        // and hold up whatever comes next.
        Set(MinQp, 20);
        if (!Name.Contains("NVIDIA")) Set(BFrames, 0); // NVIDIA has none in low-latency mode and rejects the setting

        using (var o = MediaFactory.MFCreateMediaType())
        {
            o.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            o.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            o.Set(MediaTypeAttributeKeys.AvgBitrate, mean);
            Common(o, width, height);
            o.Set(MediaTypeAttributeKeys.Mpeg2Profile, 100u); // High
            o.Set(new Guid("c16eb52b-73a1-476f-8d62-839d6a020652"), 1u << 24); // MF_MT_MAX_KEYFRAME_SPACING
            _mft.SetOutputType(0, o, 0);
        }
        using (var i = MediaFactory.MFCreateMediaType())
        {
            i.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            i.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
            Common(i, width, height);
            _mft.SetInputType(0, i, 0);
        }

        var info = _mft.GetOutputStreamInfo(0);
        _providesSamples = (info.Flags & 0x300) != 0;
        _outputSize = Math.Max(info.Size, width * height * 2);

        _events = _mft.QueryInterface<IMFMediaEventGenerator>();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        _pump = new Thread(Pump) { IsBackground = true, Name = "encoder-events", Priority = ThreadPriority.AboveNormal };
        _pump.Start();
    }

    static void Common(IMFMediaType t, int width, int height)
    {
        t.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)width << 32) | (uint)height);
        t.Set(MediaTypeAttributeKeys.FrameRate, (60ul << 32) | 1);
        t.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1ul << 32) | 1);
        t.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);      // progressive
        t.Set(MediaTypeAttributeKeys.VideoPrimaries, 2u);     // BT.709
        t.Set(MediaTypeAttributeKeys.TransferFunction, 5u);   // BT.709
        t.Set(MediaTypeAttributeKeys.YuvMatrix, 1u);          // BT.709
        t.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u);  // 16-235
    }

    static (IMFTransform, string) Create(long luid)
    {
        using var filter = MediaFactory.MFCreateAttributes(1);
        filter.SetBlob(new Guid("1d39518c-e220-4da8-a07f-ba172552d6b1"), BitConverter.GetBytes(luid)); // MFT_ENUM_ADAPTER_LUID
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
        MediaFactory.MFTEnum2(TransformCategoryGuids.VideoEncoder, 0x4 | 0x40 /* hardware, sorted */, null, output, filter, out nint list, out uint count);
        int i = 0;
        try
        {
            while (i < count)
            {
                using var activate = new IMFActivate(((nint*)list)[i++]);
                string name = "H.264 encoder";
                try { name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute); } catch (SharpGenException) { }
                try { return (activate.ActivateObject<IMFTransform>(), name); }
                catch (SharpGenException e) { Log.Info($"{name} did not start: {e.Message}"); }
            }
        }
        finally
        {
            for (; i < count; i++) Marshal.Release(((nint*)list)[i]); // the ones not needed
            Marshal.FreeCoTaskMem(list);
        }
        throw new EncoderUnavailableException();
    }

    void Pump()
    {
        try
        {
            while (true)
            {
                using var e = _events.GetEvent(0);
                switch (e.EventType)
                {
                    case MediaEventTypes.TransformNeedInput: _needInput.Release(); break;
                    case MediaEventTypes.TransformHaveOutput: _haveOutput.Release(); break;
                }
            }
        }
        catch (SharpGenException) { } // shut down
        catch (ObjectDisposedException) { }
    }

    /// Hands one NV12 texture to the encoder without waiting for the result.
    public void Submit(ID3D11Texture2D nv12, bool key)
    {
        if (!_needInput.Wait(1000)) throw new EncoderUnavailableException();
        if (key) Set(ForceKeyFrame, 1);
        using (var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, nv12, 0, false))
        using (var sample = MediaFactory.MFCreateSample())
        {
            using (var b2 = buffer.QueryInterface<IMF2DBuffer>()) buffer.CurrentLength = b2.ContiguousLength;
            sample.AddBuffer(buffer);
            sample.SampleTime = System.Diagnostics.Stopwatch.GetElapsedTime(_start).Ticks;
            sample.SampleDuration = 166_667;
            _mft.ProcessInput(0, sample, 0);
        }
    }

    /// Waits for the oldest submitted frame. Returns length-prefixed NAL units, valid until the next call.
    public ReadOnlySpan<byte> Take(out bool isKey)
    {
        using var result = Output();
        using var contiguous = result.ConvertToContiguousBuffer();
        contiguous.Lock(out nint p, out _, out int length);
        try { return Repack(new ReadOnlySpan<byte>((void*)p, length), out isKey); }
        finally { contiguous.Unlock(); }
    }

    IMFSample Output()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!_haveOutput.Wait(1000)) throw new EncoderUnavailableException();
            IMFSample? own = null;
            if (!_providesSamples)
            {
                own = MediaFactory.MFCreateSample();
                using var mem = MediaFactory.MFCreateMemoryBuffer(_outputSize);
                own.AddBuffer(mem);
            }
            var data = new OutputDataBuffer { StreamID = 0, Sample = own };
            var r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
            data.Events?.Dispose();
            if (r.Success) return data.Sample!;
            own?.Dispose();
            if (r.Code != unchecked((int)0xC00D6D61)) r.CheckError();
            // Stream change: Intel's encoder does this once, before its first frame, and then
            // signals the output again.
            using var type = _mft.GetOutputAvailableType(0, 0);
            _mft.SetOutputType(0, type, 0);
        }
        throw new EncoderUnavailableException();
    }

    /// Start codes -> 4-byte lengths, the form iOS wants, so the iPad does no parsing.
    ReadOnlySpan<byte> Repack(ReadOnlySpan<byte> src, out bool isKey)
    {
        isKey = false;
        if (_avcc.Length < src.Length * 4 / 3 + 16) _avcc = new byte[src.Length * 2];
        int at = 0;
        int start = NextStart(src, 0, out int nal);
        while (start >= 0)
        {
            int next = NextStart(src, nal, out int nextNal);
            var unit = src[nal..(next < 0 ? src.Length : next)];
            unit = unit.TrimEnd((byte)0); // zeros after a unit are padding, never picture data
            if (unit.Length > 0)
                switch (unit[0] & 0x1f)
                {
                    case 7: if (!unit.SequenceEqual(Sps)) Sps = unit.ToArray(); break;
                    case 8: if (!unit.SequenceEqual(Pps)) Pps = unit.ToArray(); break;
                    case 6 or 9 or 12: break; // SEI, delimiters and filler are only weight
                    default:
                        if ((unit[0] & 0x1f) == 5) isKey = true;
                        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_avcc.AsSpan(at), unit.Length);
                        unit.CopyTo(_avcc.AsSpan(at + 4));
                        at += 4 + unit.Length;
                        break;
                }
            (start, nal) = (next, nextNal);
        }
        return _avcc.AsSpan(0, at);
    }

    static int NextStart(ReadOnlySpan<byte> s, int from, out int payload)
    {
        int i = s[from..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        payload = i < 0 ? -1 : from + i + 3;
        return i < 0 ? -1 : from + i;
    }

    // ICodecAPI::SetValue is vtable slot 9; the binding library does not wrap this interface.
    void Set(Guid key, uint value) => SetVariant(key, 19, value);
    void Set(Guid key, bool value) => SetVariant(key, 11, value ? 0xFFFFu : 0u);
    void SetVariant(Guid key, ushort vt, uint value)
    {
        byte* v = stackalloc byte[24];
        new Span<byte>(v, 24).Clear();
        *(ushort*)v = vt;
        *(uint*)(v + 8) = value;
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, void*, int>)(*(void***)_codecApi)[9];
        int hr = fn(_codecApi, &key, v);
        if (hr < 0) Log.Info($"Encoder ignored setting {key} (0x{hr:x8})");
    }

    public void Dispose()
    {
        try
        {
            _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
            _mft.ProcessMessage(TMessageType.MessageCommandFlush, 0);
            using var s = _mft.QueryInterfaceOrNull<IMFShutdown>();
            s?.Shutdown(); // makes the event pump return
        }
        catch (SharpGenException) { }
        if (!_pump.Join(1000)) Log.Info("Encoder event thread did not stop.");
        Marshal.Release(_codecApi);
        _events.Dispose();
        _mft.Dispose();
        _manager.Dispose();
        _needInput.Dispose();
        _haveOutput.Dispose();
    }
}
