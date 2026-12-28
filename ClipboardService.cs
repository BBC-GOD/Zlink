using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Zlink;

/// <summary>
/// Text clipboard sync with the phone. Runs scrcpy's server with only its control channel (no video, no sound,
/// so it costs next to nothing): the phone sends its clipboard whenever it changes, and we can set it.
/// </summary>
public sealed class ClipboardService
{
    const string Jar = "/data/local/tmp/zlink-clip.jar";
    const string Launcher = "/data/local/tmp/zlink-launcher.jar";
    const int MaxBytes = 256 * 1024 - 20;   // scrcpy's limit for one message

    readonly Scrcpy _scrcpy;
    readonly object _gate = new();
    CancellationTokenSource? _cts;
    NetworkStream? _stream;

    public event Action<string>? PhoneText;
    public event Action<bool, string?>? State;     // connected, problem
    public string? Serial { get; private set; }

    public ClipboardService(Scrcpy scrcpy) => _scrcpy = scrcpy;

    public void Start(string serial)
    {
        if (!Regex.IsMatch(serial, @"^[A-Za-z0-9_.:\-]+$")) throw new ArgumentException("Invalid device");
        lock (_gate)
        {
            if (_cts != null && Serial == serial) { State?.Invoke(_stream != null, null); return; }
            _cts?.Cancel();
            _stream = null;
            Serial = serial;
            var cts = _cts = new CancellationTokenSource();
            _ = Task.Run(() => Loop(serial, cts.Token));
        }
    }

    public void Stop()
    {
        lock (_gate) { _cts?.Cancel(); _cts = null; _stream = null; Serial = null; }
        State?.Invoke(false, null);
    }

    async Task Loop(string serial, CancellationToken ct)
    {
        int wait = 2;
        while (!ct.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try { await Session(serial, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { if (!ct.IsCancellationRequested) State?.Invoke(false, ex.Message); }
            wait = DateTime.UtcNow - started > TimeSpan.FromMinutes(1) ? 2 : Math.Min(wait * 2, 30);
            try { await Task.Delay(TimeSpan.FromSeconds(wait), ct); } catch (OperationCanceledException) { return; }
        }
    }

    async Task Session(string serial, CancellationToken ct)
    {
        await _scrcpy.Adb("start-server");
        var dir = Path.Combine(AppContext.BaseDirectory, "scrcpy");
        foreach (var (local, remote) in new[] { (Path.Combine(dir, "scrcpy-server"), Jar), (Path.Combine(AppContext.BaseDirectory, "helper", "zlink-launcher.jar"), Launcher) })
        {
            var push = await Scrcpy.RunAdb(new[] { "-s", serial, "push", local, remote }, 30, ct);
            if (push.Code != 0) throw new IOException("Could not copy the clipboard helper to the phone.");
        }
        var scid = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x8");
        var f = await Scrcpy.RunAdb(new[] { "-s", serial, "forward", "tcp:0", "localabstract:scrcpy_" + scid }, 10, ct);
        if (f.Code != 0 || !int.TryParse(f.Output.Trim(), out var port)) throw new IOException("Could not open a connection to the phone.");

        Process? server = null;
        TcpClient? socket = null;
        try
        {
            var options = $"{await Version(ct)} scid={scid} log_level=warn video=false audio=false control=true tunnel_forward=true " +
                "cleanup=false power_on=false send_device_meta=false send_dummy_byte=true";
            var psi = new ProcessStartInfo(Scrcpy.AdbExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-s", serial, "shell", $"CLASSPATH={Jar}:{Launcher} ZL_ARGS='{options}' app_process / ZlinkCam" }) psi.ArgumentList.Add(a);
            server = Process.Start(psi)!;
            server.OutputDataReceived += (_, _) => { }; server.ErrorDataReceived += (_, _) => { };
            server.BeginOutputReadLine(); server.BeginErrorReadLine();

            // adb accepts the connection before the server listens, so wait for the first byte
            var one = new byte[1];
            for (int i = 0; i < 80 && socket == null && !server.HasExited; i++)
            {
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync("127.0.0.1", port, ct);
                    if (await client.GetStream().ReadAsync(one, ct) == 1) socket = client;
                }
                catch (IOException) { }
                catch (SocketException) { }
                if (socket == null) { client.Dispose(); await Task.Delay(100, ct); }
            }
            if (socket == null) throw new IOException("The clipboard helper did not start on the phone.");

            var stream = socket.GetStream();
            lock (_gate) { ct.ThrowIfCancellationRequested(); _stream = stream; }
            State?.Invoke(true, null);

            var head = new byte[8];
            while (true)
            {
                await stream.ReadExactlyAsync(head.AsMemory(0, 1), ct);
                switch (head[0])
                {
                    case 0:     // the phone's clipboard changed
                        await stream.ReadExactlyAsync(head.AsMemory(0, 4), ct);
                        int length = BinaryPrimitives.ReadInt32BigEndian(head);
                        if (length < 0 || length > 1 << 20) throw new IOException("Bad clipboard data.");
                        var text = new byte[length];
                        await stream.ReadExactlyAsync(text, ct);
                        if (length > 0) PhoneText?.Invoke(Encoding.UTF8.GetString(text));
                        break;
                    case 1:     // acknowledgement
                        await stream.ReadExactlyAsync(head.AsMemory(0, 8), ct);
                        break;
                    default: throw new IOException("Unexpected message from the phone.");
                }
            }
        }
        catch (EndOfStreamException) { throw new IOException("The phone closed the clipboard connection. Reconnecting…"); }
        finally
        {
            lock (_gate) { if (!ct.IsCancellationRequested) _stream = null; }
            socket?.Dispose();
            try { if (server is { HasExited: false }) server.Kill(true); } catch { }
            try { await Scrcpy.RunAdb(new[] { "-s", serial, "forward", "--remove", "tcp:" + port }, 5); } catch { }
        }
    }

    static async Task<string> Version(CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "scrcpy", "scrcpy.exe"), "--version")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        var m = Regex.Match(await p.StandardOutput.ReadToEndAsync(ct), @"^scrcpy (\S+)");
        return m.Success ? m.Groups[1].Value : throw new InvalidOperationException("Could not read the scrcpy version.");
    }

    bool Write(byte[] message)
    {
        lock (_gate)
        {
            if (_stream == null) return false;
            try { _stream.Write(message); return true; }
            catch (IOException) { return false; }
            catch (ObjectDisposedException) { return false; }
        }
    }

    /// <summary>Puts text on the phone's clipboard. False if not connected or the text is too long.</summary>
    public bool Send(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length == 0 || bytes.Length > MaxBytes) return false;
        var m = new byte[14 + bytes.Length];    // type, sequence (0 = no reply), paste flag, length, text
        m[0] = 9;
        BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(10), bytes.Length);
        bytes.CopyTo(m, 14);
        return Write(m);
    }

    /// <summary>Asks for whatever is on the phone's clipboard now; it arrives through PhoneText.</summary>
    public bool Request() => Write(new byte[] { 8, 0 });
}
