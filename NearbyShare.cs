using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace Zlink;

/// <summary>LAN file sharing over HTTPS. Phones and other PCs join from their browser after pairing.</summary>
public class NearbyShare
{
    const int Port = 47800, BeaconPort = 47801, MaxCodeMisses = 10;

    class Device { public string Id = "", Name = "", Token = ""; public DateTime Seen; public bool Auto; }
    class Item
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        public string Device { get; init; } = "";
        public string Who { get; init; } = "";
        public string Name { get; set; } = "";
        public string Dir { get; init; } = "in"; // in = to this PC
        public long Size { get; init; }
        public long Done { get; set; }
        public double Speed { get; set; }
        public string State { get; set; } = "waiting";
        public DateTime At { get; set; } = DateTime.Now;
        internal string Path = "";
        internal long Last;
        internal readonly CancellationTokenSource Cts = new();
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string DataDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zlink");
    static readonly string SaveDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Zlink");
    static readonly string HistoryFile = System.IO.Path.Combine(DataDir, "nearby-history.json");

    public event Action<object>? Message;
    readonly object _gate = new();
    readonly List<Device> _devices = new();
    readonly List<Item> _items = new();
    readonly Dictionary<string, (string Name, string Url, DateTime Seen)> _peers = new();
    List<JsonElement> _history = new();
    readonly string _me = Guid.NewGuid().ToString("N");
    CancellationTokenSource? _run;
    TcpListener? _listener;
    string _key = "", _code = "", _url = "", _qr = "";
    int _misses;
    string _sent = "";

