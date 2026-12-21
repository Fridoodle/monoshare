using System.Collections.Concurrent;
using System.Runtime.InteropServices;
namespace Monoshare;

// The resident process uses a hidden message-only window that receives paths from later
// invocations (WM_COPYDATA), owns the clipboard and a non-activating status popup, and runs the
// continuations of the share flow (see UiContext). Raw Win32 because the app has no UI framework.
internal static unsafe class Host
{
    public const string ClassName = "monoshare.host";
    const uint WmCopyData = 0x004A, WmApp = 0x8000, WmTimer = 0x0113;
    static readonly IntPtr MessageOnly = -3;
    static IntPtr window, popup, timer;
    static Action? clicked;
    static readonly ConcurrentQueue<Action> posted = new();
    public static Action<string>? PathReceived;

    [StructLayout(LayoutKind.Sequential)] struct WndClassEx { public uint Size, Style; public IntPtr Proc; public int ClassExtra, WindowExtra; public IntPtr Instance, Icon, Cursor, Background, Menu, ClassName, IconSmall; }
    [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr Window; public uint Message; public IntPtr W, L; public uint Time; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CopyData { public IntPtr Data; public int Length; public IntPtr Pointer; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint action, uint param, out Rect rect, uint flags);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr LoadCursorW(IntPtr instance, IntPtr id);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFontW(int height, int width, int angle, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint family, string face);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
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
        var wc = new WndClassEx { Size = (uint)sizeof(WndClassEx), Proc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&Proc, ClassName = name, Background = 6, Cursor = LoadCursorW(0, 32512) };
        RegisterClassExW(in wc);
        window = CreateWindowExW(0, ClassName, null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        if (window == 0) throw new InvalidOperationException("Could not create the message window.");
        Marshal.FreeHGlobal(name);
        SynchronizationContext.SetSynchronizationContext(new UiContext());
    }
    public static void Run() { while (GetMessageW(out var msg, 0, 0, 0) > 0) DispatchMessageW(in msg); }
    public static void Quit() => PostQuitMessage(0);
    public static void Destroy() { HidePopup(); DestroyWindow(window); }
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
                case 0x0111 when hwnd == popup && (w >> 16) == 0: // WM_COMMAND from a static label
                case 0x0202 when hwnd == popup: // WM_LBUTTONUP
                    var click = clicked;
                    HidePopup();
                    click?.Invoke();
                    return 0;
                case WmTimer when w == timer: HidePopup(); return 0;
            }
        }
        catch (Exception e) { Notify("MonoShare error", e.Message, error: true); }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    // Keep progress visible through cold startup, even before Explorer's tray is ready.
    // A unique timer prevents a queued timeout from dismissing a newer result.
    static IntPtr heading, body;
    public static void Notify(string title, string text, bool error = false, Action? click = null)
    {
        HidePopup();
        clicked = click;
        int dpi = (int)GetDpiForSystem();
        int Px(int n) => n * dpi / 96;
        SystemParametersInfoW(0x30, 0, out var area, 0); // SPI_GETWORKAREA
        int height = error ? 164 : 138;
        popup = CreateWindowExW(0x08000088, ClassName, "MonoShare", 0x80800000,
            area.Right - Px(416), area.Bottom - Px(height + 16), Px(400), Px(height), 0, 0, 0, 0);
        if (popup == 0) { Sharer.Log("Could not create notification window"); return; }
        IntPtr Label(string value, int y, int h, int size, int weight)
        {
            // SS_NOTIFY | SS_NOPREFIX: a click anywhere works, filenames retain ampersands.
            var label = CreateWindowExW(0, "STATIC", value, 0x50000180, Px(16), Px(y), Px(366), Px(h), popup, 0, 0, 0);
            var font = CreateFontW(-Px(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            SendMessageW(label, 0x30, font, 1);
            return font;
        }
        if (title.Length > 29) { text = title + "\n" + text; title = error ? "Error" : "Sharing"; }
        heading = Label("MonoShare  ·  " + title, 12, 26, 17, 600);
        body = Label(text, 42, height - 50, 15, 400);
        ShowWindow(popup, 4); // SW_SHOWNOACTIVATE
        timer++;
        if (click == null) SetTimer(window, timer, 9000, 0);
    }
    static void HidePopup()
    {
        if (popup == 0) return;
        KillTimer(window, timer);
        DestroyWindow(popup);
        popup = 0;
        clicked = null;
        DeleteObject(heading);
        DeleteObject(body);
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
