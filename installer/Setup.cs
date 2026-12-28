// Zlink Setup / Uninstall
//
// One source file, two programs:
//   - compiled WITH the resource "payload.zip"  -> Zlink-Setup.exe (the installer you share)
//   - compiled WITHOUT it                       -> Uninstall.exe (copied into the install folder)
//
// Written in C# 5 on purpose: that is what the compiler built into Windows
// (C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe) understands.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Zlink Setup")]
[assembly: AssemblyProduct("Zlink")]
[assembly: AssemblyCompany("Zlink")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

static class Theme
{
    // Same palette and glass rims as the app (wwwroot/index.html + glass.css).
    static Color H(string c) { return ColorTranslator.FromHtml(c); }
    public static readonly Color Bg = H("#0a090d"), Card = H("#131118"), Field = H("#060508"),
        Button = H("#1c1924"), ButtonHover = H("#2a2536"), Line = H("#2b2636"), Rim = H("#4d4561"),
        Text = H("#f1eef7"), Dim = H("#958ea6"), Accent = H("#ff6a13"), AccentHover = H("#ff8a45"),
        Ink = H("#160a02"), Bad = H("#ff6b7d"),
        Violet = H("#8b30e8"), Track = H("#2e2939");
    public const string Face = "Segoe UI";

    public static System.Drawing.Drawing2D.GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Panel(Graphics g, RectangleF r, float radius, Color fill, Color rim)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var p = Round(r, radius))
        using (var b = new SolidBrush(fill))
        using (var pen = new Pen(rim))
        {
            g.FillPath(b, p);
            g.DrawPath(pen, p);
        }
    }

    public static Color Mix(Color a, Color b, float t)
    {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
}

// Rounded button that eases into its hover colour and sinks when pressed.
class GlassButton : Button
{
    public Color Base, Hover;
    float t;
    bool over, down;
    readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();

    public GlassButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        anim.Interval = 15;
        anim.Tick += delegate
        {
            t = Math.Max(0, Math.Min(1, t + (over ? 0.14f : -0.14f)));
            if (t <= 0 || t >= 1) anim.Stop();
            Invalidate();
        };
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); over = true; anim.Start(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); over = false; down = false; anim.Start(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Card);
        Color fill = Enabled ? Theme.Mix(Base, Hover, t) : Theme.Button;
        float inset = down ? 2f : 0.5f;
        var r = new RectangleF(inset, inset, Width - 1 - inset * 2, Height - 1 - inset * 2);
        Theme.Panel(e.Graphics, r, Height / 4f, fill, Focused && ShowFocusCues ? Theme.Text : Theme.Mix(fill, Color.White, 0.22f));
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? ForeColor : Theme.Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

// A check box drawn as the app's switch (same move and timing as wwwroot/switch.css).
class GlassSwitch : CheckBox
{
    float left = 1, right = 1, fill = 1, fromLeft = 1, fromRight = 1, fromFill = 1;
    readonly Stopwatch clock = new Stopwatch();
    readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();

