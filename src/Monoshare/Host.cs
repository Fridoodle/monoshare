using System.Collections.Concurrent;
using System.Runtime.InteropServices;
namespace Monoshare;

// The resident process's only window: a hidden message-only window that receives paths from later
// invocations (WM_COPYDATA), owns the clipboard and the short-lived notification icon, and runs the
// continuations of the share flow (see UiContext). Raw Win32 because the app has no UI framework.
internal static unsafe class Host
{
    public const string ClassName = "monoshare.host";
    const uint WmCopyData = 0x004A, WmApp = 0x8000, WmTray = WmApp + 1, WmTimer = 0x0113;
    const uint NinBalloonHide = 0x0403, NinBalloonTimeout = 0x0404, NinBalloonUserClick = 0x0405;
    static readonly IntPtr MessageOnly = -3;
    static IntPtr window, largeIcon, smallIcon; static bool iconShown;
    static readonly ConcurrentQueue<Action> posted = new();
    public static Action<string>? PathReceived;

    [StructLayout(LayoutKind.Sequential)] struct WndClassEx { public uint Size, Style; public IntPtr Proc; public int ClassExtra, WindowExtra; public IntPtr Instance, Icon, Cursor, Background, Menu, ClassName, IconSmall; }
    [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr Window; public uint Message; public IntPtr W, L; public uint Time; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CopyData { public IntPtr Data; public int Length; public IntPtr Pointer; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public uint Size; public IntPtr Window; public uint Id, Flags, CallbackMessage; public IntPtr Icon;
        public fixed char Tip[128]; public uint State, StateMask; public fixed char Info[256]; public uint Version; public fixed char InfoTitle[64]; public uint InfoFlags; public Guid Item; public IntPtr BalloonIcon;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassExW(in WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? name);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessageW(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr w, ref CopyData l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr mem);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint ExtractIconExW(string file, int index, IntPtr* large, IntPtr* small, uint count);
    [DllImport("shell32.dll")] static extern bool Shell_NotifyIconW(uint message, in NotifyIconData data);

    // Hands a path to the running instance. False when there is none (or it does not answer).
    public static bool SendToRunning(string path)
    {
        var hwnd = FindWindowExW(MessageOnly, 0, ClassName, null); if (hwnd == 0) return false;
        fixed (char* text = path)
        {
            var data = new CopyData { Data = 1, Length = (path.Length + 1) * 2, Pointer = (IntPtr)text };
            return SendMessageTimeoutW(hwnd, WmCopyData, 0, ref data, 0x2 /* abort if hung */, 5000, out var ok) != 0 && ok == 1;
        }
    }
    public static void Create()
    {
        var name = Marshal.StringToHGlobalUni(ClassName);
        var wc = new WndClassEx { Size = (uint)sizeof(WndClassEx), Proc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&Proc, ClassName = name };
        RegisterClassExW(in wc);
        window = CreateWindowExW(0, ClassName, null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        if (window == 0) throw new InvalidOperationException("Could not create the message window.");
        IntPtr large, small; if (ExtractIconExW(Environment.ProcessPath!, 0, &large, &small, 1) > 0) { largeIcon = large; smallIcon = small; }
        SynchronizationContext.SetSynchronizationContext(new UiContext());
    }
    public static void Run() { while (GetMessageW(out var msg, 0, 0, 0) > 0) DispatchMessageW(in msg); }
    public static void Quit() => PostQuitMessage(0);
    public static void Destroy() { HideIcon(); DestroyWindow(window); }
    public static void Post(Action action) { posted.Enqueue(action); PostMessageW(window, WmApp, 0, 0); }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WmApp: while (posted.TryDequeue(out var action)) action(); return 0;
                case WmCopyData:
                    var data = (CopyData*)l;
                    if (data->Data != 1 || data->Length < 2 || data->Length > 65536) return 0;
                    var path = new string((char*)data->Pointer, 0, data->Length / 2 - 1);
                    // Handled after SendMessage returns: the sending process must not wait for the share.
                    Post(() => PathReceived?.Invoke(path)); return 1;
                case WmTray when (uint)(l & 0xFFFF) is NinBalloonHide or NinBalloonTimeout or NinBalloonUserClick: HideIcon(); return 0;
                case WmTimer: KillTimer(hwnd, w); HideIcon(); return 0;
            }
        }
        catch (Exception e) { Notify("MonoShare error", e.Message, error: true); }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    // A notification needs a notification-area icon: it is added for the balloon and removed again as soon as
    // the balloon is gone (or after 10 s), so no icon stays in the tray.
    public static void Notify(string title, string text, bool error = false)
    {
        var data = new NotifyIconData { Size = (uint)sizeof(NotifyIconData), Window = window, Id = 1, Flags = 0x1 | 0x2 | 0x4 | 0x10, CallbackMessage = WmTray, Icon = smallIcon, BalloonIcon = largeIcon };
        data.InfoFlags = error ? 0x3u : largeIcon != 0 ? 0x4u | 0x20u : 0x1u;
        Copy("MonoShare", data.Tip, 128); Copy(title, data.InfoTitle, 64); Copy(text, data.Info, 256);
        if (!iconShown) { iconShown = Shell_NotifyIconW(0, in data); data.Version = 4; Shell_NotifyIconW(4, in data); }
        else Shell_NotifyIconW(1, in data);
        SetTimer(window, 1, 10_000, 0);
    }
    static void Copy(string text, char* target, int capacity) { var span = new Span<char>(target, capacity); span.Clear(); text.AsSpan(0, Math.Min(text.Length, capacity - 1)).CopyTo(span); }
    static void HideIcon()
    {
        if (!iconShown) return; iconShown = false;
        var data = new NotifyIconData { Size = (uint)sizeof(NotifyIconData), Window = window, Id = 1 };
        Shell_NotifyIconW(2, in data);
    }

    public static bool CopyText(string text)
    {
        // Another app may hold the clipboard for a moment.
        for (int attempt = 0; attempt < 10; attempt++, Thread.Sleep(50))
        {
            if (!OpenClipboard(window)) continue;
            try
            {
                EmptyClipboard();
                var memory = GlobalAlloc(0x0002 /* moveable */, (nuint)((text.Length + 1) * 2)); if (memory == 0) return false;
                var target = (char*)GlobalLock(memory); text.AsSpan().CopyTo(new Span<char>(target, text.Length)); target[text.Length] = '\0'; GlobalUnlock(memory);
                if (SetClipboardData(13 /* CF_UNICODETEXT */, memory) == 0) { GlobalFree(memory); return false; }
                return true;
            }
            finally { CloseClipboard(); }
        }
        return false;
    }

    // Makes async share code resume on the window's thread, like WinForms does, so share state needs no locks.
    sealed class UiContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => Host.Post(() => d(state));
        public override SynchronizationContext CreateCopy() => this;
    }
}
