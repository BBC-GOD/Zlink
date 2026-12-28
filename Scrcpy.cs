using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zlink;

/// <summary>Thin wrapper around adb.exe and scrcpy.exe (bundled in the scrcpy folder).</summary>
public sealed class Scrcpy
{
    static string Dir => Path.Combine(AppContext.BaseDirectory, "scrcpy");
    static string AdbPath => Path.Combine(Dir, "adb.exe");
    static string ScrcpyPath => Path.Combine(Dir, "scrcpy.exe");
    public static string AdbExe => AdbPath;
    public static bool Installed => File.Exists(AdbPath) && File.Exists(ScrcpyPath);

    public event Action<string>? Log;
    public event Action<string, bool>? Running;

    readonly Dictionary<string, Process> _procs = new();

    // Only letters, digits and a few separators may reach the command line.
    static string Safe(string s)
    {
        if (!Regex.IsMatch(s, @"^[A-Za-z0-9_.:\-]+$")) throw new ArgumentException("Invalid value: " + s);
        return s;
    }

    /// <summary>Runs adb through cmd with output redirected to a file, so the adb daemon can never hold a pipe open.</summary>
    public async Task<string> Adb(string args)
    {
        if (!Installed) throw new FileNotFoundException("The scrcpy folder is missing. Run BUILD-WINDOWS.bat again.");
        var tmp = Path.Combine(Path.GetTempPath(), $"phonelink-{Guid.NewGuid():N}.txt");
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{AdbPath}\" {args} > \"{tmp}\" 2>&1\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Dir
        };
        using var p = Process.Start(psi)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        try { return File.Exists(tmp) ? (await File.ReadAllTextAsync(tmp)).Trim() : ""; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Runs adb directly with an argument list (no shell quoting). Call Adb("start-server") first so no daemon is spawned here.</summary>
    public static async Task<(int Code, string Output)> RunAdb(IEnumerable<string> args, int timeoutSec, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(AdbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Dir
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return (-1, "timeout");
        }
        return (p.ExitCode, (await o) + (await e));
    }

    /// <summary>Like RunAdb but returns raw stdout bytes (for exec-out screencap and similar).</summary>
    public static async Task<(int Code, byte[] Data)> RunAdbBytes(IEnumerable<string> args, int timeoutSec, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(AdbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Dir
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var ms = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
        _ = p.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        try { await p.WaitForExitAsync(cts.Token); await copy; }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return (-1, Array.Empty<byte>());
        }
        return (p.ExitCode, ms.ToArray());
    }

    public async Task<List<object>> Devices()
    {
        var output = await Adb("devices -l");
        var list = new List<object>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of") || line.StartsWith("*")) continue;
            var parts = Regex.Split(line, @"\s+");
            if (parts.Length < 2) continue;
            var model = parts.FirstOrDefault(x => x.StartsWith("model:"))?[6..].Replace('_', ' ') ?? parts[0];
            list.Add(new { serial = parts[0], state = parts[1], model, wireless = parts[0].Contains(':') });
        }
        return list;
    }

    public Task<string> Pair(string addr, string code) =>
        Adb($"pair {Safe(addr)} {Safe(code)}");

    public Task<string> Connect(string addr) =>
        Adb($"connect {Safe(addr)}");

    /// <summary>Switches a USB phone to wireless debugging on port 5555 and connects to it.</summary>
    public async Task<string> GoWireless(string serial)
    {
        Safe(serial);
        var route = await Adb($"-s {serial} shell ip route");
        var m = Regex.Match(route, @"dev wlan\d+.*?src (\d+\.\d+\.\d+\.\d+)");
        if (!m.Success) m = Regex.Match(route, @"src (\d+\.\d+\.\d+\.\d+)");
        if (!m.Success) return "Could not read the phone's Wi-Fi address. Connect the phone to Wi-Fi and try again.";
        await Adb($"-s {serial} tcpip 5555");
        await Task.Delay(1500);
        return await Adb($"connect {m.Groups[1].Value}:5555");
    }

    public bool IsRunning(string serial)
    {
        lock (_procs) return _procs.TryGetValue(serial, out var p) && !p.HasExited;
    }

