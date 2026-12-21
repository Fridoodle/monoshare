using System.Net;
using System.Net.Sockets;
using System.Text;
using Monoshare;

int failed = 0;
void Test(string name, Action body) { try { body(); Console.WriteLine("ok   " + name); } catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e.Message); } }
void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}"); }
void True(bool value, string message) { if (!value) throw new Exception(message); }

Test("native notifications escape filenames and reserve the button for pending shares", () =>
{
    const string name = "Rock & Roll's cover.png";
    var xml = System.Xml.Linq.XDocument.Parse(Notification.Content("Creating link…", name, "Cancel").GetXml());
    Equal(name, xml.Descendants("text").Last().Value);
    Equal("Cancel", xml.Descendants("action").Single().Attribute("content")?.Value);
    Equal("true", xml.Descendants("audio").Single().Attribute("silent")?.Value);
    var done = System.Xml.Linq.XDocument.Parse(Notification.Content("Link copied", name, null).GetXml());
    Equal(0, done.Descendants("action").Count());
    Equal("Link copied", done.Descendants("text").First().Value);
});
Test("range parsing follows single-range HTTP rules", () =>
{
    (long, long)? R(string? h, long len, out bool bad) => ShareServer.ParseRange(h, len, out bad); bool u;
    Equal<(long, long)?>((0, 99), R("bytes=0-", 100, out u)); Equal<(long, long)?>((10, 19), R("bytes=10-19", 100, out u));
    Equal<(long, long)?>((90, 99), R("bytes=-10", 100, out u)); Equal<(long, long)?>((50, 99), R("bytes=50-500", 100, out u));
    Equal<(long, long)?>(null, R("bytes=100-", 100, out u)); True(u, "start past end must be unsatisfiable");
    foreach (var ignored in new[] { "items=0-1", "bytes=0-1,5-6", "bytes=x-1", "bytes=5-2", "bytes=" }) { Equal<(long, long)?>(null, R(ignored, 100, out u)); True(!u, "ignored: " + ignored); }
});
Test("tunnel host is found, API host is not", () =>
{
    Equal<string?>("https://brave-cat-tree.trycloudflare.com", SharePolicy.FindQuickTunnelUrl("INF |  https://Brave-Cat-Tree.trycloudflare.com   |"));
    Equal<string?>(null, SharePolicy.FindQuickTunnelUrl("ERR failed: Post \"https://api.trycloudflare.com/tunnel\""));
});
Test("tunnel needs both registration and URL in either stream order", () =>
{
    const string url = "https://one-two.trycloudflare.com", registered = "INF Registered tunnel connection";
    foreach (var first in new[] { url, registered })
    {
        var startup = new CloudflaredTunnel.Startup();
        Equal<string?>(null, startup.Read(first));
        Equal(url, startup.Read(first == url ? registered : url));
    }
    True(Sharer.Retryable(new TimeoutException()), "startup timeout should retry");
    True(Sharer.Retryable(new IOException()), "early exit should retry");
    True(!Sharer.Retryable(new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests)), "respect rate limits");
    True(!Sharer.Retryable(new InvalidDataException()), "checksum failure should stop");
});
if (Environment.GetEnvironmentVariable("MONOSHARE_TEST_TUNNEL") is { } transport)
    Test("live tunnel serves a synthetic page", () =>
    {
        using var server = new ShareServer();
        server.Start();
        var token = SharePolicy.NewToken();
        server.Add(new(token, "", "test"u8.ToArray()));
        using var tunnel = CloudflaredTunnel.StartAsync(server.Port, Console.WriteLine, default, transport == "http2").GetAwaiter().GetResult();
        Thread.Sleep(2500);
        var url = tunnel.PublicUrl + SharePolicy.PagePath(token);
        Equal<string?>(null, Sharer.ProbeUntilReachableAsync(url, TimeSpan.FromSeconds(80), default).GetAwaiter().GetResult());
        using var http = new HttpClient();
        Equal("test", http.GetStringAsync(url).GetAwaiter().GetResult());
    });
