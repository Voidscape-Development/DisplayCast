#pragma warning disable CS0649 // interop structs are filled by native code
using System.Runtime.InteropServices;
using libomtnet;

namespace DisplayCast;

/// <summary>Video is BGRA/BGRX; audio is planar 32-bit float with <c>planeStride</c> bytes per channel.</summary>
public delegate void VideoHandler(nint data, int width, int height, int stride);
public delegate void AudioHandler(nint data, int rate, int channels, int samples, int planeStride);

public interface IReceiver : IDisposable
{
    /// <summary>Waits up to 500 ms for one frame and passes it to the matching handler.</summary>
    void Receive(VideoHandler video, AudioHandler? audio);
}

public static class Sources
{
    public static void Init()
    {
        var dir = Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V6") ?? Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V5");
        NativeLibrary.SetDllImportResolver(typeof(Sources).Assembly, (name, _, _) =>
            name == Ndi.Lib && dir != null && NativeLibrary.TryLoad(Path.Combine(dir, name + ".dll"), out var h) ? h : 0);
        try { Ndi.Init(); }
        catch (DllNotFoundException) { throw new Exception("NDI runtime not found. Install it from https://ndi.video/tools/ and restart."); }
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libvmx.dll"))) throw new Exception("libvmx.dll (OMT codec) is missing from the application folder.");
        Omt.List(); // starts OMT discovery
    }

    public static IEnumerable<string> List() => Ndi.List().Select(n => "ndi:" + n).Concat(Omt.List().Select(n => "omt:" + n)).Order();

    /// <param name="low">Request the reduced-bandwidth preview stream (used for dense multiviews).</param>
    public static IReceiver Open(string id, bool low, bool audio) => id.StartsWith("ndi:") ? new Ndi.Receiver(id[4..], low) : new Omt.Receiver(id[4..], low, audio);
}

static unsafe class Ndi
{
    public const string Lib = "Processing.NDI.Lib.x64";

    struct Source { public nint Name, Url; }
    struct FindCreate { public byte ShowLocal; public nint Groups, ExtraIps; }
    struct RecvCreate { public Source Source; public int ColorFormat, Bandwidth; public byte AllowFields; public nint Name; }
    struct Video { public int Width, Height, FourCC, RateN, RateD; public float Aspect; public int Format; public long Timecode; public nint Data; public int Stride; public nint Metadata; public long Timestamp; }
    struct Audio { public int Rate, Channels, Samples; public long Timecode; public int FourCC; public nint Data; public int Stride; public nint Metadata; public long Timestamp; }

    [DllImport(Lib)] static extern byte NDIlib_initialize();
    [DllImport(Lib)] static extern nint NDIlib_find_create_v2(FindCreate* settings);
    [DllImport(Lib)] static extern Source* NDIlib_find_get_current_sources(nint find, uint* count);
    [DllImport(Lib)] static extern nint NDIlib_recv_create_v3(RecvCreate* settings);
    [DllImport(Lib)] static extern void NDIlib_recv_destroy(nint recv);
    [DllImport(Lib)] static extern int NDIlib_recv_capture_v3(nint recv, Video* video, Audio* audio, void* metadata, uint timeoutMs);
    [DllImport(Lib)] static extern void NDIlib_recv_free_video_v2(nint recv, Video* video);
    [DllImport(Lib)] static extern void NDIlib_recv_free_audio_v3(nint recv, Audio* audio);

    static nint finder;
    static readonly object gate = new();

    public static void Init()
    {
        if (NDIlib_initialize() == 0) throw new Exception("NDI could not initialise on this CPU.");
        var settings = new FindCreate { ShowLocal = 1 };
        finder = NDIlib_find_create_v2(&settings);
    }

    public static List<string> List() => [.. Current().Select(s => s.Name)];

    static List<(string Name, string? Url)> Current()
    {
        lock (gate) // the returned array is only valid until the finder's next call
        {
            uint count;
            var s = NDIlib_find_get_current_sources(finder, &count);
            return [.. Enumerable.Range(0, (int)count).Select(i => (Marshal.PtrToStringUTF8(s[i].Name)!, Marshal.PtrToStringUTF8(s[i].Url)))];
        }
    }

    public sealed class Receiver : IReceiver
    {
        readonly nint recv;

        public Receiver(string name, bool low)
        {
            // A name alone makes NDI run its own discovery before connecting; our finder has been running since startup,
            // so wait briefly for it to resolve the source and connect straight to its address.
            string? url;
            for (var end = Environment.TickCount64 + 5000; (url = Current().Find(s => s.Name == name).Url) == null && Environment.TickCount64 < end;) Thread.Sleep(50);
            var source = new Source { Name = Marshal.StringToCoTaskMemUTF8(name), Url = Marshal.StringToCoTaskMemUTF8(url) };
            // ColorFormat 0 = BGRX/BGRA, Bandwidth 0 = lowest, 100 = highest
            var settings = new RecvCreate { Source = source, Bandwidth = low ? 0 : 100 };
            recv = NDIlib_recv_create_v3(&settings);
            Marshal.FreeCoTaskMem(source.Name); Marshal.FreeCoTaskMem(source.Url);
        }

        public void Receive(VideoHandler video, AudioHandler? audio)
        {
            Video v = default; Audio a = default;
            switch (NDIlib_recv_capture_v3(recv, &v, audio == null ? null : &a, null, 500))
            {
                case 1: video(v.Data, v.Width, v.Height, v.Stride); NDIlib_recv_free_video_v2(recv, &v); break;
                case 2: audio!(a.Data, a.Rate, a.Channels, a.Samples, a.Stride); NDIlib_recv_free_audio_v3(recv, &a); break;
            }
        }

        public void Dispose() => NDIlib_recv_destroy(recv);
    }
}

static class Omt
{
    public static string[] List() => OMTDiscovery.GetInstance().GetAddresses();

    public sealed class Receiver(string name, bool low, bool withAudio) : IReceiver
    {
        readonly OMTFrameType types = withAudio ? OMTFrameType.Video | OMTFrameType.Audio : OMTFrameType.Video;
        readonly OMTReceive recv = new(name, withAudio ? OMTFrameType.Video | OMTFrameType.Audio : OMTFrameType.Video,
            OMTPreferredVideoFormat.BGRA, low ? OMTReceiveFlags.Preview : OMTReceiveFlags.None);
        OMTMediaFrame f;

        public void Receive(VideoHandler video, AudioHandler? audio)
        {
            if (!recv.Receive(types, 500, ref f)) return;
            if (f.Type == OMTFrameType.Video) video(f.Data, f.Width, f.Height, f.Stride);
            else if (f.Type == OMTFrameType.Audio) audio?.Invoke(f.Data, f.SampleRate, f.Channels, f.SamplesPerChannel, f.SamplesPerChannel * 4);
        }

        public void Dispose() => recv.Dispose();
    }
}
