# MajorCraft Launcher (`MajorCraft.exe`)

[![CI](https://github.com/Sanarakal/MajorCraft-Launcher/actions/workflows/ci.yml/badge.svg)](https://github.com/Sanarakal/MajorCraft-Launcher/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/Sanarakal/MajorCraft-Launcher?label=release&color=6366f1)](https://github.com/Sanarakal/MajorCraft-Launcher/releases/latest)
[![License: GPL v3](https://img.shields.io/badge/license-GPL--3.0-blue.svg)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6.svg)](#build-from-source)
[![Size: ~1 MB · 0 DLLs](https://img.shields.io/badge/size-~1%20MB%20%C2%B7%200%20DLLs-10b981.svg)](#key-features)

> **English** · **[Читать на русском](#-русская-версия)**

An ultra-lightweight (~1 MB, zero external runtime DLLs), open-source native **C# / WPF** launcher for **Minecraft Java Edition `1.21.1` (Fabric)** built for the [MajorCraft (`world404.ru`)](https://world404.ru) community.

<p align="center">
  <img src="docs/screenshots/launcher-home.png" alt="MajorCraft Launcher v2.2.0 — Dark Glass Fluent 2.0 Home & 3D Skin Viewer" width="100%" />
</p>

| Modpack Browser (`70` modules + search) | Performance, DXGI GPU & Diagnostics |
| :---: | :---: |
| ![Mods View](docs/screenshots/launcher-mods.png) | ![Settings View](docs/screenshots/launcher-settings.png) |

---

## Key Features

- **Native Dark Glass Fluent 2.0 (~1 MB, 0 external DLLs):** Built directly on `.NET Framework 4.7.1/4.8` & WPF — no Electron/Chromium overhead. Supports Windows 11 Mica Alt backdrop, native Snap Layouts, adaptive resizable layout, and custom dark controls.
- **Interactive 3D Skin & Cape Viewer (`Viewport3D`):** Real-time 3D character preview with Classic/Slim arms, 2nd texture layer, and Authlib-Injector 3D capes, plus a built-in multi-account switcher.
- **Native DXGI GPU Detection & Iris Presets:** Queries 64-bit dedicated VRAM via `dxgi.dll`, classifies GPUs into `Ultra` / `Fast` / `Off` shader presets, and sets Windows `GpuPreference=2` on dual-GPU laptops.
- **Zero-Touch Stack Provisioning & Dual-Mirror CDN:** Automatically downloads and verifies (`SHA-256` / `SHA-512` / `SHA-1`) portable **Eclipse Temurin Java 21** (adaptive Generational ZGC flags for Java 21–25+), Minecraft `1.21.1`, Fabric Loader, `.mrpack` modpacks, shaderpacks, and `authlib-injector` with HTTP Range resume and automatic mirror fallback.
- **Per-User Installer & Deep-Link IPC:** No-UAC Inno Setup installer (`MajorCraft-Setup.exe`) into `%LOCALAPPDATA%\MajorCraft`, user-scoped `majorcraft://` protocol via SID-ACL `NamedPipe`, system tray mode, Discord Rich Presence, live DevTools console, and smart crash analyzer with redacted ZIP diagnostics.

## Security & Reproducible Builds

- **Zero Embedded Closed-Source Binaries:** `MajorCraft.exe` is compiled 100% from open-source C#/WPF code in `windows/`. All external runtimes/mods are fetched on demand and verified cryptographically.
- **Deterministic GitHub Actions Releases:** Official binaries and `SHA256SUMS.txt` are built exclusively on GitHub-hosted `windows-latest` runners with `/p:Deterministic=true` and verified by the built-in `MajorCraft.exe --self-test` suite (`34` automated checks).
- **Local Secret Protection:** Session tokens are encrypted with Windows DPAPI (`CurrentUser`), Zip Slip path traversal is blocked canonically, and diagnostic exports automatically redact tokens and user profile paths.
- See [SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md), and [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for full details.

## Download & Verify

Download `MajorCraft-Setup-<version>.exe` (recommended per-user installer) or portable `MajorCraft-<version>.exe` from **[GitHub Releases](https://github.com/Sanarakal/MajorCraft-Launcher/releases/latest)** or **[world404.ru/start](https://world404.ru/start)**, then verify its hash against `SHA256SUMS.txt`:

```powershell
Get-FileHash .\MajorCraft-Setup-2.3.0.exe -Algorithm SHA256
```

## Build from Source

Requires Windows 10/11 (x64) and MSBuild (Visual Studio 2022 or Build Tools with `.NET Framework 4.7.1 / 4.8 Targeting Pack`):

```powershell
# Build deterministic MajorCraft.exe and run 34 built-in self-tests
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1 -SkipPackage

# Build full release artifacts (MajorCraft-<ver>.exe, MajorCraft-Windows.zip, SHA256SUMS.txt)
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1
```

See [CONTRIBUTING.md](CONTRIBUTING.md) and [CHANGELOG.md](CHANGELOG.md) for development rules and release history.

---

## Русская версия

Официальный открытый нативный лаунчер для Windows (`~1 МБ`, `0` сторонних DLL) для игры на сервере **МайорКрафт** (`Minecraft 1.21.1 Fabric`, [`https://world404.ru`](https://world404.ru)).

### Основные возможности

- **Лёгкий Dark Glass Fluent 2.0:** написан на чистом C# / WPF (`.NET Framework 4.7.1/4.8`) без тяжёлого Electron — поддержка Windows 11 Mica Alt, нативных Snap Layouts и масштабируемого окна.
- **Интерактивный 3D-манекен скина и плащей:** вращаемый 3D-предпросмотр персонажа (Classic/Slim + второй слой + 3D-плащи Authlib-Injector) и переключение нескольких аккаунтов.
- **Автонастройка видеокарты и шейдеров:** нативный детект видеокарты через `dxgi.dll`, автоподбор пресета шейдеров Iris (`Ультра` / `Баланс` / `Без шейдеров`) и автоматическая привязка дискретной GPU на ноутбуках.
- **Dual-Mirror CDN с докачкой и проверкой хешей:** автоустановка портативной **Eclipse Temurin Java 21** (адаптивные флаги ZGC для Java 21–25+), Minecraft `1.21.1`, Fabric, модпака `.mrpack` и `authlib-injector` с обязательной сверкой `SHA-256` / `SHA-512`.
- **Защита и диагностика:** шифрование сессии через Windows DPAPI, запуск с сайта по `majorcraft://` (SID-ACL `NamedPipe`), системный трей, Discord Rich Presence, DevTools-консоль, анализ сбоев и выгрузка ZIP-диагностики со скрытием секретов.

### Скачивание и сборка

- Готовые сборки (`MajorCraft-Setup-<ver>.exe`, `MajorCraft-<ver>.exe`, `SHA256SUMS.txt`): **[GitHub Releases](https://github.com/Sanarakal/MajorCraft-Launcher/releases/latest)** и **[world404.ru/start](https://world404.ru/start)**.
- Сборка из исходников и прогон `34` встроенных автотестов:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1
  ```

---

## License & Legal

- **Source Code:** [GNU General Public License v3.0](LICENSE) (`GPL-3.0`)
- **Trademarks:** [TRADEMARK.md](TRADEMARK.md)
- **Privacy Policy:** [PRIVACY.md](PRIVACY.md)
- **Code Signing Policy:** [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)
- **Security Policy:** [SECURITY.md](SECURITY.md)

> Not an official Minecraft product. Not approved by or associated with Mojang or Microsoft.
