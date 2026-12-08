using Microsoft.Win32;
namespace Monoshare;

// monoshare.exe                  registers the Explorer verb (one UAC prompt) and says how to use it
// monoshare.exe --share <file>   shares the file, or stops sharing it if it is already shared
// monoshare.exe --register       writes the Explorer verb (asks for administrator rights)
// monoshare.exe --unregister     removes the Explorer verb (asks for administrator rights)
internal static class Program
{
    const string VerbKey = @"Software\Classes\*\shell\monoshare";

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--register" or "--unregister"]) return Machine(args[0] == "--register") ? 0 : 1;
        string? path = args is ["--share", var p] ? p : null;
        if (args.Length > 0 && path == null) return 2;
        if (path != null && Host.SendToRunning(path)) return 0;

        // One resident process per user session owns the server and the tunnel. A process that loses the race
        // hands its path to the winner once the winner's window exists; a winner that is shutting down releases
        // the mutex only after its window is gone.
        using var mutex = new Mutex(false, @"Local\monoshare");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            try { if (mutex.WaitOne(200)) break; } catch (AbandonedMutexException) { break; }
            // Started without a file while monoshare runs: only fix the verb.
            if (path == null) { if (!Registered()) Machine(true); return 0; }
            if (path != null && Host.SendToRunning(path)) return 0;
            if (DateTime.UtcNow > deadline) return 1;
        }
        try
        {
            Host.Create();
            var sharer = new Sharer();
            Host.PathReceived = sharer.Toggle;
            if (path != null) sharer.Toggle(path);
            else
            {
                if (Registered() || Machine(true)) Host.Notify("MonoShare is ready", "Right-click any file, then Share with MonoShare.");
                else Host.Notify("MonoShare is not set up", "Windows needs administrator approval to add Share with MonoShare to the right-click menu. Start MonoShare again to retry.", error: true);
                sharer.ExitWhenIdle();
            }
            Host.Run();
            // Window first: a new invocation must not hand its path to a process that is already leaving.
            Host.Destroy();
            sharer.Dispose();
            return 0;
        }
        finally { mutex.ReleaseMutex(); }
    }

    // Classic verb for all users (HKLM). Windows 11's November 2026 context menu ignores the same verb under HKCU,
    // although the shell API still lists it. Same layout as verbs Explorer shows: no MultiSelectModel, unquoted Icon.
    // A multi-selection starts one share per file. A moved EXE: start it once without arguments to fix the verb.
    const string Label = "Share with MonoShare";
    static string Command => $"\"{Environment.ProcessPath}\" --share \"%1\"";
    static bool Registered()
    {
        using var verb = Registry.LocalMachine.OpenSubKey(VerbKey);
        using var command = verb?.OpenSubKey("command");
        return verb?.GetValue("") as string == Label && command?.GetValue("") as string == Command;
    }
    // Writes (or removes) the verb; without administrator rights it reruns itself elevated and waits. False when it failed or UAC was declined.
    static bool Machine(bool register)
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(VerbKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(VerbKey, false); // left over from 0.1.0's per-user verb
            if (!register) return true;
            using var verb = Registry.LocalMachine.CreateSubKey(VerbKey);
            verb.SetValue("", Label); verb.SetValue("Icon", $"{Environment.ProcessPath},0");
            using var command = verb.CreateSubKey("command");
            command.SetValue("", Command);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            try
            {
                using var elevated = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, register ? "--register" : "--unregister") { UseShellExecute = true, Verb = "runas" });
                elevated!.WaitForExit();
                return elevated.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception) { return false; } // UAC declined
        }
    }
}
