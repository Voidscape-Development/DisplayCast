#pragma warning disable CS0649 // interop structs are filled by native code
using System.Runtime.InteropServices;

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
        try { Omt.List(); }
        catch (DllNotFoundException) { throw new Exception("libomt.dll / libvmx.dll not found. Copy them next to DisplayCast.exe from https://github.com/openmediatransport/libomtnet/releases"); }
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

    public static void Init()
    {
        if (NDIlib_initialize() == 0) throw new Exception("NDI could not initialise on this CPU.");
        var settings = new FindCreate { ShowLocal = 1 };
        finder = NDIlib_find_create_v2(&settings);
    }

    public static List<string> List()
    {
        uint count;
        var sources = NDIlib_find_get_current_sources(finder, &count);
        return [.. Enumerable.Range(0, (int)count).Select(i => Marshal.PtrToStringUTF8(sources[i].Name)!)];
    }

    public sealed class Receiver : IReceiver
    {
        readonly nint recv;

        public Receiver(string name, bool low)
        {
            var utf8 = Marshal.StringToCoTaskMemUTF8(name);
            // ColorFormat 0 = BGRX/BGRA, Bandwidth 0 = lowest, 100 = highest
            var settings = new RecvCreate { Source = { Name = utf8 }, Bandwidth = low ? 0 : 100 };
            recv = NDIlib_recv_create_v3(&settings);
            Marshal.FreeCoTaskMem(utf8);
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

static unsafe class Omt
{
    const string Lib = "libomt";
    const int VideoType = 2, AudioType = 4, FormatBgra = 2, FlagPreview = 1;

    struct Frame
    {
        public int Type; public long Timestamp; public int Codec, Width, Height, Stride, Flags, RateN, RateD; public float Aspect;
        public int ColorSpace, SampleRate, Channels, Samples; public nint Data; public int DataLength;
        public nint Compressed; public int CompressedLength; public nint Metadata; public int MetadataLength;
    }

    [DllImport(Lib)] static extern nint* omt_discovery_getaddresses(int* count);
    [DllImport(Lib)] static extern nint omt_receive_create([MarshalAs(UnmanagedType.LPUTF8Str)] string address, int frameTypes, int format, int flags);
    [DllImport(Lib)] static extern void omt_receive_destroy(nint instance);
    [DllImport(Lib)] static extern Frame* omt_receive(nint instance, int frameTypes, int timeoutMs);

    public static List<string> List()
    {
        int count;
        var names = omt_discovery_getaddresses(&count);
        return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUTF8(names[i])!)];
    }

    public sealed class Receiver(string name, bool low, bool withAudio) : IReceiver
    {
        readonly int types = withAudio ? VideoType | AudioType : VideoType;
        readonly nint recv = omt_receive_create(name, withAudio ? VideoType | AudioType : VideoType, FormatBgra, low ? FlagPreview : 0);

        public void Receive(VideoHandler video, AudioHandler? audio)
        {
            var f = omt_receive(recv, types, 500);
            if (f == null) return;
            if (f->Type == VideoType) video(f->Data, f->Width, f->Height, f->Stride);
            else if (f->Type == AudioType) audio?.Invoke(f->Data, f->SampleRate, f->Channels, f->Samples, f->Samples * 4);
        }

        public void Dispose() => omt_receive_destroy(recv);
    }
}
