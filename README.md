# Zlink
Zlink brings your Android phone to your Windows PC. Mirror the screen, control it with mouse and keyboard, and hear its sound. Transfer photos, videos and files both ways, use the phone camera as a webcam, check notifications, SMS and battery, sync your clipboard and share files on your local network. Works over USB or Wi-Fi. No root needed at all.




[README (1).md](https://github.com/user-attachments/files/36936427/README.1.md)
<div align="center">

<img src="Assets/icon.png" width="112" alt="Zlink icon">

# Zlink

**Your Android phone, on your Windows PC.**

Mirror the screen, control it with mouse and keyboard, move files and use the camera as a webcam.

![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-111111?style=flat-square)
![Android](https://img.shields.io/badge/Android-phone-111111?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-8-111111?style=flat-square)

[**Download the latest release**](../../releases/latest)

</div>

---

## Install

1. Open the [**Releases**](../../releases/latest) tab.
2. Download `Zlink-Setup.exe`.
3. Run it. No administrator rights are needed to install.
4. Open **Zlink** from the Desktop or Start menu.

> If Windows shows "Windows protected your PC", choose **More info**, then **Run anyway**. This appears because the installer is not code-signed.

## Connect your phone

1. On the phone, open **Settings > About phone** and tap **Build number** 7 times.
2. Open **Developer options** and turn on **USB debugging**.
3. Connect the USB cable and tap **Allow** on the phone.

To connect without a cable, use **Wireless debugging** in Developer options.

## Features

| Area | What you can do |
| --- | --- |
| **Mirror** | Control the phone with mouse and keyboard, hear its sound on the PC, open any app directly, and mirror several phones at once |
| **File transfer** | Browse photos, videos, music and documents like a gallery, send in both directions, drag and drop, and pick the exact folder |
| **Webcam** | Use the phone camera on the PC, take photos, record video, and adjust zoom, color and exposure |
| **Dashboard** | See battery, storage and network details, notifications, calls and SMS, and control flashlight, lock and reboot |
| **Nearby Share** | Send files between this PC and paired phones or PCs on your local network, through a browser |
| **Tools** | Sync clipboard text and links, run speed and packet loss tests, and take screenshots |

The app has dark and light themes, a mini always-on-top window, a tray icon and automatic Wi-Fi reconnection.

## Requirements

| Feature | Needs |
| --- | --- |
| App | Windows 10 or 11, 64-bit |
| Phone sound | Android 11 or newer |
| Webcam | Android 12 or newer |

## Good to know

- **Webcam in Zoom, Meet, Discord or OBS:** press **Install camera** once (administrator permission is asked), then choose **Zlink Camera**. Apps that only accept Media Foundation cameras, such as Windows Camera, will not list it. Press **Remove camera** before uninstalling. The phone microphone is not included.
- **Notifications, calls and SMS:** some phones or Android versions block parts of this.
- **Clipboard sync:** off by default. History is stored unencrypted on your PC.
- **Phone helper:** a small program runs on the phone through ADB to read app names and control the flashlight. No app is installed and no root is needed.

## Build from source

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
2. Run `BUILD-WINDOWS.bat`. It downloads scrcpy and adb and builds the app into `publish`.
3. Optional: run `MAKE-INSTALLER.bat` to create `Zlink-Setup.exe`.

## Built with

- [scrcpy](https://github.com/Genymobile/scrcpy) and ADB for mirroring and phone access
- .NET 8, WPF and WebView2 for the app and its HTML interface
- [Unity Capture](https://github.com/schellingb/UnityCapture) (MIT, Copyright (c) 2018 Bernhard Schelling) for the virtual camera
- [QRCoder](https://github.com/codebude/QRCoder) for pairing codes
- [Lucide](https://lucide.dev) icons