Test("only safe types are inline; names survive in headers", () =>
{
    Equal(("video/mp4", true), SharePolicy.Mime("a.MP4")); Equal(("image/png", true), SharePolicy.Mime("a.png"));
    foreach (var bad in new[] { "a.html", "a.svg", "a.exe", "a.mkv", "noext" }) Equal(("application/octet-stream", false), SharePolicy.Mime(bad));
    Equal("attachment; filename=\"_ber _x_.zip\"; filename*=UTF-8''%C3%BCber%20%22x%22.zip", SharePolicy.Disposition(@"C:\d\über ""x"".zip", false));
    Equal("/t/file.zip", SharePolicy.FilePath("t", @"C:\a b\x.ZIP")); Equal("/t/file", SharePolicy.FilePath("t", @"C:\x.a b"));
    Equal(FileKind.Video, SharePolicy.Kind("x.mkv")); Equal(FileKind.Image, SharePolicy.Kind("x.HEIC")); Equal(FileKind.Other, SharePolicy.Kind("x.pdf"));
    Equal(FileKind.Audio, SharePolicy.Kind("x.FLAC")); Equal(("audio/mpeg", true), SharePolicy.Mime("x.mp3")); Equal(("application/octet-stream", false), SharePolicy.Mime("x.wma"));
});
Test("embed copy only when the lowest bitrate fits the budget", () =>
{
    True(SharePolicy.FitsEmbed(TimeSpan.FromSeconds(60), 10L << 20), "1 min fits 10 MB");
    True(!SharePolicy.FitsEmbed(TimeSpan.FromMinutes(10), 10L << 20), "10 min does not fit 10 MB");
    True(!SharePolicy.FitsEmbed(TimeSpan.Zero, 10L << 20), "unknown length never fits");
    True(SharePolicy.FitsStill(TimeSpan.FromMinutes(4), 10L << 20), "4 min song fits 10 MB"); True(!SharePolicy.FitsStill(TimeSpan.FromMinutes(10), 10L << 20), "10 min song does not fit 10 MB");
});
Test("still frame converts BGRX to even-sized NV12", () =>
{
    int w = 3, h = 3; var px = new byte[3 * 3 * 4]; Array.Fill(px, (byte)255);
    var nv12 = EmbedCopy.ToNv12(px, ref w, ref h); Equal(2, w); Equal(2, h); Equal(6, nv12.Length);
    Equal(235, (int)nv12[0]); Equal(128, (int)nv12[4]); Equal(128, (int)nv12[5]);
});
Test("page escapes the name and tags what each kind needs", () =>
{
    var html = SharePage.Build(new("<script>x</script>.mp4", "1 MB", "https://a.trycloudflare.com/t", "https://a.trycloudflare.com/t/file.mp4", "https://a.trycloudflare.com/t/preview.jpg", 1280, 720,
        "https://a.trycloudflare.com/t/file.mp4", "https://a.trycloudflare.com/t/embed.mp4", 1280, 720));
    True(!html.Contains("<script>x"), "name not escaped"); True(html.Contains("og:video\" content=\"https://a.trycloudflare.com/t/embed.mp4"), "og:video missing");
    True(html.Contains("file.mp4?download"), "download button missing");
    var plain = SharePage.Build(new("a.zip", "1 MB", "https://a/t", "https://a/t/file.zip"));
    True(!plain.Contains("og:video") && !plain.Contains("og:image") && !plain.Contains("<video"), "plain page has media tags");
    var song = SharePage.Build(new("a.mp3", "3:00 · 5 MB", "https://a/t", "https://a/t/file.mp3", EmbedUrl: "https://a/t/embed.mp4", EmbedWidth: 720, EmbedHeight: 720, AudioUrl: "https://a/t/file.mp3"));
    True(song.Contains("<audio src=\"https://a/t/file.mp3\"") && song.Contains("og:video\" content=\"https://a/t/embed.mp4"), "audio page lacks player or embed");
    Equal("1:05 · 1920×1080 · 1.5 MB", SharePage.Describe(1536 * 1024, TimeSpan.FromSeconds(65), 1920, 1080));
});
Test("server serves page, file with ranges, and 404 after stop", () =>
{
    var dir = Directory.CreateTempSubdirectory("monoshare-test").FullName;
    try
    {
        var data = Enumerable.Range(0, 300000).Select(i => (byte)(i * 7)).ToArray(); var file = Path.Combine(dir, "über.bin"); File.WriteAllBytes(file, data);
        using var server = new ShareServer(); server.Start();
        server.Add(new("tok", file, Encoding.UTF8.GetBytes("<p>page</p>")));
        using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{server.Port}") };
        HttpResponseMessage Get(string path, string? range = null) { var r = new HttpRequestMessage(HttpMethod.Get, path); if (range != null) r.Headers.TryAddWithoutValidation("Range", range); return http.Send(r); }
        Equal("<p>page</p>", Get("/tok").Content.ReadAsStringAsync().Result);
        var full = Get("/tok/file.bin"); Equal(200, (int)full.StatusCode); True(full.Content.ReadAsByteArrayAsync().Result.SequenceEqual(data), "body differs");
        Equal("application/octet-stream", full.Content.Headers.ContentType!.MediaType); Equal("attachment", full.Content.Headers.ContentDisposition!.DispositionType);
        Equal("über.bin", full.Content.Headers.ContentDisposition.FileNameStar);
        var part = Get("/tok/file.bin", "bytes=100-199"); Equal(206, (int)part.StatusCode); True(part.Content.ReadAsByteArrayAsync().Result.SequenceEqual(data[100..200]), "range differs");
        Equal("attachment", Get("/tok/file.bin?view").Content.Headers.ContentDisposition!.DispositionType);
        var html = Path.Combine(dir, "a.html"); File.WriteAllText(html, "<script>1</script>"); server.Add(new("h", html, [])); var view = Get("/h/file.html?view");
        Equal("text/html", view.Content.Headers.ContentType!.MediaType); Equal("inline", view.Content.Headers.ContentDisposition!.DispositionType);
        Equal("sandbox allow-scripts", view.Headers.GetValues("Content-Security-Policy").Single()); Equal("attachment", Get("/h/file.html").Content.Headers.ContentDisposition!.DispositionType);
        Equal(404, (int)Get("/tok/../file.bin").StatusCode); Equal(404, (int)Get("/other/file.bin").StatusCode); Equal(404, (int)Get("/tok/preview.jpg").StatusCode);
        server.Remove("tok");
        Equal(404, (int)Get("/tok").StatusCode); Equal(404, (int)Get("/tok/file.bin").StatusCode);
        True(File.Exists(file), "the shared file must never be deleted");
    }
    finally { Directory.Delete(dir, true); }
});
Test("a page GET waits for the full page; HEAD and the file do not", () =>
{
    using var server = new ShareServer(); server.Start();
    var finished = new TaskCompletionSource();
    server.Add(new("tok", Environment.ProcessPath!, Encoding.UTF8.GetBytes("plain"), Ready: finished.Task));
    using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{server.Port}") };
    Equal(200, (int)http.Send(new HttpRequestMessage(HttpMethod.Head, "/tok")).StatusCode);
    var range = new HttpRequestMessage(HttpMethod.Get, "/tok/file.exe"); range.Headers.TryAddWithoutValidation("Range", "bytes=0-9"); Equal(206, (int)http.Send(range).StatusCode);
    var page = http.GetStringAsync("/tok");
    Thread.Sleep(300); True(!page.IsCompleted, "page must wait while the full page is made");
    server.Add(new("tok", Environment.ProcessPath!, Encoding.UTF8.GetBytes("full"))); finished.SetResult();
    Equal("full", page.Result);
});
Test("links live 20 min after the last use, never past 24 h, and never end mid-download", () =>
{
    True(!SharePolicy.Expired(TimeSpan.FromHours(3), TimeSpan.FromMinutes(19), false), "used 19 min ago must stay");
    True(SharePolicy.Expired(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(20), false), "unused for 20 min must end");
    True(!SharePolicy.Expired(TimeSpan.FromHours(5), TimeSpan.FromHours(1), true), "running download must keep it");
    True(SharePolicy.Expired(TimeSpan.FromHours(24), TimeSpan.Zero, true), "24 h is the hard limit");
    using var server = new ShareServer(); server.Start(); server.Add(new("tok", Environment.ProcessPath!, Encoding.UTF8.GetBytes("p")));
    Thread.Sleep(50); using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{server.Port}") };
    var before = server.Usage("tok").Idle; http.GetStringAsync("/tok").Wait();
    True(server.Usage("tok").Idle < before, "a page view must count as use"); True(!server.Usage("tok").Downloading, "no transfer running");
});
Test("server refuses bodies and other methods", () =>
{
    using var server = new ShareServer(); server.Start();
    string Raw(string request) { using var c = new TcpClient("127.0.0.1", server.Port); var s = c.GetStream(); s.ReadTimeout = 3000; s.Write(Encoding.ASCII.GetBytes(request)); var b = new byte[256]; int n = s.Read(b); return Encoding.ASCII.GetString(b, 0, n); }
    True(Raw("POST /x HTTP/1.1\r\nHost: x\r\n\r\n").StartsWith("HTTP/1.1 405"), "POST not refused");
    True(Raw("GET /x HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\n\r\n").StartsWith("HTTP/1.1 400"), "body not refused");
});
Test("idle connections hold no slot and a stalled download frees its slot", () =>
{
    var dir = Directory.CreateTempSubdirectory("monoshare-test").FullName;
    try
    {
        var file = Path.Combine(dir, "big.bin"); File.WriteAllBytes(file, new byte[64 << 20]);
        using var server = new ShareServer(1, TimeSpan.FromSeconds(1)); server.Start(); server.Add(new("tok", file, Encoding.UTF8.GetBytes("p")));
        var idle = Enumerable.Range(0, 5).Select(_ => new TcpClient("127.0.0.1", server.Port)).ToList();
        using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{server.Port}") };
        Equal("p", http.GetStringAsync("/tok").Result);
        // Starts a download and never reads it: the server must drop it once its socket buffers are full.
        using var stalled = new TcpClient("127.0.0.1", server.Port) { ReceiveBufferSize = 4096 };
        stalled.GetStream().Write("GET /tok/file.bin HTTP/1.1\r\nHost: x\r\n\r\n"u8);
        Thread.Sleep(300);
        Equal(503, (int)http.Send(new(HttpMethod.Head, "/tok/file.bin")).StatusCode);
        var deadline = DateTime.UtcNow.AddSeconds(15); int status;
        while ((status = (int)http.Send(new(HttpMethod.Head, "/tok/file.bin")).StatusCode) == 503 && DateTime.UtcNow < deadline) Thread.Sleep(200);
        Equal(200, status);
        idle.ForEach(c => c.Dispose());
    }
    finally { Directory.Delete(dir, true); }
});
Test("fast start moves the index in front of the media", () =>
{
    var dir = Directory.CreateTempSubdirectory("monoshare-test").FullName;
    try
    {
        byte[] Box(string type, byte[] body) { var b = new byte[8 + body.Length]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length); Encoding.ASCII.GetBytes(type).CopyTo(b, 4); body.CopyTo(b, 8); return b; }
        var stco = Box("stco", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 24]);
        var input = Path.Combine(dir, "in.mp4"); var output = Path.Combine(dir, "out.mp4");
        File.WriteAllBytes(input, [.. Box("ftyp", new byte[8]), .. Box("mdat", new byte[16]), .. Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", stco)))))]);
        True(Mp4FastStartAccess.Apply(input, output), "not moved");
        var bytes = File.ReadAllBytes(output); Equal("moov", Encoding.ASCII.GetString(bytes, 20, 4));
        int at = bytes.AsSpan().IndexOf("stco"u8); Equal(24u + 60u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 12)));
    }
    finally { Directory.Delete(dir, true); }
});

