using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Zlink;

/// <summary>
/// The phone camera as a webcam. Runs scrcpy's server with video_source=camera (Android 12+), passes the
/// H.264 packets to the page, and can install the "Zlink Camera" device that other Windows apps see.
/// </summary>
public sealed class WebcamService
{
    const string Jar = "/data/local/tmp/zlink-camera.jar";
    const string Launcher = "/data/local/tmp/zlink-launcher.jar";
    static string ScrcpyDir => Path.Combine(AppContext.BaseDirectory, "scrcpy");

    public event Action<object>? Message;
    readonly Scrcpy _scrcpy;
    CancellationTokenSource? _cts;
    Process? _server;
    NetworkStream? _control;
    double _zoom = 1;       // what the phone is set to now, so a reconnect can restore it
    bool _torch;
    public bool Running => _cts != null;

    public WebcamService(Scrcpy scrcpy) => _scrcpy = scrcpy;

    static string Serial(string s) => Regex.IsMatch(s, @"^[A-Za-z0-9_.:\-]+$") ? s : throw new ArgumentException("Invalid device");

    static async Task<string> Version()
    {
        var psi = new ProcessStartInfo(Path.Combine(ScrcpyDir, "scrcpy.exe"), "--version")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = ScrcpyDir };
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync();
        var m = Regex.Match(text, @"^scrcpy (\S+)");
        return m.Success ? m.Groups[1].Value : throw new InvalidOperationException("Could not read the scrcpy version.");
    }

    async Task Push(string serial)
    {
        await _scrcpy.Adb("start-server");
        foreach (var (local, remote) in new[] { (Path.Combine(ScrcpyDir, "scrcpy-server"), Jar), (Path.Combine(AppContext.BaseDirectory, "helper", "zlink-launcher.jar"), Launcher) })
        {
            var r = await Scrcpy.RunAdb(new[] { "-s", serial, "push", local, remote }, 30);
            if (r.Code != 0) throw new IOException("Could not copy the camera helper to the phone. " + r.Output);
        }
    }

    /// <summary>Lists the phone's cameras and says whether it can be used as a webcam.</summary>
    public async Task Info(string serial)
    {
        try
        {
            Serial(serial);
            if (!Running) await RestoreBrightness(serial);
            var sdk = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "getprop", "ro.build.version.sdk" }, 10);
            if (int.TryParse(sdk.Output.Trim(), out var level) && level < 31)
            {
                Message?.Invoke(new { type = "camInfo", serial, cameras = Array.Empty<object>(), error = "The webcam needs Android 12 or newer on the phone." });
                return;
            }
            await Push(serial);
            var list = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", $"CLASSPATH={Jar} app_process / com.genymobile.scrcpy.Server {await Version()} log_level=info cleanup=false list_cameras=true" }, 20);
            var cameras = new List<object>();
            foreach (var line in list.Output.Split('\n'))
            {
                var m = Regex.Match(line, @"--camera-id=(\S+)\s+\((\w+), (\d+)x(\d+)");
                if (!m.Success) continue;
                var z = Regex.Match(line, @"zoom-range=\W*([\d.]+)[^\d]+([\d.]+)");
                double Num(string s, double d) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;
                cameras.Add(new
                {
                    id = m.Groups[1].Value,
                    facing = m.Groups[2].Value,
                    mp = Math.Round(Num(m.Groups[3].Value, 0) * Num(m.Groups[4].Value, 0) / 1e6),
                    zoomMin = z.Success ? Num(z.Groups[1].Value, 1) : 1,
                    zoomMax = z.Success ? Num(z.Groups[2].Value, 8) : 8
                });
            }
            Message?.Invoke(new { type = "camInfo", serial, cameras, error = cameras.Count == 0 ? "No camera was reported by the phone." : null });
        }
        catch (Exception ex) { Message?.Invoke(new { type = "camInfo", serial, cameras = Array.Empty<object>(), error = ex.Message }); }
    }

    public void Start(string serial, JsonElement o)
    {
        Stop();
        Serial(serial);
        string camera = o.TryGetProperty("camera", out var c) ? c.GetString() ?? "" : "";
        if (!Regex.IsMatch(camera, @"^[A-Za-z0-9_\-]*$")) camera = "";
        int size = o.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv) && hv >= 1080 ? 1920 : 1280;
        int fps = o.TryGetProperty("fps", out var f) && f.TryGetInt32(out var fv) && fv >= 60 ? 60 : 30;
        double zoom = o.TryGetProperty("zoom", out var z) && z.TryGetDouble(out var zv) ? Math.Clamp(zv, 0.1, 100) : 1;
        bool torch = o.TryGetProperty("torch", out var t) && t.ValueKind == JsonValueKind.True;

        _zoom = zoom;
        _torch = torch;
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => Stream(serial, camera, size, fps, cts));
    }

    // ---------- Samsung adaptive brightness ----------
    // Phones without a light sensor (Galaxy A31 and others) measure the light with the front camera every few
    // seconds, and Android takes the webcam away each time. So automatic brightness is off while the webcam runs.

    const string LightApp = "com.samsung.adaptivebrightnessgo";
    static readonly SemaphoreSlim Brightness = new(1, 1);

    // which phones still need it switched back on; kept on disk in case Zlink closes or the cable is pulled first
    static string PausedFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zlink", "brightness-paused.txt");
    static HashSet<string> Paused() => File.Exists(PausedFile) ? File.ReadAllLines(PausedFile).ToHashSet() : new();
    static void SavePaused(HashSet<string> serials)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PausedFile)!);
        File.WriteAllLines(PausedFile, serials);
    }

    static Task<(int Code, string Output)> Ask(string serial, string command) =>
        Scrcpy.RunAdb(new[] { "-s", serial, "shell", command }, 8);

    async Task PauseBrightness(string serial, List<string> log)
    {
        await Brightness.WaitAsync();
        try
        {
            if (!(await Ask(serial, "pm path " + LightApp)).Output.Contains("package:")) return;
            if ((await Ask(serial, "settings get system screen_brightness_mode")).Output.Trim() != "1") return;
            var paused = Paused();
            paused.Add(serial);
            SavePaused(paused);     // written first, so it is restored even if the next step is interrupted
            await Ask(serial, "settings put system screen_brightness_mode 0");
            lock (log) log.Add("Paused adaptive brightness while the webcam is on.");
            Message?.Invoke(new { type = "toast", text = "Adaptive brightness is paused on the phone while the webcam is on." });
        }
        catch (Exception ex) { lock (log) log.Add("Could not pause adaptive brightness: " + ex.Message); }
        finally { Brightness.Release(); }
    }

    /// <summary>Switches automatic brightness back on for a phone where the webcam paused it.</summary>
    public async Task RestoreBrightness(string? serial = null)
    {
        await Brightness.WaitAsync();
        try
        {
            var paused = Paused();
            foreach (var s in paused.Where(s => serial == null || s == serial).ToList())
                if ((await Ask(s, "settings put system screen_brightness_mode 1")).Code == 0) paused.Remove(s);
            SavePaused(paused);
        }
        catch (Exception) { }   // the phone is gone; it is tried again the next time it is used
        finally { Brightness.Release(); }
    }

    // Some phones refuse a size or frame rate they advertise, so each try asks for less than the one before.
    sealed record Attempt(int Size, int Fps, string Camera, bool Extras);

    static IEnumerable<Attempt> Attempts(string camera, int size, int fps) => new[]
    {
        new Attempt(size, fps, camera, true),
        new Attempt(1280, 30, camera, true),
        new Attempt(1280, 0, camera, false),
        new Attempt(640, 0, camera, false),
    }.Distinct();

    async Task Stream(string serial, string camera, int size, int fps, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        string? error = null;
        var log = new List<string>();
        try
        {
            Message?.Invoke(new { type = "camState", state = "starting" });
            await Push(serial);
            await PauseBrightness(serial, log);
            var version = await Version();
            foreach (var attempt in Attempts(camera, size, fps))
            {
                lock (log) log.Add($"--- try: max_size={attempt.Size} fps={attempt.Fps} camera={attempt.Camera}");
                var (live, failure) = await Session(serial, version, attempt, log, ct);
                error = failure;
                // once pictures have arrived the settings work, so from here the same ones are used to reconnect
                if (live) error = await Reconnect(serial, version, attempt, failure, log, ct);
                if (live || failure == null || ct.IsCancellationRequested) break;
                await Task.Delay(700, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) error = ex.Message; }
        finally
        {
            if (error != null) { SaveLog(log); error = error.TrimEnd('.') + ". Details are in Documents\\Zlink\\webcam-log.txt."; }
            if (_cts == cts) { _cts = null; _control = null; _server = null; }
            // a restart replaces the session, so only report the end of the current one
            if (_cts == null)
            {
                await RestoreBrightness(serial);
                if (_cts == null) Message?.Invoke(new { type = "camState", state = "stopped", error });
            }
        }
    }

    /// <summary>
    /// Android gives the camera to anything that outranks the helper (face unlock, the Camera app), which ends
    /// the stream. Take it back as soon as it is free. Returns an error only when that stops working.
    /// </summary>
    async Task<string?> Reconnect(string serial, string version, Attempt attempt, string? failure, List<string> log, CancellationToken ct)
    {
        var drops = new Queue<DateTime>();
        int misses = 0;
        while (failure != null && !ct.IsCancellationRequested)
        {
            var taker = await TakenBy(serial, log, ct);
            SaveLog(log);
            var light = taker == LightApp;
            var who = taker == null ? "Another app" : light ? "Adaptive brightness" : taker.Contains("face", StringComparison.OrdinalIgnoreCase) ? "Face unlock" : taker;
            drops.Enqueue(DateTime.UtcNow);
            while (drops.Peek() < DateTime.UtcNow.AddMinutes(-2)) drops.Dequeue();
            if (drops.Count > 15 || misses >= 12)
                return light ? "Adaptive brightness keeps taking the camera. Turn it off in the phone's display settings."
                    : who + " keeps taking the camera. Close the phone's camera apps, and turn off features that use the camera.";
            if (light) await PauseBrightness(serial, log);     // it was switched back on while the webcam ran

            Message?.Invoke(new { type = "camState", state = "starting", note = who + " took the camera. Getting it back…" });
            await Task.Delay(2000, ct);
            var (live, next) = await Session(serial, version, attempt, log, ct);
            failure = next;
            misses = live ? 0 : misses + 1;
        }
        return null;
    }

    /// <summary>The app the phone's camera service says it evicted us for, or null if it does not say.</summary>
    static async Task<string?> TakenBy(string serial, List<string> log, CancellationToken ct)
    {
        var r = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "dumpsys", "media.camera" }, 10, ct);
        var events = r.Output.Split('\n').Where(l => Regex.IsMatch(l, "EVICT|Evicted by|CONNECT|DIED|REJECT")).Take(12).Select(l => l.TrimEnd());
        lock (log) { log.Add("--- phone camera events (newest first)"); log.AddRange(events); }
        var m = Regex.Match(r.Output, @"EVICT device \S+ client held by package com\.android\.shell[^\n]*\n[^\n]*Evicted by device \S+ client for package (\S+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>One run of the server. Returns whether any picture arrived, and why it ended (null if it was stopped here).</summary>
    async Task<(bool Live, string? Error)> Session(string serial, string version, Attempt a, List<string> log, CancellationToken ct)
    {
        TcpClient? video = null, control = null;
        Process? server = null;
        string? forward = null;
        bool live = false;
        int first;
        lock (log) first = log.Count;
        try
        {
            var scid = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x8");
            var f = await Scrcpy.RunAdb(new[] { "-s", serial, "forward", "tcp:0", "localabstract:scrcpy_" + scid }, 10, ct);
            if (f.Code != 0 || !int.TryParse(f.Output.Trim(), out var port)) throw new IOException("Could not open a connection to the phone. " + f.Output);
            forward = "tcp:" + port;

            var options = $"{version} scid={scid} log_level=info " +
                "tunnel_forward=true video_source=camera audio=false control=true cleanup=false clipboard_autosync=false " +
                "send_device_meta=false send_stream_meta=false send_frame_meta=true send_dummy_byte=true " +
                $"camera_ar=16:9 max_size={a.Size} video_bit_rate={(a.Size > 1280 ? 12000000 : 8000000)}" +
                (a.Fps > 0 ? " camera_fps=" + a.Fps : "") +
                (a.Extras && Math.Abs(_zoom - 1) > 0.001 ? " camera_zoom=" + _zoom.ToString("0.###", CultureInfo.InvariantCulture) : "") +
                (a.Extras && _torch ? " camera_torch=true" : "") +
                (a.Camera.Length > 0 ? " camera_id=" + a.Camera : "");
            // the options go in a variable: a long command line crashes the encoder on some Samsung phones (see ZlinkCam.java)
            var command = $"CLASSPATH={Jar}:{Launcher} ZL_ARGS='{options}' app_process / ZlinkCam";

            var psi = new ProcessStartInfo(Scrcpy.AdbExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-s", serial, "shell", command }) psi.ArgumentList.Add(arg);
            server = _server = Process.Start(psi)!;
            void Log(object _, DataReceivedEventArgs e)
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                // a lost camera reports every dropped frame, which would bury the rest
                if (!e.Data.Contains("Camera capture failed")) lock (log) if (log.Count < 600) log.Add(e.Data);
                Message?.Invoke(new { type = "log", text = e.Data });
            }
            server.OutputDataReceived += Log; server.ErrorDataReceived += Log;
            server.BeginOutputReadLine(); server.BeginErrorReadLine();

            // adb accepts the connection before the server listens, so wait for the first byte
            var one = new byte[1];
            for (int i = 0; i < 80 && video == null; i++)
            {
                if (server.HasExited) break;
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync("127.0.0.1", port, ct);
                    if (await client.GetStream().ReadAsync(one, ct) == 1) video = client;
                }
                catch (IOException) { }
                catch (SocketException) { }
                if (video == null) { client.Dispose(); await Task.Delay(100, ct); }
            }
            if (video == null) throw new IOException("The camera did not start.");
            control = new TcpClient();
            await control.ConnectAsync("127.0.0.1", port, ct);
            _control = control.GetStream();

            var stream = video.GetStream();
            var header = new byte[12];
            while (!ct.IsCancellationRequested)
            {
                // a camera that opens but never delivers a picture counts as a failed try
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (!live) wait.CancelAfter(TimeSpan.FromSeconds(8));
                await stream.ReadExactlyAsync(header, wait.Token);
                ulong flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(header);
                int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                if (length <= 0 || length > 16 * 1024 * 1024) throw new IOException("Bad camera data.");
                var data = new byte[length];
                await stream.ReadExactlyAsync(data, wait.Token);
                bool config = (flags & (1UL << 62)) != 0;
                if (!live && !config) { live = true; Message?.Invoke(new { type = "camState", state = "live" }); }
                Message?.Invoke(new
                {
                    type = "camPacket",
                    config,
                    key = (flags & (1UL << 61)) != 0,
                    pts = (long)(flags & ((1UL << 61) - 1)),
                    data = Convert.ToBase64String(data)
                });
            }
            return (live, null);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return (live, null);
            // the stream closes before the phone's own message has been read, so let the output finish first
            if (server != null)
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await server.WaitForExitAsync(limit.Token);
                }
                catch (OperationCanceledException) { }
            string? reason;
            lock (log) reason = Reason(log.Skip(first).ToList());
            var plain = ex is EndOfStreamException ? "The camera stopped without saying why."
                : ex is OperationCanceledException ? "The camera opened but sent no picture." : ex.Message;
            return (live, (reason ?? plain) + " Unlock the phone and close its camera apps, then try again.");
        }
        finally
        {
            video?.Dispose();
            control?.Dispose();
            _control = null;
            try { if (server is { HasExited: false }) server.Kill(true); } catch { }
            if (forward != null) try { await Scrcpy.RunAdb(new[] { "-s", serial, "forward", "--remove", forward }, 5); } catch { }
        }
    }

    /// <summary>The phone's first error line, with the Java exception under it when there is one.</summary>
    static string? Reason(List<string> lines)
    {
        int i = lines.FindIndex(l => l.Contains("ERROR") || l.Contains("Exception"));
        if (i < 0) return null;
        var text = Regex.Replace(lines[i], @"^\[server\]\s*ERROR:\s*", "").Trim();
        var cause = lines.Skip(i + 1).Take(4).FirstOrDefault(l => l.Contains("Exception") && !l.TrimStart().StartsWith("at "));
        if (cause != null) text += " (" + cause.Trim() + ")";
        return (text.Length > 220 ? text[..220] + "…" : text).TrimEnd('.') + ".";
    }

    static void SaveLog(List<string> log)
    {
        try { lock (log) Save(Environment.SpecialFolder.MyDocuments, "webcam-log.txt", System.Text.Encoding.UTF8.GetBytes(string.Join("\n", log)), false); }
        catch (Exception) { }
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        _control = null;
        cts?.Cancel();
        try { if (_server is { HasExited: false }) _server.Kill(true); } catch { }
    }

    // scrcpy control messages: 18 torch (+ on/off), 19 zoom in, 20 zoom out
    void Control(params byte[] message)
    {
        try { _control?.Write(message); } catch (IOException) { } catch (ObjectDisposedException) { }
    }
    public void Zoom(bool closer)
    {
        _zoom *= closer ? 1 + 1 / 16.0 : 1 / (1 + 1 / 16.0);
        Control(closer ? (byte)19 : (byte)20);
    }
    public void Torch(bool on)
    {
        _torch = on;
        Control(18, on ? (byte)1 : (byte)0);
    }

    // ---------- saving ----------

    public static string Save(Environment.SpecialFolder root, string name, byte[] data, bool append)
    {
        var dir = Path.Combine(Environment.GetFolderPath(root), "Zlink");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using var f = new FileStream(path, append ? FileMode.Append : FileMode.Create);
        f.Write(data);
        return path;
    }
}
