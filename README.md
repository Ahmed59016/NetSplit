# NetSplit

Use your **LAN cable** and your **Wi‑Fi** at the same time on Windows 10/11.

![NetSplit Command Center](guide-src/img/dashboard.png)

- **Boost** – IDM downloads and Air Explorer transfers use both connections at once, so the speeds add up.
- **App routing** – pick LAN or Wi‑Fi per app (games on the cable, downloads on Wi‑Fi).
- **Access control** – block an app from the internet, or allow it only on LAN or only on Wi‑Fi (Windows Firewall rules).
- **Speed limits** – cap any app's download and upload speed.
- **DNS** – fast, encrypted DNS (Cloudflare, Google, Quad9, AdGuard or your own).
- **Unblock** – gets around ISP site blocks with Zapret or GoodbyeDPI, no VPN.
- **Fix all** – if a file is missing or gets deleted, one button downloads and repairs it.
- **Undo all** – one button puts every change back.

## Download

Go to **[Releases](../../releases/latest)**:

| File | For |
|---|---|
| `NetSplit-3.2-Setup.exe` | Normal install. Adds Start menu shortcuts and an uninstaller. Microsoft's .NET 8 Desktop Runtime is included. |
| `NetSplit-3.2-Portable.zip` | No install: extract and run `NetSplit.exe`. Settings stay in a `Data` folder next to it. Needs the .NET 8 Desktop Runtime. |

NetSplit asks for administrator rights when it starts, because it changes connection priority, DNS and firewall rules.

## Help

A getting-started guide with screenshots comes with both downloads (HTML, CHM and PDF). The source is [`guide-src/guide.html`](guide-src/guide.html).

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows.

```powershell
cd NetSplit
dotnet publish -c Release -o ..\dist
```

This makes `dist\NetSplit.exe` (one 1.5 MB file). Then:

```powershell
.\guide-src\build-guides.ps1    # HTML, CHM and PDF guides -> setup\Help
.\setup-src\build-setup.ps1     # setup exe and portable zip -> setup
```

The setup and the CHM packer are compiled with the C# compiler that ships with Windows, so no extra tools are needed. The PDF is printed with Microsoft Edge.

| Folder | Contents |
|---|---|
| `NetSplit/` | The app (WPF, .NET 8) |
| `setup-src/` | Installer / uninstaller source |
| `guide-src/` | Help guide, screenshots, CHM packer |
| `tests/` | Proxy test harness |
| `tools/` | Helper scripts (icon, diagnostics) |

`NetSplit.exe --selftest <report> split|counters|serve|access` runs the built-in tests.

## Third-party tools

Included unmodified in [`setup-src/tools`](setup-src/tools), with their licences: [WinDivert](https://github.com/basil00/WinDivert) 2.2.2 (LGPLv3 / GPLv2) and [GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) 0.2.2 (Apache 2.0).
Downloaded from their own sites when needed: [Zapret](https://github.com/bol-van/zapret), [ForceBindIP](https://r1ch.net/projects/forcebindip) and Microsoft's Visual C++ runtime.

## License

[MIT](LICENSE)
