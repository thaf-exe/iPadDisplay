using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace IPadDisplay;

/// The display is gone, perhaps only for the moment Windows takes to move it between graphics chips.
sealed class DisplayMissingException() : IOException("Windows removed the virtual display.");

/// Desktop Duplication of one output plus GPU colour conversion. Blocks in the kernel while
/// nothing on the display changes, so an idle desktop costs nothing.
sealed class Capture : IDisposable
{
    readonly IDXGIOutputDuplication _dup;
    readonly ID3D11DeviceContext _context;
    readonly ID3D11VideoDevice _videoDevice;
    readonly ID3D11VideoContext1 _video;
    readonly ID3D11VideoProcessorEnumerator _enum;
    readonly ID3D11VideoProcessor _processor;
    readonly ID3D11Texture2D _desktop;
    readonly ID3D11VideoProcessorInputView _input;
    readonly ID3D11Texture2D[] _nv12 = new ID3D11Texture2D[3];
    readonly ID3D11VideoProcessorOutputView[] _output = new ID3D11VideoProcessorOutputView[3];
    int _next;

    public ID3D11Device Device { get; }
    public long AdapterLuid { get; }
    public string AdapterName { get; }
    public int Width { get; }
    public int Height { get; }
    /// Size of the encoded picture: the desktop, scaled down if the iPad could not show it all anyway.
    public int EncodedWidth { get; }
    public int EncodedHeight { get; }
    public Vortice.RawRect Bounds { get; }

    public CursorState Cursor { get; } = new();

    public Capture(string display, int panelWidth, int panelHeight)
    {
        var rotation = ModeRotation.Identity;
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            using (adapter)
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    using (output)
                    {
                        var d = output.Description;
                        if (d.DeviceName != display) continue;
                        AdapterName = adapter.Description1.Description;
                        AdapterLuid = Unsafe(adapter.Description1.Luid);
                        Bounds = d.DesktopCoordinates;
                        rotation = d.Rotation;
                        Width = Bounds.Right - Bounds.Left;
                        Height = Bounds.Bottom - Bounds.Top;
                        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown,
                            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, null!, out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
                        Device = device!;
                        _context = context!;
                        using (var mt = Device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
                        using (var dxgi = Device.QueryInterface<IDXGIDevice1>()) dxgi.MaximumFrameLatency = 1;
                        using (var output1 = output.QueryInterface<IDXGIOutput1>()) _dup = output1.DuplicateOutput(Device);
                        goto found;
                    }
        throw new DisplayMissingException();
    found:
        double scale = Math.Min(1, Math.Min((double)panelWidth / Width, (double)panelHeight / Height));
        (EncodedWidth, EncodedHeight) = ((int)(Width * scale) & ~1, (int)(Height * scale) & ~1);
        // Windows hands over a turned display in its unturned layout.
        bool sideways = rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
        var (surfaceWidth, surfaceHeight) = sideways ? (Height, Width) : (Width, Height);
        _desktop = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)surfaceWidth, (uint)surfaceHeight, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource));
        _videoDevice = Device.QueryInterface<ID3D11VideoDevice>();
        _video = _context.QueryInterface<ID3D11VideoContext1>();
        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)surfaceWidth, InputHeight = (uint)surfaceHeight,
            OutputWidth = (uint)EncodedWidth, OutputHeight = (uint)EncodedHeight,
            InputFrameRate = new Rational(60, 1), OutputFrameRate = new Rational(60, 1),
            Usage = VideoUsage.OptimalSpeed,
        };
        _enum = _videoDevice.CreateVideoProcessorEnumerator(content);
        _processor = _videoDevice.CreateVideoProcessor(_enum, 0);
        _video.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
        _video.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);
        _video.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false); // no vendor "enhancement" of text
        if (rotation is ModeRotation.Rotate90 or ModeRotation.Rotate180 or ModeRotation.Rotate270)
            _video.VideoProcessorSetStreamRotation(_processor, 0, true, rotation switch
            {
                ModeRotation.Rotate90 => VideoProcessorRotation.Rotation90,
                ModeRotation.Rotate180 => VideoProcessorRotation.Rotation180,
                _ => VideoProcessorRotation.Rotation270,
            });
        _input = _videoDevice.CreateVideoProcessorInputView(_desktop, _enum,
            new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
        for (int i = 0; i < _nv12.Length; i++)
        {
            _nv12[i] = Device.CreateTexture2D(new Texture2DDescription(Format.NV12, (uint)EncodedWidth, (uint)EncodedHeight, 1, 1,
                BindFlags.RenderTarget | BindFlags.VideoEncoder));
            _output[i] = _videoDevice.CreateVideoProcessorOutputView(_nv12[i], _enum,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        }
    }

    static unsafe long Unsafe<T>(T luid) where T : unmanaged => *(long*)&luid;

    /// Waits for a change. Returns true if there are new pixels; the cursor is updated either way.
    /// Throws SharpGenException when the display changed and capture must be rebuilt.
    public bool Wait(int timeoutMs)
    {
        var r = _dup.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
        if (r == Vortice.DXGI.ResultCode.WaitTimeout) return false;
        r.CheckError();
        try
        {
            if (info.LastMouseUpdateTime != 0) Cursor.Update(_dup, info);
            if (info.LastPresentTime == 0) return false;
            using var texture = resource!.QueryInterface<ID3D11Texture2D>();
            _context.CopyResource(_desktop, texture);
            return true;
        }
        finally { resource?.Dispose(); _dup.ReleaseFrame(); }
    }

    /// Converts the latest desktop image to the encoder's format.
    public ID3D11Texture2D Convert()
    {
        int i = _next;
        _next = (_next + 1) % _nv12.Length;
        _video.VideoProcessorBlt(_processor, _output[i], 0, 1, [new VideoProcessorStream { Enable = true, InputSurface = _input }]).CheckError();
        return _nv12[i];
    }

    public void Dispose()
    {
        foreach (var o in _output) o.Dispose();
        foreach (var t in _nv12) t.Dispose();
        _input.Dispose(); _processor.Dispose(); _enum.Dispose(); _video.Dispose(); _videoDevice.Dispose();
        _desktop.Dispose(); _dup.Dispose(); _context.Dispose(); Device.Dispose();
    }
}

