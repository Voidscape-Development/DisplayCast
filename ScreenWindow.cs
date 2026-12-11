using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DisplayCast;

/// <summary>Borderless fullscreen window for one display. Frames are uploaded straight into GPU bitmaps and composited with Direct2D.</summary>
sealed class ScreenWindow : Form
{
    static readonly ID2D1Factory D2D = D2D1.D2D1CreateFactory<ID2D1Factory>(Vortice.Direct2D1.FactoryType.MultiThreaded);
    static readonly IDWriteTextFormat TextFont = CreateFont(20), BigFont = CreateFont(96);

    readonly object gate = new();
    readonly AutoResetEvent dirty = new(false);
    readonly nint hwnd;
    ID2D1HwndRenderTarget target = null!;
    ID2D1SolidColorBrush white = null!, shade = null!;
    volatile Slot?[] slots = new Slot?[Layouts.MaxSlots];
    volatile ScreenState state = new();
    volatile string identity = "";
    long identifyUntil;
    Rectangle want;

    public ScreenWindow()
    {
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false; TopMost = true;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        hwnd = Handle;
        CreateTarget();
        new Thread(Render) { IsBackground = true }.Start();
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnPaint(PaintEventArgs e) => dirty.Set();
    protected override void OnMouseEnter(EventArgs e) => Cursor.Hide();
    protected override void OnMouseLeave(EventArgs e) => Cursor.Show();
    protected override void OnResize(EventArgs e) { lock (gate) target?.Resize(new SizeI(Width, Height)); }
    // Per-monitor DPI: moving a hidden window to a display with another scale makes WinForms rescale it on Show, shrinking it into a corner. Keep our bounds.
    protected override void OnDpiChanged(DpiChangedEventArgs e) { e.Cancel = true; if (!want.IsEmpty) Bounds = want; }

    void Place(Rectangle bounds)
    {
        Bounds = want = bounds;
        Show();
        if (Bounds != want) Bounds = want; // Show can apply a pending DPI change
    }

    static IDWriteTextFormat CreateFont(float size)
    {
        var font = DWrite.DWriteCreateFactory<IDWriteFactory>().CreateTextFormat("Segoe UI", size);
        font.TextAlignment = TextAlignment.Center; font.ParagraphAlignment = ParagraphAlignment.Center;
        return font;
    }

    void CreateTarget()
    {
        lock (gate)
        {
            target?.Dispose();
            GetClientRect(hwnd, out var rc);
            target = D2D.CreateHwndRenderTarget(new RenderTargetProperties(),
                new HwndRenderTargetProperties { Hwnd = hwnd, PixelSize = new SizeI(rc.Width, rc.Height), PresentOptions = PresentOptions.Immediately });
            white = target.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
            shade = target.CreateSolidColorBrush(new Color4(0, 0, 0, .6f));
        }
    }

    /// <summary>Reconciles the window with the desired state; only slots whose source changed are reconnected. UI thread only.</summary>
    public void Apply(Screen screen, ScreenState st)
    {
        state = st;
        var count = st.Visible ? Layouts.Get(st.Layout).Length : 0; // hidden windows drop all receivers
        var next = new Slot?[Layouts.MaxSlots];
        for (var i = 0; i < next.Length; i++)
        {
            var source = i < count && i < st.Sources.Length ? st.Sources[i] : null;
            var key = (source, count > 4, st.AudioSlot == i);
            if (source != null && slots[i]?.Key == key) { next[i] = slots[i]; continue; }
            if (slots[i] is { } old) old.Stop = true;
            if (source != null) next[i] = new Slot(this, source, key.Item2, key.Item3);
        }
        slots = next;
        if (st.Visible || Identifying) Place(screen.Bounds); else Hide();
        dirty.Set();
    }

    bool Identifying => Environment.TickCount64 < Interlocked.Read(ref identifyUntil);

    /// <summary>Shows <paramref name="text"/> large over the whole display for 5 s, showing the window if hidden. UI thread only.</summary>
    public void Identify(Screen screen, string text)
    {
        identity = text;
        Interlocked.Exchange(ref identifyUntil, Environment.TickCount64 + 5000);
        Place(screen.Bounds);
        dirty.Set();
    }

    /// <summary>Signal of each slot of the current layout: null when empty or hidden.</summary>
    public object?[] Status() => [.. slots.Take(Layouts.Get(state.Layout).Length).Select(s => s?.Status)];

    void Render()
    {
        while (true)
        {
            dirty.WaitOne(500); // new frame, or periodic repaint so "No signal" appears
            var (st, s, ident) = (state, slots, Identifying);
            if (!st.Visible && !ident) continue;
            lock (gate)
            {
                target.BeginDraw();
                target.Clear(new Color4(0, 0, 0, 1));
                var size = target.Size;
                var rects = Layouts.Get(st.Layout);
                for (var i = 0; i < rects.Length && st.Visible; i++)
                    s[i]?.Draw(new Rect(rects[i][0] * size.Width, rects[i][1] * size.Height, rects[i][2] * size.Width, rects[i][3] * size.Height),
                        st.Labels, st.Fill?.ElementAtOrDefault(i) == true, st.Names?.ElementAtOrDefault(i));
                if (ident)
                {
                    target.FillRectangle(new Rect(0, 0, size.Width, size.Height), shade);
                    target.DrawText(identity, BigFont, new Rect(0, 0, size.Width, size.Height), white);
                }
                if (target.EndDraw().Failure) CreateTarget(); // device lost
            }
            Thread.Sleep(4); // coalesce bursts from several sources into one present
        }
    }

    [DllImport("user32")] static extern bool GetClientRect(nint hwnd, out System.Drawing.Rectangle rect); // RECT: Width/Height fields hold right/bottom

    /// <summary>One layout cell: a receiver thread that uploads video into a bitmap and plays audio if it is the screen's audio slot.</summary>
    sealed class Slot
    {
        public readonly (string?, bool, bool) Key;
        public volatile bool Stop;
        readonly ScreenWindow win;
        readonly string source;
        ID2D1Bitmap? bitmap;
        ID2D1RenderTarget? owner;
        AudioOut? sound;
        long lastFrame;
        int width, height;
        float fps;

        public Slot(ScreenWindow win, string source, bool low, bool audio)
        {
            (this.win, this.source, Key) = (win, source, (source, low, audio));
            new Thread(() =>
            {
                using (var rx = Sources.Open(source, low, audio, true))
                    while (!Stop) rx.Receive(Video, audio ? Audio : null);
                lock (win.gate) bitmap?.Dispose();
                sound?.Dispose();
            }) { IsBackground = true }.Start();
        }

        bool Live => Environment.TickCount64 - Volatile.Read(ref lastFrame) < 2000;
        public object Status => Live ? new { live = true, width, height, fps = MathF.Round(fps, 2) } : new { live = false };

        void Video(nint data, int width, int height, int stride, float fps)
        {
            (this.width, this.height, this.fps) = (width, height, fps);
            lock (win.gate)
            {
                if (owner != win.target || bitmap!.PixelSize.Width != width || bitmap.PixelSize.Height != height)
                {
                    bitmap?.Dispose();
                    owner = win.target;
                    bitmap = owner.CreateBitmap(new SizeI(width, height), new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore)));
                }
                bitmap.CopyFromMemory(data, (uint)stride);
            }
            lastFrame = Environment.TickCount64;
            win.dirty.Set();
        }

