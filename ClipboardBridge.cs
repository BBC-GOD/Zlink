using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Zlink;

/// <summary>The Windows half of clipboard sync: notices copies on this PC and writes what arrives from the phone.</summary>
public sealed class ClipboardBridge
{
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr hwnd);

    static string ClipDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zlink", "clips");

    readonly ClipboardService _phone;
    readonly Action<object> _send;
    readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(200) };
    string _last = "";      // what both sides already have, so it is not bounced back

    public bool Enabled, ToPc = true, ToPhone = true;

    public ClipboardBridge(Window window, ClipboardService phone, Action<object> send)
    {
        _phone = phone; _send = send;
        _settle.Tick += (_, _) => { _settle.Stop(); Read(); };
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        AddClipboardFormatListener(source!.Handle);
        source!.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            // apps often write the clipboard in several steps, so read once it goes quiet
            if (msg == 0x031D && Enabled) { _settle.Stop(); _settle.Start(); }
            return IntPtr.Zero;
        });
        phone.PhoneText += text => window.Dispatcher.BeginInvoke(() => FromPhone(text));
        phone.State += (on, problem) => send(new { type = "clipState", on, problem, serial = phone.Serial });
    }

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    void FromPhone(string text)
    {
        if (!Enabled) return;
        _send(new { type = "clip", kind = "text", text, from = "phone", time = Now });
        if (ToPc && text != _last) { _last = text; Set(() => Clipboard.SetText(text)); }
    }

    void Read()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            // password managers mark secrets with these so that clipboard tools leave them alone
            if (data == null || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return;
            if (data.GetData("CanIncludeInClipboardHistory") is MemoryStream allow && allow.Length >= 4 && allow.ReadByte() == 0) return;

            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (text.Length == 0 || text.Length > 200_000 || text == _last) return;
                _last = text;
                _send(new { type = "clip", kind = "text", text, from = "pc", time = Now });
                if (ToPhone) _phone.Send(text);
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image) Keep(image);
        }
        catch (ExternalException) { }   // another app is holding the clipboard
    }

    void Keep(BitmapSource image)
    {
        var png = Png(image);
        var name = Convert.ToHexString(SHA256.HashData(png))[..24] + ".png";
        Directory.CreateDirectory(ClipDir);
        File.WriteAllBytes(Path.Combine(ClipDir, name), png);
        var scale = Math.Min(1.0, 160.0 / Math.Max(image.PixelWidth, image.PixelHeight));
        var thumb = Png(new TransformedBitmap(image, new ScaleTransform(scale, scale)));
        _send(new { type = "clip", kind = "image", file = name, thumb = "data:image/png;base64," + Convert.ToBase64String(thumb), text = $"Image {image.PixelWidth} × {image.PixelHeight}", from = "pc", time = Now });
    }

    static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var m = new MemoryStream();
        encoder.Save(m);
        return m.ToArray();
    }

    static void Set(Action write)
    {
        try { write(); } catch (ExternalException) { }
    }

    /// <summary>The saved image for a history entry, or null. Only names we made are accepted.</summary>
    public static string? FileFor(string name)
    {
        var path = Path.Combine(ClipDir, Path.GetFileName(name));
        return name.Length > 0 && File.Exists(path) ? path : null;
    }

    public void CopyText(string text) { _last = text; Set(() => Clipboard.SetText(text)); }

    public void CopyImage(string name)
    {
        if (FileFor(name) is not { } path) return;
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.UriSource = new Uri(path); bitmap.EndInit();
        Set(() => Clipboard.SetImage(bitmap));
    }

    public static void Forget(string name)
    {
        try { if (FileFor(name) is { } path) File.Delete(path); } catch (IOException) { }
    }
}
