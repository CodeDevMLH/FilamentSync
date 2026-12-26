<div align="center">
  <img src="assets/icons/logo.svg" alt="FilamentSync Logo" width="96" height="96" />
  <h1>FilamentSync</h1>
  <p>
    <strong>Cross-platform NFC &amp; Barcode Filament Manager for Bambuddy, Spoolman &amp; Offline Storage</strong>
  </p>
  <p>
    <img alt="Platforms" src="https://img.shields.io/badge/Platforms-Android%20%7C%20Windows%20%7C%20Linux-00AE42?style=flat-square" />
    <img alt=".NET 11" src="https://img.shields.io/badge/.NET-11.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" />
    <img alt="Languages" src="https://img.shields.io/badge/Languages-EN%20%7C%20DE%20%7C%20FR%20%7C%20ES-0284C7?style=flat-square" />
    <img alt="License: AGPL-3.0" src="https://img.shields.io/badge/License-AGPL--3.0-orange?style=flat-square" />
  </p>
</div>

---

**FilamentSync** bridges Bambu Lab RFID spools and third-party filaments with **[Bambuddy](https://github.com/maziggy/bambuddy)**, **[Spoolman](https://github.com/Donkie/Spoolman)**, or local offline CSV storage, on **Android** (.NET MAUI Blazor) as well as **Windows &amp; Linux** (Photino.Blazor + PC/SC USB NFC readers).

> [!NOTE]
> **AI / Vibe-Coding Disclosure:** The additions, redesign, and new features (on top of [BambuMan.App](https://github.com/bambuman/BambuMan.App) and inspired by [filament_to_bambuddy](https://github.com/hibikipr/filament_to_bambuddy)) were largely coded with AI assistance and tested in real-world use.

---

## Features

- **Unified NFC &amp; Manual / Barcode Scanner:**
  - Reads official **Bambu Lab MIFARE Classic** RFID tags (Android NFC &amp; PC/SC USB readers like ACR122U) and sends the **32-character AMS-compatible `tray_uuid`**, `Bambu Lab` brand, subtype/effect mapping, and Bambuddy color catalog matching.
  - Re-scanning an already existing spool shows an **orange notice banner**, never overwrites weight on scan, and optionally moves the spool straight to your default storage location.
  - Built-in **camera barcode / EAN / UPC / SKU scanner** with flashlight toggle, input prefill, anddatabase lookup.
- **Selectable Filament Databases:**
  - Embedded **SpoolmanDB** (offline default), **Open Filament Database (OFD)**, **SpoolmanDB-Community**, or **Combined**, plus a local learning barcode cache with manual refresh/clear controls.
- **Live Bambuddy Inventory:**
  - Browse active spools, filter by storage location or search query, edit gross weight &amp; location, 1-tap quick-move to your default location, **archive or delete** spools, and **assign directly to an AMS slot** from an inline modal showing loaded spools.
- **Standalone OpenSpool NFC Tag Writer:**
  - Write custom **OpenSpool** NFC tags for third-party spools (works with **NTAG215/216**, unformatted `NdefFormatable` stickers, and an optional **NTAG213 compact mode (144 B)**).
  - Pre-fill tag fields from a barcode scan or filament database search, and optionally auto-create &amp; UID-link the spool in Bambuddy in one step.
- **Dedicated AMS Slot Assignment:**
  - View loaded filaments per AMS slot, pick a spool from inventory or simply tap any Bambu / OpenSpool NFC tag to select it.
- **Modern, Customizable UI:**
  - **English, German, French, and Spanish** localization.
  - **Auto / Light / Dark** themes, 5 accent color palettes
  - **Configurable gross/net scan weight & core weight** etc.

---

## Demo &amp; Screenshots

### Demo Video

<video src="https://github.com/user-attachments/assets/5d51eb9a-cee5-4c56-938d-3b22ff5c5ac7" controls muted playsinline width="1080">
  Browser or Markdown viewer does not support inline video playback.
</video>



### Mobile (Android)

| NFC Scanner | Live Inventory | AMS Slot Assignment |
| :---: | :---: | :---: |
| <img src="pictures/scanner-mobile.png" alt="Android NFC Scanner" width="240" /> | <img src="pictures/inventory-mobile.png" alt="Android Live Inventory" width="240" /> | <img src="pictures/AMS-mobile.png" alt="Android AMS Slot Assignment" width="240" /> |

<details>
<summary>More Mobile Screenshots (Barcode Scanner, Tag Writer, Settings &amp; Logs)</summary>

| Manual / Barcode Scanner | OpenSpool Tag Writer |
| :---: | :---: |
| <img src="pictures/manual_barcode_scanner-mobile.png" alt="Android Manual and Barcode Scanner" width="240" /> | <img src="pictures/write_tag-mobile.png" alt="Android OpenSpool Tag Writer" width="240" /> |

| Settings | Logs |
| :---: | :---: |
| <img src="pictures/settings-mobile.png" alt="Android Settings" width="240" /> | <img src="pictures/logs-mobile.png" alt="Android Logs" width="240" /> |

</details>

### Desktop (Windows &amp; Linux)

| NFC Scanner | Live Inventory |
| :---: | :---: |
| <img src="pictures/Scanner_Desktop.png" alt="Desktop NFC Scanner" width="440" /> | <img src="pictures/inventory_Desktop.png" alt="Desktop Live Inventory" width="440" /> |

<details>
<summary>More Desktop Screenshots (Manual/Barcode, Tag Writer, AMS &amp; NFC Reader Settings)</summary>

| Manual / Barcode Lookup | OpenSpool Tag Writer |
| :---: | :---: |
| <img src="pictures/manual_Desktop.png" alt="Desktop Manual and Barcode Lookup" width="440" /> | <img src="pictures/tag_Desktop.png" alt="Desktop OpenSpool Tag Writer" width="440" /> |

| AMS Slot Assignment | Settings &amp; External NFC Reader (PC/SC) |
| :---: | :---: |
| <img src="pictures/ams_Desktop.png" alt="Desktop AMS Slot Assignment" width="440" /> | <img src="pictures/nfc_settings_Desktop.png" alt="Desktop Settings and External PC/SC NFC Reader" width="440" /> |

</details>

---

## Bambuddy API Key Setup

In Bambuddy (**Settings → API Keys → + Create Key**), create an API key with **Read Status** and **Manage Inventory** permissions:

<p>
  <img src="pictures/API-Key-create.png" alt="Create Bambuddy API Key for FilamentSync" width="780" />
</p>

---

## Installation &amp; Building

### Pre-built Releases
Download the latest release assets from the **Releases** page:
- **Android:** `FilamentSync-v*-android.apk`
- **Windows (x64):** `FilamentSync-v*-windows-x64-setup.exe` *(installer, no admin required)* or `FilamentSync-v*-windows-x64-portable.zip` *(self-contained)*
- **Linux (x64):** `FilamentSync-v*-linux-x64.deb` *(Debian/Ubuntu package)* or `FilamentSync-v*-linux-x64-portable.tar.gz` *(self-contained)*

### Building from Source
**Prerequisites:** .NET 11 SDK (plus Java 21, Android SDK, and `dotnet workload install maui-android` for Android builds).

- **Android APK (signed release):**
  ```bash
  dotnet publish src/FilamentSync.Android/FilamentSync.Android.csproj \
    -c Release -f net11.0-android \
    -p:AndroidPackageFormat=apk \
    -p:AndroidKeyStore=True \
    -p:AndroidSigningKeyStore=/path/to/filamentsync-release.keystore \
    -p:AndroidSigningKeyAlias=filamentsync \
    -p:AndroidSigningKeyPass=YOUR_PASSWORD \
    -p:AndroidSigningStorePass=YOUR_PASSWORD
  ```
- **Windows Desktop (`win-x64`, Photino.Blazor):**
  ```bash
  dotnet publish src/FilamentSync.Desktop/FilamentSync.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
  # Optional Windows installer (requires NSIS / makensis):
  makensis -DAPP_VERSION="1.3.8" -DSOURCE_DIR="$PWD/publish/win-x64" -DICON_PATH="$PWD/assets/icons/filamentsync.ico" -DOUT_FILE="$PWD/FilamentSync-v1.3.8-windows-x64-setup.exe" packaging/windows/FilamentSync.nsi
  ```
- **Linux Desktop (`linux-x64`, Photino.Blazor):**
  ```bash
  dotnet publish src/FilamentSync.Desktop/FilamentSync.Desktop.csproj -c Release -r linux-x64 --self-contained true -o publish/linux-x64
  # Optional .deb package:
  bash packaging/linux/build-deb.sh 1.3.8 publish/linux-x64 assets/icons/logo.png assets/icons/logo.svg FilamentSync-v1.3.8-linux-x64.deb
  # Required runtime packages on Debian/Ubuntu:
  sudo apt install libwebkit2gtk-4.1-0 libpcsclite1 pcscd && sudo systemctl enable --now pcscd
  ```
- **Unit Tests:**
  ```bash
  dotnet test --project src/FilamentSync.Shared.Test/FilamentSync.Shared.Test.csproj --filter-not-trait "Category=Integration"
  ```


To sign Android releases, configure these repository secrets:
`ANDROID_KEYSTORE_BASE64`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASS`, `ANDROID_STORE_PASS` *(without them, CI falls back to a debug-signed APK)*.

---

## Repository Layout

```text
.github/workflows/build.yml   # GitHub Actions CI/CD & automatic Releases
assets/
  icons/                      # Central app icons, SVG logos, splash & Windows .ico
packaging/
  windows/FilamentSync.nsi    # NSIS Windows installer script
  linux/build-deb.sh          # Debian/Ubuntu .deb packager script
src/
  Directory.Build.props       # Central version for Android, Windows, Linux & Releases
  FilamentSync.sln            # Visual Studio / dotnet solution
  FilamentSync.Android/       # Android MAUI Blazor app
  FilamentSync.Desktop/       # Cross-platform Windows & Linux Desktop app (Photino.Blazor)
  FilamentSync.Shared/        # Shared core logic, NFC, filament catalogs & localization
  FilamentSync.Shared.Test/   # Unit tests (xUnit)
  Bambuddy.Api/               # Generated Bambuddy API client
  SpoolMan.Api/               # Generated Spoolman API client
```

---

## Contributing

Contributions are very welcome! Whether you found a bug, have an idea for a new feature, want to improve translations, or have a fix ready.

---

## Credits &amp; Acknowledgments

FilamentSync stands on the shoulders of awesome open-source projects:

### Base Projects
- **[BambuMan.App](https://github.com/bambuman/BambuMan.App)** *(AGPL-3.0)* - The original Bambu Lab NFC tag reader &amp; Spoolman/Bambuddy companion app that FilamentSync is forked from.
- **[filament_to_bambuddy](https://github.com/hibikipr/filament_to_bambuddy)** *(AGPL-3.0)* - Major inspiration and reference for third-party barcode scanning, multi-database filament lookup (OFD &amp; SpoolmanDB-Community), Bambuddy color/location mapping, and quick-inventory workflows.

### Supported Backends &amp; Open Tag Standards
- **[Bambuddy](https://github.com/maziggy/bambuddy)** *(AGPL-3.0)* - Self-hosted command center &amp; filament inventory for Bambu Lab printers.
- **[Spoolman](https://github.com/Donkie/Spoolman)** *(MIT)* - Self-hosted filament spool inventory manager.
- **[OpenSpool](https://github.com/spuder/OpenSpool)** - Open NFC tag JSON payload format used by FilamentSync's standalone tag writer.

### Filament Databases
- **[SpoolmanDB](https://github.com/Donkie/SpoolmanDB)** *(MIT)* - Embedded offline filament &amp; Bambu Lab catalog.
- **[Open Filament Database (OFD)](https://openfilamentdatabase.org)** - Community-maintained filament &amp; GTIN/barcode database.
- **[SpoolmanDB-Community](https://github.com/Icezaza2543/SpoolmanDB-Community)** *(MIT)* - Extended community filament &amp; barcode dataset.

### Frameworks &amp; Libraries
- **[.NET MAUI &amp; Blazor Hybrid](https://dotnet.microsoft.com/apps/maui)** - Android application host &amp; UI framework.
- **[Photino.Blazor](https://github.com/tryphotino/photino.Blazor)** - Lightweight native desktop WebView host for Windows &amp; Linux.
- **[BarcodeScanning.Native.Maui](https://github.com/afriscic/BarcodeScanning.Native.Maui)** - Native camera barcode &amp; QR scanner for Android.
- **[pcsc-sharp](https://github.com/danm-de/pcsc-sharp)** - Cross-platform PC/SC smart card / USB NFC reader library for Windows &amp; Linux.
- **[Lucide Icons](https://lucide.dev)** &amp; **[Blazicons](https://github.com/kyleherzog/Blazicons)** - Crisp open-source SVG icons.
- **[OpenAPI Generator](https://openapi-generator.tech)** - Generated C# clients for the Bambuddy and Spoolman APIs.

