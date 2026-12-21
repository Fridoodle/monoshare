using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Monoshare;

// Cloudflare Quick Tunnel: an outbound connection only. No account, no port forwarding,
// works behind DS-Lite/CGNAT and keeps the home IP out of the shared link.
internal sealed class CloudflaredTunnel : IDisposable
{
    public const string Version = "2026.9.3";
    const string Sha256 = "f096265ec2fcbe9bb6e2d64268db167ced3fcbb83d894bdb9e2fcdb26f2ea7e2";
    const string Url = "https://github.com/cloudflare/cloudflared/releases/download/" + Version + "/cloudflared-windows-amd64.exe";
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);
    public static string ExePath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "monoshare", "tools", $"cloudflared-{Version}.exe");
    readonly Process process; readonly IntPtr job; readonly Queue<string> log = new(); bool disposed;
    public string PublicUrl { get; private set; } = "";
    public DateTime RegisteredAt { get; private set; }
    readonly CancellationTokenSource closed = new();
    public CancellationToken Closed => closed.Token;
    public bool HasExited => process.HasExited;
    public event EventHandler? Exited;

    CloudflaredTunnel(Process process, IntPtr job) { this.process = process; this.job = job; }

    public static async Task<CloudflaredTunnel> StartAsync(int port, Action<string>? progress, CancellationToken cancel, bool useTcp = false)
    {
        var exe = await EnsureBinaryAsync(progress, cancel);
        progress?.Invoke("Requesting link…");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in new[] { "tunnel", "--no-autoupdate", "--url", $"http://127.0.0.1:{port}" }) info.ArgumentList.Add(arg);
        if (useTcp) { info.ArgumentList.Add("--protocol"); info.ArgumentList.Add("http2"); }
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var job = KillOnCloseJob();
        var tunnel = new CloudflaredTunnel(process, job);
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = new Startup();
        async Task MissingUrlAsync()
        {
            // Allow stdout to catch up with stderr, without spending the entire startup
            // timeout on a connection that registered without a usable hostname.
            await Task.Delay(2000).ConfigureAwait(false);
            ready.TrySetException(new IOException("Cloudflare registered without a usable link."));
        }
        DataReceivedEventHandler onLine = (_, e) =>
        {
            if (e.Data is not { } line) return;
            lock (tunnel.log)
            {
                tunnel.log.Enqueue(line);
                while (tunnel.log.Count > 20) tunnel.log.Dequeue();
                if (ready.Task.IsCompleted) return;
                bool registered = startup.Registered;
                if (startup.Read(line) is { } url) ready.TrySetResult(url);
                else if (!registered && startup.Registered) _ = MissingUrlAsync();
            }
        };
        process.ErrorDataReceived += onLine; process.OutputDataReceived += onLine;
        process.Exited += (_, _) =>
        {
            tunnel.closed.Cancel();
            // Drain both redirected streams before classifying a fast exit (especially HTTP 429).
            try { process.WaitForExit(); } catch (InvalidOperationException) { return; }
            ready.TrySetException(tunnel.ExitReason());
            tunnel.Exited?.Invoke(tunnel, EventArgs.Empty);
        };
        try
        {
            process.Start();
            // If monoshare dies, Windows closes the job handle and ends the tunnel with it.
            if (job != IntPtr.Zero) AssignProcessToJobObject(job, process.Handle);
            process.BeginErrorReadLine(); process.BeginOutputReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel); timeout.CancelAfter(StartTimeout);
            try { tunnel.PublicUrl = await ready.Task.WaitAsync(timeout.Token); tunnel.RegisteredAt = DateTime.UtcNow; }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException("Cloudflare tunnel did not respond in time. " + tunnel.LastLog()); }
            return tunnel;
        }
        catch { tunnel.Dispose(); throw; }
    }
    string LastLog() { lock (log) return log.Count == 0 ? "" : "Last message: " + log.Last(); }
    internal sealed class Startup
    {
        string? url;
        bool registered;
        public bool Registered => registered;
        public string? Read(string line)
        {
            url ??= SharePolicy.FindQuickTunnelUrl(line);
            registered |= line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase);
            return registered ? url : null;
        }
    }

    Exception ExitReason()
    {
        bool limited; lock (log) limited = log.Any(l => l.Contains("429") || l.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase));
        return limited ? new InvalidOperationException("Too many links created from this connection. Wait a few minutes and try again.") : new IOException("cloudflared exited. " + LastLog());
    }
    public string[] RecentLog { get { lock (log) return log.ToArray(); } }

    // MonoClip's copy of the same pinned release saves the one-time download.
    static readonly string MonoClipCopy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonoClip", "tools", $"cloudflared-{Version}.exe");
    public static bool Installed => File.Exists(ExePath) || File.Exists(MonoClipCopy);
    static async Task<string> EnsureBinaryAsync(Action<string>? progress, CancellationToken cancel)
    {
        foreach (var known in new[] { ExePath, MonoClipCopy }) if (File.Exists(known) && await HashAsync(known, cancel) == Sha256) return known;
        Directory.CreateDirectory(Path.GetDirectoryName(ExePath)!);
        var partial = ExePath + ".part";
        try
        {
            progress?.Invoke("Downloading cloudflared (one time)…");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            using var download = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            download.CancelAfter(http.Timeout);
            cancel = download.Token;
            using (var response = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancel))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0, done = 0; int lastPercent = -1;
                await using var source = await response.Content.ReadAsStreamAsync(cancel); await using var file = File.Create(partial);
                var buffer = new byte[1 << 16];
                for (int n; (n = await source.ReadAsync(buffer, cancel)) > 0;)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), cancel); done += n;
                    int percent = total > 0 ? (int)(done * 100 / total) : -1; if (percent / 10 != lastPercent / 10) { lastPercent = percent; progress?.Invoke($"Downloading cloudflared (one time)… {percent}%"); }
                }
            }
            // Pinned official release: anything else is never executed.
            if (await HashAsync(partial, cancel) != Sha256) throw new InvalidDataException("cloudflared download has a wrong checksum and was discarded.");
            File.Move(partial, ExePath, true);
            return ExePath;
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
    static async Task<string> HashAsync(string path, CancellationToken cancel) { await using var s = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(s, cancel)).ToLowerInvariant(); }

    public void Dispose()
    {
        if (disposed) return; disposed = true; closed.Cancel();
        try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(3000); } } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        process.Dispose(); if (job != IntPtr.Zero) CloseHandle(job);
    }

    [StructLayout(LayoutKind.Sequential)] struct BasicLimit { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] struct ExtendedLimit { public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    const int ExtendedLimitInformation = 9; const uint KillOnJobClose = 0x2000;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    static IntPtr KillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null); if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimit { Basic = new() { LimitFlags = KillOnJobClose } };
        if (!SetInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimit>())) { CloseHandle(job); return IntPtr.Zero; }
        return job;
    }
}
