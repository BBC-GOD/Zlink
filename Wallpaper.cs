using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zlink;

/// <summary>
/// Gets the phone wallpaper for the mirror tab. First it tries to read the wallpaper file directly
/// (works on rooted phones, emulators and some custom ROMs). If the phone refuses, the Capture wallpaper
/// button presses Home once and keeps a soft, cropped snapshot of the home screen instead.
/// It also analyses the picture and returns two dominant colours for the glow around the phone.
/// </summary>
public sealed class WallpaperService
{
    readonly Scrcpy _adb;
    readonly string _dir;
    public event Action<object>? Message;

    public WallpaperService(Scrcpy adb, string cacheDir)
    {
        _adb = adb;
        _dir = Path.Combine(cacheDir, "wallpaper");
        Directory.CreateDirectory(_dir);
    }

    static string Key(string serial) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(serial)))[..16];
    static void Del(string p) { try { File.Delete(p); } catch { } }

    /// <param name="refresh">Throw away what is cached and read again.</param>
    /// <param name="manual">The user pressed the button: the screen may be woken and errors are reported.</param>
    public async Task Request(string serial, bool refresh, bool manual)
    {
        try
        {
            var key = Key(serial);
            var sys = Path.Combine(_dir, key + "-wallpaper.jpg");
            var cap = Path.Combine(_dir, key + "-capture.jpg");
            var nosys = Path.Combine(_dir, key + ".nosys");
            await _adb.Adb("start-server");
            if (refresh) { Del(sys); Del(nosys); }

            // 1. direct read (rooted phones, emulators, some ROMs)
            if (File.Exists(sys) || (!File.Exists(nosys) && await TrySystem(serial, sys)))
            {
                Emit(serial, sys, "wallpaper", manual);
                return;
            }
            File.WriteAllText(nosys, "1");

            // 2. show the last snapshot at once, then take a fresh one automatically
            if (!refresh && File.Exists(cap)) Emit(serial, cap, "capture", false);

            if (manual) { await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "input keyevent KEYCODE_WAKEUP" }, 8); await Task.Delay(600); }
            var (awake, locked) = await PhoneState(serial);
            if (locked || (!awake && !manual))
            {
                // the phone is asleep or locked: wait and let the page ask again
                Message?.Invoke(new { type = "wallpaper", serial, url = (string?)null, manual, needsHome = manual, retry = !manual });
                return;
            }
            if (await TryCapture(serial, cap)) Emit(serial, cap, "capture", manual);
            else Message?.Invoke(new { type = "wallpaper", serial, url = (string?)null, manual, error = manual ? "Could not read the wallpaper" : null });
        }
        catch (Exception ex)
        {
            Message?.Invoke(new { type = "wallpaper", serial, url = (string?)null, manual, error = ex.Message });
        }
    }

    void Emit(string serial, string file, string source, bool manual)
    {
        var (a, b) = Analyze(file);
        var v = File.GetLastWriteTimeUtc(file).Ticks;
        Message?.Invoke(new
        {
            type = "wallpaper", serial, manual, source, a, b,
            url = $"https://cache.phonelink.app/wallpaper/{Path.GetFileName(file)}?v={v}"
        });
    }

    // Normal phones refuse; rooted phones, emulators and some ROMs allow it.
    async Task<bool> TrySystem(string serial, string outJpg)
    {
        string[] cmds =
        {
            "cat /data/system/users/0/wallpaper_orig",
            "cat /data/system/users/0/wallpaper",
            "su -c 'cat /data/system/users/0/wallpaper_orig'",
            "su -c 'cat /data/system/users/0/wallpaper'",
        };
        foreach (var c in cmds)
        {
            var (_, data) = await Scrcpy.RunAdbBytes(new[] { "-s", serial, "exec-out", c }, 20);
            if (data.Length > 4096 && Save(data, outJpg, soft: false)) return true;
        }
        return false;
    }

    async Task<(bool Awake, bool Locked)> PhoneState(string serial)
    {
        var (_, power) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "dumpsys power" }, 15);
        var awake = Regex.IsMatch(power, @"mWakefulness=Awake") || Regex.IsMatch(power, @"Display Power: state=ON");
        var (_, win) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "dumpsys window" }, 20);
        var locked = Regex.IsMatch(win, @"(mShowingLockscreen|isKeyguardShowing|mKeyguardShowing|mDreamingLockscreen)=true");
        return (awake, locked);
    }

    async Task<bool> TryCapture(string serial, string outJpg)
    {
        await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "input keyevent KEYCODE_HOME" }, 8);
        await Task.Delay(900);
        var (_, data) = await Scrcpy.RunAdbBytes(new[] { "-s", serial, "exec-out", "screencap -p" }, 20);
        return data.Length > 4096 && Save(data, outJpg, soft: true);
    }

    /// <summary>Saves a JPEG. Soft mode crops the status and navigation bars and keeps only a tiny picture so icons melt into colour.</summary>
    static bool Save(byte[] data, string dst, bool soft)
    {
        try
        {
            using var ms = new MemoryStream(data);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (soft) bmp.DecodePixelWidth = 90; else bmp.DecodePixelHeight = 1200;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            BitmapSource src = bmp;
            if (soft)
            {
                int top = (int)(bmp.PixelHeight * 0.06), height = (int)(bmp.PixelHeight * 0.84);
                var crop = new CroppedBitmap(bmp, new Int32Rect(0, top, bmp.PixelWidth, height));
                crop.Freeze();
                src = crop;
            }

            var enc = new JpegBitmapEncoder { QualityLevel = soft ? 92 : 86 };
            enc.Frames.Add(BitmapFrame.Create(src));
            using var o = File.Create(dst);
            enc.Save(o);
            return true;
        }
        catch { Del(dst); return false; }
    }

    static double Dist((double r, double g, double b) x, (double r, double g, double b) y) =>
        Math.Sqrt((x.r - y.r) * (x.r - y.r) + (x.g - y.g) * (x.g - y.g) + (x.b - y.b) * (x.b - y.b));

    /// <summary>Two dominant, colourful tones from the picture (hex strings).</summary>
    static (string A, string B) Analyze(string file)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = 48;
        bmp.UriSource = new Uri(file);
        bmp.EndInit();
        bmp.Freeze();
        var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);

        var buckets = new Dictionary<int, (int N, long R, long G, long B)>();
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            byte b = px[i], g = px[i + 1], r = px[i + 2];
            int k = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            buckets.TryGetValue(k, out var v);
            buckets[k] = (v.N + 1, v.R + r, v.G + g, v.B + b);
        }

        var ranked = buckets.Values.Select(v =>
        {
            double r = v.R / (double)v.N, g = v.G / (double)v.N, b = v.B / (double)v.N;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double sat = max == 0 ? 0 : (max - min) / max;
            return (r, g, b, score: v.N * (0.25 + sat) * (max > 40 ? 1.0 : 0.2));
        }).OrderByDescending(x => x.score).ToList();

        var picked = new List<(double r, double g, double b)>();
        foreach (var c in ranked)
        {
            if (picked.All(p => Dist(p, (c.r, c.g, c.b)) > 70)) picked.Add((c.r, c.g, c.b));
            if (picked.Count == 2) break;
        }
        if (picked.Count == 0) picked.Add((155, 123, 255));
        if (picked.Count == 1) picked.Add((picked[0].r * .55, picked[0].g * .55, picked[0].b * .55));

        static string Hex((double r, double g, double b) c) => $"#{(int)c.r:X2}{(int)c.g:X2}{(int)c.b:X2}";
        return (Hex(picked[0]), Hex(picked[1]));
    }
}
