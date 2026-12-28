using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;

namespace Zlink;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string DefaultSaveDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Zlink");

    readonly Scrcpy _scrcpy = new();
    readonly FileService _files;
    readonly WallpaperService _wall;
    readonly PcFiles _pc;
    readonly PhoneService _phone;
    readonly PhoneMonitor _monitor;

    readonly WebcamService _cam;
    readonly ClipboardService _clip;
    readonly NearbyShare _nearby = new();
    ClipboardBridge? _clipBridge;
    readonly NetworkService _net = new();
    readonly VirtualCamera _vcam = new();
    CoreWebView2Environment? _env;
    CoreWebView2SharedBuffer? _camBuffer;

    System.Windows.Forms.NotifyIcon? _tray;
    bool _keepTray = true, _exiting, _mini, _trayHinted;
    Rect _normal;
    double _normalMinW, _normalMinH;

    public MainWindow()
    {
        InitializeComponent();
        _files = new FileService(_scrcpy);
        _wall = new WallpaperService(_scrcpy, _files.CacheDir);
        _pc = new PcFiles(_files.CacheDir);
        _phone = new PhoneService(_scrcpy);
        _monitor = new PhoneMonitor(_scrcpy, _phone);
        _cam = new WebcamService(_scrcpy);
        _cam.Message += Send;
        _nearby.Message += Send;
        _clip = new ClipboardService(_scrcpy);

        SourceInitialized += (_, _) =>
        {
            _clipBridge = new ClipboardBridge(this, _clip, Send);
            int on = 1; // dark title bar
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, sizeof(int));
        };
        Loaded += async (_, _) => await InitWeb();
        Closing += (_, e) =>
        {
            if (_keepTray && !_exiting)
            {
                e.Cancel = true;
                Hide();
                if (!_trayHinted) { _trayHinted = true; _tray?.ShowBalloonTip(3000, "Zlink is still running", "Open it again from the tray icon. Right-click the icon to exit.", System.Windows.Forms.ToolTipIcon.Info); }
                return;
            }
            _nearby.Stop(); _scrcpy.StopAll(); _files.Cancel(); _cam.Stop(); _clip.Stop(); Task.Run(() => _cam.RestoreBrightness()).Wait(5000); _camBuffer?.Dispose();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        };
        InitTray();

        _scrcpy.Log += s => Send(new { type = "log", text = s });
        _scrcpy.Running += (serial, r) => { Send(new { type = "running", serial, value = r }); Dispatcher.BeginInvoke(() => MirrorDock.Sync(_scrcpy, serial)); };
        _monitor.Message += Send;
        _monitor.Balloon += (title, text) => Dispatcher.BeginInvoke(() => _tray?.ShowBalloonTip(5000, title, text, System.Windows.Forms.ToolTipIcon.Info));
        _files.Message += Send;
        _wall.Message += Send;
        _pc.Message += Send;
        _phone.Message += Send;
        _phone.IconDir = Path.Combine(_files.CacheDir, "icons");
    }

    async Task InitWeb()
    {
        Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(10, 9, 13);
        var profile = Path.Combine(Path.GetTempPath(), "Zlink-WebView2");
        var oldProfile = Path.Combine(Path.GetTempPath(), "AP.Monitoring-WebView2"); // name before Zlink
        try { if (!Directory.Exists(profile) && Directory.Exists(oldProfile)) Directory.Move(oldProfile, profile); } catch { }
        var env = _env = await CoreWebView2Environment.CreateAsync(null, profile);
        await Web.EnsureCoreWebView2Async(env);

        var wv = Web.CoreWebView2;
        wv.Settings.AreDefaultContextMenusEnabled = false;
        wv.Settings.AreDevToolsEnabled = false;
        wv.Settings.IsStatusBarEnabled = false;
        wv.SetVirtualHostNameToFolderMapping("phonelink.app",
            Path.Combine(AppContext.BaseDirectory, "wwwroot"), CoreWebView2HostResourceAccessKind.Allow);
        // your user folder is exposed only for <img>/<audio>/<video> previews, never to scripts
        wv.SetVirtualHostNameToFolderMapping("pc.phonelink.app", PcFiles.ProfileDir, CoreWebView2HostResourceAccessKind.DenyCors);
        wv.SetVirtualHostNameToFolderMapping("cache.phonelink.app",
            _files.CacheDir, CoreWebView2HostResourceAccessKind.Allow);
        wv.WebMessageReceived += async (_, e) => await OnMessage(e.WebMessageAsJson, e.AdditionalObjects);
        wv.Navigate("https://phonelink.app/index.html");
        _monitor.QuietWhen = () => _files.IsBusy || _scrcpy.AnyRunning() || _cam.Running;
        _monitor.Start();
        _scrcpy.TrackDevices(() => _ = RefreshSoon());
    }

    // ---------- viewer actions: Edit, Share, Open ----------

    static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".heic", ".heif" };

    // Only ordinary media and document types are ever opened, never programs or scripts.
    static readonly HashSet<string> OpenOk = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".heic", ".heif",
        ".mp4", ".mkv", ".mov", ".3gp", ".webm", ".avi", ".m4v",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".rtf", ".epub",
        ".zip", ".rar", ".7z"
    };

    /// <summary>Turns a preview URL from the page into a real file, and only if it sits in one of our two preview folders.</summary>
    (string Full, bool Original)? ResolvePreview(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return null;
            var host = u.Host.ToLowerInvariant();
            string root, guard;
            bool original;
            if (host == "cache.phonelink.app") { root = _files.CacheDir; guard = Path.Combine(root, "media"); original = false; }
            else if (host == "pc.phonelink.app") { root = PcFiles.ProfileDir; guard = root; original = true; }
            else return null;

            var rel = string.Join(Path.DirectorySeparatorChar,
                u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString));
            var full = Path.GetFullPath(Path.Combine(root, rel));
            var prefix = guard.TrimEnd('\\') + "\\";
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
            return (full, original);
        }
        catch { return null; }
    }

    void ViewerAct(string act, string url, string name)
    {
        var res = ResolvePreview(url);
        if (res == null) { Send(new { type = "toast", text = "That file is not ready yet." }); return; }
        var (full, original) = res.Value;
        try
        {
            // Phone files are cached under a hashed name; give the copy its real name so it opens and pastes properly.
            if (!original)
            {
                var bad = Path.GetInvalidFileNameChars();
                var clean = new string((name ?? "").Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
                if (clean.Length == 0 || clean.Length > 150) clean = Path.GetFileName(full);
                var dir = Path.Combine(_files.CacheDir, "share");
                Directory.CreateDirectory(dir);
                var dst = Path.Combine(dir, clean);
                try { File.Copy(full, dst, true); }
                catch (IOException)
                {
                    dir = Path.Combine(dir, Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(dir);
                    dst = Path.Combine(dir, clean);
                    File.Copy(full, dst, true);
                }
                full = dst;
            }

            var ext = Path.GetExtension(full);
            if (!OpenOk.Contains(ext))
            {
                Send(new { type = "toast", text = "This kind of file cannot be opened from here. Save it to the PC instead." });
                return;
            }

            switch (act)
            {
                case "open":
                    Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
                    break;
                case "edit":
                    try { Process.Start(new ProcessStartInfo(full) { UseShellExecute = true, Verb = "edit" }); }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // no editor registered for this type: Paint for pictures, otherwise the normal app
                        if (ImageExt.Contains(ext)) Process.Start(new ProcessStartInfo("mspaint.exe", "\"" + full + "\"") { UseShellExecute = true });
                        else Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
                    }
                    break;
                case "share":
                {
                    var list = new System.Collections.Specialized.StringCollection { full };
                    System.Windows.Clipboard.SetFileDropList(list);
                    Send(new { type = "toast", text = "File copied. Paste it into any chat, email or folder." });
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Send(new { type = "toast", text = "Could not do that: " + ex.Message });
        }
    }

    static object CamDriver() => new { type = "camDriver", installed = VirtualCamera.Installed, available = VirtualCamera.Available };

    void Send(object payload)
    {
        Dispatcher.BeginInvoke(() => Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, Json)));
    }

    CancellationTokenSource? _refreshCts;
    async Task RefreshSoon()
    {
        _refreshCts?.Cancel();
        var c = _refreshCts = new CancellationTokenSource();
        try { await Task.Delay(120, c.Token); await Refresh(); }
        catch (OperationCanceledException) { }
    }

    async Task Refresh() => Send(new { type = "devices", items = await _scrcpy.Devices() });

    void InitTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon { Text = "Zlink", Visible = true };
        try
        {
            var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
            if (sri != null) _tray.Icon = new System.Drawing.Icon(sri.Stream);
        }
        catch { }
        var menu = new GlassMenu();
        menu.Items.Add("Open Zlink", null, (_, _) => ShowMain());
        menu.Items.Add("Mini window", null, (_, _) => { ShowMain(); SetMini(!_mini); });
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; Close(); Application.Current.Shutdown(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowMain();
    }

    void ShowMain()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void SetMini(bool on)
    {
        if (on == _mini) return;
        _mini = on;
        if (on)
        {
            _normal = new Rect(Left, Top, Width, Height); _normalMinW = MinWidth; _normalMinH = MinHeight;
            MinWidth = 340; MinHeight = 420; Width = 380; Height = 620; Topmost = true;
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 16; Top = wa.Bottom - Height - 16;
        }
        else
        {
            Topmost = false; MinWidth = _normalMinW; MinHeight = _normalMinH;
            Left = _normal.Left; Top = _normal.Top; Width = _normal.Width; Height = _normal.Height;
        }
        Send(new { type = "mini", on });
    }

    void SetTheme(bool dark)
    {
        GlassMenu.Dark = dark;
        int v = dark ? 1 : 0;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref v, sizeof(int));
        Background = new System.Windows.Media.SolidColorBrush(dark ? System.Windows.Media.Color.FromRgb(10, 9, 13) : System.Windows.Media.Color.FromRgb(244, 242, 247));
        Web.DefaultBackgroundColor = dark ? System.Drawing.Color.FromArgb(10, 9, 13) : System.Drawing.Color.FromArgb(244, 242, 247);
    }

    async Task OnMessage(string json, IReadOnlyList<object>? extra)
    {
        try
        {
            // a message posted together with dropped files arrives as a JSON string
            using var outer = JsonDocument.Parse(json);
            var payload = outer.RootElement.ValueKind == JsonValueKind.String ? outer.RootElement.GetString() ?? "{}" : json;
            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            bool B(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            long L(string n) => r.TryGetProperty(n, out var v) && v.TryGetInt64(out var l) ? l : 0;

            switch (S("cmd"))
            {
                case "init":
                    Send(new { type = "tools", ok = Scrcpy.Installed });
                    Send(new { type = "defaults", saveDir = DefaultSaveDir, pc = Environment.MachineName });
                    if (Scrcpy.Installed) await Refresh();
                    break;
                case var nb when nb.StartsWith("nb"):
                    await _nearby.Handle(nb, S, (extra ?? Array.Empty<object>()).OfType<CoreWebView2File>().Select(f => f.Path).ToList());
                    break;
                case var tl when tl.StartsWith("tool."): await ToolAction(tl, S); break;
                case "devices":
                    await Refresh();
                    break;
                case "camInfo": await _cam.Info(S("serial")); Send(CamDriver()); break;
                case "camStart": _cam.Start(S("serial"), r); break;
                case "camStatus": Send(CamDriver()); break;
                case "clipStart":
                    if (_clipBridge != null) { _clipBridge.Enabled = true; _clipBridge.ToPc = B("toPc"); _clipBridge.ToPhone = B("toPhone"); }
                    _clip.Start(S("serial"));
                    break;
                case "clipStop": if (_clipBridge != null) _clipBridge.Enabled = false; _clip.Stop(); break;
                case "clipCopy":
                    if (S("file").Length > 0) _clipBridge?.CopyImage(S("file")); else _clipBridge?.CopyText(S("text"));
                    Send(new { type = "toast", text = "Copied on this PC" });
                    break;
                case "clipSend":
                    Send(new { type = "toast", text = _clip.Send(S("text")) ? "Copied on the phone" : "Not sent. Turn sync on; very long text cannot be sent." });
                    break;
                case "clipGet": if (!_clip.Request()) Send(new { type = "toast", text = "Turn sync on first." }); break;
                case "clipPush":
                {
                    if (ClipboardBridge.FileFor(S("file")) is not { } path) break;
                    var serial = S("serial");
                    if (!System.Text.RegularExpressions.Regex.IsMatch(serial, @"^[A-Za-z0-9_.:\-]+$")) break;
                    var target = "/sdcard/Pictures/Zlink/" + Path.GetFileName(path);
                    var pushed = await Scrcpy.RunAdb(new[] { "-s", serial, "push", path, target }, 60);
                    if (pushed.Code == 0) await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d file://" + target }, 10);
                    Send(new { type = "toast", text = pushed.Code == 0 ? "Saved to Pictures/Zlink on the phone" : "Could not copy the image to the phone." });
                    break;
                }
                case "clipForget": ClipboardBridge.Forget(S("file")); break;
                case "clipOpen":
                    if (Uri.TryCreate(S("url"), UriKind.Absolute, out var link) && (link.Scheme == "http" || link.Scheme == "https"))
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
                    break;
                case "netSample": Send(await _net.Sample(S("serial"), B("wifi"))); break;
                case "netDiag": Send(await _net.Diagnose(S("serial"))); break;
                case "netSpeed": Send(await _net.Speed(S("serial"))); break;
                case "camStop": _cam.Stop(); Send(new { type = "camState", state = "stopped" }); break;
                case "camZoom": _cam.Zoom(B("closer")); break;
                case "camTorch": _cam.Torch(B("on")); break;
                case "camBuffer":
                    _camBuffer ??= _env!.CreateSharedBuffer(1920 * 1080 * 4);
                    Web.CoreWebView2.PostSharedBufferToScript(_camBuffer, CoreWebView2SharedBufferAccess.ReadWrite, null);
                    break;
                case "camFrame":
                {
                    int w = (int)L("w"), h = (int)L("h");
                    var inUse = _camBuffer != null && w > 0 && h > 0 && w <= 1920 && h <= 1080 && _vcam.Send(_camBuffer.Buffer, w, h);
                    Send(new { type = "camAck", inUse });
                    break;
                }
                case "camDriver":
                    try
                    {
                        if (B("install")) await VirtualCamera.Install(); else await VirtualCamera.Remove();
                        Send(new { type = "toast", text = B("install") ? "Zlink Camera installed. Restart the app that will use it." : "Zlink Camera removed." });
                    }
                    catch (System.ComponentModel.Win32Exception) { Send(new { type = "toast", text = "Cancelled. Administrator permission is needed." }); }
                    catch (Exception ex) { Send(new { type = "toast", text = ex.Message }); }
                    Send(CamDriver());
                    break;
                case "camShot":
                {
                    var path = WebcamService.Save(Environment.SpecialFolder.MyPictures, $"Webcam-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png", Convert.FromBase64String(S("data")), false);
                    Send(new { type = "toast", text = "Photo saved to " + path });
                    break;
                }
                case "camRec":
                {
                    var name = S("name");
                    if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^Webcam-[0-9\-]+\.webm$")) break;
                    var path = WebcamService.Save(Environment.SpecialFolder.MyVideos, name, Convert.FromBase64String(S("data")), !B("first"));
                    if (B("first")) Send(new { type = "toast", text = "Recording to " + path });
                    break;
                }
                case "pair":
                    Send(new { type = "log", text = await _scrcpy.Pair(S("addr"), S("code")) });
                    break;
                case "connect":
                    Send(new { type = "log", text = await _scrcpy.Connect(S("addr")) });
                    await Refresh();
                    break;
                case "wireless":
                    Send(new { type = "log", text = await _scrcpy.GoWireless(S("serial")) });
                    await Refresh();
                    break;
                case "start":
                    _scrcpy.Start(S("serial"), r.GetProperty("opts"), null, S("title"));
                    break;
                case "stop":
                    _scrcpy.Stop(S("serial"));
                    break;

                // ----- phone information, controls, apps, SMS -----
                case "info": Send(await _phone.Snapshot(S("serial"))); break;
                case "ping": Send(await _phone.Ping(S("serial"))); break;
                case "dnd": Send(await _phone.Dnd(S("serial"), B("on"))); break;
                case "torch": Send(await _phone.Torch(S("serial"))); break;
                case "power": Send(await _phone.Power(S("serial"), S("action"))); break;
                case "sms": Send(await _phone.SmsList(S("serial"))); break;
                case "smsSend": Send(await _phone.SmsSend(S("serial"), S("to"), S("text"))); break;
                case "apps": Send(await _phone.Apps(S("serial"))); break;
                case "appicons":
                {
                    var pk = r.GetProperty("pkgs").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                    _ = _phone.AppIcons(S("serial"), pk);
                    break;
                }
                case "appLaunch":
                    if (_scrcpy.IsRunning(S("serial"))) await _phone.AppLaunch(S("serial"), S("pkg"), S("activity"));
                    else _scrcpy.Start(S("serial"), r.GetProperty("opts"), S("pkg"), S("title"));
                    break;

                // ----- app behaviour -----
                case "monitor":
                {
                    var auto = r.TryGetProperty("auto", out var arr) && arr.ValueKind == JsonValueKind.Array
                        ? arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                        : Array.Empty<string>();
                    _monitor.Configure(B("notifs"), B("calls"), auto);
                    _keepTray = B("tray");
                    break;
                }
                case "mini": SetMini(B("on")); break;
                case "theme": SetTheme(B("dark")); break;

                // ----- file transfer -----
                case "list":
                    try { Send(await _files.List(S("serial"), S("kind"))); }
                    catch (Exception ex)
                    {
                        Send(new { type = "list", kind = S("kind"), serial = S("serial"), items = Array.Empty<object>(), error = ex.Message });
                    }
                    break;
                case "thumb":
                    _ = _files.Thumb(S("serial"), S("path"), L("size"), L("mtime"));
                    break;
                case "preview":
                    _ = _files.Preview(S("serial"), S("path"), L("size"));
                    break;
                case "pull":
                {
                    var items = r.GetProperty("items").EnumerateArray()
                        .Select(x => new RemoteFile(x.GetProperty("path").GetString() ?? "", x.GetProperty("size").GetInt64()))
                        .Where(x => x.Path.Length > 0).ToList();
                    var dest = S("dest");
                    if (string.IsNullOrWhiteSpace(dest)) dest = DefaultSaveDir;
                    _ = _files.Pull(S("serial"), items, dest);
                    break;
                }
                case "pickFiles":
                {
                    var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose files to send to the phone" };
                    if (dlg.ShowDialog(this) == true) _ = _files.Push(S("serial"), dlg.FileNames, S("dest"));
                    break;
                }
                case "dropped":
                {
                    var paths = (extra ?? Array.Empty<object>()).OfType<CoreWebView2File>().Select(f => f.Path).ToList();
                    if (paths.Count > 0) _ = _files.Push(S("serial"), paths, S("dest"));
                    break;
                }
                case "pclist":
                    try { Send(await _pc.List(S("kind"))); }
                    catch (Exception ex) { Send(new { type = "pclist", kind = S("kind"), items = Array.Empty<object>(), error = ex.Message }); }
                    break;
                case "pcthumb":
                    _ = _pc.Thumb(S("path"), L("size"), L("mtime"));
                    break;
                case "pcpreview":
                    _ = _pc.Preview(S("path"), L("size"));
                    break;
                case "pushPaths":
                {
                    var paths = r.GetProperty("paths").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                    if (paths.Count > 0) _ = _files.Push(S("serial"), paths, S("dest"));
                    break;
                }
                case "pickFolder":
                {
                    var dlg = new OpenFolderDialog { Title = "Choose where to save files from the phone" };
                    if (dlg.ShowDialog(this) == true) Send(new { type = "folder", path = dlg.FolderName });
                    break;
                }
                case "openFolder":
                    if (Directory.Exists(S("path"))) Process.Start("explorer.exe", $"\"{S("path")}\"");
                    break;
                case "browse":
                    Send(await _files.Browse(S("serial"), S("path")));
                    break;
                case "mkdir":
                {
                    var err = await _files.Mkdir(S("serial"), S("path"), S("name"));
                    if (err != null) Send(new { type = "toast", text = err });
                    Send(await _files.Browse(S("serial"), S("path")));
                    break;
                }
                case "viewerAct":
                    ViewerAct(S("act"), S("url"), S("name"));
                    break;
                case "wallpaper":
                    _ = _wall.Request(S("serial"), B("refresh"), B("manual"));
                    break;
                case "cancel":
                    _files.Cancel();
                    break;
            }
        }
        catch (Exception ex)
        {
            Send(new { type = "log", text = "Error: " + ex.Message });
        }
    }
}
