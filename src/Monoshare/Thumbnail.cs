using System.Runtime.InteropServices;
namespace Monoshare;

// Pixels: the same picture as 32-bit BGRX rows (only when asked for), for the audio embed's still frame.
internal sealed record Jpeg(byte[] Bytes, int Width, int Height, byte[]? Pixels = null);

// Preview image for the share page: the Windows shell thumbnail (as in Explorer), encoded as JPEG with WIC.
// Plain vtable calls: NativeAOT has no built-in COM interop. Null when Windows has no thumbnail for the file.
internal static unsafe class Thumbnail
{
    static readonly Guid ImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b"), WicFactoryClass = new("cacaf262-9370-4615-a13b-9f5539da4c0a"),
        WicFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057"),
        Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    [StructLayout(LayoutKind.Sequential)] struct NativeSize { public int Width, Height; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid riid, out IntPtr item);
    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved, uint model);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("ole32.dll")] static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);
    [DllImport("ole32.dll")] static extern int CreateStreamOnHGlobal(IntPtr global, int deleteOnRelease, out IntPtr stream);
    [DllImport("ole32.dll")] static extern int GetHGlobalFromStream(IntPtr stream, out IntPtr global);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr global);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr global);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
    const int ThumbnailOnly = 0x8, BiggerSizeOk = 0x1; const uint Apartment = 0x2, InprocServer = 0x1, IgnoreAlpha = 2, NoCache = 2;

    // The shell thumbnail API needs an STA thread; the share flow runs elsewhere.
    public static Task<Jpeg?> CreateAsync(string file, int size, bool pixels = false)
    {
        var done = new TaskCompletionSource<Jpeg?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(0, Apartment);
            try { done.SetResult(Create(file, size, pixels)); } catch (Exception e) { done.SetException(e); } finally { if (hr >= 0) CoUninitialize(); }
        }) { IsBackground = true, Name = "monoshare thumbnail" };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return done.Task;
    }
    static void** V(IntPtr com) => *(void***)com;
    static Jpeg? Create(string file, int size, bool pixels)
    {
        if (SHCreateItemFromParsingName(Path.GetFullPath(file), 0, in ImageFactory, out var factory) < 0 || factory == 0) return null;
        IntPtr bitmap = 0, wic = 0, source = 0, stream = 0, encoder = 0, frame = 0, options = 0;
        try
        {
            // IShellItemImageFactory::GetImage is the first method after IUnknown.
            if (((delegate* unmanaged[Stdcall]<IntPtr, NativeSize, int, IntPtr*, int>)V(factory)[3])(factory, new NativeSize { Width = size, Height = size }, ThumbnailOnly | BiggerSizeOk, &bitmap) < 0 || bitmap == 0) return null;
            if (CoCreateInstance(in WicFactoryClass, 0, InprocServer, in WicFactory, out wic) < 0) return null;
            // IWICImagingFactory::CreateBitmapFromHBITMAP = 21, CreateEncoder = 8.
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, IntPtr*, int>)V(wic)[21])(wic, bitmap, 0, IgnoreAlpha, &source) < 0) return null;
            uint width, height; if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)V(source)[3])(source, &width, &height) < 0) return null;
            // IWICBitmapSource::CopyPixels = 7; IgnoreAlpha made the source 32bpp BGR.
            byte[]? raw = pixels ? new byte[width * height * 4] : null;
            if (raw != null) fixed (byte* at = raw) if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, byte*, int>)V(source)[7])(source, 0, width * 4, (uint)raw.Length, at) < 0) return null;
            if (CreateStreamOnHGlobal(0, 1, out stream) < 0) return null;
            var container = JpegContainer; if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>)V(wic)[8])(wic, &container, null, &encoder) < 0) return null;
            // IWICBitmapEncoder: Initialize = 3, CreateNewFrame = 10, Commit = 11.
            // IWICBitmapFrameEncode: Initialize = 3, SetSize = 4, SetPixelFormat = 6, WriteSource = 11, Commit = 12.
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)V(encoder)[3])(encoder, stream, NoCache) < 0) return null;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr*, int>)V(encoder)[10])(encoder, &frame, &options) < 0) return null;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)V(frame)[3])(frame, options) < 0) return null;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)V(frame)[4])(frame, width, height) < 0) return null;
            var format = Bgr24; if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)V(frame)[6])(frame, &format) < 0) return null;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)V(frame)[11])(frame, source, 0) < 0) return null;
            if (((delegate* unmanaged[Stdcall]<IntPtr, int>)V(frame)[12])(frame) < 0 || ((delegate* unmanaged[Stdcall]<IntPtr, int>)V(encoder)[11])(encoder) < 0) return null;
            // IStream::Seek = 5: the current position after writing is the JPEG's length.
            ulong length; if (((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)V(stream)[5])(stream, 0, 1, &length) < 0) return null;
            if (GetHGlobalFromStream(stream, out var global) < 0) return null;
            var bytes = new byte[length]; var data = GlobalLock(global);
            try { Marshal.Copy(data, bytes, 0, bytes.Length); } finally { GlobalUnlock(global); }
            return new(bytes, (int)width, (int)height, raw);
        }
        finally
        {
            foreach (var com in new[] { options, frame, encoder, stream, source, wic, factory }) if (com != 0) Marshal.Release(com);
            if (bitmap != 0) DeleteObject(bitmap);
        }
    }
}
