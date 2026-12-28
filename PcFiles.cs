using System.IO;

namespace Zlink;

/// <summary>Lists, thumbnails and previews files on this PC so they can be picked in the same gallery as the phone files.</summary>
public sealed class PcFiles
{
    static readonly Dictionary<string, string[]> Exts = new()
    {
        ["photos"] = new[] { "jpg", "jpeg", "png", "webp", "gif", "bmp", "heic", "heif" },
        ["videos"] = new[] { "mp4", "mkv", "mov", "3gp", "webm", "avi", "m4v" },
        ["music"]  = new[] { "mp3", "m4a", "aac", "wav", "flac", "ogg", "opus", "wma" },
        ["files"]  = new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "rtf", "zip", "rar", "7z", "apk", "epub" },
    };

    static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string[] Skip = { "\\node_modules\\", "\\.git\\", "\\AppData\\", "\\$RECYCLE.BIN\\" };

    readonly string _cache;
    readonly SemaphoreSlim _gate = new(3);
    CancellationTokenSource _cts = new();
    public event Action<object>? Message;

    public PcFiles(string cacheDir) { _cache = cacheDir; }

    public static string ProfileDir => Profile;

    static IEnumerable<string> Roots()
    {
        var list = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        return list.Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<object> List(string kind)
    {
        if (!Exts.TryGetValue(kind, out var exts))
            return new { type = "pclist", kind, items = Array.Empty<object>(), error = "Unknown category" };

        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var set = new HashSet<string>(exts.Select(e => "." + e), StringComparer.OrdinalIgnoreCase);

        var items = await Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new List<(DateTime T, FileInfo F)>();
            var opt = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 8,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
            };
            foreach (var root in Roots())
            {
                try
                {
                    foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", opt))
                    {
                        if (f.Length == 0 || !set.Contains(f.Extension)) continue;
                        if (Skip.Any(s => f.FullName.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                        if (!seen.Add(f.FullName)) continue;
                        found.Add((f.LastWriteTimeUtc, f));
                        if (found.Count > 30000) break;
                    }
                }
                catch { }
            }
            return found.OrderByDescending(x => x.T).Take(2000)
                .Select(x => new { path = x.F.FullName, name = x.F.Name, size = x.F.Length, mtime = new DateTimeOffset(x.T).ToUnixTimeSeconds() })
                .ToList();
        });
        return new { type = "pclist", kind, items, error = (string?)null };
    }

    public async Task Thumb(string path, long size, long mtime)
    {
        var token = _cts.Token;
        var key = FileService.Hash($"pc|{path}|{size}|{mtime}");
        var file = Path.Combine(_cache, "thumbs", key + ".jpg");
        try
        {
            if (!File.Exists(file) && File.Exists(path))
            {
                await _gate.WaitAsync(token);
                try { await Task.Run(() => FileService.MakeThumb(path, file), token); }
                finally { _gate.Release(); }
            }
            Message?.Invoke(new { type = "thumb", path, url = File.Exists(file) ? $"https://cache.phonelink.app/thumbs/{key}.jpg" : null });
        }
        catch (OperationCanceledException) { }
        catch { Message?.Invoke(new { type = "thumb", path, url = (string?)null }); }
    }

    /// <summary>Gives the page a URL it can play or show. Files inside your user folder are served directly; others are copied (up to 400 MB).</summary>
    public async Task Preview(string path, long size)
    {
        string? url = null;
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full))
            {
                if (full.StartsWith(Profile + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(Profile, full);
                    url = "https://pc.phonelink.app/" + string.Join("/", rel.Split('\\').Select(Uri.EscapeDataString));
                }
                else if (new FileInfo(full).Length <= 400L * 1024 * 1024)
                {
                    var ext = FileService.SafeExt(full);
                    var name = FileService.Hash("pcprev|" + full + "|" + size) + ext;
                    var dst = Path.Combine(_cache, "media", name);
                    if (!File.Exists(dst)) await Task.Run(() => File.Copy(full, dst, true));
                    url = "https://cache.phonelink.app/media/" + name;
                }
            }
        }
        catch { }
        Message?.Invoke(new { type = "preview", path, url });
    }
}
