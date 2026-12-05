# Contributing to MajorCraft Launcher / Участие в разработке

Thank you for your interest in contributing to **MajorCraft Windows Launcher**!  
Спасибо за интерес к развитию открытого лаунчера **МайорКрафт**!

---

## Development Setup / Сборка из исходного кода

### Requirements / Требования
- Windows 10 or Windows 11 (x64)
- MSBuild from **Visual Studio 2022** or **Visual Studio Build Tools** with `.NET Framework 4.7.1 / 4.8 Targeting Pack`
- PowerShell 5.1+

### Build & Run Self-Tests / Сборка и самопроверка

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1 -SkipPackage
```

This script:
1. Generates `windows/Assets/MajorCraft.ico` from the master brand icon.
2. Runs a deterministic Release x64 MSBuild (`/p:Deterministic=true`).
3. Executes `MajorCraft.exe --self-test` (`18` built-in unit/security checks).

To build the full portable distribution package (`MajorCraft-<ver>.exe`, `MajorCraft-Windows.zip`, `SHA256SUMS.txt`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1
```

---

## Engineering Guidelines / Правила разработки

- **Zero external runtime DLLs:** Keep `MajorCraft.exe` self-contained (`~1 MB`) using `.NET Framework 4.7.1/4.8` and WPF APIs without heavy Electron/Chromium or third-party NuGet dependencies.
- **No embedded closed-source binaries:** Never bundle `.jar`, `.exe`, or proprietary DLLs inside the executable or repository. External components (`authlib-injector`, Temurin JRE, Fabric/Modrinth files) must be downloaded at runtime and verified cryptographically (`SHA-256` / `SHA-512`).
- **Security first:** Protect against Zip Slip path traversal, keep DPAPI token encryption (`CurrentUser`), validate all `majorcraft://` protocol arguments, and ensure logs/crash diagnostics never leak tokens or personal paths.
- **Encoding:** Use **UTF-8 without BOM** for JSON, config, workflow, and documentation files.
- **Tests:** Add or update checks in `App.xaml.cs` (`RunSelfTests`) whenever modifying core parsing, URL builders, GPU/RAM logic, or crash analysis.

---

## Pull Request Process / Как отправить Pull Request

1. Fork the repository and create a feature/fix branch from `main`.
2. Keep commits small, focused, and clearly described (`feat(...)`, `fix(...)`, `docs(...)`).
3. Verify locally that `.\windows\Build-WindowsLauncher.ps1 -SkipPackage` passes with exit code `0`.
4. Open a Pull Request targeting `main` and fill out the PR checklist.

---

## License & Trademark / Лицензия и бренд

- Contributions are licensed under **[GNU General Public License v3.0](LICENSE)** (`GPL-3.0`).
- Official brand names, logos, and artwork remain subject to [TRADEMARK.md](TRADEMARK.md).
