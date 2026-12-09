using System.Net;
using System.Net.Sockets;
namespace Monoshare;

// All shares of this process. Runs on the host window's thread (Host.UiContext), so its state needs no locks.
// Sharing a file starts a link that lives while it is used (SharePolicy.Expired); sharing the same file again stops it. One server and
// one Cloudflare tunnel serve every share; each share has its own random path. When nothing is shared any
// more the process exits: after KeepTunnel while a tunnel is open (the next share skips the ~8 s new tunnel), else after IdleExit.
internal sealed class Sharer
{
    const int Attempts = 3;
    static readonly TimeSpan IdleExit = TimeSpan.FromSeconds(10), KeepTunnel = TimeSpan.FromMinutes(30);
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "monoshare");
    // Only temporary files monoshare made itself live here (embed copies). The user's files are never deleted.
    static readonly string Temp = Path.Combine(Data, "share");
    static readonly string UploadFile = Path.Combine(Data, "upload-speed.txt");
    // The app has no window, so this session log is the only trace of what went wrong. Overwritten at every start.
    static readonly string LogFile = Path.Combine(Data, "log.txt");
    public static void Log(string line) { try { Directory.CreateDirectory(Data); System.IO.File.AppendAllText(LogFile, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    sealed class Share(string file, string token)
    {
        public readonly string File = file, Token = token; public readonly CancellationTokenSource Cancel = new();
        public string? Copy; public bool Live;
    }
    readonly Dictionary<string, Share> shares = new(StringComparer.OrdinalIgnoreCase);
    ShareServer? server; Task<CloudflaredTunnel>? tunnel; double upload; int idleVersion;

    public Sharer()
    {
        try { if (System.IO.File.Exists(UploadFile) && double.TryParse(System.IO.File.ReadAllText(UploadFile), System.Globalization.CultureInfo.InvariantCulture, out var known) && known > 0) upload = known; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { System.IO.File.Delete(LogFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        // Copies from a crashed session are never served again.
        try { if (Directory.Exists(Temp)) foreach (var f in Directory.EnumerateFiles(Temp)) TryDelete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Toggle(string path)
    {
        string file;
        try { file = Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { Host.Notify("Could not share", "Invalid path.", error: true); ExitWhenIdle(); return; }
        if (shares.TryGetValue(file, out var running)) { Stop(running); Host.Notify(running.Live ? "Stopped sharing" : "Share cancelled", Path.GetFileName(file)); return; }
        if (Directory.Exists(file)) { Host.Notify("Could not share", "Folders cannot be shared. Share a file or a ZIP.", error: true); ExitWhenIdle(); return; }
        if (!System.IO.File.Exists(file)) { Host.Notify("Could not share", "File not found: " + Path.GetFileName(file), error: true); ExitWhenIdle(); return; }
        var share = new Share(file, SharePolicy.NewToken()); shares[file] = share;
        _ = StartAsync(share);
    }

    async Task StartAsync(Share share)
    {
        var name = Path.GetFileName(share.File); var cancel = share.Cancel.Token; Task<Prepared>? prepared = null;
        // Set once the full page is in place (or never will be): page requests wait for it.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var local = server ??= StartServer();
            // Feedback right away: a new tunnel takes ~8 s (much longer when Cloudflare answers 530), and a second click would stop the share.
            Host.Notify("Creating link…", CloudflaredTunnel.Installed ? name : $"{name} · first use: downloading Cloudflare's tunnel (about 55 MB)");
            // The preview is prepared while Cloudflare assigns the link, but the link never waits for it: until it is
            // done the page is a plain one, and page requests wait for the full one (ShareServer.PageWait).
            var budget = SharePolicy.EmbedBudget(upload);
            prepared = Task.Run(() => PrepareAsync(share, budget, cancel), cancel);
            var plain = new Prepared(new FileInfo(share.File).Length, null, null, null, null);
            for (int attempt = 1; ; attempt++)
            {
                bool fresh = tunnel == null;
                var t = await (tunnel ??= OpenTunnelAsync(local)).WaitAsync(cancel);
                // A re-share during the start stops it; its route must not come back after Stop removed it.
                cancel.ThrowIfCancellationRequested();
                local.Add(prepared.IsCompletedSuccessfully ? Route(share, t.PublicUrl, prepared.Result) : Route(share, t.PublicUrl, plain) with { Ready = finished.Task });
                // Never ask for a brand-new host before Cloudflare has set it up (~1.5 s after registering):
                // an early request makes the edge cache "no such tunnel" and answer 530 for up to 10+ s.
                if (fresh) { var settle = t.RegisteredAt + TimeSpan.FromSeconds(2.5) - DateTime.UtcNow; if (settle > TimeSpan.Zero) await Task.Delay(settle, cancel); }
                Log($"probing {t.PublicUrl} for {name} (attempt {attempt})");
                // A cached 530 from an early hit lasts 10+ s, so a fresh host gets longer than that before it is replaced:
                // every replacement costs another ~10 s and counts against Cloudflare's quick-tunnel rate limit.
                var problem = await ProbeUntilReachableAsync(t.PublicUrl + SharePolicy.PagePath(share.Token), TimeSpan.FromSeconds(20), cancel);
                Log(problem == null ? "reachable" : "probe failed: " + problem);
                if (problem == null)
                {
                    share.Live = true;
                    var url = t.PublicUrl + SharePolicy.PagePath(share.Token);
                    bool copied = Host.CopyText(url);
                    Host.Notify(copied ? "Link copied" : "Link ready", copied ? $"{name} · stays online while people view it (20 min idle, max 24 h). Share it again to stop." : url);
                    _ = ExpireAsync(share);
                    _ = FinishAsync(share, local, t.PublicUrl, prepared, finished);
                    return;
                }
                // The tunnel answers for no share any more: drop it (and the links through it), then try a new one.
                if (tunnel is { IsCompletedSuccessfully: true } current && ReferenceEquals(current.Result, t)) CloseTunnel("the Cloudflare link stopped working");
                if (attempt == Attempts) throw new InvalidOperationException($"Cloudflare did not provide a working link ({problem}). Try again in a few minutes.");
                await Task.Delay(TimeSpan.FromSeconds(2), cancel);
            }
        }
        catch (Exception e)
        {
            finished.TrySetResult();
            // Let a running embed copy finish first, otherwise it could recreate the file after cleanup.
            try { if (prepared != null) await prepared; } catch { }
            if (cancel.IsCancellationRequested) return; // Stopped on purpose; Stop already cleaned up.
            Log($"share failed for {name}: {e}");
            Stop(share); Host.Notify("Could not share " + name, e.Message, error: true);
        }
    }

    // Swaps in the page with preview and embed once they are ready. Runs on the host thread, like Stop, so a share
    // stopped meanwhile is seen here and its route is not brought back.
    async Task FinishAsync(Share share, ShareServer local, string host, Task<Prepared> prepared, TaskCompletionSource finished)
    {
        try
        {
            Prepared p;
            try { p = await prepared; }
            catch (Exception e)
            {
                // The plain page stays. A cancelled copy may be half written: never leave it behind.
                if (share.Copy != null) TryDelete(share.Copy);
                if (!share.Cancel.IsCancellationRequested) Log($"preview failed for {Path.GetFileName(share.File)}: {e}");
                return;
            }
            if (share.Cancel.IsCancellationRequested) { if (share.Copy != null) TryDelete(share.Copy); return; }
            local.Add(Route(share, host, p));
        }
        finally { finished.TrySetResult(); }
    }

    // Embed: what chat apps play as og:video (null: no player in the chat preview), and its size.
    sealed record Prepared(long Size, Jpeg? Preview, VideoInfo? Video, string? EmbedPath, VideoInfo? Embed);
    // Preview image and video facts for the page, and the embed copy when the video needs one.
    static async Task<Prepared> PrepareAsync(Share share, long budget, CancellationToken cancel)
    {
        long size = new FileInfo(share.File).Length; var kind = SharePolicy.Kind(share.File);
        if (kind == FileKind.Other) return new(size, null, null, null, null);
        // A thumbnail that takes too long only costs the preview image, never the share.
        // Audio: the cover art (when Windows has one) is also the embed's still frame, so it is kept small and raw.
        var preview = kind == FileKind.Image && SharePolicy.DirectImage(share.File, size) ? Task.FromResult<Jpeg?>(null) : Thumbnail.CreateAsync(share.File, kind == FileKind.Audio ? 720 : 1280, kind == FileKind.Audio);
        Jpeg? jpeg; try { jpeg = await preview.WaitAsync(TimeSpan.FromSeconds(5), cancel); } catch (Exception e) when (e is not OperationCanceledException || !cancel.IsCancellationRequested) { jpeg = null; }
        if (kind == FileKind.Image) return new(size, jpeg, null, null, null);
        if (kind == FileKind.Audio) return PrepareAudio(share, size, jpeg, budget, cancel);
        var video = EmbedCopy.Probe(share.File);
        if (video == null) return new(size, jpeg, null, null, null);
        // Small MP4s are embedded as they are. Others get a copy, unless even the lowest bitrate would not fit.
        if (SharePolicy.Mime(share.File).Type == "video/mp4" && size <= budget) return new(size, jpeg, video, SharePolicy.FilePath(share.Token, share.File), video);
        if (!SharePolicy.FitsEmbed(video.Duration, budget)) return new(size, jpeg, video, null, null);
        Directory.CreateDirectory(Temp); var copy = Path.Combine(Temp, share.Token + ".embed.mp4"); share.Copy = copy;
        try { EmbedCopy.Create(share.File, copy, video.Duration, budget, cancel); return new(size, jpeg, video, SharePolicy.EmbedPath(share.Token), EmbedCopy.Probe(copy)); }
        catch (Exception e) when (e is not OperationCanceledException) { TryDelete(copy); share.Copy = null; return new(size, jpeg, video, null, null); }
    }
    // The embed is the cover art (or a plain dark frame) with the sound, when it fits the budget.
    static Prepared PrepareAudio(Share share, long size, Jpeg? cover, long budget, CancellationToken cancel)
    {
        if (EmbedCopy.ProbeAudio(share.File) is not { } duration) return new(size, cover, null, null, null);
        var length = new VideoInfo(0, 0, duration);
        if (!SharePolicy.FitsStill(duration, budget)) return new(size, cover, length, null, null);
        int width = cover?.Pixels != null ? cover.Width : 640, height = cover?.Pixels != null ? cover.Height : 360;
        var frame = EmbedCopy.ToNv12(cover?.Pixels ?? Enumerable.Repeat((byte)0x0c, width * height * 4).ToArray(), ref width, ref height);
        Directory.CreateDirectory(Temp); var copy = Path.Combine(Temp, share.Token + ".embed.mp4"); share.Copy = copy;
        try { EmbedCopy.CreateStill(share.File, copy, frame, width, height, cancel); return new(size, cover, length, SharePolicy.EmbedPath(share.Token), new(width, height, duration)); }
        catch (Exception e) when (e is not OperationCanceledException) { TryDelete(copy); share.Copy = null; return new(size, cover, length, null, null); }
    }
    static ShareRoute Route(Share share, string host, Prepared p)
    {
        var kind = SharePolicy.Kind(share.File); string file = host + SharePolicy.FilePath(share.Token, share.File);
        string? image = p.Preview != null ? host + SharePolicy.ImagePath(share.Token) : kind == FileKind.Image && SharePolicy.DirectImage(share.File, p.Size) ? file : null;
        string? embed = p.EmbedPath != null ? host + p.EmbedPath : null;
        // The page plays the original when browsers can, else the embed copy.
        string? player = kind != FileKind.Video ? null : SharePolicy.Mime(share.File).Type.StartsWith("video/") ? file : embed;
        // Audio browsers play gets an audio player under the cover; other audio (WMA, AAC) plays from the embed copy.
        string? audio = kind == FileKind.Audio && SharePolicy.Mime(share.File).Type.StartsWith("audio/") ? file : null;
        if (kind == FileKind.Audio && audio == null) player = embed;
        var info = new SharePageInfo(Path.GetFileName(share.File), SharePage.Describe(p.Size, p.Video?.Duration, p.Video?.Width ?? 0, p.Video?.Height ?? 0),
            host + SharePolicy.PagePath(share.Token), file, image, p.Preview?.Width ?? 0, p.Preview?.Height ?? 0, player,
            embed, p.Embed?.Width ?? 1280, p.Embed?.Height ?? 720, ShowImage: kind is FileKind.Image or FileKind.Audio, AudioUrl: audio,
            ViewUrl: SharePolicy.ViewType(share.File) != null ? file + "?view" : null);
        return new(share.Token, share.File, System.Text.Encoding.UTF8.GetBytes(SharePage.Build(info)), p.Preview?.Bytes, share.Copy);
    }

    async Task ExpireAsync(Share share)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(1), share.Cancel.Token); } catch (OperationCanceledException) { return; }
            if (server == null) return;
            var (idle, downloading) = server.Usage(share.Token);
            if (SharePolicy.Expired(DateTime.UtcNow - started, idle, downloading)) break;
        }
        Stop(share); Host.Notify("Link expired", Path.GetFileName(share.File));
    }
    // Ends a share: its path stops working and its embed copy is deleted.
    void Stop(Share share)
    {
        if (!shares.Remove(share.File)) return;
        share.Cancel.Cancel(); server?.Remove(share.Token);
        if (share.Copy != null) TryDelete(share.Copy);
        ExitWhenIdle();
    }
    // Waits so the last notification stays visible and the next share within KeepTunnel reuses the tunnel.
    public async void ExitWhenIdle()
    {
        if (shares.Count > 0) return;
        int version = ++idleVersion;
        await Task.Delay(tunnel is { IsFaulted: false, IsCanceled: false } ? KeepTunnel : IdleExit);
        if (shares.Count == 0 && version == idleVersion) Host.Quit();
    }
    public void Dispose()
    {
        foreach (var share in shares.Values.ToList()) { share.Cancel.Cancel(); if (share.Copy != null) TryDelete(share.Copy); }
        shares.Clear(); CloseTunnel(null); server?.Dispose(); server = null;
    }

    ShareServer StartServer() { var s = new ShareServer { Sent = Measured }; s.Start(); return s; }
    // Runs on a server thread; the estimate is a plain double, a lost update only skips one measurement.
    void Measured(long bytes, TimeSpan elapsed)
    {
        var next = SharePolicy.UpdateUploadEstimate(upload, bytes, elapsed); if (next == upload) return; upload = next;
        try { Directory.CreateDirectory(Data); System.IO.File.WriteAllText(UploadFile, ((long)next).ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    async Task<CloudflaredTunnel> OpenTunnelAsync(ShareServer local)
    {
        try
        {
            // Not cancelled with the share that opened it: other shares may be waiting for the same tunnel.
            var t = await CloudflaredTunnel.StartAsync(local.Port, null, CancellationToken.None);
            // A tunnel that dies ends every share it carried; the next share opens a new one.
            t.Exited += (_, _) => Host.Post(() => { if (tunnel is { IsCompletedSuccessfully: true } current && ReferenceEquals(current.Result, t)) CloseTunnel("Cloudflare closed the tunnel"); ExitWhenIdle(); });
            return t;
        }
        catch { Host.Post(() => tunnel = null); throw; }
    }
    // Drops the tunnel. Live shares had links through it, so they end too (reason: why, for their notification).
    void CloseTunnel(string? reason)
    {
        var t = tunnel; tunnel = null;
        if (t is { IsCompletedSuccessfully: true }) t.Result.Dispose();
        if (reason == null) return;
        foreach (var share in shares.Values.Where(s => s.Live).ToList()) { Stop(share); Host.Notify("Link ended", $"{Path.GetFileName(share.File)}: {reason}.", error: true); }
    }
    static void TryDelete(string path) { try { System.IO.File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // Checks the route through Cloudflare without looking up the brand-new host name: connect to the
    // edge addresses of trycloudflare.com and let TLS/Host select the tunnel. IPv4 and IPv6 are probed
    // in parallel and must each answer twice in a row. Returns null when reachable, else the last problem.
    static async Task<string?> ProbeUntilReachableAsync(string url, TimeSpan limit, CancellationToken cancel)
    {
        IPAddress[] edge;
        try { edge = await Dns.GetHostAddressesAsync("trycloudflare.com", cancel); } catch (SocketException) { return null; }
        var families = edge.GroupBy(a => a.AddressFamily).Select(g => g.ToArray()).ToList();
        if (families.Count == 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel); deadline.CancelAfter(limit);
        var results = await Task.WhenAll(families.Select(f => FamilyAsync(f, url, deadline.Token)));
        cancel.ThrowIfCancellationRequested();
        // A family that never connects (no IPv6 on this network) is not required.
        if (results.All(r => !r.Usable)) return null;
        return results.FirstOrDefault(r => r.Usable && !r.Ok).Detail;
    }
    static async Task<(bool Ok, bool Usable, string? Detail)> FamilyAsync(IPAddress[] addresses, string url, CancellationToken token)
    {
        int streak = 0, connectFailures = 0; bool responded = false; string last = "no response";
        try
        {
            while (true)
            {
                var (ok, answered, detail) = await ProbeAsync(addresses, url, token);
                if (answered) responded = true; else if (++connectFailures >= 3 && !responded) return (false, false, detail);
                streak = ok ? streak + 1 : 0; if (!ok) last = detail;
                if (streak >= 2) return (true, true, null);
                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException) { return (false, responded || connectFailures < 3, last); }
    }
    static async Task<(bool Ok, bool Responded, string Detail)> ProbeAsync(IPAddress[] addresses, string url, CancellationToken cancel)
    {
        using var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero, ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(addresses, 443, token); return new NetworkStream(socket, true); } catch { socket.Dispose(); throw; }
            }
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        try { using var r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), cancel); return (r.IsSuccessStatusCode, true, "HTTP " + (int)r.StatusCode); }
        catch (HttpRequestException e) { return (false, false, e.Message); }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { return (false, false, "timeout"); }
    }
}
