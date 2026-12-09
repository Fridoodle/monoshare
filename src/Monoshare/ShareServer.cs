using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
namespace Monoshare;

// Everything served for one share: the page, the shared file itself, and optionally a preview image and a
// smaller MP4 copy for chat embeds. File is the user's original and is only ever read.
// Ready: while it runs, the full route (preview, embed) is still being made and replaces this one when done.
internal sealed record ShareRoute(string Token, string File, byte[] Html, byte[]? Jpeg = null, string? EmbedFile = null, Task? Ready = null);

// Serves the shares on loopback. The tunnel connects from this PC, so no inbound firewall rule, port
// forwarding or admin rights are needed, and the LAN never sees the port.
internal sealed class ShareServer : IDisposable
{
    const int MaxHeaderBytes = 8192;
    // shortcut: Discord's crawler timeout is not documented; raise this if embeds of long preparations go missing.
    static readonly TimeSpan PageWait = TimeSpan.FromSeconds(15);
    static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);
    // A viewer that stops reading is dropped after this long, so it cannot hold a transfer slot forever.
    readonly TimeSpan stallTimeout;
    // Swapped atomically: a stopped share is gone for every request that starts after Remove.
    volatile ShareRoute[] routes = [];
    // Per share: when it was last requested and how many file transfers are running (keeps a link alive while used).
    sealed class Activity { public long Last = Environment.TickCount64; public int Open; }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Activity> activity = new();
    readonly TcpListener listener = new(IPAddress.Loopback, 0); readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim slots; readonly HashSet<TcpClient> clients = []; bool disposed;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    // Bytes and time of every file response that was sent completely (used to estimate the upload speed).
    public Action<long, TimeSpan>? Sent { get; set; }
    // Slots limit running file transfers, not connections: pages, previews and 404s never hold one, so nobody
    // can block a share by opening idle connections, with or without the link.
    public ShareServer(int maxConnections = SharePolicy.MaxConnections, TimeSpan? stallTimeout = null) { slots = new(maxConnections, maxConnections); this.stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30); }
    public void Add(ShareRoute route) { lock (clients) routes = [.. routes.Where(r => r.Token != route.Token), route]; activity.TryAdd(route.Token, new()); }
    public void Remove(string token) { lock (clients) routes = [.. routes.Where(r => r.Token != token)]; activity.TryRemove(token, out _); }
    // Time since the share's last request ended or started, and whether a transfer is running right now.
    public (TimeSpan Idle, bool Downloading) Usage(string token) => activity.TryGetValue(token, out var a) ? (TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref a.Last)), Volatile.Read(ref a.Open) > 0) : (TimeSpan.Zero, false);
    public void Start() { listener.Start(); _ = AcceptAsync(); }
    async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = ServeAsync(client);
        }
    }
    async Task ServeAsync(TcpClient client)
    {
        lock (clients) { if (disposed) { client.Dispose(); return; } clients.Add(client); }
        try
        {
            client.NoDelay = true; var stream = client.GetStream();
            var buffer = new byte[MaxHeaderBytes]; int filled = 0;
            while (true)
            {
                int end;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    idle.CancelAfter(IdleTimeout);
                    while ((end = buffer.AsSpan(0, filled).IndexOf("\r\n\r\n"u8)) < 0)
                    {
                        if (filled == buffer.Length) { await WriteHead(stream, "431 Request Header Fields Too Large", [], 0, false); return; }
                        int n = await stream.ReadAsync(buffer.AsMemory(filled), idle.Token); if (n == 0) return; filled += n;
                    }
                }
                var head = Encoding.ASCII.GetString(buffer, 0, end); filled -= end + 4; Buffer.BlockCopy(buffer, end + 4, buffer, 0, filled);
                if (!await Respond(stream, head)) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { lock (clients) clients.Remove(client); client.Dispose(); }
    }
    // Returns whether the connection stays open for another request.
    async Task<bool> Respond(NetworkStream stream, string head)
    {
        var lines = head.Split("\r\n"); var request = lines[0].Split(' ');
        if (request.Length != 3 || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) { await WriteHead(stream, "400 Bad Request", [], 0, false); return false; }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1)) { int colon = line.IndexOf(':'); if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim(); }
        bool keepAlive = request[2] == "HTTP/1.1" && !string.Equals(headers.GetValueOrDefault("Connection"), "close", StringComparison.OrdinalIgnoreCase);
        // Requests with a body are never valid here; refusing them keeps the stream in sync.
        if (headers.ContainsKey("Transfer-Encoding") || (headers.TryGetValue("Content-Length", out var body) && body != "0")) { await WriteHead(stream, "400 Bad Request", [], 0, false); return false; }
        if (request[0] is not ("GET" or "HEAD")) { await WriteHead(stream, "405 Method Not Allowed", [("Allow", "GET, HEAD")], 0, false); return false; }
        var target = Encoding.UTF8.GetBytes(request[1].Split('?')[0]);
        bool Is(string path) => CryptographicOperations.FixedTimeEquals(target, Encoding.UTF8.GetBytes(path));
        // The link is handed out before the preview is ready: a page GET (a chat crawler or a viewer) waits for it,
        // so the first fetch already carries the embed. HEAD (the reachability probe) and the file itself never wait.
        if (request[0] == "GET" && routes.FirstOrDefault(r => r.Ready is { IsCompleted: false } && (Is(SharePolicy.PagePath(r.Token)) || Is(SharePolicy.PagePath(r.Token) + "/"))) is { Ready: { } ready })
            await Task.WhenAny(ready, Task.Delay(PageWait, stop.Token));
        foreach (var r in routes)
        {
            var use = activity.GetValueOrDefault(r.Token);
            if (Is(SharePolicy.PagePath(r.Token)) || Is(SharePolicy.PagePath(r.Token) + "/")) { Touch(use); return await SendBytes(stream, request[0], r.Html, "text/html; charset=utf-8", keepAlive); }
            if (r.Jpeg != null && Is(SharePolicy.ImagePath(r.Token))) { Touch(use); return await SendBytes(stream, request[0], r.Jpeg, "image/jpeg", keepAlive); }
            if (r.EmbedFile != null && Is(SharePolicy.EmbedPath(r.Token)) && File.Exists(r.EmbedFile)) return await SendFile(stream, request[0], headers, r.EmbedFile, "video/mp4", "inline", keepAlive, use);
            if (Is(SharePolicy.FilePath(r.Token, r.File)))
            {
                if (!File.Exists(r.File)) break;
                var (type, inline) = SharePolicy.Mime(r.File);
                // ?download on the page's button forces a save dialog even for types browsers would show.
                bool download = request[1].EndsWith("?download", StringComparison.Ordinal);
                // ?view on the page's View button shows PDF, HTML, SVG and text in the browser's own viewer.
                if (request[1].EndsWith("?view", StringComparison.Ordinal) && SharePolicy.ViewType(r.File) is { } view)
                    return await SendFile(stream, request[0], headers, r.File, view, SharePolicy.Disposition(r.File, true), keepAlive, use, sandbox: view != "application/pdf");
                return await SendFile(stream, request[0], headers, r.File, type, SharePolicy.Disposition(r.File, inline && !download), keepAlive, use);
            }
        }
        await WriteHead(stream, "404 Not Found", [], 0, keepAlive); return keepAlive;
    }
    static void Touch(Activity? use) { if (use != null) Volatile.Write(ref use.Last, Environment.TickCount64); }
    async Task<bool> SendFile(NetworkStream stream, string method, Dictionary<string, string> headers, string file, string type, string disposition, bool keepAlive, Activity? use, bool sandbox = false)
    {
        // Protect the home upload: extra viewers retry later instead of splitting the bandwidth further.
        if (!slots.Wait(0)) { await WriteHead(stream, "503 Service Unavailable", [("Retry-After", "5")], 0, keepAlive); return keepAlive; }
        Touch(use); if (use != null) Interlocked.Increment(ref use.Open);
        try { return await SendFileCore(stream, method, headers, file, type, disposition, keepAlive, sandbox); }
        finally { slots.Release(); if (use != null) { Interlocked.Decrement(ref use.Open); Touch(use); } }
    }
    async Task<bool> SendFileCore(NetworkStream stream, string method, Dictionary<string, string> headers, string file, string type, string disposition, bool keepAlive, bool sandbox)
    {
        long length = new FileInfo(file).Length;
        var range = ParseRange(headers.GetValueOrDefault("Range"), length, out bool unsatisfiable);
        if (unsatisfiable) { await WriteHead(stream, "416 Range Not Satisfiable", [("Content-Range", $"bytes */{length}")], 0, keepAlive); return keepAlive; }
        var (start, last) = range ?? (0, length - 1); long count = length == 0 ? 0 : last - start + 1;
        List<(string, string)> extra = [("Content-Type", type), ("Accept-Ranges", "bytes"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"), ("Content-Disposition", disposition)];
        // Chrome's PDF viewer refuses sandboxed documents, so PDF (which cannot reach the page origin) is left out.
        if (sandbox) extra.Add(("Content-Security-Policy", "sandbox allow-scripts"));
        if (range != null) extra.Add(("Content-Range", $"bytes {start}-{last}/{length}"));
        await WriteHead(stream, range != null ? "206 Partial Content" : "200 OK", extra, count, keepAlive);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (method == "GET" && count > 0) { await CopyFile(stream, file, start, count); Sent?.Invoke(count, clock.Elapsed); }
        return keepAlive;
    }
    async Task<bool> SendBytes(NetworkStream stream, string method, byte[] body, string type, bool keepAlive)
    {
        await WriteHead(stream, "200 OK", [("Content-Type", type), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"), ("Referrer-Policy", "no-referrer")], body.Length, keepAlive);
        if (method == "GET") await Write(stream, body);
        return keepAlive;
    }
    async Task CopyFile(NetworkStream stream, string file, long start, long count)
    {
        // ReadWrite | Delete: the user's file may be open in another app, or moved, while a viewer downloads it.
        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan) { Position = start };
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), stop.Token); if (n == 0) throw new IOException("File is shorter than expected.");
            await Write(stream, buffer.AsMemory(0, n)); count -= n;
        }
    }
    async Task WriteHead(NetworkStream stream, string status, IEnumerable<(string Name, string Value)> headers, long contentLength, bool keepAlive)
    {
        var text = new StringBuilder("HTTP/1.1 ").Append(status).Append("\r\n");
        foreach (var (name, value) in headers) text.Append(name).Append(": ").Append(value).Append("\r\n");
        text.Append("Content-Length: ").Append(contentLength).Append("\r\nConnection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n\r\n");
        await Write(stream, Encoding.ASCII.GetBytes(text.ToString()));
    }
    async Task Write(NetworkStream stream, ReadOnlyMemory<byte> data)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); stall.CancelAfter(stallTimeout);
        await stream.WriteAsync(data, stall.Token);
    }
    // Single byte range per RFC 9110. Malformed or multi-range headers are ignored (full response).
    public static (long Start, long End)? ParseRange(string? header, long length, out bool unsatisfiable)
    {
        unsatisfiable = false;
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.Contains(',')) return null;
        var spec = header[6..].Trim(); int dash = spec.IndexOf('-'); if (dash < 0) return null;
        string first = spec[..dash].Trim(), last = spec[(dash + 1)..].Trim();
        if (first.Length == 0)
        {
            if (!long.TryParse(last, System.Globalization.NumberStyles.None, null, out var suffix)) return null;
            if (suffix == 0 || length == 0) { unsatisfiable = true; return null; }
            return (Math.Max(0, length - suffix), length - 1);
        }
        if (!long.TryParse(first, System.Globalization.NumberStyles.None, null, out var start)) return null;
        long end = length - 1;
        if (last.Length > 0) { if (!long.TryParse(last, System.Globalization.NumberStyles.None, null, out end)) return null; if (end < start) return null; }
        if (start >= length) { unsatisfiable = true; return null; }
        return (start, Math.Min(end, length - 1));
    }
    public void Dispose()
    {
        lock (clients) { if (disposed) return; disposed = true; }
        stop.Cancel(); listener.Stop();
        lock (clients) { foreach (var c in clients) c.Dispose(); clients.Clear(); }
    }
}
