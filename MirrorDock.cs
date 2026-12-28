using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Zlink;

/// <summary>Glass control panel that stays beside the scrcpy mirror window.</summary>
sealed class MirrorDock : Window
{
    static readonly Dictionary<string, MirrorDock> Open = new();

    public static void Sync(Scrcpy s, string serial)
    {
        var on = s.IsRunning(serial);
        if (on && !Open.ContainsKey(serial)) { var d = new MirrorDock(s, serial); Open[serial] = d; d.Show(); }
        else if (!on && Open.TryGetValue(serial, out var d)) d.Close();
    }

    readonly Scrcpy _s;
    readonly string _serial;
    readonly WebView2 _web = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(60) };

    MirrorDock(Scrcpy s, string serial)
    {
        _s = s; _serial = serial;
        Title = "Mirror controls"; Width = 300; Height = 640;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; ShowActivated = false;
        Left = Top = -10000;
        Content = _web;
        Loaded += async (_, _) => await Init();
        _timer.Tick += (_, _) => Follow();
        Closed += (_, _) => { _timer.Stop(); Open.Remove(_serial); _web.Dispose(); };
    }

    async System.Threading.Tasks.Task Init()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Path.GetTempPath(), "Zlink-WebView2"));
            await _web.EnsureCoreWebView2Async(env);
            var wv = _web.CoreWebView2;
            wv.Settings.AreDefaultContextMenusEnabled = false;
            wv.SetVirtualHostNameToFolderMapping("phonelink.app", Path.Combine(AppContext.BaseDirectory, "wwwroot"), CoreWebView2HostResourceAccessKind.Allow);
            wv.WebMessageReceived += async (_, e) =>
            {
                try { await Act(e.TryGetWebMessageAsString()); }
                catch { }
            };
            wv.Navigate("https://phonelink.app/mirror.html");
            _timer.Start();
        }
        catch { Close(); }
    }

    async System.Threading.Tasks.Task Act(string cmd)
    {
        string[] shell = cmd switch
        {
            "back" => new[] { "input", "keyevent", "4" },
            "home" => new[] { "input", "keyevent", "3" },
            "recent" => new[] { "input", "keyevent", "187" },
            "power" => new[] { "input", "keyevent", "26" },
            "volup" => new[] { "input", "keyevent", "24" },
            "voldown" => new[] { "input", "keyevent", "25" },
            "notif" => new[] { "cmd", "statusbar", "expand-notifications" },
            "quick" => new[] { "cmd", "statusbar", "expand-settings" },
            _ => Array.Empty<string>()
        };
        if (cmd == "stop") _s.Stop(_serial);
        else if (cmd == "shot")
        {
            var (code, png) = await Scrcpy.RunAdbBytes(new[] { "-s", _serial, "exec-out", "screencap", "-p" }, 15);
            if (code != 0 || png.Length == 0) return;
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), $"Phone-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await File.WriteAllBytesAsync(file, png);
            _ = _web.CoreWebView2?.ExecuteScriptAsync("saved()");
        }
        else if (shell.Length > 0)
        {
            var args = new List<string> { "-s", _serial, "shell" };
            args.AddRange(shell);
            await Scrcpy.RunAdb(args, 10);
        }
    }

    (int X, int Y, int W, int H, bool Top) _placed; // skip window calls when nothing moved

    void Follow()
    {
        var p = _s.Proc(_serial);
        if (p == null) { Close(); return; }
        p.Refresh();
        var target = p.MainWindowHandle;
        var me = new WindowInteropHelper(this).Handle;
        if (target == IntPtr.Zero || IsIconic(target) || !GetWindowRect(target, out var r)) { Hide(); return; }

        var mi = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromWindow(target, 2), ref mi);
        var w = mi.Work;
        if (r.Left <= w.Left && r.Right >= w.Right && r.Bottom - r.Top >= w.Bottom - w.Top) { Hide(); return; } // fullscreen
        if (!IsVisible) Show();

        var scale = GetDpiForWindow(target) / 96.0;
        int width = (int)(300 * scale), height = Math.Min((int)(660 * scale), w.Bottom - w.Top);
        int x = r.Right + 8;
        if (x + width > w.Right) x = r.Left - width - 8;
        if (x < w.Left) x = w.Right - width;
        int y = Math.Clamp(r.Top, w.Top, w.Bottom - height);

        var front = GetForegroundWindow();
        var next = (x, y, width, height, front == target || front == me);
        if (next == _placed && IsVisible) return;
        _placed = next;
        Topmost = next.Item5;
        SetWindowPos(me, IntPtr.Zero, x, y, width, height, 0x0014); // keep z-order, don't take focus
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref MonitorInfo mi);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
}
