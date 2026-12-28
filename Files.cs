using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zlink;

public sealed record RemoteFile(string Path, long Size);

/// <summary>Browsing, previews and transfers between the phone (adb) and this PC.</summary>
public sealed class FileService
{
    const string Root = "/storage/emulated/0/";
    static readonly string RootDir = Root.TrimEnd('/');

    static readonly Dictionary<string, string[]> Exts = new()
    {
        ["photos"] = new[] { "jpg", "jpeg", "png", "webp", "gif", "bmp", "heic", "heif" },
        ["videos"] = new[] { "mp4", "mkv", "mov", "3gp", "webm", "avi", "m4v" },
        ["music"]  = new[] { "mp3", "m4a", "aac", "wav", "flac", "ogg", "opus", "wma" },
        ["files"]  = new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "rtf", "zip", "rar", "7z", "apk", "epub" },
    };

    readonly Scrcpy _adb;
    readonly SemaphoreSlim _thumbGate = new(3);
    CancellationTokenSource _thumbCts = new();
    CancellationTokenSource? _xferCts;
    bool _busy;
    readonly object _lock = new();

    public string CacheDir { get; } = Path.Combine(Path.GetTempPath(), "Zlink-cache");
    public event Action<object>? Message;

    sealed class Meter { public long LastBytes; public double LastT; public double Speed; }

    public FileService(Scrcpy adb)
    {
        _adb = adb;
        foreach (var d in new[] { "thumbs", "media", "tmp", "wallpaper" }) Directory.CreateDirectory(Path.Combine(CacheDir, d));
        // previews and temp files are disposable
        foreach (var d in new[] { "media", "tmp" })
            foreach (var f in Directory.GetFiles(Path.Combine(CacheDir, d)))
                try { File.Delete(f); } catch { }
    }

    // ---------- listing ----------

    public async Task<object> List(string serial, string kind)
    {
        if (!Exts.TryGetValue(kind, out var exts))
            return new { type = "list", kind, serial, items = Array.Empty<object>(), error = "Unknown category" };

        _thumbCts.Cancel();
        _thumbCts = new CancellationTokenSource();
        lock (_tq) _tq.Clear();

        await _adb.Adb("start-server");
        var names = string.Join(" -o ", exts.Select(e => $"-iname '*.{e}'"));
        var cmd = $"find {Root} \\( -path '*/Android/data' -o -path '*/Android/obb' -o -name '.*' \\) -prune -o -type f \\( {names} \\) -exec stat -c '%Y|%s|%n' {{}} + 2>/dev/null";
        var (code, output) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", cmd }, 120);

        var rows = new List<(long M, long S, string P)>();
        foreach (var line in output.Split('\n'))
        {
            var a = line.TrimEnd('\r').Split('|', 3);
            if (a.Length < 3 || !long.TryParse(a[0], out var m) || !long.TryParse(a[1], out var s) || s <= 0) continue;
            if (IsHidden(a[2])) continue;
            rows.Add((m, s, a[2]));
        }

        var items = rows.OrderByDescending(r => r.M).Take(2000)
            .Select(r => new { path = r.P, name = Path.GetFileName(r.P), size = r.S, mtime = r.M }).ToList();
        string? error = items.Count == 0 && code != 0 ? output.Trim() : null;
        return new { type = "list", kind, serial, items, error };
    }

    static bool IsHidden(string p)
    {
        if (!p.StartsWith(Root)) return true;
        if (p.Contains("/Android/data/") || p.Contains("/Android/obb/")) return true;
        return p[Root.Length..].Split('/').Any(seg => seg.StartsWith('.'));
    }

    // ---------- thumbnails and previews ----------

    internal static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..20];

    public bool IsBusy { get { lock (_lock) return _busy; } }

    // Newest request first, so the tiles you just scrolled to load before the ones you left behind.
    readonly LinkedList<(string Serial, string Path, long Size, long Mtime)> _tq = new();
    int _tRunning;
    const int ThumbWorkers = 4;

    public Task Thumb(string serial, string path, long size, long mtime)
    {
        lock (_tq)
        {
            _tq.AddFirst((serial, path, size, mtime));
            while (_tq.Count > 80)
            {
                var drop = _tq.Last!.Value; _tq.RemoveLast();
                Message?.Invoke(new { type = "thumb", path = drop.Path, url = (string?)null, retry = true });
            }
        }
        PumpThumbs();
        return Task.CompletedTask;
    }

    void PumpThumbs()
    {
        lock (_tq)
        {
            while (_tRunning < ThumbWorkers && _tq.Count > 0)
            {
                var job = _tq.First!.Value; _tq.RemoveFirst(); _tRunning++;
                var token = _thumbCts.Token;
                _ = Task.Run(async () =>
                {
                    try { await ThumbWork(job.Serial, job.Path, job.Size, job.Mtime, token); }
                    finally { lock (_tq) _tRunning--; PumpThumbs(); }
                });
            }
        }
    }

    async Task ThumbWork(string serial, string path, long size, long mtime, CancellationToken token)
    {
        var key = Hash($"{serial}|{path}|{size}|{mtime}");
        var file = Path.Combine(CacheDir, "thumbs", key + ".jpg");
        try
        {
            if (!File.Exists(file))
            {
                var tmp = Path.Combine(CacheDir, "tmp", Guid.NewGuid().ToString("N") + SafeExt(path));
                try
                {
                    var (code, _) = await Scrcpy.RunAdb(new[] { "-s", serial, "pull", path, tmp }, 90, token);
                    if (code == 0 && File.Exists(tmp)) MakeThumb(tmp, file);
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            Message?.Invoke(new { type = "thumb", path, url = File.Exists(file) ? $"https://cache.phonelink.app/thumbs/{key}.jpg" : null });
        }
        catch (OperationCanceledException) { }
        catch { Message?.Invoke(new { type = "thumb", path, url = (string?)null }); }
    }

    internal static void MakeThumb(string src, string dst)
    {
        try
        {
            int rotate = 0;
            using (var probe = File.OpenRead(src))
            {
                try
                {
                    var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (frame.Metadata is BitmapMetadata md && md.GetQuery("/app1/ifd/{ushort=274}") is ushort o)
                        rotate = o switch { 6 => 90, 3 => 180, 8 => 270, _ => 0 };
                }
                catch { }
            }

            using var fs = File.OpenRead(src);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 360;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();

            BitmapSource final = bmp;
            if (rotate != 0) { var t = new TransformedBitmap(bmp, new RotateTransform(rotate)); t.Freeze(); final = t; }

            var enc = new JpegBitmapEncoder { QualityLevel = 82 };
            enc.Frames.Add(BitmapFrame.Create(final));
            using var o2 = File.Create(dst);
            enc.Save(o2);
        }
        catch { try { File.Delete(dst); } catch { } }
    }

    internal static string SafeExt(string path)
    {
        var e = Path.GetExtension(path).ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(e, @"^\.[a-z0-9]{1,5}$") ? e : "";
    }

    public async Task Preview(string serial, string path, long size)
    {
        try
        {
            var ext = SafeExt(path);
            var key = Hash($"{serial}|{path}|{size}");
            var file = Path.Combine(CacheDir, "media", key + ext);
            if (!File.Exists(file))
            {
                var part = file + ".part";
                var (code, _) = await Scrcpy.RunAdb(new[] { "-s", serial, "pull", path, part }, 900);
                if (code == 0 && File.Exists(part)) File.Move(part, file, true);
            }
            Message?.Invoke(new { type = "preview", path, url = File.Exists(file) ? $"https://cache.phonelink.app/media/{key}{ext}" : null });
        }
        catch { Message?.Invoke(new { type = "preview", path, url = (string?)null }); }
    }

    // ---------- folder browser (destination picker) ----------

    /// <summary>Accepts only folders inside the phone's shared storage.</summary>
    static string? NormPhone(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        p = p.Trim().TrimEnd('/');
        if (p != RootDir && !p.StartsWith(RootDir + "/")) return null;
        if (p.Split('/').Any(seg => seg == ".." || seg == ".")) return null;
        if (p.Any(char.IsControl)) return null;
        return p;
    }

    public async Task<object> Browse(string serial, string path)
    {
        var p = NormPhone(path);
        if (p == null) return new { type = "browse", path, dirs = Array.Empty<object>(), error = "That folder is not allowed." };
        await _adb.Adb("start-server");
        var (code, o) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", $"find {ShQ(p)} -mindepth 1 -maxdepth 1 -type d 2>/dev/null" }, 25);
        var dirs = o.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith(p + "/"))
            .Select(l => new { name = l[(p.Length + 1)..], path = l })
            .Where(d => d.name.Length > 0 && !d.name.Contains('/') && !d.name.StartsWith('.'))
            .OrderBy(d => d.name, StringComparer.OrdinalIgnoreCase).ToList();
        return new { type = "browse", path = p, dirs, error = dirs.Count == 0 && code != 0 ? o.Trim() : null };
    }

    /// <summary>Creates a folder; returns an error text or null.</summary>
    public async Task<string?> Mkdir(string serial, string parent, string name)
    {
        var p = NormPhone(parent);
        name = (name ?? "").Trim();
        if (p == null || name.Length == 0 || name.Length > 100 || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
            return "Invalid folder name.";
        var (code, o) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "mkdir -p " + ShQ(p + "/" + name) }, 15);
        return code == 0 && o.Trim().Length == 0 ? null : (o.Trim().Length > 0 ? o.Trim() : "Could not create the folder.");
    }

    // ---------- transfers ----------

    public void Cancel() { try { _xferCts?.Cancel(); } catch { } }

    bool Begin(out CancellationToken ct)
    {
        lock (_lock)
        {
            if (_busy) { ct = default; Message?.Invoke(new { type = "log", text = "A transfer is already running." }); return false; }
            _busy = true;
            _xferCts = new CancellationTokenSource();
            ct = _xferCts.Token;
            return true;
        }
    }

    void End() { lock (_lock) { _busy = false; } }

    void Report(string dir, string name, int idx, int count, long done, long total, Meter m, Stopwatch sw)
    {
        var t = sw.Elapsed.TotalSeconds;
        var dt = t - m.LastT;
        if (dt >= 0.25)
        {
            var inst = (done - m.LastBytes) / dt;
            m.Speed = m.Speed == 0 ? inst : m.Speed * 0.7 + inst * 0.3;
            m.LastT = t; m.LastBytes = done;
        }
        var pct = total > 0 ? Math.Min(100.0, done * 100.0 / total) : idx * 100.0 / count;
        var eta = m.Speed > 1 ? Math.Max(0, (total - done) / m.Speed) : 0;
        Message?.Invoke(new { type = "xfer", dir, name, index = idx, count, done, total, pct, speed = m.Speed, eta });
    }

    static string ShQ(string s) => "'" + s.Replace("'", "'\\''") + "'";

    static string Clean(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var c = string.Concat(name.Select(ch => bad.Contains(ch) ? '_' : ch)).Trim();
        return c.Length == 0 ? "file" : c;
    }

    static string Unique(string p)
    {
        if (!File.Exists(p)) return p;
        var d = Path.GetDirectoryName(p)!; var n = Path.GetFileNameWithoutExtension(p); var e = Path.GetExtension(p);
        for (int i = 1; ; i++) { var c = Path.Combine(d, $"{n} ({i}){e}"); if (!File.Exists(c)) return c; }
    }

    public async Task Pull(string serial, List<RemoteFile> items, string dest)
    {
        if (!Begin(out var ct)) return;
        int ok = 0, failed = 0;
        string? local = null;
        long total = items.Sum(i => i.Size), doneBase = 0;
        var sw = Stopwatch.StartNew(); var meter = new Meter();
        try
        {
            Directory.CreateDirectory(dest);
            await _adb.Adb("start-server");
            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var it = items[i];
                var name = Path.GetFileName(it.Path);
                local = Unique(Path.Combine(dest, Clean(name)));
                var job = Scrcpy.RunAdb(new[] { "-s", serial, "pull", it.Path, local }, 7200, ct);
                while (!job.IsCompleted)
                {
                    long cur = File.Exists(local) ? new FileInfo(local).Length : 0;
                    Report("pull", name, i + 1, items.Count, doneBase + Math.Min(cur, it.Size), total, meter, sw);
                    await Task.WhenAny(job, Task.Delay(250));
                }
                var (code, _) = await job;
                if (code == 0 && File.Exists(local)) ok++; else { failed++; try { File.Delete(local); } catch { } }
                local = null;
                doneBase += it.Size;
                Report("pull", name, i + 1, items.Count, doneBase, total, meter, sw);
            }
            Message?.Invoke(new { type = "xferDone", dir = "pull", ok, failed, cancelled = false, dest });
        }
        catch (OperationCanceledException)
        {
            if (local != null) try { File.Delete(local); } catch { }
            Message?.Invoke(new { type = "xferDone", dir = "pull", ok, failed, cancelled = true, dest });
        }
        catch (Exception ex)
        {
            Message?.Invoke(new { type = "log", text = "Transfer error: " + ex.Message });
            Message?.Invoke(new { type = "xferDone", dir = "pull", ok, failed = failed + 1, cancelled = false, dest });
        }
        finally { End(); }
    }

    static string RemoteDirFor(string ext)
    {
        ext = ext.TrimStart('.').ToLowerInvariant();
        if (Exts["photos"].Contains(ext)) return Root + "Pictures/Zlink";
        if (Exts["videos"].Contains(ext)) return Root + "Movies/Zlink";
        if (Exts["music"].Contains(ext)) return Root + "Music/Zlink";
        return Root + "Download/Zlink";
    }

    async Task<long> RemoteSize(string serial, string remote, CancellationToken ct)
    {
        try
        {
            var (code, o) = await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "stat -c %s " + ShQ(remote) }, 8, ct);
            return code == 0 && long.TryParse(o.Trim(), out var n) ? n : 0;
        }
        catch (OperationCanceledException) { throw; }
        catch { return 0; }
    }

    /// <summary>Sends files or whole folders to the phone. destDir null = sort by type; otherwise the exact phone folder.</summary>
    public async Task Push(string serial, IEnumerable<string> paths, string? destDir = null)
    {
        string? dest = null;
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            dest = NormPhone(destDir);
            if (dest == null) { Message?.Invoke(new { type = "log", text = "That phone folder is not allowed." }); return; }
        }

        var jobs = new List<(FileInfo F, string Dir)>();
        foreach (var p in paths)
        {
            if (File.Exists(p))
            {
                var fi = new FileInfo(p);
                jobs.Add((fi, dest ?? RemoteDirFor(fi.Extension)));
            }
            else if (Directory.Exists(p))
            {
                var di = new DirectoryInfo(p);
                var baseDir = (dest ?? Root + "Download/Zlink") + "/" + di.Name;
                var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
                foreach (var f in di.EnumerateFiles("*", opt))
                {
                    var rel = Path.GetRelativePath(di.FullName, f.DirectoryName!).Replace('\\', '/');
                    jobs.Add((f, rel == "." ? baseDir : baseDir + "/" + rel));
                }
            }
        }
        if (jobs.Count == 0) { Message?.Invoke(new { type = "log", text = "Nothing to send." }); return; }
        if (!Begin(out var ct)) return;

        int ok = 0, failed = 0;
        string? remote = null;
        long total = jobs.Sum(j => j.F.Length), doneBase = 0;
        var sw = Stopwatch.StartNew(); var meter = new Meter();
        try
        {
            await _adb.Adb("start-server");
            for (int i = 0; i < jobs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (f, dir) = jobs[i];
                remote = dir + "/" + f.Name;
                await Scrcpy.RunAdb(new[] { "-s", serial, "shell", $"mkdir -p {ShQ(dir)} && rm -f {ShQ(remote)}" }, 15, ct);

                var job = Scrcpy.RunAdb(new[] { "-s", serial, "push", f.FullName, remote }, 7200, ct);
                while (!job.IsCompleted)
                {
                    await Task.WhenAny(job, Task.Delay(450));
                    if (job.IsCompleted) break;
                    long cur = await RemoteSize(serial, remote, ct);
                    Report("push", f.Name, i + 1, jobs.Count, doneBase + Math.Min(cur, f.Length), total, meter, sw);
                }
                var (code, _) = await job;
                if (code == 0)
                {
                    ok++;
                    try
                    {
                        var uri = "file://" + string.Join("/", remote.Split('/').Select(Uri.EscapeDataString));
                        await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + ShQ(uri) }, 10, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
                else failed++;
                remote = null;
                doneBase += f.Length;
                Report("push", f.Name, i + 1, jobs.Count, doneBase, total, meter, sw);
            }
            Message?.Invoke(new { type = "xferDone", dir = "push", ok, failed, cancelled = false, dest });
        }
        catch (OperationCanceledException)
        {
            if (remote != null)
                try { await Scrcpy.RunAdb(new[] { "-s", serial, "shell", "rm -f " + ShQ(remote) }, 8); } catch { }
            Message?.Invoke(new { type = "xferDone", dir = "push", ok, failed, cancelled = true, dest });
        }
        catch (Exception ex)
        {
            Message?.Invoke(new { type = "log", text = "Transfer error: " + ex.Message });
            Message?.Invoke(new { type = "xferDone", dir = "push", ok, failed = failed + 1, cancelled = false, dest });
        }
        finally { End(); }
    }
}
