using System.IO;

namespace Zlink;

public partial class MainWindow
{
    static readonly Dictionary<string, int> PhoneKeys = new()
    {
        ["back"] = 4, ["home"] = 3, ["recents"] = 187, ["prev"] = 88, ["play"] = 85,
        ["next"] = 87, ["voldown"] = 25, ["mute"] = 164, ["volup"] = 24
    };

    async Task ToolAction(string cmd, Func<string, string> arg)
    {
        var serial = arg("serial");
        if (!System.Text.RegularExpressions.Regex.IsMatch(serial, @"^[A-Za-z0-9_.:\-]+$")) return;
        async Task<bool> Adb(params string[] a) => (await Scrcpy.RunAdb(new[] { "-s", serial }.Concat(a).ToArray(), 30)).Code == 0;
        void Toast(string text) => Send(new { type = "toast", text });

        if (cmd == "tool.key" && PhoneKeys.TryGetValue(arg("key"), out var code))
        {
            if (!await Adb("shell", $"input keyevent {code}")) Toast("The phone did not respond.");
        }
        else if (cmd == "tool.link" && Uri.TryCreate(arg("url"), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https"))
        {
            var safe = u.AbsoluteUri.Replace("'", "%27");
            Toast(await Adb("shell", $"am start -a android.intent.action.VIEW -d '{safe}'") ? "Link opened on the phone" : "Could not open the link.");
        }
        else if (cmd == "tool.shot")
        {
            Directory.CreateDirectory(DefaultSaveDir);
            var file = Path.Combine(DefaultSaveDir, $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            const string temp = "/sdcard/zlink-shot.png";
            var ok = await Adb("shell", $"screencap -p {temp}") && await Adb("pull", temp, file);
            await Adb("shell", $"rm -f {temp}");
            Toast(ok ? "Screenshot saved to " + file : "Could not take a screenshot.");
        }
    }
}