    public void Start(string serial, JsonElement o, string? app = null, string? title = null)
    {
        Stop(serial);
        Safe(serial);

        bool B(string n, bool d) => o.TryGetProperty(n, out var v) ? v.ValueKind == JsonValueKind.True : d;
        int I(string n, int d) => o.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : d;
        string kb = o.TryGetProperty("keyboard", out var kv) ? kv.GetString() ?? "sdk" : "sdk";

        var psi = new ProcessStartInfo(ScrcpyPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Dir
        };
        psi.Environment["ADB"] = AdbPath;

        var name = string.IsNullOrWhiteSpace(title) ? "" : new string(title.Where(c => !char.IsControl(c) && c != '"').ToArray());
        var a = psi.ArgumentList;
        a.Add("-s"); a.Add(serial);
        a.Add("--window-title=" + (name.Length > 0 ? "Zlink - " + name : "Zlink"));
        if (!string.IsNullOrEmpty(app) && Regex.IsMatch(app, @"^[A-Za-z0-9_.]+$")) a.Add("--start-app=" + app);
        if (!B("audio", true)) a.Add("--no-audio");
        if (kb == "uhid") a.Add("--keyboard=uhid");
        var max = I("maxSize", 0);
        if (max > 0) { a.Add("-m"); a.Add(max.ToString()); }
        a.Add("-b"); a.Add(I("bitrate", 8) + "M");
        a.Add("--max-fps"); a.Add(I("fps", 60).ToString());
        if (B("stayAwake", true)) a.Add("--stay-awake");
        if (B("screenOff", false)) a.Add("--turn-screen-off");
        if (B("onTop", false)) a.Add("--always-on-top");
        if (B("fullscreen", false)) a.Add("-f");

        // low latency: small audio buffer, encoder low-latency hint, faster Windows renderer
        if (B("lowLatency", true))
        {
            a.Add("--audio-buffer=30");
            a.Add("--video-codec-options=low-latency=1");
            a.Add("--render-driver=direct3d");
            a.Add("--no-mipmaps");
        }

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data); };
        p.Exited += (_, _) =>
        {
            lock (_procs) { if (_procs.TryGetValue(serial, out var cur) && cur == p) _procs.Remove(serial); }
            Running?.Invoke(serial, false);
        };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (_procs) _procs[serial] = p;
        Running?.Invoke(serial, true);
    }

    public Process? Proc(string serial)
    {
        lock (_procs) return _procs.TryGetValue(serial, out var p) && !p.HasExited ? p : null;
    }

    public void Stop(string serial)
    {
        Process? p;
        lock (_procs) { _procs.TryGetValue(serial, out p); _procs.Remove(serial); }
        try { if (p is { HasExited: false }) p.Kill(true); } catch { }
    }

    public void StopAll()
    {
        string[] keys;
        lock (_procs) keys = _procs.Keys.ToArray();
        foreach (var k in keys) Stop(k);
    }

    public bool AnyRunning()
    {
        lock (_procs) return _procs.Values.Any(p => !p.HasExited);
    }

    static async Task<bool> ReadExact(Stream s, byte[] buf, int n)
    {
        int o = 0;
        while (o < n) { int r = await s.ReadAsync(buf.AsMemory(o, n - o)); if (r <= 0) return false; o += r; }
        return true;
    }

    /// <summary>Calls back the moment a phone is plugged in, unplugged or changes state, so no polling is needed.</summary>
    public void TrackDevices(Action changed)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    if (!Installed) { await Task.Delay(3000); continue; }
                    await Adb("start-server");
                    var psi = new ProcessStartInfo(AdbPath, "track-devices")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Dir
                    };
                    using var p = Process.Start(psi)!;
                    _ = p.StandardError.ReadToEndAsync();
                    var s = p.StandardOutput.BaseStream;
                    var hdr = new byte[4];
                    while (await ReadExact(s, hdr, 4))
                    {
                        int len = Convert.ToInt32(Encoding.ASCII.GetString(hdr), 16);
                        if (len > 0 && !await ReadExact(s, new byte[len], len)) break;
                        changed();
                    }
                    try { p.Kill(true); } catch { }
                }
                catch { }
                await Task.Delay(2000);
            }
        });
    }

    /// <summary>Serials of devices that are connected and authorised.</summary>
    public async Task<List<string>> ReadySerials()
    {
        var o = await Adb("devices");
        var list = new List<string>();
        foreach (var raw in o.Split('\n'))
        {
            var t = raw.Trim();
            if (t.Length == 0 || t.StartsWith("List of") || t.StartsWith("*")) continue;
            var parts = Regex.Split(t, @"\s+");
            if (parts.Length >= 2 && parts[1] == "device") list.Add(parts[0]);
        }
        return list;
    }
}
