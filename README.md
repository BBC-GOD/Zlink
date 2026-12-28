# Zlink

Mirror an Android phone on your PC. Control it with the mouse and keyboard, and hear its sound through your PC headphones.

The interface is an HTML page (`wwwroot/index.html`) shown inside a small Windows app. The app drives scrcpy and adb, which are downloaded and bundled by the build script.

## Build

1. Install the .NET 8 SDK.
2. Double-click `BUILD-WINDOWS.bat`.
3. Run `publish\Zlink.exe`.

If the scrcpy download fails, put the scrcpy win64 zip (still zipped) next to the script, or extract it into a `scrcpy` folder here, and run it again. The build stops if any scrcpy file is missing.

## Phone setup

1. Settings, About phone, tap Build number 7 times.
2. Developer options, turn on USB debugging.
3. Connect the USB cable and tap Allow on the phone.

Sound forwarding needs Android 11 or newer. Wireless mode: Developer options, Wireless debugging.

## Two-way gallery

Under the percentage bar, two tabs choose the direction: Phone to PC and PC to Phone. Both use the same gallery, covers, play buttons, selection circles and bottom bar. In PC to Phone, your Pictures, Videos, Music, Documents, Downloads and Desktop folders are shown; select files and press Send to phone. Dragging files from Windows onto the window still works for anything outside those folders.

## File transfer tab

- Browse the phone like a gallery: Photos (with covers), Videos, Music (with a play button) and Files.
- Click the circle on a tile to select, then Save to PC. Files go to Downloads\Zlink unless you change the folder.
- Send from PC, or drag files from Windows onto the window. Photos go to Pictures/Zlink, videos to Movies/Zlink, music to Music/Zlink, everything else to Download/Zlink on the phone.
- The bar shows percent, speed and time left, and the packets between the phone and the PC icon fly in the direction of the transfer.

## Exact folder on the phone

In the File transfer tab, click the Phone folder chip to browse the phone like a file manager (Internal storage, DCIM, Download and so on), create new folders, and choose where files from your PC are copied. Choose Auto by type to go back to sorting by file type.

## Wallpaper on the phone icon

When a phone is connected, its wallpaper appears inside the phone in the Mirror tab and its main colors tint the glow around it. It disappears when the phone is unplugged.
Normal Android phones do not let adb read the wallpaper file, so the app captures it by itself as soon as the phone is connected, awake and unlocked: it presses Home once and keeps a soft snapshot. If the phone is locked it waits and tries again. Capture again redoes it on demand. Rooted phones, emulators and some custom ROMs are read directly with no button needed.

## Dashboard tab

Phone information (device, battery, storage, network, hardware, live status with latency), quick controls (flashlight, do not disturb, lock, wake, reboot, shut down), phone notifications on Windows, incoming call alerts, an SMS manager, connection history, per-phone profiles, dark and light themes, a mini always-on-top window, a tray icon that keeps Zlink running in the background, and automatic reconnection for phones used over Wi-Fi. Use Customize to show, hide and reorder the widgets.

Notes:
- Notifications, calls and SMS are read through adb. Some phones or Android versions block parts of this.
- The flashlight uses the Flashlight tile in the phone quick settings. SMS send opens a prefilled message and taps Send for you.
- App names in the apps list are worked out from package names, and the icons are colored tiles.

## Apps without mirroring

In the Mirror tab, the round button next to the big phone lists every app on the phone. Pick one and the phone is mirrored with that app opened. If the phone is already mirrored, the app simply opens on it. Several phones can be mirrored at once.

## Speed and smoothness

- Low latency mirroring is on by default: smaller audio buffer, encoder low-latency hint and the faster Windows renderer. For even less delay use a lower resolution (1280) and 30 or 60 fps.
- Phones are detected the moment they are plugged in (no polling), and background scans of notifications pause while you mirror or transfer.
- The phone ring, transfer packets and progress bar run on the GPU, and long galleries only draw what is on screen.

## On-phone helper

`helper/phonelink.jar` is a tiny program (source in `helper-src/Helper.java`) that the app runs on the phone through adb as the shell user. Nothing is installed and no root is needed. It gives the real app names and icons (sorted A to Z in the apps list) and turns the flashlight on and off directly. The flashlight stays on while Zlink is connected.
To rebuild it: compile Helper.java against android.jar (API 23) and convert it with dx into phonelink.jar.

## Files

- `wwwroot/index.html` the interface
- `MainWindow.xaml.cs` links the interface to the app
- `Scrcpy.cs` runs adb and scrcpy
- `Files.cs` lists files, makes thumbnails and runs transfers
- `Assets/` the app icon
- `wwwroot/switch.css` the switches
- `wwwroot/zlink.css` purple accents

## Share it as one file

Run `BUILD-WINDOWS.bat` first, then double-click `MAKE-INSTALLER.bat`. It does not build the app again: it packs the `publish` folder and writes a single `Zlink-Setup.exe` next to it. Send that one file instead of the folder.

On the other PC, running `Zlink-Setup.exe` copies the app to `%LocalAppData%\Programs\Zlink` (no administrator rights), adds a Desktop and a Start menu shortcut, installs the Microsoft WebView2 runtime if it is missing, and registers an entry in Settings, Apps so it can be uninstalled normally.

Windows may show "Windows protected your PC" the first time, because the file is not code-signed. Choose More info, then Run anyway.

## Photos, videos, music and documents

The File transfer tab works like a phone gallery. Photos and Videos have a Pictures / Albums switch, and each album can be opened or selected as a whole. Photos open in a viewer with zoom, rotate, Edit, Share, Open and Details. Videos use a custom player (seek bar, play/pause, 10 s skip, volume, speed, full screen). Music plays in a bar at the bottom with previous/next, seek, volume, shuffle and repeat. Documents open a preview (PDF and text) or an info card.

Edit, Share and Open act on a copy of the file on this PC. Share puts the file on the clipboard so it can be pasted into a chat, email or folder. Icons are from Lucide (lucide.dev), embedded in the page so the app works offline.

## Webcam tab

Uses the phone camera as a webcam (Android 12 or newer). Zoom with the mouse wheel over the picture, drag to move, double-click to reset. Phone zoom and flashlight act on the phone; exposure, color, sharpness, mirror and rotation are applied on the PC. Photos go to Pictures\\Zlink and recordings to Videos\\Zlink.

For Zoom, Meet, Discord or OBS to see it, press Install camera (asks for administrator permission once) and choose "Zlink Camera" in that app. It is a DirectShow camera built on Unity Capture (MIT, Copyright (c) 2018 Bernhard Schelling, github.com/schellingb/UnityCapture), so apps that only accept Media Foundation cameras, such as the Windows Camera app, will not list it. Press Remove camera before uninstalling Zlink. The phone microphone is not included.

## Tools tab

- **Clipboard**: text and links sync both ways while "Clipboard sync" is on (off by default). History is kept on this PC, unencrypted. Images copied on the phone cannot be read over ADB.
- **Network**: response time, Wi-Fi link, phone traffic, speed test, packet loss and connection history. Measurements run only while the page is open (the history uses the checks Zlink already makes).