/// The pointer travels separately from the video. Moving the mouse then sends a few bytes and
/// moves one layer on the iPad instead of encoding and decoding whole frames.
sealed class CursorState
{
    public bool Visible;
    public int X, Y;               // top-left of the image, in display pixels
    public bool Moved, Reshaped;
    public int Width, Height;
    public byte[] Pixels = [];     // premultiplied BGRA

    public unsafe void Update(IDXGIOutputDuplication dup, OutduplFrameInfo info)
    {
        Visible = info.PointerPosition.Visible;
        X = info.PointerPosition.Position.X;
        Y = info.PointerPosition.Position.Y;
        Moved = true;
        if (info.PointerShapeBufferSize == 0) return;
        var raw = new byte[info.PointerShapeBufferSize];
        OutduplPointerShapeInfo shape;
        fixed (byte* p = raw)
            dup.GetFramePointerShape((uint)raw.Length, (nint)p, out _, out shape);
        Build(raw, (int)shape.Type, (int)shape.Width, (int)shape.Height, (int)shape.Pitch);
    }

    const int Pad = 1; // room for the outline drawn around inverting cursors

    internal void Build(byte[] raw, int type, int w, int h, int pitch)
    {
        if (type == 1) h /= 2; // monochrome: AND mask stacked on XOR mask
        int W = w + 2 * Pad, H = h + 2 * Pad;
        var px = new byte[W * H * 4];
        var invert = new bool[W * H];
        bool anyInvert = false;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int d = (y + Pad) * W + x + Pad;
                byte b, g, r, a;
                if (type == 1)
                {
                    int bit = 0x80 >> (x & 7);
                    bool and = (raw[y * pitch + x / 8] & bit) != 0, xor = (raw[(y + h) * pitch + x / 8] & bit) != 0;
                    b = g = r = (byte)(xor && !and ? 255 : 0);
                    a = (byte)(and ? 0 : 255);
                    if (and && xor) { a = 255; invert[d] = anyInvert = true; }
                }
                else
                {
                    int s = y * pitch + x * 4;
                    (b, g, r, a) = (raw[s], raw[s + 1], raw[s + 2], raw[s + 3]);
                    if (type == 4)
                    {
                        // Masked colour: alpha 0 = opaque, 255 = XOR with the screen.
                        if (a == 0) a = 255;
                        else if ((b | g | r) == 0) a = 0;
                        else { b = g = r = 0; a = 255; invert[d] = anyInvert = true; }
                    }
                }
                px[d * 4] = (byte)(b * a / 255); px[d * 4 + 1] = (byte)(g * a / 255);
                px[d * 4 + 2] = (byte)(r * a / 255); px[d * 4 + 3] = a;
            }
        // A layer cannot invert what is under it, so inverting pixels (the text I-beam) become
        // black with a white edge, which stays visible on any background.
        if (anyInvert)
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int d = y * W + x;
                    if (px[d * 4 + 3] != 0) continue;
                    for (int n = 0; n < 9; n++)
                    {
                        int nx = x + n % 3 - 1, ny = y + n / 3 - 1;
                        if (nx < 0 || ny < 0 || nx >= W || ny >= H || !invert[ny * W + nx]) continue;
                        px[d * 4] = px[d * 4 + 1] = px[d * 4 + 2] = px[d * 4 + 3] = 255;
                        break;
                    }
                }
        (Width, Height, Pixels, Reshaped) = (W, H, px, true);
    }

    public int DrawX => X - Pad;
    public int DrawY => Y - Pad;
}
