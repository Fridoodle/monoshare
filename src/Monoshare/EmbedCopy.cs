using System.Runtime.InteropServices;
using static Monoshare.Mf;
namespace Monoshare;

internal sealed record VideoInfo(int Width, int Height, TimeSpan Duration);

// Media Foundation work on shared videos. Probe reads size and length of any video Windows can open (MP4, MOV,
// MKV, WebM, AVI, WMV). EmbedCopy writes a smaller H.264/AAC MP4 for chat embeds: Discord shows a player only when
// it can download the whole og:video within a few seconds, and it never plays MKV or MOV. Decoding, scaling and
// encoding run on the GPU (Direct3D 11) when possible, because the software path keeps most CPU cores busy.
internal static unsafe class EmbedCopy
{
    // Fastest and lightest first: everything on the GPU, then GPU encoding only, then all in software.
    static readonly (bool Gpu, bool Hardware)[] Ways = [(true, true), (false, true), (false, false)];
    static readonly Guid Pcm = new("00000001-0000-0010-8000-00AA00389B71"), Aac = new("00001610-0000-0010-8000-00AA00389B71"),
        Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"),
        BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d"), AvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731"),
        AllIndependent = new("c9173739-5e56-461c-b713-46fb995cb95f");

    public static VideoInfo? Probe(string video)
    {
        if (MFStartup(MfVersion, StartupLite) < 0) return null;
        IntPtr reader = 0, native = 0;
        try
        {
            if (MFCreateSourceReaderFromURL(video, 0, out reader) < 0 || NativeType(reader, FirstVideo, out native) < 0) return null;
            ulong size = GetU64(native, FrameSize);
            var duration = PresentationAttribute(reader, MediaSource, Duration, out var value) && value.Type == VtUi8 ? TimeSpan.FromTicks(value.Long) : TimeSpan.Zero;
            return new((int)(size >> 32), (int)(uint)size, duration);
        }
        catch (InvalidOperationException) { return null; }
        finally { Release(ref native); Release(ref reader); MFShutdown(); }
    }

    // Writes a fast-start MP4 to target and returns how it was made. Throws when Windows cannot decode or encode the video.
    public static string Create(string video, string target, TimeSpan duration, long budget, CancellationToken cancel = default)
    {
        var raw = target + ".raw.mp4"; int bitrate = SharePolicy.EmbedVideoBitrate(duration, budget);
        Check(MFStartup(MfVersion, StartupLite), "Media Foundation startup");
        try
        {
            // Every way with sound first, then without: an audio format the AAC encoder refuses must not cost the video.
            string way = ""; var attempts = Ways.Select(w => (w, true)).Concat(Ways.Select(w => (w, false))).ToArray();
            for (int i = 0; ; i++)
            {
                try { Transcode(video, raw, bitrate, attempts[i].w.Gpu, attempts[i].w.Hardware, attempts[i].Item2, cancel); way = $"{(attempts[i].w.Gpu ? "GPU" : attempts[i].w.Hardware ? "CPU decode, GPU encode" : "software")}{(attempts[i].Item2 ? "" : ", no sound")}"; break; }
                catch (Exception e) when (e is not OperationCanceledException && i < attempts.Length - 1) { File.Delete(raw); }
            }
            Mp4FastStart.Apply(raw, target);
            return way;
        }
        finally { MFShutdown(); if (File.Exists(raw)) File.Delete(raw); }
    }
    // Length of an audio file Windows can open (MP3, M4A, WAV, FLAC, WMA; OGG and Opus with the Web Media Extensions).
    public static TimeSpan? ProbeAudio(string audio)
    {
        if (MFStartup(MfVersion, StartupLite) < 0) return null;
        IntPtr reader = 0, native = 0;
        try
        {
            if (MFCreateSourceReaderFromURL(audio, 0, out reader) < 0 || NativeType(reader, FirstAudio, out native) < 0) return null;
            return PresentationAttribute(reader, MediaSource, Duration, out var value) && value.Type == VtUi8 && value.Long > 0 ? TimeSpan.FromTicks(value.Long) : null;
        }
        catch (InvalidOperationException) { return null; }
        finally { Release(ref native); Release(ref reader); MFShutdown(); }
    }

    // Writes a fast-start MP4 of one still picture (NV12, width x height) with the audio file's sound as 128 kbps AAC.
    // Chat apps play og:video but never og:audio. One frame per second keeps the picture track tiny; the software
    // H.264 encoder is enough for that. Throws when Windows cannot decode the audio.
    public static void CreateStill(string audio, string target, byte[] nv12, int width, int height, CancellationToken cancel = default)
    {
        var raw = target + ".raw.mp4";
        Check(MFStartup(MfVersion, StartupLite), "Media Foundation startup");
        try { StillTranscode(audio, raw, nv12, width, height, cancel); Mp4FastStart.Apply(raw, target); }
        finally { MFShutdown(); if (File.Exists(raw)) File.Delete(raw); }
    }
    static void StillTranscode(string audio, string output, byte[] nv12, int width, int height, CancellationToken cancel)
    {
        const long Second = 10_000_000;
        IntPtr reader = 0, writer = 0, attributes = 0, encoded = 0, picture = 0, audioIn = 0, audioOut = 0, buffer = 0, frame = 0, sample = 0;
        try
        {
            Check(MFCreateSourceReaderFromURL(audio, 0, out reader), "Opening the audio");
            SelectStream(reader, AllStreams, false); SelectStream(reader, FirstAudio, true);
            audioIn = PcmType(); SetReaderType(reader, FirstAudio, audioIn, "Decoding the audio");
            Check(MFCreateAttributes(out attributes, 1), "attributes"); SetU32(attributes, DisableThrottling, 1);
            Check(MFCreateSinkWriterFromURL(output, 0, attributes, out writer), "Creating the copy");
            encoded = VideoType(H264, width, height, 1UL << 32 | 1); SetU32(encoded, AvgBitrate, SharePolicy.StillVideoBitrate); SetU32(encoded, Profile, 100);
            uint video = AddStream(writer, encoded, "video stream");
            picture = VideoType(Nv12, width, height, 1UL << 32 | 1); SetWriterInput(writer, video, picture, "Encoding the picture");
            audioOut = AacType(SharePolicy.StillAudioBytesPerSecond);
            uint sound = AddStream(writer, audioOut, "audio stream"); SetWriterInput(writer, sound, audioIn, "audio copy");
            BeginWriting(writer);
            buffer = MemoryBuffer(nv12);
            // Frames go in before the sound they show under, so the file stays interleaved by time.
            long next = 0;
            while (ReadSample(reader, FirstAudio, out sample, out var time))
            {
                cancel.ThrowIfCancellationRequested();
                if (sample == 0) continue;
                for (; next <= time; next += Second)
                {
                    Check(MFCreateSample(out frame), "frame"); AddBuffer(frame, buffer);
                    SetSampleTime(frame, next); SetSampleDuration(frame, Second); WriteSample(writer, video, frame); Release(ref frame);
                }
                WriteSample(writer, sound, sample); Release(ref sample);
            }
            FinishWriting(writer);
        }
        finally
        {
            Release(ref sample); Release(ref frame); Release(ref buffer); Release(ref audioOut); Release(ref audioIn); Release(ref picture); Release(ref encoded); Release(ref attributes); Release(ref writer); Release(ref reader);
        }
    }
    // 32-bit BGRX pixels (stride width * 4) to NV12 (BT.601 limited range), cropped to even sizes as H.264 needs.
    public static byte[] ToNv12(byte[] bgrx, ref int width, ref int height)
    {
        int stride = width * 4; width &= ~1; height &= ~1;
        var nv12 = new byte[width * height * 3 / 2];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4, b = bgrx[i], g = bgrx[i + 1], r = bgrx[i + 2];
                nv12[y * width + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                // One chroma pair per 2x2 block, from its top-left pixel.
                if ((x & 1) == 0 && (y & 1) == 0)
                {
                    int c = width * height + y / 2 * width + x;
                    nv12[c] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    nv12[c + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        return nv12;
    }
    static void Transcode(string video, string output, int bitrate, bool gpu, bool hardware, bool sound, CancellationToken cancel)
    {
        IntPtr reader = 0, writer = 0, attributes = 0, native = 0, decoded = 0, encoded = 0, audioIn = 0, audioOut = 0, device = 0, manager = 0;
        try
        {
            if (gpu)
            {
                // Media Foundation uses the device from several threads.
                Check(D3D11CreateDevice(0, HardwareDriver, 0, VideoSupport, 0, 0, SdkVersion, out device, 0, 0), "Direct3D device");
                var iid = Multithread; Check(Marshal.QueryInterface(device, in iid, out var protect), "Direct3D multithreading");
                try { ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Vtbl(protect)[5])(protect, 1); } finally { Marshal.Release(protect); }
                Check(MFCreateDXGIDeviceManager(out var token, out manager), "device manager");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)Vtbl(manager)[7])(manager, device, token), "device manager reset");
            }
            Check(MFCreateAttributes(out attributes, 2), "attributes"); SetU32(attributes, AdvancedVideoProcessing, 1); if (gpu) SetUnknown(attributes, D3DManager, manager);
            Check(MFCreateSourceReaderFromURL(video, attributes, out reader), "Opening the video"); Release(ref attributes);
            SelectStream(reader, AllStreams, false); SelectStream(reader, FirstVideo, true);
            Check(NativeType(reader, FirstVideo, out native), "video format");
            ulong size = GetU64(native, FrameSize);
            // MKV and WebM sources do not always state a frame rate.
            ulong rate; try { rate = GetU64(native, FrameRate); } catch (InvalidOperationException) { rate = 30UL << 32 | 1; }
            int sourceWidth = (int)(size >> 32), sourceHeight = (int)(uint)size; if (sourceWidth <= 0 || sourceHeight <= 0) throw new InvalidDataException("Video has no size.");
            double sourceFps = (uint)rate > 0 ? (double)(rate >> 32) / (uint)rate : 30;
            int height = Math.Min(SharePolicy.EmbedHeight(bitrate), sourceHeight) & ~1, width = (int)Math.Round((double)sourceWidth * height / sourceHeight) & ~1; uint fps = (uint)Math.Clamp(Math.Round(sourceFps), 1, 30);
            Release(ref native);

            // Decoder output: NV12 already scaled to the copy's size.
            decoded = VideoType(Nv12, width, height, rate);
            SetReaderType(reader, FirstVideo, decoded, "Decoding the video");
            Check(MFCreateAttributes(out attributes, 3), "attributes"); SetU32(attributes, HardwareTransforms, hardware ? 1u : 0u); SetU32(attributes, DisableThrottling, 1); if (gpu) SetUnknown(attributes, D3DManager, manager);
            Check(MFCreateSinkWriterFromURL(output, 0, attributes, out writer), "Creating the copy");
            encoded = VideoType(H264, width, height, (ulong)fps << 32 | 1); SetU32(encoded, AvgBitrate, (uint)bitrate); SetU32(encoded, Profile, 100);
            var routes = new List<Route> { new(FirstVideo, AddStream(writer, encoded, "video stream"), Video: true) };
            Release(ref decoded); decoded = VideoType(Nv12, width, height, (ulong)fps << 32 | 1);
            SetWriterInput(writer, routes[0].Writer, decoded, "Encoding the copy");

            // The first audio track (MonoClip's playback mix): AAC is copied as is, anything else (Opus, AC-3, PCM) is re-encoded to AAC.
            if (sound && AudioStreams(reader) is [var first, ..] && NativeType(reader, first.Stream, out audioIn) >= 0)
            {
                SelectStream(reader, first.Stream, true);
                // MKV and WebM sources describe AAC without what the MP4 sink needs, so only MP4-family AAC is copied.
                if (GetGuid(audioIn, Subtype) == Aac && Path.GetExtension(video).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov") audioOut = audioIn;
                else
                {
                    Release(ref audioIn); audioIn = PcmType(); audioOut = AacType(24000);
                }
                SetReaderType(reader, first.Stream, audioIn, "audio format");
                var track = new Route(first.Stream, AddStream(writer, audioOut, "audio stream"), Video: false);
                SetWriterInput(writer, track.Writer, audioIn, "audio copy"); routes.Add(track);
            }
            BeginWriting(writer);

            // Video frames above 30 fps are dropped evenly; the kept ones last one output frame each.
            long frame = 10_000_000 / fps, nextFrame = long.MinValue;
            Interleave(reader, writer, routes, (route, sample, time) =>
            {
                if (!route.Video) return SampleFate.Write;
                // 1 ms tolerance for timestamps that are not exact multiples of the source frame time.
                if (nextFrame != long.MinValue && time + 10_000 < nextFrame) return SampleFate.Drop;
                nextFrame = nextFrame == long.MinValue || nextFrame + frame < time ? time + frame : nextFrame + frame;
                SetSampleDuration(sample, frame); return SampleFate.Write;
            }, cancel);
            FinishWriting(writer);
        }
        finally
        {
            if (audioOut == audioIn) audioOut = 0;
            Release(ref audioOut); Release(ref audioIn); Release(ref encoded); Release(ref decoded); Release(ref native); Release(ref attributes); Release(ref writer); Release(ref reader); Release(ref manager); Release(ref device);
        }
    }
    static IntPtr VideoType(Guid subtype, int width, int height, ulong rate)
    {
        Check(MFCreateMediaType(out var type), "media type");
        SetGuid(type, MajorType, Mf.Video); SetGuid(type, Subtype, subtype); SetU64(type, FrameSize, (ulong)width << 32 | (uint)height);
        SetU64(type, FrameRate, rate); SetU64(type, PixelAspect, 1UL << 32 | 1); SetU32(type, Interlace, 2); // progressive
        return type;
    }
    // 48 kHz stereo: the source reader converts any decoded sound to it, and the AAC encoder takes it.
    static IntPtr PcmType() { var t = AudioType(Pcm, 48000, 2); SetU32(t, BitsPerSample, 16); SetU32(t, BlockAlign, 4); SetU32(t, AvgBytes, 48000 * 4); SetU32(t, AllIndependent, 1); return t; }
    static IntPtr AacType(uint bytesPerSecond) { var t = AudioType(Aac, 48000, 2); SetU32(t, BitsPerSample, 16); SetU32(t, AvgBytes, bytesPerSecond); return t; }
    static IntPtr AudioType(Guid subtype, uint rate, uint channels)
    {
        Check(MFCreateMediaType(out var type), "media type");
        SetGuid(type, MajorType, Audio); SetGuid(type, Subtype, subtype); SetU32(type, SampleRate, rate); SetU32(type, Channels, channels);
        return type;
    }
}
