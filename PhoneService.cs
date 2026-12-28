using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Zlink;

public sealed record NotifItem(string Key, string Pkg, string Title, string Text);

/// <summary>Everything that talks to a phone through adb besides mirroring and files: info, controls, apps, SMS, notifications and calls.</summary>
public sealed class PhoneService
{
    readonly Scrcpy _adb;
    public PhoneService(Scrcpy adb) { _adb = adb; }

    public event Action<object>? Message;
    public string IconDir { get; set; } = Path.Combine(Path.GetTempPath(), "Zlink-cache", "icons");

    // ---- the on-phone helper: a tiny dex run through app_process as the shell user (nothing is installed, no root)
    const string RemoteJar = "/data/local/tmp/phonelink.jar";
    static string LocalJar => Path.Combine(AppContext.BaseDirectory, "helper", "phonelink.jar");
    static string HelperCmd(string args) => $"CLASSPATH={RemoteJar} app_process /system/bin com.phonelink.Helper {args}";
    readonly HashSet<string> _helperReady = new();
    readonly Dictionary<string, Process> _torch = new();

    async Task<bool> EnsureHelper(string serial)
    {
        lock (_helperReady) if (_helperReady.Contains(serial)) return true;
        if (!File.Exists(LocalJar)) return false;
        var size = new FileInfo(LocalJar).Length;
        var have = (await Shell(serial, $"stat -c %s {RemoteJar} 2>/dev/null", 8)).Trim();
        if (!(long.TryParse(have, out var n) && n == size))
        {
            await Shell(serial, $"rm -f {RemoteJar}", 8);
            var (code, _) = await Scrcpy.RunAdb(new[] { "-s", Ser(serial), "push", LocalJar, RemoteJar }, 60);
            if (code != 0) return false;
            await Shell(serial, $"chmod 444 {RemoteJar}", 8);
        }
        lock (_helperReady) _helperReady.Add(serial);
        return true;
    }

    static readonly Regex SafeSerial = new(@"^[A-Za-z0-9_.:\-]+$");
    static string Ser(string s) { if (!SafeSerial.IsMatch(s ?? "")) throw new ArgumentException("Invalid device"); return s!; }
    static string ShQ(string s) => "'" + s.Replace("'", "'\\''") + "'";

    async Task<string> Shell(string serial, string cmd, int timeout = 15)
    {
        var (_, o) = await Scrcpy.RunAdb(new[] { "-s", Ser(serial), "shell", cmd }, timeout);
        return o;
    }

    // ------------------------------------------------------------ information

    const string InfoScript =
        "echo '##P'; for k in ro.product.model ro.product.manufacturer ro.product.brand ro.build.version.release ro.build.version.sdk ro.build.version.security_patch ro.product.board ro.hardware ro.soc.manufacturer ro.soc.model ro.product.cpu.abi ro.build.display.id; do echo \"$k=$(getprop $k)\"; done; " +
        "echo '##B'; dumpsys battery; " +
        "echo '##M'; grep -E 'MemTotal|MemAvailable' /proc/meminfo; " +
        "echo '##D'; df -k /data | tail -n 1; " +
        "echo '##W'; wm size; wm density; " +
        "echo '##C'; grep -m1 -i '^hardware' /proc/cpuinfo; grep -c '^processor' /proc/cpuinfo; cat /sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq 2>/dev/null; cat /sys/devices/system/cpu/cpu7/cpufreq/cpuinfo_max_freq 2>/dev/null; " +
        "echo '##N'; ip -f inet addr show wlan0 2>/dev/null | grep inet; dumpsys wifi | grep -m1 'mWifiInfo'; " +
        "echo '##Z'; settings get global zen_mode; echo '##END'";

    static Dictionary<string, string> Sections(string o)
    {
        var d = new Dictionary<string, StringBuilder>();
        StringBuilder? cur = null;
        foreach (var raw in o.Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (l.StartsWith("##")) { cur = new StringBuilder(); d[l[2..]] = cur; continue; }
            cur?.AppendLine(l);
        }
        return d.ToDictionary(k => k.Key, v => v.Value.ToString());
    }

    static Dictionary<string, string> KV(string text, char sep)
    {
        var d = new Dictionary<string, string>();
        foreach (var raw in text.Split('\n'))
        {
            var i = raw.IndexOf(sep);
            if (i <= 0) continue;
            d[raw[..i].Trim()] = raw[(i + 1)..].Trim();
        }
        return d;
    }

