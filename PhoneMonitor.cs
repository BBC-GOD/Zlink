namespace Zlink;

/// <summary>Background service: watches notifications and calls on every connected phone and reconnects wireless phones.</summary>
public sealed class PhoneMonitor
{
    readonly Scrcpy _adb;
    readonly PhoneService _phone;
    readonly Dictionary<string, HashSet<string>> _seen = new();
    readonly Dictionary<string, bool> _ringing = new();
    volatile bool _notifs = true, _calls = true;
    volatile string[] _auto = Array.Empty<string>();

    /// <summary>While this returns true (mirroring or transferring) the heavy notification scan is skipped so nothing competes for the cable.</summary>
    public Func<bool>? QuietWhen { get; set; }

    public event Action<object>? Message;
    public event Action<string, string>? Balloon;

    public PhoneMonitor(Scrcpy adb, PhoneService phone) { _adb = adb; _phone = phone; }

    public void Configure(bool notifs, bool calls, string[] auto) { _notifs = notifs; _calls = calls; _auto = auto; }


    public void Start()
    {
        _ = Task.Run(WatchLoop);
        _ = Task.Run(ReconnectLoop);
    }

    async Task WatchLoop()
    {
        while (true)
        {
            try
            {
                var ready = await _adb.ReadySerials();
                foreach (var gone in _seen.Keys.Where(k => !ready.Contains(k)).ToList()) { _seen.Remove(gone); _ringing.Remove(gone); }
                foreach (var serial in ready)
                {
                    if (_notifs && !(QuietWhen?.Invoke() ?? false)) await NotifPass(serial);
                    if (_calls) await CallPass(serial);
                }
            }
            catch { }
            await Task.Delay(5000);
        }
    }

    async Task NotifPass(string serial)
    {
        try
        {
            var items = await _phone.Notifications(serial);
            var keys = items.Select(i => $"{i.Key}|{i.Title}|{i.Text}").ToList();
            if (!_seen.TryGetValue(serial, out var seen)) { _seen[serial] = new HashSet<string>(keys); return; } // first pass is only a baseline
            for (int i = 0; i < items.Count; i++)
            {
                if (!seen.Add(keys[i])) continue;
                var n = items[i];
                var app = PhoneService.LabelFor(n.Pkg);
                Message?.Invoke(new { type = "notif", serial, pkg = n.Pkg, app, title = n.Title, text = n.Text, time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                Balloon?.Invoke(n.Title.Length > 0 ? $"{app} · {n.Title}" : app, n.Text.Length > 0 ? n.Text : app);
            }
            if (seen.Count > 600) _seen[serial] = new HashSet<string>(keys);
        }
        catch { }
    }

    async Task CallPass(string serial)
    {
        try
        {
            var (ringing, number) = await _phone.CallState(serial);
            _ringing.TryGetValue(serial, out var was);
            _ringing[serial] = ringing;
            if (ringing && !was)
            {
                var name = await _phone.ContactName(serial, number);
                Message?.Invoke(new { type = "call", serial, state = "ringing", number, name });
                Balloon?.Invoke("Incoming call", name ?? (number.Length > 0 ? number : "Unknown number"));
            }
            else if (!ringing && was) Message?.Invoke(new { type = "call", serial, state = "idle", number = "", name = (string?)null });
        }
        catch { }
    }

    async Task ReconnectLoop()
    {
        while (true)
        {
            await Task.Delay(15000);
            try
            {
                var addrs = _auto;
                if (addrs.Length == 0) continue;
                var ready = await _adb.ReadySerials();
                foreach (var addr in addrs)
                    if (!ready.Contains(addr)) await _adb.Connect(addr);
            }
            catch { }
        }
    }
}