        void Audio(nint data, int rate, int channels, int samples, int planeStride)
        {
            var st = win.state;
            if (st.Muted) return;
            try
            {
                channels = Math.Min(channels, 2);
                if (sound?.Matches(st.AudioDevice, rate, channels) != true) { sound?.Dispose(); sound = new AudioOut(st.AudioDevice, rate, channels); }
                sound.Play(data, samples, planeStride, st.Volume);
            }
            catch { sound = null; } // device unplugged or busy: retry on the next frame
        }

        /// <summary>Called by the render thread with the window lock held.</summary>
        public void Draw(Rect cell, bool label, bool fill, string? title)
        {
            var t = win.target;
            var name = string.IsNullOrWhiteSpace(title) ? source[4..] : title;
            if (bitmap != null && owner == t && Live)
            {
                float sx = cell.Width / bitmap.PixelSize.Width, sy = cell.Height / bitmap.PixelSize.Height, scale = fill ? Math.Max(sx, sy) : Math.Min(sx, sy);
                float w = bitmap.PixelSize.Width * scale, h = bitmap.PixelSize.Height * scale;
                t.PushAxisAlignedClip(cell, AntialiasMode.Aliased); // a filled source overflows its cell
                t.DrawBitmap(bitmap, new Rect(cell.X + (cell.Width - w) / 2, cell.Y + (cell.Height - h) / 2, w, h), 1, BitmapInterpolationMode.Linear, null);
                t.PopAxisAlignedClip();
            }
            else t.DrawText(name + "\nNo signal", TextFont, cell, win.white);
            if (!label) return;
            var strip = new Rect(cell.X, cell.Bottom - 34, cell.Width, 34);
            t.FillRectangle(strip, win.shade);
            t.DrawText(name, TextFont, strip, win.white);
        }
    }
}

/// <summary>WASAPI playback of planar float audio on a chosen output device (null = Windows default).</summary>
sealed unsafe class AudioOut : IDisposable
{
    readonly string? device;
    readonly WasapiOut output;
    readonly BufferedWaveProvider buffer;
    byte[] bytes = [];

    public AudioOut(string? device, int rate, int channels)
    {
        this.device = device;
        buffer = new(WaveFormat.CreateIeeeFloatWaveFormat(rate, channels)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(500) };
        using var devices = new MMDeviceEnumerator();
        output = new(device == null ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : devices.GetDevice(device), AudioClientShareMode.Shared, true, 60);
        output.Init(buffer);
        output.Play();
    }

    public static object Devices()
    {
        using var devices = new MMDeviceEnumerator();
        return devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => new { id = d.ID, name = d.FriendlyName }).ToList();
    }

    public bool Matches(string? dev, int rate, int channels) => dev == device && buffer.WaveFormat.SampleRate == rate && buffer.WaveFormat.Channels == channels;

    public void Play(nint data, int samples, int planeStride, float volume)
    {
        var channels = buffer.WaveFormat.Channels;
        if (bytes.Length != samples * channels * 4) bytes = new byte[samples * channels * 4];
        var interleaved = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        for (var c = 0; c < channels; c++)
        {
            var plane = new ReadOnlySpan<float>((void*)(data + c * planeStride), samples);
            for (var i = 0; i < samples; i++) interleaved[i * channels + c] = plane[i] * volume;
        }
        buffer.AddSamples(bytes, 0, bytes.Length);
    }

    public void Dispose() => output.Dispose();
}