    static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    static long L(string s) => long.TryParse(Regex.Match(s ?? "", @"-?\d+").Value, out var n) ? n : 0;

    public async Task<object> Snapshot(string serial)
    {
        var o = await Shell(serial, InfoScript, 25);
        var s = Sections(o);
        string Sec(string k) => s.TryGetValue(k, out var v) ? v : "";

        var p = KV(Sec("P"), '=');
        var b = KV(Sec("B"), ':');
        var mem = KV(Sec("M"), ':');

        // storage: Filesystem 1K-blocks Used Available Use% Mounted
        long total = 0, used = 0, free = 0;
        var df = Regex.Split(Sec("D").Trim(), @"\s+");
        if (df.Length >= 4) { total = L(df[1]) * 1024; used = L(df[2]) * 1024; free = L(df[3]) * 1024; }

        var wm = Sec("W");
        var size = Regex.Match(wm, @"(?:Override|Physical) size:\s*(\d+x\d+)");
        var overrideSize = Regex.Match(wm, @"Override size:\s*(\d+x\d+)");
        var dens = Regex.Match(wm, @"(?:Override|Physical) density:\s*(\d+)");

        var cl = Sec("C").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        string cpuName = cl.FirstOrDefault(x => x.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase)) is { } h ? h[(h.IndexOf(':') + 1)..].Trim() : "";
        long cores = cl.Select(x => x.All(char.IsDigit) ? L(x) : 0).FirstOrDefault(x => x > 0 && x <= 32);
        double maxKhz = cl.Where(x => x.All(char.IsDigit) && x.Length >= 6).Select(x => (double)L(x)).DefaultIfEmpty(0).Max();

        var n = Sec("N");
        var ip = Regex.Match(n, @"inet (\d+\.\d+\.\d+\.\d+)").Groups[1].Value;
        var ssid = Regex.Match(n, @"SSID: ""?([^"",]+)""?").Groups[1].Value;
        if (ssid.Contains("unknown", StringComparison.OrdinalIgnoreCase)) ssid = "";
        var rssiM = Regex.Match(n, @"RSSI: (-?\d+)");
        var link = Regex.Match(n, @"Link speed: (\d+)").Groups[1].Value;
        var freq = Regex.Match(n, @"Frequency: (\d+)").Groups[1].Value;

        var socName = (G(p, "ro.soc.manufacturer") + " " + G(p, "ro.soc.model")).Trim();
        var cpu = cpuName.Length > 0 ? cpuName : socName.Length > 0 ? socName : G(p, "ro.hardware");
        int status = (int)L(G(b, "status"));
        string power = G(b, "AC powered") == "true" ? "AC" : G(b, "USB powered") == "true" ? "USB" : G(b, "Wireless powered") == "true" ? "Wireless" : "";