    static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public NearbyShare()
    {
        try { _history = JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(HistoryFile)) ?? new(); } catch { }
    }

    public void Start()
    {
        if (_run != null) return;
        try
        {
            var cert = Certificate();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            _run = new CancellationTokenSource();
            _url = $"https://{LanIp()}:{Port}/";
            _misses = 0;
            NewKey();
            _ = Accept(cert, _run.Token);
            _ = Listen(_run.Token);
            _ = Tick(_run.Token);
        }
        catch (Exception ex) { _listener?.Stop(); Toast("Could not start sharing: " + ex.Message); }
    }

    public void Stop()
    {
        _run?.Cancel(); _run = null; _listener?.Stop();
        lock (_gate)
        {
            foreach (var t in _items.ToList()) Finish(t, "cancelled");
            _devices.Clear(); _peers.Clear();
        }
        Publish();
    }

    public async Task Handle(string cmd, Func<string, string> arg, List<string> paths)
    {
        switch (cmd)
        {
            case "nbList": _sent = ""; break;
            case "nbStart": Start(); break;
            case "nbAuto": lock (_gate) { if (_devices.FirstOrDefault(d => d.Id == arg("id")) is { } a) a.Auto = !a.Auto; } break;
            case "nbReveal":
                var saved = System.IO.Path.Combine(SaveDir, System.IO.Path.GetFileName(arg("name")));
                if (File.Exists(saved)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{saved}\"");
                else Toast("That file was moved or deleted.");
                break;
            case "nbStop": Stop(); return;
            case "nbDrop": Offer(arg("to"), paths); break;
            case "nbPick":
                var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
                if (dlg.ShowDialog() == true) Offer(arg("to"), dlg.FileNames);
                break;
            case "nbAnswer": lock (_gate) Answer(arg("id"), arg("ok") == "1", "in"); break;
            case "nbCancel": lock (_gate) { if (Find(arg("id")) is { } t) Finish(t, "cancelled"); } break;
            case "nbForget":
                lock (_gate) Drop(arg("id"));
                break;
            case "nbClear": lock (_gate) { _history.Clear(); SaveHistory(); } break;
            case "nbFolder":
                Directory.CreateDirectory(SaveDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SaveDir) { UseShellExecute = true });
                break;
            case "nbAdb":
                var serial = arg("serial");
                if (_run == null || !System.Text.RegularExpressions.Regex.IsMatch(serial, @"^[A-Za-z0-9_.:\-]+$")) { Toast("Turn sharing on and connect a phone first."); break; }
                var r = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", $"am start -a android.intent.action.VIEW -d '{_url}#k={_key}'" }, 15);
                Toast(r.Code == 0 ? "Pairing page opened on the phone" : "Could not open the page on the phone.");
                break;
        }
        Publish();
    }

    void Toast(string text) => Message?.Invoke(new { type = "toast", text });

    void Offer(string deviceId, IEnumerable<string> paths)
    {
        lock (_gate)
        {
            var d = _devices.FirstOrDefault(x => x.Id == deviceId);
            if (d == null) { Toast("Pair a device first, then choose it."); return; }
            foreach (var p in paths.Where(File.Exists))
                _items.Add(new Item { Device = d.Id, Who = d.Name, Name = System.IO.Path.GetFileName(p), Size = new FileInfo(p).Length, Dir = "out", Path = p });
        }
    }

    Item? Find(string id) => _items.FirstOrDefault(x => x.Id == id);

    void Answer(string id, bool ok, string dir)
    {
        var t = Find(id);
        if (t == null || t.Dir != dir || t.State != "waiting") return;
        if (ok) t.State = "ready"; else Finish(t, "declined");
    }

    // call with _gate held: unpairs a device and cancels its transfers
    void Drop(string id)
    {
        foreach (var t in _items.Where(x => x.Device == id).ToList()) Finish(t, "cancelled");
        _devices.RemoveAll(d => d.Id == id);
    }

    // call with _gate held
    void Finish(Item t, string state)
    {
        if (!_items.Remove(t)) return;
        t.State = state; t.At = DateTime.Now;
        if (state != "done") t.Cts.Cancel();
        _history.Insert(0, JsonSerializer.SerializeToElement(t, Json));
        if (_history.Count > 200) _history.RemoveRange(200, _history.Count - 200);
        SaveHistory();
    }

    void SaveHistory()
    {
        try { Directory.CreateDirectory(DataDir); File.WriteAllText(HistoryFile, JsonSerializer.Serialize(_history)); } catch { }
    }

    void NewKey()
    {
        _key = Secret(); _code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        using var data = new QRCodeGenerator().CreateQrCode($"{_url}#k={_key}", QRCodeGenerator.ECCLevel.M);
        _qr = "data:image/png;base64," + Convert.ToBase64String(new PngByteQRCode(data).GetGraphic(6));
    }

    public void Publish()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var state = JsonSerializer.SerializeToElement(new
            {
                type = "nb", on = _run != null, url = _url, code = _misses < MaxCodeMisses ? _code : "(blocked: turn sharing off and on)", qr = _qr,
                devices = _devices.Select(d => new { d.Id, d.Name, d.Auto, online = (now - d.Seen).TotalSeconds < 6 }),
                peers = _peers.Where(p => (now - p.Value.Seen).TotalSeconds < 10).Select(p => new { id = p.Key, p.Value.Name, p.Value.Url }),
                items = _items, history = _history.Take(50)
            }, Json);
            var text = state.GetRawText();
            if (text == _sent) return; // nothing changed: leave the page alone
            _sent = text;
            Message?.Invoke(state);
        }
    }

    async Task Tick(CancellationToken stop)
    {
        using var udp = new UdpClient { EnableBroadcast = true };
        for (var n = 0; !stop.IsCancellationRequested; n++)
        {
            lock (_gate)
            {
                // a browser killed without saying goodbye stops polling: unpair it after a minute
                foreach (var d in _devices.Where(d => (DateTime.UtcNow - d.Seen).TotalSeconds > 60
                    && !_items.Any(t => t.Device == d.Id && t.State == "active")).ToList()) Drop(d.Id);
                foreach (var t in _items.Where(x => x.State == "active"))
                {
                    var rate = (t.Done - t.Last) * 2.0; t.Last = t.Done;
                    t.Speed = t.Speed == 0 ? rate : t.Speed * .7 + rate * .3;
                }
            }
            if (n % 6 == 0)
            {
                var b = Encoding.UTF8.GetBytes($"ZLINK1|{_me}|{Port}|{Environment.MachineName}");
                try { await udp.SendAsync(b, new IPEndPoint(IPAddress.Broadcast, BeaconPort)); } catch { }
            }
            Publish();
            try { await Task.Delay(500, stop); } catch { break; }
        }
    }

    async Task Listen(CancellationToken stop)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, BeaconPort));
            while (true)
            {
                var got = await udp.ReceiveAsync(stop);
                var p = Encoding.UTF8.GetString(got.Buffer).Split('|', 4);
                if (p.Length == 4 && p[0] == "ZLINK1" && p[1] != _me && int.TryParse(p[2], out var port))
                    lock (_gate) _peers[p[1]] = (p[3], $"https://{got.RemoteEndPoint.Address}:{port}/", DateTime.UtcNow);
            }
        }
        catch { }
    }

    async Task Accept(X509Certificate2 cert, CancellationToken stop)
    {
        try { while (true) _ = Serve(await _listener!.AcceptTcpClientAsync(stop), cert, stop); }
        catch { }
    }

    async Task Serve(TcpClient client, X509Certificate2 cert, CancellationToken stop)
    {
        using var _ = client;
        try
        {
            using var s = new SslStream(client.GetStream());
            using var head = CancellationTokenSource.CreateLinkedTokenSource(stop);
            head.CancelAfter(20000);
            await s.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, head.Token);
            var text = new StringBuilder(); var one = new byte[1];
            while (!text.ToString().EndsWith("\r\n\r\n"))
            {
                if (text.Length > 16000 || await s.ReadAsync(one, head.Token) == 0) return;
                text.Append((char)one[0]);
            }
            var lines = text.ToString().Split("\r\n");
            var first = lines[0].Split(' ');
            var url = new Uri("https://x" + first[1]);
            var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(a => a.Length == 2)
                .GroupBy(a => a[0].ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());
            long length = long.TryParse(headers.GetValueOrDefault("content-length"), out var l) ? l : 0;
            var route = first[0] + " " + url.AbsolutePath;
            var query = url.Query.TrimStart('?').Split('&').Select(q => q.Split('=', 2)).Where(a => a.Length == 2)
                .ToDictionary(a => a[0], a => a[1]);
            var id = query.GetValueOrDefault("id") ?? "";

            Task Reply(object body, int status = 200) => Write(s, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body, Json), stop);
            async Task<JsonElement> Body()
            {
                if (length is <= 0 or > 8000) throw new IOException("bad body");
                var b = new byte[length]; await s.ReadExactlyAsync(b, head.Token);
                return JsonSerializer.Deserialize<JsonElement>(b);
            }

            if (route == "GET /")
            {
                await Write(s, 200, "text/html; charset=utf-8", await File.ReadAllBytesAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot", "nearby-phone.html"), stop), stop);
                return;
            }
            if (route == "POST /pair")
            {
                var j = await Body();
                var key = j.GetProperty("key").GetString() ?? "";
                object? result = null;
                lock (_gate)
                {
                    // the short code can be guessed, so it stops working after too many wrong tries; the QR key still works
                    if (Same(key, _key) || (_misses < MaxCodeMisses && Same(key, _code)))
                    {
                        var name = (j.GetProperty("name").GetString() ?? "Device").Trim();
                        var d = new Device { Id = Guid.NewGuid().ToString("N"), Name = name[..Math.Min(name.Length, 40)], Token = Secret(), Seen = DateTime.UtcNow };
                        _devices.Add(d); _misses = 0; NewKey();
                        result = new { token = d.Token };
                    }
                    else if (key.Length == _code.Length && _misses < MaxCodeMisses && ++_misses == MaxCodeMisses)
                        Toast("Too many wrong pairing codes. Scan the QR code, or turn sharing off and on.");
                }
                if (result == null) await Task.Delay(1000, stop);
                await Reply(result ?? new { }, result == null ? 403 : 200);
                return;
            }

            var token = headers.GetValueOrDefault("x-token") ?? "";
            Device? dev; Item? item;
            lock (_gate)
            {
                dev = _devices.FirstOrDefault(d => Same(d.Token, token));
                if (dev != null) dev.Seen = DateTime.UtcNow;
                item = _items.FirstOrDefault(t => t.Id == id && t.Device == dev?.Id);
            }
            if (dev == null) { await Reply(new { }, 401); return; }

            switch (route)
            {
                case "GET /state":
                    byte[] state;
                    lock (_gate) state = JsonSerializer.SerializeToUtf8Bytes(new { pc = Environment.MachineName, items = _items.Where(t => t.Device == dev.Id) }, Json);
                    await Write(s, 200, "application/json", state, stop);
                    break;
                case "POST /bye":
                    lock (_gate) Drop(dev.Id);
                    Publish();
                    await Reply(new { });
                    break;
                case "POST /offer":
                    var o = await Body();
                    var file = System.IO.Path.GetFileName(o.GetProperty("name").GetString() ?? "");
                    file = string.Concat(file.Split(System.IO.Path.GetInvalidFileNameChars())).Trim(' ', '.');
                    var add = new Item { Device = dev.Id, Who = dev.Name, Name = file.Length is > 0 and <= 180 ? file : "file", Size = Math.Max(0, o.GetProperty("size").GetInt64()) };
                    bool full;
                    if (dev.Auto) add.State = "ready";
                    lock (_gate) { full = _items.Count(t => t.Device == dev.Id) >= 100; if (!full) _items.Add(add); }
                    await Reply(new { add.Id }, full ? 429 : 200);
                    break;
                case "POST /answer":
                    lock (_gate) if (item != null) Answer(id, query.GetValueOrDefault("ok") == "1", "out");
                    await Reply(new { });
                    break;
                case "POST /cancel":
                    lock (_gate) if (item != null) Finish(item, "cancelled");
                    await Reply(new { });
                    break;
                case "PUT /up":
                case "GET /down":
                    var up = route == "PUT /up";
                    bool go;
                    lock (_gate)
                    {
                        go = item != null && item.State == "ready" && item.Dir == (up ? "in" : "out") && (!up || length == item.Size);
                        if (go) item!.State = "active";
                    }
                    if (!go) { await Reply(new { }, 409); break; }
                    await Move(s, item!, up, stop);
                    break;
                default: await Reply(new { }, 404); break;
            }
        }
        catch { }
    }

    async Task Move(SslStream s, Item t, bool up, CancellationToken stop)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop, t.Cts.Token);
        var part = "";
        var ok = false;
        try
        {
            if (up) { Directory.CreateDirectory(SaveDir); part = System.IO.Path.Combine(SaveDir, t.Id + ".part"); }
            await using (var file = up ? File.Create(part) : File.OpenRead(t.Path))
            {
                if (!up) await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {t.Size}\r\nConnection: close\r\n\r\n"), idle.Token);
                Stream from = up ? s : file, to = up ? file : s;
                var buf = new byte[128 * 1024];
                while (t.Done < t.Size)
                {
                    idle.CancelAfter(30000);
                    var n = await from.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, t.Size - t.Done)), idle.Token);
                    if (n == 0) throw new IOException("connection closed");
                    await to.WriteAsync(buf.AsMemory(0, n), idle.Token);
                    t.Done += n;
                }
                await to.FlushAsync(idle.Token);
            }
            if (up)
            {
                var dest = System.IO.Path.Combine(SaveDir, t.Name);
                for (var i = 2; File.Exists(dest); i++)
                    dest = System.IO.Path.Combine(SaveDir, $"{System.IO.Path.GetFileNameWithoutExtension(t.Name)} ({i}){System.IO.Path.GetExtension(t.Name)}");
                File.Move(part, dest);
                MarkAsFromNetwork(dest);
                t.Name = System.IO.Path.GetFileName(dest);
                await Write(s, 200, "application/json", "{}"u8.ToArray(), stop);
            }
            ok = true;
        }
        finally
        {
            if (up && !ok) try { File.Delete(part); } catch { }
            lock (_gate) Finish(t, ok ? "done" : "failed");
        }
    }

    // lets Windows warn before a received program or script is run (needs NTFS; other drives have no such mark)
    static void MarkAsFromNetwork(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    static async Task Write(Stream s, int status, string type, byte[] body, CancellationToken stop)
    {
        var head = $"HTTP/1.1 {status} OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), stop);
        await s.WriteAsync(body, stop);
        await s.FlushAsync(stop);
    }

    static X509Certificate2 Certificate()
    {
        var path = System.IO.Path.Combine(DataDir, "nearby.pfx");
        if (!File.Exists(path))
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=Zlink", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(2));
            Directory.CreateDirectory(DataDir);
            File.WriteAllBytes(path, made.Export(X509ContentType.Pfx));
        }
        return new X509Certificate2(path);
    }

    static string LanIp() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString()
        ?? throw new IOException("Connect this PC to Wi-Fi or a local network.");
}
