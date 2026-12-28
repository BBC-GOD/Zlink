using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Zlink;

/// <summary>Measurements for the network monitor. Nothing runs unless the page asks.</summary>
public sealed class NetworkService
{
    static string Ser(string s) => Regex.IsMatch(s, @"^[A-Za-z0-9_.:\-]+$") ? s : throw new ArgumentException("Invalid device");

    static async Task<string> Shell(string serial, string command, int timeout = 10) =>
        (await Scrcpy.RunAdb(new[] { "-s", serial, "shell", command }, timeout)).Output;

    static double Number(string text, string pattern, double fallback = double.NaN)
    {
        var m = Regex.Match(text, pattern);
        return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
    static double? Maybe(double v) => double.IsNaN(v) ? null : v;

    /// <summary>The phone's traffic counters, and its Wi-Fi link when asked (that part is slower).</summary>
    public async Task<object> Sample(string serial, bool wifi)
    {
        Ser(serial);
        var output = await Shell(serial, "cat /proc/net/dev" + (wifi ? "; dumpsys wifi | grep -m1 'mWifiInfo'" : ""));
        long rx = 0, tx = 0, mrx = 0, mtx = 0;
        foreach (Match m in Regex.Matches(output, @"^\s*((?:wlan|rmnet_data|ccmni)\d*):\s*(\d+)(?:\s+\d+){7}\s+(\d+)", RegexOptions.Multiline))
        {
            long r = long.Parse(m.Groups[2].Value), t = long.Parse(m.Groups[3].Value);
            if (m.Groups[1].Value.StartsWith("wlan")) { rx += r; tx += t; } else { mrx += r; mtx += t; }
        }
        object? link = null;
        if (wifi)
        {
            var line = output.Split('\n').FirstOrDefault(l => l.Contains("mWifiInfo")) ?? "";
            var rssi = Number(line, @"RSSI: (-?\d+)");
            if (rssi > -127)
                link = new
                {
                    ssid = Regex.Match(line, "SSID: \"?([^\",]*)\"?,").Groups[1].Value,
                    rssi = (int)rssi,
                    speed = Maybe(Number(line, @"Link speed: (\d+)")),
                    mhz = Maybe(Number(line, @"Frequency: (\d+)"))
                };
        }
        return new { type = "netSample", serial, ok = output.Contains(':'), time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rx, tx, mrx, mtx, wifiAsked = wifi, wifi = link };
    }

    /// <summary>Packet loss: phone to router, phone to the internet and, on wireless, this PC to the phone.</summary>
    public async Task<object> Diagnose(string serial)
    {
        Ser(serial);
        var route = await Shell(serial, "ip route get 8.8.8.8");
        var gateway = Regex.Match(route, @"via (\d+\.\d+\.\d+\.\d+)").Groups[1].Value;
        var tests = new List<object>();
        foreach (var (name, host) in new[] { ("Phone to router", gateway), ("Phone to internet (8.8.8.8)", "8.8.8.8") })
        {
            if (host.Length == 0) continue;
            var o = await Shell(serial, "ping -c 10 -i 0.2 -W 1 " + host, 25);
            tests.Add(new { name, loss = Maybe(Number(o, @"([\d.]+)% packet loss")), ms = Maybe(Number(o, @"= [\d.]+/([\d.]+)/")) });
        }
        var address = serial.Contains(':') ? serial[..serial.LastIndexOf(':')] : "";
        if (IPAddress.TryParse(address, out var ip))
        {
            using var ping = new Ping();
            int lost = 0; long total = 0;
            for (int i = 0; i < 10; i++)
            {
                try { var r = await ping.SendPingAsync(ip, 1000); if (r.Status == IPStatus.Success) total += r.RoundtripTime; else lost++; }
                catch (PingException) { lost++; }
                await Task.Delay(100);
            }
            tests.Add(new { name = "This PC to phone", loss = (double?)(lost * 10), ms = lost < 10 ? (double?)Math.Round((double)total / (10 - lost), 1) : null });
        }
        return new { type = "netDiag", serial, tests };
    }

    /// <summary>Times a copy each way over the current connection.</summary>
    public async Task<object> Speed(string serial)
    {
        Ser(serial);
        const int Size = 24 * 1024 * 1024;
        var name = "zlink-speed-" + Guid.NewGuid().ToString("N") + ".bin";
        var local = Path.Combine(Path.GetTempPath(), name);
        var remote = "/data/local/tmp/" + name;
        try
        {
            await File.WriteAllBytesAsync(local, RandomNumberGenerator.GetBytes(Size));    // random, so nothing can compress it
            async Task<double> Time(string verb, string from, string to)
            {
                var sw = Stopwatch.StartNew();
                var r = await Scrcpy.RunAdb(new[] { "-s", serial, verb, from, to }, 90);
                if (r.Code != 0) throw new IOException("The test copy failed.");
                return Math.Round(Size / 1048576.0 / sw.Elapsed.TotalSeconds, 1);
            }
            var up = await Time("push", local, remote);
            var down = await Time("pull", remote, local);
            return new { type = "netSpeed", serial, toPhone = (double?)up, toPc = (double?)down, error = (string?)null };
        }
        catch (Exception ex) { return new { type = "netSpeed", serial, toPhone = (double?)null, toPc = (double?)null, error = (string?)ex.Message }; }
        finally
        {
            try { File.Delete(local); } catch (IOException) { }
            await Shell(serial, "rm -f " + remote);
        }
    }
}