        return new
        {
            type = "info", serial,
            model = G(p, "ro.product.model"), manufacturer = G(p, "ro.product.manufacturer"), brand = G(p, "ro.product.brand"),
            android = G(p, "ro.build.version.release"), sdk = G(p, "ro.build.version.sdk"), patch = G(p, "ro.build.version.security_patch"),
            build = G(p, "ro.build.display.id"), abi = G(p, "ro.product.cpu.abi"),
            cpu,
            board = G(p, "ro.product.board"), cores, maxGhz = Math.Round(maxKhz / 1_000_000, 2),
            ramTotal = L(G(mem, "MemTotal")) * 1024, ramAvail = L(G(mem, "MemAvailable")) * 1024,
            storageTotal = total, storageUsed = used, storageFree = free,
            screen = overrideSize.Success ? overrideSize.Groups[1].Value : size.Groups[1].Value,
            density = dens.Groups[1].Value,
            battery = new
            {
                level = (int)L(G(b, "level")), temp = L(G(b, "temperature")) / 10.0, status,
                power, health = (int)L(G(b, "health")), voltage = L(G(b, "voltage"))
            },
            wifi = new { ssid, ip, rssi = rssiM.Success ? (int)L(rssiM.Groups[1].Value) : (int?)null, link = link.Length > 0 ? (int)L(link) : (int?)null, freq = freq.Length > 0 ? (int)L(freq) : (int?)null },
            dnd = (int)L(Sec("Z"))
        };
    }

    public async Task<object> Ping(string serial)
    {
        var sw = Stopwatch.StartNew();
        var (code, o) = await Scrcpy.RunAdb(new[] { "-s", Ser(serial), "shell", "echo 1" }, 6);
        return new { type = "ping", serial, ms = code == 0 && o.Trim().StartsWith("1") ? (int)sw.ElapsedMilliseconds : -1 };
    }

    // ------------------------------------------------------------ controls

    public async Task<object> Dnd(string serial, bool on)
    {
        await Shell(serial, on ? "cmd notification set_dnd priority" : "cmd notification set_dnd off", 10);
        var z = await Shell(serial, "settings get global zen_mode", 8);
        return new { type = "ctl", serial, what = "dnd", ok = true, value = (int)L(z) };
    }

    public async Task<object> Power(string serial, string action)
    {
        switch (action)
        {
            case "lock": await Shell(serial, "input keyevent KEYCODE_SLEEP", 8); break;
            case "wake": await Shell(serial, "input keyevent KEYCODE_WAKEUP", 8); break;
            case "reboot": await Scrcpy.RunAdb(new[] { "-s", Ser(serial), "reboot" }, 15); break;
            case "shutdown":
            {
                var o = await Shell(serial, "reboot -p", 10);
                if (Regex.IsMatch(o, "denied|not permitted|error|not found", RegexOptions.IgnoreCase)) await Shell(serial, "svc power shutdown", 10);
                break;
            }
            default: return new { type = "ctl", serial, what = "power", ok = false, text = "Unknown action" };
        }
        return new { type = "ctl", serial, what = "power:" + action, ok = true };
    }

    // ---- reading the phone screen (used for the flashlight tile and the SMS send button)

    sealed record UiNode(string Text, string Desc, string Id, bool Clickable, bool? Checked, int X, int Y);

    async Task<List<UiNode>> UiDump(string serial)
    {
        var o = await Shell(serial, "uiautomator dump /dev/tty", 25);
        var list = new List<UiNode>();
        foreach (Match m in Regex.Matches(o, @"<node\s[^>]*>"))
        {
            var a = new Dictionary<string, string>();
            foreach (Match at in Regex.Matches(m.Value, @"([\w-]+)=""([^""]*)""")) a[at.Groups[1].Value] = at.Groups[2].Value;
            var bm = Regex.Match(G(a, "bounds"), @"\[(\d+),(\d+)\]\[(\d+),(\d+)\]");
            if (!bm.Success) continue;
            int x = ((int)L(bm.Groups[1].Value) + (int)L(bm.Groups[3].Value)) / 2, y = ((int)L(bm.Groups[2].Value) + (int)L(bm.Groups[4].Value)) / 2;
            bool? chk = G(a, "checkable") == "true" ? G(a, "checked") == "true" : null;
            list.Add(new UiNode(G(a, "text"), G(a, "content-desc"), G(a, "resource-id"), G(a, "clickable") == "true", chk, x, y));
        }
        return list;
    }

    async Task<UiNode?> FindNode(string serial, Func<UiNode, bool> pred) => (await UiDump(serial)).FirstOrDefault(pred);

    /// <summary>Turns the flashlight on or off directly through the camera service. No panels are opened on the phone.</summary>
    public async Task<object> Torch(string serial)
    {
        Ser(serial);
        Process? running;
        lock (_torch) _torch.TryGetValue(serial, out running);
        if (running is { HasExited: false })
        {
            try { await running.StandardInput.WriteLineAsync("off"); await running.StandardInput.FlushAsync(); } catch { }
            if (!running.WaitForExit(2500)) { try { running.Kill(true); } catch { } }
            lock (_torch) _torch.Remove(serial);
            return new { type = "ctl", serial, what = "torch", ok = true, value = false };
        }

        string why = "the helper could not start";
        if (await EnsureHelper(serial))
        {
            var psi = new ProcessStartInfo(Scrcpy.AdbExe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in new[] { "-s", serial, "shell", HelperCmd("torch") }) psi.ArgumentList.Add(a);
            var proc = Process.Start(psi)!;
            var first = proc.StandardOutput.ReadLineAsync();
            if (await Task.WhenAny(first, Task.Delay(9000)) == first && (await first)?.Trim() is { } line)
            {
                if (line == "ok")
                {
                    proc.EnableRaisingEvents = true;
                    proc.Exited += (_, _) => { lock (_torch) { if (_torch.TryGetValue(serial, out var q) && q == proc) _torch.Remove(serial); } };
                    lock (_torch) _torch[serial] = proc;
                    _ = proc.StandardOutput.ReadToEndAsync();
                    _ = proc.StandardError.ReadToEndAsync();
                    return new { type = "ctl", serial, what = "torch", ok = true, value = true };
                }
                why = line.StartsWith("err:") ? line[4..] : line;
            }
            else why = "no answer from the phone";
            try { proc.Kill(true); } catch { }
        }
        var r = await TorchPanel(serial);
        return r;
    }

    /// <summary>Last resort for phones that refuse camera access from adb: use the quick settings tile.</summary>
    async Task<object> TorchPanel(string serial)
    {
        static bool IsTorch(UiNode n) => Regex.IsMatch(n.Desc + " " + n.Text, "flashlight|torch", RegexOptions.IgnoreCase);
        await Shell(serial, "input keyevent KEYCODE_WAKEUP", 8);
        await Shell(serial, "cmd statusbar expand-settings", 8);
        await Task.Delay(900);
        var node = await FindNode(serial, IsTorch);
        if (node == null)
        {
            await Shell(serial, "cmd statusbar collapse", 8);
            return new { type = "ctl", serial, what = "torch", ok = false, text = "This phone does not allow the flashlight to be controlled from the PC." };
        }
        await Shell(serial, $"input tap {node.X} {node.Y}", 8);
        await Task.Delay(500);
        var after = await FindNode(serial, IsTorch);
        await Shell(serial, "cmd statusbar collapse", 8);
        bool? on = after == null ? null : after.Checked ?? (bool?)Regex.IsMatch(after.Desc, @"\bon\b", RegexOptions.IgnoreCase);
        return new { type = "ctl", serial, what = "torch", ok = true, value = on };
    }

    // ------------------------------------------------------------ SMS

    public async Task<object> SmsList(string serial)
    {
        var o = await Shell(serial, "content query --uri content://sms --projection address:date:type:read:body --sort 'date DESC'", 40);
        if (Regex.IsMatch(o, "Permission Denial|SecurityException|requires android.permission", RegexOptions.IgnoreCase))
            return new { type = "sms", serial, items = Array.Empty<object>(), error = "This phone does not let adb read messages." };

        var items = new List<object>();
        foreach (var chunk in Regex.Split(o, @"(?m)^Row: \d+ ").Skip(1))
        {
            var m = Regex.Match(chunk, @"address=(?<a>.*?), date=(?<d>\d+), type=(?<t>\d+), read=(?<r>\d+), body=(?<b>.*)", RegexOptions.Singleline);
            if (!m.Success) continue;
            items.Add(new { address = m.Groups["a"].Value, date = L(m.Groups["d"].Value) / 1000, kind = (int)L(m.Groups["t"].Value), read = m.Groups["r"].Value == "1", body = m.Groups["b"].Value.Trim() });
            if (items.Count >= 500) break;
        }
        return new { type = "sms", serial, items, error = (string?)null };
    }

    static readonly Regex SendWords = new(@"(?i)(^|[^a-z])(send|ارسال|إرسال|enviar|envoyer|senden|invia|gönder|отправ\w*|发送|傳送|送信|보내기)([^a-z]|$)");
    static readonly Regex NotSend = new(@"(?i)send_?later|schedule|attach|search|sendto|send_?as|send_?options|sim_?select|retry", RegexOptions.None);

    static (bool Ok, long? Id) LastSent(string o)
    {
        if (Regex.IsMatch(o, "Permission Denial|SecurityException|requires android.permission", RegexOptions.IgnoreCase)) return (false, null);
        var m = Regex.Match(o, @"_id=(\d+)");
        return (true, m.Success ? long.Parse(m.Groups[1].Value) : 0);
    }

    UiNode? PickSend(List<UiNode> nodes)
    {
        var c = nodes.Where(n => !NotSend.IsMatch(n.Id) && (n.Id.Contains("send", StringComparison.OrdinalIgnoreCase) || SendWords.IsMatch(n.Desc) || SendWords.IsMatch(n.Text))).ToList();
        return c.OrderByDescending(n => n.Clickable).ThenByDescending(n => n.X).ThenByDescending(n => n.Y).FirstOrDefault();
    }

    public async Task<object> SmsSend(string serial, string to, string text)
    {
        object Fail(string t) => new { type = "ctl", serial, what = "sms", ok = false, text = t };
        if (!Regex.IsMatch(to ?? "", @"^\+?[0-9 ()\-]{3,20}$")) return Fail("That phone number is not valid.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 600) return Fail("The message is empty or too long.");
        var num = Regex.Replace(to!, @"[ ()\-]", "");

        await Shell(serial, "input keyevent KEYCODE_WAKEUP", 8);
        var q = "content query --uri content://sms/sent --projection _id --sort '_id DESC'";
        var before = LastSent(await Shell(serial, q, 15));

        await Shell(serial, "am start -a android.intent.action.SENDTO -d " + ShQ("sms:" + num) + " --es sms_body " + ShQ(text) + " --ez exit_on_sent true", 15);

        // wait for the composer, then press its Send button
        UiNode? send = null;
        for (int i = 0; i < 9 && send == null; i++)
        {
            await Task.Delay(i == 0 ? 1300 : 700);
            send = PickSend(await UiDump(serial));
        }
        if (send == null) return Fail("The message app did not open. Unlock the phone and make sure Messages is the default SMS app.");

        await Shell(serial, $"input tap {send.X} {send.Y}", 8);
        await Task.Delay(1500);

        var after = LastSent(await Shell(serial, q, 15));
        if (before.Ok && after.Ok)
            return after.Id > before.Id ? new { type = "ctl", serial, what = "sms", ok = true, text = "Message sent." }
                                         : Fail("The Send button was pressed but the phone did not send it. Check the SIM and signal.");

        // sent box is not readable: confirm by looking at the screen again
        var still = PickSend(await UiDump(serial));
        if (still != null && Regex.IsMatch(string.Join(" ", (await UiDump(serial)).Select(n => n.Text)), Regex.Escape(text.Length > 20 ? text[..20] : text)))
            return Fail("The Send button was pressed but the message is still in the box. Check the SIM and signal.");
        return new { type = "ctl", serial, what = "sms", ok = true, text = "Message sent." };
    }

    // ------------------------------------------------------------ apps

    static readonly Dictionary<string, string> Known = new()
    {
        ["com.whatsapp"] = "WhatsApp", ["com.whatsapp.w4b"] = "WhatsApp Business", ["org.telegram.messenger"] = "Telegram",
        ["org.telegram.plus"] = "Telegram Plus", ["com.instagram.android"] = "Instagram", ["com.google.android.youtube"] = "YouTube",
        ["com.android.chrome"] = "Chrome", ["com.google.android.apps.maps"] = "Maps", ["com.google.android.gm"] = "Gmail",
        ["com.spotify.music"] = "Spotify", ["com.zhiliaoapp.musically"] = "TikTok", ["com.snapchat.android"] = "Snapchat",
        ["com.twitter.android"] = "X", ["com.facebook.katana"] = "Facebook", ["com.facebook.orca"] = "Messenger",
        ["com.netflix.mediaclient"] = "Netflix", ["com.google.android.apps.photos"] = "Photos", ["com.google.android.dialer"] = "Phone",
        ["com.google.android.apps.messaging"] = "Messages", ["com.android.settings"] = "Settings", ["com.google.android.GoogleCamera"] = "Camera",
        ["com.android.camera"] = "Camera", ["com.sec.android.app.camera"] = "Camera", ["com.sec.android.gallery3d"] = "Gallery",
        ["com.google.android.calendar"] = "Calendar", ["com.google.android.apps.docs"] = "Drive", ["com.discord"] = "Discord",
        ["com.google.android.googlequicksearchbox"] = "Google", ["com.android.vending"] = "Play Store", ["com.google.android.deskclock"] = "Clock",
        ["com.google.android.contacts"] = "Contacts", ["com.android.contacts"] = "Contacts", ["com.samsung.android.dialer"] = "Phone",
        ["com.samsung.android.messaging"] = "Messages", ["com.microsoft.office.outlook"] = "Outlook", ["com.reddit.frontpage"] = "Reddit",
        ["ir.eitaa.messenger"] = "Eitaa", ["ir.resaneh1.iptv"] = "Rubika", ["com.mojang.minecraftpe"] = "Minecraft",
        ["com.android.mms"] = "Messages", ["com.android.calculator2"] = "Calculator", ["com.google.android.calculator"] = "Calculator"
    };
    static readonly HashSet<string> Skip = new() { "com", "org", "net", "io", "ir", "app", "apps", "android", "google", "mobile", "lite", "release", "client", "main", "samsung", "sec", "miui", "xiaomi", "huawei", "oppo", "vivo", "oneplus" };

    public static string LabelFor(string pkg)
    {
        if (Known.TryGetValue(pkg, out var k)) return k;
        var parts = pkg.Split('.').Where(x => x.Length > 0).ToList();
        if (parts.Count == 0) return pkg;
        var good = parts.Where(x => !Skip.Contains(x.ToLowerInvariant())).ToList();
        var pick = good.Count > 0 ? good[^1] : parts[^1];
        pick = Regex.Replace(pick, "([a-z])([A-Z])", "$1 $2").Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(pick.ToLowerInvariant());
    }

    public async Task<object> Apps(string serial)
    {
        if (await EnsureHelper(serial))
        {
            var (_, o) = await Scrcpy.RunAdb(new[] { "-s", Ser(serial), "shell", HelperCmd("apps") }, 45);
            var seen = new HashSet<string>(); var list = new List<(string Pkg, string Act, string Label, bool User)>();
            foreach (var line in o.Split('\n'))
            {
                var f = line.TrimEnd('\r').Split('\t');
                if (f.Length < 4 || !Regex.IsMatch(f[0], @"^[A-Za-z0-9_.]+$") || f[0] == "com.android.shell" || !seen.Add(f[0])) continue;
                list.Add((f[0], f[0] + "/" + f[1], f[2], f[3] == "u"));
            }
            if (list.Count > 0)
            {
                var items = list.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Pkg)
                    .Select(x => new { pkg = x.Pkg, activity = x.Act, label = x.Label, user = x.User }).ToList();
                return new { type = "apps", serial, items };
            }
        }
        return await AppsFallback(serial);
    }

    /// <summary>Real app icons, drawn by the phone itself. They are cached on the PC and sent to the page as they arrive.</summary>
    public async Task AppIcons(string serial, List<string> pkgs)
    {
        try
        {
            Ser(serial);
            Directory.CreateDirectory(IconDir);
            var done = new List<object>(); var todo = new List<string>();
            foreach (var pk in pkgs.Where(x => Regex.IsMatch(x, @"^[A-Za-z0-9_.]+$")).Distinct())
            {
                var f = Path.Combine(IconDir, pk + ".png");
                if (File.Exists(f) && new FileInfo(f).Length > 0) done.Add(new { pkg = pk, url = $"https://cache.phonelink.app/icons/{pk}.png" });
                else todo.Add(pk);
            }
            if (done.Count > 0) Message?.Invoke(new { type = "appicons", serial, items = done });
            if (todo.Count == 0 || !await EnsureHelper(serial)) return;

            var psi = new ProcessStartInfo(Scrcpy.AdbExe)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-s", serial, "exec-out", HelperCmd("icons " + string.Join(" ", todo)) }) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            _ = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            cts.Token.Register(() => { try { proc.Kill(true); } catch { } });
            var s = proc.StandardOutput.BaseStream;
            var batch = new List<object>();
            while (true)
            {
                var sb = new StringBuilder(); var one = new byte[1]; bool eof = false;
                while (true) { if (await s.ReadAsync(one) <= 0) { eof = true; break; } if (one[0] == (byte)'\n') break; sb.Append((char)one[0]); }
                if (eof) break;
                var name = sb.ToString();
                if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.]+$")) break;
                var hdr = new byte[4]; if (!await ReadFull(s, hdr)) break;
                int len = (hdr[0] << 24) | (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                if (len < 0 || len > 4_000_000) break;
                var data = new byte[len]; if (len > 0 && !await ReadFull(s, data)) break;
                if (len > 0)
                {
                    await File.WriteAllBytesAsync(Path.Combine(IconDir, name + ".png"), data);
                    batch.Add(new { pkg = name, url = $"https://cache.phonelink.app/icons/{name}.png" });
                    if (batch.Count >= 6) { Message?.Invoke(new { type = "appicons", serial, items = batch.ToList() }); batch.Clear(); }
                }
            }
            if (batch.Count > 0) Message?.Invoke(new { type = "appicons", serial, items = batch });
        }
        catch { }
    }

    static async Task<bool> ReadFull(Stream s, byte[] buf)
    {
        int o = 0;
        while (o < buf.Length) { int r = await s.ReadAsync(buf.AsMemory(o)); if (r <= 0) return false; o += r; }
        return true;
    }

    async Task<object> AppsFallback(string serial)
    {
        var userSet = new HashSet<string>(Regex.Matches(await Shell(serial, "pm list packages -3", 25), @"package:(\S+)").Select(m => m.Groups[1].Value));

        string q = "-a android.intent.action.MAIN -c android.intent.category.LAUNCHER";
        var o = await Shell(serial, "cmd package query-activities --brief " + q, 30);
        var comps = Regex.Matches(o, @"(?m)^\s*([A-Za-z0-9_.]+)/([A-Za-z0-9_.$]+)\s*$");
        if (comps.Count == 0)
        {
            o = await Shell(serial, "pm query-activities --brief " + q, 30);
            comps = Regex.Matches(o, @"(?m)^\s*([A-Za-z0-9_.]+)/([A-Za-z0-9_.$]+)\s*$");
        }

        var byPkg = new Dictionary<string, string?>();
        foreach (Match m in comps) byPkg.TryAdd(m.Groups[1].Value, m.Groups[1].Value + "/" + m.Groups[2].Value);
        if (byPkg.Count == 0)
            foreach (Match m in Regex.Matches(await Shell(serial, "pm list packages", 25), @"package:(\S+)")) byPkg.TryAdd(m.Groups[1].Value, null);

        var items = byPkg.Where(kv => kv.Key != "com.android.shell")
            .Select(kv => new { pkg = kv.Key, activity = kv.Value, label = LabelFor(kv.Key), user = userSet.Contains(kv.Key) })
            .OrderBy(x => x.label, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new { type = "apps", serial, items };
    }

    public async Task AppLaunch(string serial, string pkg, string? activity)
    {
        if (!Regex.IsMatch(pkg ?? "", @"^[A-Za-z0-9_.]+$")) return;
        if (!string.IsNullOrEmpty(activity) && Regex.IsMatch(activity, @"^[A-Za-z0-9_.$]+/[A-Za-z0-9_.$]+$"))
            await Shell(serial, "am start -n " + ShQ(activity) + " -a android.intent.action.MAIN -c android.intent.category.LAUNCHER", 12);
        else
            await Shell(serial, "monkey -p " + pkg + " -c android.intent.category.LAUNCHER 1", 12);
    }

    // ------------------------------------------------------------ notifications and calls (polled by PhoneMonitor)

    static string Extra(string block, string name)
    {
        var m = Regex.Match(block, Regex.Escape(name) + @"=([^\r\n]*)");
        return m.Success ? Regex.Replace(m.Groups[1].Value.Trim(), @"\s\([A-Za-z.]+\)$", "") : "";
    }

    public async Task<List<NotifItem>> Notifications(string serial)
    {
        var o = await Shell(serial, "dumpsys notification --noredact", 30);
        var list = new List<NotifItem>();
        foreach (var blk in o.Split(new[] { "NotificationRecord(" }, StringSplitOptions.None).Skip(1))
        {
            var pkg = Regex.Match(blk, @"pkg=(\S+)").Groups[1].Value;
            if (pkg is "" or "android" or "com.android.systemui") continue;
            var fl = Regex.Match(blk, @"flags=0x([0-9a-fA-F]+)");
            if (fl.Success && (Convert.ToInt64(fl.Groups[1].Value, 16) & (0x2 | 0x40 | 0x200)) != 0) continue; // ongoing, foreground service, group summary
            var title = Extra(blk, "android.title"); var text = Extra(blk, "android.text");
            if (title.Length == 0 && text.Length == 0) continue;
            list.Add(new NotifItem(Regex.Match(blk, @"key=(\S+)").Groups[1].Value, pkg, title, text));
        }
        return list;
    }

    public async Task<(bool Ringing, string Number)> CallState(string serial)
    {
        var o = await Shell(serial, "dumpsys telephony.registry | grep -E 'mCallState|mCallIncomingNumber'", 12);
        var number = Regex.Matches(o, @"mCallIncomingNumber=(\S*)").Select(m => m.Groups[1].Value).FirstOrDefault(x => x.Length > 0) ?? "";
        return (Regex.IsMatch(o, @"mCallState=1"), number);
    }

    public async Task<string?> ContactName(string serial, string number)
    {
        if (!Regex.IsMatch(number, @"^\+?[0-9]{3,20}$")) return null;
        var o = await Shell(serial, "content query --uri content://com.android.contacts/phone_lookup/" + Uri.EscapeDataString(number) + " --projection display_name", 10);
        var m = Regex.Match(o, @"display_name=(.*)");
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }
}