// Native mode: thumbnail, probe and embed copy on a real video (needs Windows codecs and a GPU or the software path).
if (args is ["--video", var video])
{
    Test("probe, thumbnail and embed copy of " + Path.GetFileName(video), () =>
    {
        var info = EmbedCopy.Probe(video) ?? throw new Exception("probe failed"); Console.WriteLine($"     {info}");
        var jpeg = Thumbnail.CreateAsync(video, 1280).Result ?? throw new Exception("no thumbnail"); True(jpeg.Bytes[0] == 0xFF && jpeg.Bytes[1] == 0xD8, "not a JPEG"); Console.WriteLine($"     thumbnail {jpeg.Width}x{jpeg.Height}, {jpeg.Bytes.Length} bytes");
        var copy = Path.Combine(Path.GetTempPath(), "monoshare-embed-test.mp4");
        var clock = System.Diagnostics.Stopwatch.StartNew(); var way = EmbedCopy.Create(video, copy, info.Duration, 10L << 20);
        var made = EmbedCopy.Probe(copy) ?? throw new Exception("copy unreadable"); Console.WriteLine($"     copy {made}, {new FileInfo(copy).Length / 1024} KB in {clock.ElapsedMilliseconds} ms ({way}), audio tracks: {AudioTracks(copy)}");
        File.Delete(copy);
    });
}
// Native mode: audio probe, cover art and still-picture embed on a real audio file.
if (args is ["--audio", var audio])
{
    Test("probe, cover and still embed of " + Path.GetFileName(audio), () =>
    {
        var length = EmbedCopy.ProbeAudio(audio) ?? throw new Exception("probe failed"); Console.WriteLine($"     {length}");
        var cover = Thumbnail.CreateAsync(audio, 720, true).Result; Console.WriteLine(cover == null ? "     no cover" : $"     cover {cover.Width}x{cover.Height}");
        int w = cover?.Pixels != null ? cover.Width : 640, h = cover?.Pixels != null ? cover.Height : 360;
        var frame = EmbedCopy.ToNv12(cover?.Pixels ?? new byte[w * h * 4], ref w, ref h);
        var copy = Path.Combine(Path.GetTempPath(), "monoshare-still-test.mp4"); var clock = System.Diagnostics.Stopwatch.StartNew();
        EmbedCopy.CreateStill(audio, copy, frame, w, h);
        var made = EmbedCopy.Probe(copy) ?? throw new Exception("copy unreadable"); Console.WriteLine($"     copy {made}, {new FileInfo(copy).Length / 1024} KB in {clock.ElapsedMilliseconds} ms, audio tracks: {AudioTracks(copy)}");
        True(Math.Abs((made.Duration - length).TotalSeconds) < 2, "copy length differs"); True(AudioTracks(copy) == 1, "copy has no sound");
        if (Environment.GetEnvironmentVariable("MONOSHARE_KEEP") == null) File.Delete(copy);
    });
}
Console.WriteLine(failed == 0 ? "All tests passed." : $"{failed} test(s) failed.");
return failed == 0 ? 0 : 1;

static int AudioTracks(string file)
{
    Mf.MFStartup(Mf.MfVersion, Mf.StartupLite);
    try { Mf.Check(Mf.MFCreateSourceReaderFromURL(file, 0, out var reader), "open"); try { return Mf.AudioStreams(reader).Count; } finally { Mf.Release(ref reader); } }
    finally { Mf.MFShutdown(); }
}
static class Mp4FastStartAccess { public static bool Apply(string i, string o) => Mp4FastStart.Apply(i, o); }