    public GlassSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        anim.Interval = 15;
        anim.Tick += delegate
        {
            float s = clock.ElapsedMilliseconds / 1000f, goal = Checked ? 1 : 0;
            float lead = Smooth((s - 0.08f) / 0.34f), tail = Settle((s - 0.2f) / 0.5f);
            left = fromLeft + (goal - fromLeft) * (Checked ? tail : lead);
            right = fromRight + (goal - fromRight) * (Checked ? lead : tail);
            fill = fromFill + (goal - fromFill) * Smooth((s - 0.1f) / 0.44f);
            if (s >= 0.7f) { left = right = fill = goal; anim.Stop(); }
            Invalidate();
        };
    }

    static float Smooth(float t) { t = Math.Max(0, Math.Min(1, t)); return t * t * (3 - 2 * t); }

    // Ease out with a small overshoot.
    static float Settle(float t)
    {
        t = Math.Max(0, Math.Min(1, t)) - 1;
        return 1 + t * t * (2.4f * t + 1.4f);
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        base.OnCheckedChanged(e);
        fromLeft = left; fromRight = right; fromFill = fill;
        clock.Restart();
        anim.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Theme.Card);
        float u = Height / 30f * 0.94f, w = 52 * u, h = 30 * u, y = (Height - h) / 2;
        var track = new RectangleF(0.5f, y, w, h);
        Theme.Panel(g, track, h / 2, Theme.Track, Focused && ShowFocusCues ? Theme.Text : Theme.Track);
        if (fill > 0.01f)
            Theme.Panel(g, new RectangleF(track.X, y, h + (w - h) * fill, h), h / 2, Theme.Violet, Theme.Violet);

        float x1 = (3 + 22 * left) * u, x2 = (27 + 22 * right) * u, k = h - 6 * u;
        Theme.Panel(g, new RectangleF(x1, y + 3 * u, Math.Max(k, x2 - x1), k), k / 2, Color.White, Color.White);

        TextRenderer.DrawText(g, Text, Font, new Rectangle((int)w + 10, 0, Width - (int)w - 10, Height), ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
    }
}

static class App
{
    public const string Name = "Zlink";
    public const string Version = "1.0.0";
    public const string ExeName = "Zlink.exe";
    public const string UninstallExe = "Uninstall.exe";
    public const string ManifestFile = ".phonelink-files";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Zlink";

