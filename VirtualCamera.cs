using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Zlink;

/// <summary>
/// "Zlink Camera": the open-source Unity Capture DirectShow filter (MIT) registered under our name,
/// fed through its shared memory. Frames are RGBA with the bottom row first.
/// </summary>
public sealed class VirtualCamera
{
    const string Name = "Zlink Camera";
    // must match the files fetched by get-vcam.ps1
    static readonly (string File, string Hash)[] Dlls =
    {
        ("UnityCaptureFilter32.dll", "aa3ebdf03dea7f3aab3dd7b724751f49ed71672256b57c6a19aa6809cabf30ba"),
        ("UnityCaptureFilter64.dll", "72812f5363d8ecb45632253f8c8c888844b1b62e27616f3c8cc21064ccde25e5")
    };
    static string Source => Path.Combine(AppContext.BaseDirectory, "vcam");
    // Program Files is writable by administrators only, so the registered DLL cannot be swapped by another program
    static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);

    static bool Registered(string friendly)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\{860BB310-5D01-11d0-BD3B-00A0C911CE86}\Instance");
        if (k == null) return false;
        foreach (var sub in k.GetSubKeyNames())
        {
            using var s = k.OpenSubKey(sub);
            if (s?.GetValue("FriendlyName") as string == friendly) return true;
        }
        return false;
    }

    public static bool Installed => Registered(Name);
    public static bool Available => Dlls.All(d => File.Exists(Path.Combine(Source, d.File)));

    static async Task Elevated(string commands)
    {
        var psi = new ProcessStartInfo("cmd.exe", "/s /c \"" + commands + "\"") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException("Windows could not change the camera (code " + p.ExitCode + ").");
    }

    public static async Task Install()
    {
        if (!Available) throw new FileNotFoundException("The camera driver is missing. Run BUILD-WINDOWS.bat again with internet access.");
        if (Registered("Unity Video Capture")) throw new InvalidOperationException("Unity Video Capture is already installed and uses the same driver. Uninstall it first.");
        foreach (var d in Dlls)
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(Source, d.File))));
            if (!hash.Equals(d.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(d.File + " does not match the expected file.");
        }
        var steps = new List<string> { $"(if not exist \"{Target}\" mkdir \"{Target}\")" };
        foreach (var d in Dlls) steps.Add($"copy /y \"{Path.Combine(Source, d.File)}\" \"{Target}\\\" >nul");
        foreach (var d in Dlls) steps.Add($"regsvr32 /s \"{Path.Combine(Target, d.File)}\" \"/i:UnityCaptureName={Name}\"");
        await Elevated(string.Join(" && ", steps));
    }

    public static async Task Remove()
    {
        var steps = Dlls.Select(d => $"regsvr32 /s /u \"{Path.Combine(Target, d.File)}\"").ToList();
        steps.Add($"rmdir /s /q \"{Target}\"");
        await Elevated(string.Join(" & ", steps));
    }

    // ---------- frames ----------

    IntPtr _mutex, _want, _sent, _map, _view;
    long _lastWanted;

    /// <summary>Copies one frame to the camera. Returns true while an app is actually showing Zlink Camera. Call from one thread.</summary>
    public bool Send(IntPtr rgba, int width, int height)
    {
        if (!Open()) return false;
        uint wait = WaitForSingleObject(_mutex, 30);
        if (wait != 0 && wait != 0x80) return Active; // 0x80: the other side closed while holding it
        try
        {
            int bytes = checked(width * height * 4);
            if ((uint)Marshal.ReadInt32(_view) < (uint)bytes) return false;
            int[] header = { width, height, width /* stride in pixels */, 0 /* 8 bit */, 1 /* resize to fit */, 0, 1000 };
            Marshal.Copy(header, 0, _view + 4, header.Length);
            Copy(_view + 32, rgba, (nuint)bytes);
        }
        finally { ReleaseMutex(_mutex); }
        SetEvent(_sent);
        if (WaitForSingleObject(_want, 0) == 0) _lastWanted = Environment.TickCount64;
        return Active;
    }

    bool Active => _lastWanted != 0 && Environment.TickCount64 - _lastWanted < 2000;

    // The app that shows the camera creates these objects; until then there is nothing to open.
    bool Open()
    {
        if (_view != IntPtr.Zero) return true;
        if (_mutex == IntPtr.Zero) _mutex = OpenMutex(0x00100000, false, "UnityCapture_Mutx");
        if (_mutex == IntPtr.Zero) return false;
        if (_want == IntPtr.Zero) _want = CreateEvent(IntPtr.Zero, false, false, "UnityCapture_Want");
        if (_sent == IntPtr.Zero) _sent = OpenEvent(0x0002, false, "UnityCapture_Sent");
        if (_map == IntPtr.Zero) _map = OpenFileMapping(0x0002, false, "UnityCapture_Data");
        if (_want == IntPtr.Zero || _sent == IntPtr.Zero || _map == IntPtr.Zero) return false;
        _view = MapViewOfFile(_map, 0x0002, 0, 0, 0);
        return _view != IntPtr.Zero;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr OpenMutex(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool initial, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr OpenEvent(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr OpenFileMapping(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] static extern IntPtr MapViewOfFile(IntPtr map, uint access, uint high, uint low, nuint bytes);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool ReleaseMutex(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool SetEvent(IntPtr h);
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void Copy(IntPtr to, IntPtr from, nuint bytes);
}