    public static string DefaultDir()
    {
        // Upgrade in place if it is already installed.
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(UninstallKey))
            {
                if (k != null)
                {
                    string old = k.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(old)) return old;
                }
            }
        }
        catch { }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", Name);
    }

    public static string DesktopLink()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk");
    }

    public static string StartMenuLink()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk");
    }

    static string WithSep(string dir)
    {
        string full = Path.GetFullPath(dir);
        if (!full.EndsWith(Path.DirectorySeparatorChar.ToString())) full += Path.DirectorySeparatorChar;
        return full;
    }

    // Closes Zlink and the adb / scrcpy it started, only if they run from this folder.
    public static void StopApp(string dir)
    {
        string prefix = WithSep(dir);
        string[] names = { "Zlink", "scrcpy", "adb" };
        foreach (string name in names)
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                try
                {
                    string path = p.MainModule.FileName;
                    if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        p.WaitForExit(4000);
                    }
                }
                catch { }
            }
        }
    }

    // Deletes exactly the files a previous install wrote (listed in the manifest),
    // never anything else, so a wrong folder choice cannot cost anyone their files.
    public static void RemoveInstalled(string dir)
    {
        string mf = Path.Combine(dir, ManifestFile);
        if (!File.Exists(mf)) return;

        string self = "";
        try { self = Path.GetFullPath(Application.ExecutablePath); } catch { }
        string root = Path.GetFullPath(dir);
        HashSet<string> dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rel in File.ReadAllLines(mf))
        {
            if (string.IsNullOrWhiteSpace(rel)) continue;
            string path;
            try { path = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))); }
            catch { continue; }
            if (!path.StartsWith(WithSep(root), StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch { }

            string parent = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(parent) &&
                   parent.Length > root.Length &&
                   parent.StartsWith(WithSep(root), StringComparison.OrdinalIgnoreCase))
            {
                dirs.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }

        foreach (string d in dirs.OrderByDescending(x => x.Length))
        {
            try
            {
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
                    Directory.Delete(d, false);
            }
            catch { }
        }
    }

    // Plain COM late binding, so no interop assembly is needed.
    public static void CreateShortcut(string lnk, string target, string workDir, string description)
    {
        Type shell = Type.GetTypeFromProgID("WScript.Shell");
        object sh = Activator.CreateInstance(shell);
        object sc = shell.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
        Type st = sc.GetType();
        st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
        st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
        st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
        st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
        st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
    }

    public static void DeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // Zlink's window is a WebView2. Windows 11 and most updated Windows 10 already have it.
    public static bool WebView2Installed()
    {
        const string guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        string[] keys =
        {
            @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + guid,
            @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + guid
        };
        RegistryKey[] hives = { Registry.LocalMachine, Registry.CurrentUser };
        foreach (RegistryKey hive in hives)
        {
            foreach (string key in keys)
            {
                try
                {
                    using (RegistryKey k = hive.OpenSubKey(key))
                    {
                        if (k == null) continue;
                        string pv = k.GetValue("pv") as string;
                        if (!string.IsNullOrEmpty(pv) && pv != "0.0.0.0") return true;
                    }
                }
                catch { }
            }
        }
        return false;
    }

    public static bool InstallWebView2()
    {
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            string tmp = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");
            using (WebClient wc = new WebClient())
                wc.DownloadFile("https://go.microsoft.com/fwlink/p/?LinkId=2124703", tmp);
            ProcessStartInfo psi = new ProcessStartInfo(tmp, "/silent /install");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                if (!p.WaitForExit(240000)) return false;
            }
            DeleteQuiet(tmp);
            return WebView2Installed();
        }
        catch { return false; }
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try { Environment.CurrentDirectory = Path.GetTempPath(); } catch { }

        if (!Environment.Is64BitOperatingSystem)
        {
            MessageBox.Show("Zlink needs 64-bit Windows 10 or newer.", "Zlink", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        bool hasPayload = Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("payload.zip");
        if (hasPayload) Application.Run(new SetupForm());
        else RunUninstall();
    }

    static void RunUninstall()
    {
        string exe = Application.ExecutablePath;
        string dir = Path.GetDirectoryName(exe);

        DialogResult ask = MessageBox.Show(
            "Remove Zlink from this PC?\n\nThe app and its shortcuts will be deleted. " +
            "Files you saved to Downloads\\Zlink are not touched.",
            "Uninstall Zlink", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (ask != DialogResult.Yes) return;

        try
        {
            App.StopApp(dir);
            App.RemoveInstalled(dir);
            App.DeleteQuiet(App.DesktopLink());
            App.DeleteQuiet(App.StartMenuLink());
            Registry.CurrentUser.DeleteSubKeyTree(App.UninstallKey, false);

            string tmp = Path.GetTempPath();
            string[] caches = { "Zlink-cache", "Zlink-WebView2" };
            foreach (string c in caches)
            {
                try { Directory.Delete(Path.Combine(tmp, c), true); } catch { }
            }

            // This program is the one file still running, so a hidden cmd removes it a moment after we exit.
            string cmd = "/c ping 127.0.0.1 -n 3 >nul & del /f /q \"" + exe + "\" & del /f /q \"" +
                         Path.Combine(dir, App.ManifestFile) + "\" & rmdir \"" + dir + "\"";
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", cmd);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Uninstall could not finish:\n\n" + ex.Message, "Uninstall Zlink",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        MessageBox.Show("Zlink has been removed.", "Uninstall Zlink", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}

// Rounded progress line.
class ThinBar : Control
{
    double value;

    public ThinBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public double Value
    {
        get { return value; }
        set { this.value = Math.Max(0, Math.Min(1, value)); Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Card);
        Theme.Panel(e.Graphics, new RectangleF(0, 0, Width - 1, Height - 1), (Height - 1) / 2f, Theme.Button, Theme.Button);
        float w = (float)((Width - 1) * value);
        if (w >= Height)
            Theme.Panel(e.Graphics, new RectangleF(0, 0, w, Height - 1), (Height - 1) / 2f, Theme.Accent, Theme.Accent);
    }
}

class SetupForm : Form
{
    TextBox dirBox;
    Button browse, install, cancel;
    CheckBox chkDesktop, chkStart, chkRun;
    readonly System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer();
    Label lblWhere, status;
    ThinBar bar;
    bool busy, finished;
    long lastTick;

    public SetupForm()
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Zlink Setup";
        BackColor = Theme.Bg;
        DoubleBuffered = true;
        Opacity = 0;
        fade.Interval = 15;
        fade.Tick += delegate { Opacity = Math.Min(1, Opacity + 0.08); if (Opacity >= 1) fade.Stop(); };
        Shown += delegate { fade.Start(); };
        ForeColor = Theme.Text;
        Font = new Font(Theme.Face, 9.5F);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(540, 384);

        Icon appIcon = null;
        try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        if (appIcon != null)
        {
            Icon = appIcon;
            PictureBox pic = new PictureBox();
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.Bounds = new Rectangle(32, 28, 44, 44);
            try { pic.Image = new Icon(appIcon, 48, 48).ToBitmap(); } catch { pic.Image = appIcon.ToBitmap(); }
            Controls.Add(pic);
        }

        Label title = MakeLabel("Zlink", 17F, FontStyle.Bold, Theme.Text, new Rectangle(90, 24, 400, 32));
        Label sub = MakeLabel("Setup  \u00B7  version " + App.Version, 9F, FontStyle.Regular, Theme.Dim, new Rectangle(91, 56, 400, 20));
        Controls.Add(title);
        Controls.Add(sub);

        Label about = MakeLabel(
            "Mirror your Android phone on this PC, control it with the mouse and keyboard, and move files in both directions.",
            10F, FontStyle.Regular, Theme.Text, new Rectangle(32, 100, 476, 44));
        Controls.Add(about);

        lblWhere = MakeLabel("Install to", 9F, FontStyle.Regular, Theme.Dim, new Rectangle(32, 160, 300, 20));
        Controls.Add(lblWhere);

        dirBox = new TextBox();
        dirBox.BorderStyle = BorderStyle.None;
        dirBox.BackColor = Theme.Field;
        dirBox.ForeColor = Theme.Text;
        dirBox.Font = new Font(Theme.Face, 10F);
        dirBox.Bounds = new Rectangle(42, 189, 354, 20);
        dirBox.Text = App.DefaultDir();
        Controls.Add(dirBox);

        browse = MakeButton("Change...", Theme.Button, Theme.ButtonHover, Theme.Text, new Rectangle(412, 183, 96, 30));
        browse.Click += OnBrowse;
        Controls.Add(browse);

        chkDesktop = MakeCheck("Desktop shortcut", new Rectangle(32, 232, 300, 24));
        chkStart = MakeCheck("Start menu shortcut", new Rectangle(32, 260, 300, 24));
        chkRun = MakeCheck("Open Zlink now", new Rectangle(32, 232, 300, 24));
        chkRun.Visible = false;
        Controls.Add(chkDesktop);
        Controls.Add(chkStart);
        Controls.Add(chkRun);

        bar = new ThinBar();
        bar.Bounds = new Rectangle(32, 305, 476, 7);
        Controls.Add(bar);

        status = MakeLabel("Ready to install. No administrator rights needed.", 9F, FontStyle.Regular, Theme.Dim, new Rectangle(32, 318, 230, 40));
        Controls.Add(status);

        cancel = MakeButton("Cancel", Theme.Button, Theme.ButtonHover, Theme.Text, new Rectangle(284, 324, 100, 36));
        cancel.Click += delegate { Close(); };
        Controls.Add(cancel);

        install = MakeButton("Install", Theme.Accent, Theme.AccentHover, Theme.Ink, new Rectangle(392, 324, 116, 36));
        install.Font = new Font(Theme.Face, 9.5F, FontStyle.Bold);
        install.Click += OnInstallClick;
        Controls.Add(install);

        AcceptButton = install;
        CancelButton = cancel;
        FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) e.Cancel = true; };
    }

    Label MakeLabel(string text, float size, FontStyle style, Color color, Rectangle r)
    {
        Label l = new Label();
        l.Text = text;
        l.Font = new Font(Theme.Face, size, style);
        l.ForeColor = color;
        l.BackColor = Color.Transparent;
        l.Bounds = r;
        l.AutoSize = false;
        return l;
    }

    CheckBox MakeCheck(string text, Rectangle r)
    {
        CheckBox c = new GlassSwitch();
        c.Text = text;
        c.Checked = true;
        c.ForeColor = Theme.Text;
        c.BackColor = Color.Transparent;
        c.Font = new Font(Theme.Face, 10F);
        c.Bounds = r;
        return c;
    }

    Button MakeButton(string text, Color back, Color hover, Color fore, Rectangle r)
    {
        GlassButton b = new GlassButton();
        b.Text = text;
        b.Base = back;
        b.Hover = hover;
        b.ForeColor = fore;
        b.Cursor = Cursors.Hand;
        b.Bounds = r;
        return b;
    }

    // Glass card behind everything, and the frame around the folder box.
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        float k = ClientSize.Width / 540f;
        Theme.Panel(e.Graphics, new RectangleF(14 * k, 14 * k, ClientSize.Width - 28 * k, ClientSize.Height - 28 * k), 16 * k, Theme.Card, Theme.Line);
        using (Pen top = new Pen(Theme.Rim)) e.Graphics.DrawLine(top, 30 * k, 14 * k, ClientSize.Width - 30 * k, 14 * k);
        if (!finished)
            Theme.Panel(e.Graphics, new RectangleF(32 * k, 183 * k, 372 * k, 31 * k), 9 * k, Theme.Field, Theme.Line);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1; // dark title bar, like the app
        try { DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    void OnBrowse(object sender, EventArgs e)
    {
        using (FolderBrowserDialog fb = new FolderBrowserDialog())
        {
            fb.Description = "Choose where to install Zlink";
            fb.ShowNewFolderButton = true;
            try { if (Directory.Exists(dirBox.Text)) fb.SelectedPath = dirBox.Text; } catch { }
            if (fb.ShowDialog(this) == DialogResult.OK)
            {
                string picked = fb.SelectedPath;
                // Always give the app its own folder so uninstall and upgrades stay tidy.
                if (!string.Equals(Path.GetFileName(picked.TrimEnd('\\', '/')), App.Name, StringComparison.OrdinalIgnoreCase))
                    picked = Path.Combine(picked, App.Name);
                dirBox.Text = picked;
            }
        }
    }

    void OnInstallClick(object sender, EventArgs e)
    {
        if (finished)
        {
            if (chkRun.Checked) LaunchApp();
            Close();
            return;
        }

        string dir;
        try { dir = Path.GetFullPath(dirBox.Text.Trim()); }
        catch
        {
            MessageBox.Show("That folder path is not valid.", "Zlink Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        bool desk = chkDesktop.Checked, start = chkStart.Checked;
        busy = true;
        dirBox.Enabled = false;
        browse.Enabled = false;
        chkDesktop.Enabled = false;
        chkStart.Enabled = false;
        install.Enabled = false;
        cancel.Enabled = false;
        status.ForeColor = Theme.Dim;
        bar.Value = 0;

        Thread t = new Thread(delegate()
        {
            try
            {
                Run(dir, desk, start);
                BeginInvoke(new MethodInvoker(delegate { Finish(dir, null); }));
            }
            catch (Exception ex)
            {
                BeginInvoke(new MethodInvoker(delegate { Finish(dir, ex); }));
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    void SetStatus(string text, double progress)
    {
        BeginInvoke(new MethodInvoker(delegate
        {
            status.Text = text;
            if (progress >= 0) bar.Value = progress;
        }));
    }

    void Run(string dir, bool desktopLink, bool startLink)
    {
        Assembly asm = Assembly.GetExecutingAssembly();

        SetStatus("Closing Zlink if it is running...", 0.01);
        App.StopApp(dir);

        SetStatus("Preparing the folder...", 0.02);
        App.RemoveInstalled(dir);
        Directory.CreateDirectory(dir);

        List<string> written = new List<string>();
        string root = Path.GetFullPath(dir);
        string rootSep = root.EndsWith("\\") ? root : root + "\\";
        long installedBytes = 0;

        using (Stream payload = asm.GetManifestResourceStream("payload.zip"))
        using (ZipArchive zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            long total = 0;
            foreach (ZipArchiveEntry en in zip.Entries) total += en.Length;
            if (total < 1) total = 1;
            long done = 0;
            byte[] buf = new byte[81920];

            foreach (ZipArchiveEntry en in zip.Entries)
            {
                string rel = en.FullName.Replace('\\', '/');
                string dest = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(rootSep, StringComparison.OrdinalIgnoreCase)) continue; // never write outside the folder

                if (rel.EndsWith("/"))
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                using (Stream src = en.Open())
                using (FileStream dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        dst.Write(buf, 0, n);
                        done += n;
                        long now = Environment.TickCount;
                        if (now - lastTick > 60)
                        {
                            lastTick = now;
                            SetStatus("Copying files...  " + (int)(done * 100 / total) + "%", 0.04 + 0.88 * done / total);
                        }
                    }
                }
                written.Add(rel);
                installedBytes += en.Length;
            }
        }

        written.Add(App.ManifestFile);
        File.WriteAllLines(Path.Combine(root, App.ManifestFile), written.ToArray());

        if (!App.WebView2Installed())
        {
            SetStatus("Installing the Microsoft WebView2 runtime...", 0.94);
            if (!App.InstallWebView2())
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    MessageBox.Show(this,
                        "Zlink is installed, but the Microsoft WebView2 runtime could not be downloaded.\n\n" +
                        "Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and Zlink will start.",
                        "Zlink Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }));
            }
        }

        SetStatus("Creating shortcuts...", 0.97);
        string exe = Path.Combine(root, App.ExeName);
        if (desktopLink) App.CreateShortcut(App.DesktopLink(), exe, root, "Mirror and control your Android phone");
        else App.DeleteQuiet(App.DesktopLink());
        if (startLink) App.CreateShortcut(App.StartMenuLink(), exe, root, "Mirror and control your Android phone");
        else App.DeleteQuiet(App.StartMenuLink());

        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(App.UninstallKey))
        {
            k.SetValue("DisplayName", App.Name);
            k.SetValue("DisplayVersion", App.Version);
            k.SetValue("Publisher", App.Name);
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", root);
            k.SetValue("UninstallString", "\"" + Path.Combine(root, App.UninstallExe) + "\"");
            k.SetValue("EstimatedSize", (int)(installedBytes / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        SetStatus("Done.", 1.0);
    }

    void Finish(string dir, Exception error)
    {
        busy = false;
        if (error != null)
        {
            status.Text = "Setup stopped: " + error.Message;
            status.ForeColor = Theme.Bad;
            bar.Value = 0;
            dirBox.Enabled = true;
            browse.Enabled = true;
            chkDesktop.Enabled = true;
            chkStart.Enabled = true;
            install.Enabled = true;
            install.Text = "Try again";
            cancel.Enabled = true;
            return;
        }

        finished = true;
        Invalidate();
        bar.Value = 1;
        status.Text = "Zlink is installed.";
        lblWhere.Visible = false;
        dirBox.Visible = false;
        browse.Visible = false;
        chkDesktop.Visible = false;
        chkStart.Visible = false;
        chkRun.Visible = true;
        cancel.Visible = false;
        install.Enabled = true;
        install.Text = "Finish";
        AcceptButton = install;
    }

    void LaunchApp()
    {
        try
        {
            string root = Path.GetFullPath(dirBox.Text.Trim());
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(root, App.ExeName));
            psi.WorkingDirectory = root;
            psi.UseShellExecute = true;
            Process.Start(psi);
        }
        catch { }
    }
}
