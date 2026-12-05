# Changelog

All notable changes to **MajorCraft Windows Launcher** (`MajorCraft.exe`) are documented in this file.  
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and [Semantic Versioning](https://semver.org/).

---

## [2.3.0] - 2026-12-05

### Added (EN)
- **Bilingual RU / EN Interface (`LocalizationService`):** Switch seamlessly between Russian and English right inside Settings (stored in `preferences.json`).
- **In-Launcher Skin & Cape Studio:** Upload custom PNG skins (`64×64`, `64×32`, `128×128`), toggle `Classic / Slim` arm models, equip unlocked Squad 3D capes, and control 3D mannequin poses (`Walk`, `Idle`, `Back`) directly from the Home sidebar.
- **Media, Screenshots & World Backups Tab:** Browse latest Minecraft screenshots with 1-click clipboard copy, inspect shaderpacks/resourcepacks, and create compressed ZIP backups of singleplayer `saves/`.
- **Custom JVM Flags & Tuned G1GC:** Added custom JVM arguments input in Settings and improved G1GC pause targets (`-XX:MaxGCPauseMillis=30`, `-XX:G1NewSizePercent=20`, `-XX:G1ReservePercent=20`).
- **One-Click GitHub Bug Report:** Opens a pre-filled sanitized issue form (`version`, `GPU/RAM`, redacted diagnosis) without exposing tokens or local usernames.
- **Modular View Architecture & Security CI:** Split `MainWindow` into `Views/MainWindow.{Mods,Account,Media,Console}.cs`, added Discord RPC handshake reader + portal button, paused 3D rendering while Minecraft is running, and expanded headless self-tests to `34` checks.

### Изменения (RU)
- **Переключатель языка `RU / EN`:** переключение между русским и английским интерфейсом в настройках лаунчера.
- **Мини-кабинет скина и 3D-плащей внутри лаунчера:** загрузка PNG-скина, переключение `Classic / Slim`, выбор открытых плащей Отряда и позы 3D-манекена (`Ходьба`, `Стойка`, `Спина`) с автоматической паузой рендера во время игры.
- **Вкладка «Медиа»:** галерея скриншотов `screenshots/` с копированием в буфер, просмотр шейдеров/ресурспаков и 1-клик ZIP-бэкап одиночных миров.
- **Кастомные аргументы JVM, улучшенный G1GC и кнопка «Сообщить о баге»:** ручные флаги JVM, оптимизированные паузы G1GC, чтение handshake в Discord RPC и предзаполненный GitHub Issue без утечки приватных данных; автотесты `--self-test` расширены до `34`.

---

## [2.2.1] - 2026-12-05

### Added & Fixed (EN)
- **Instant Re-Launch (`.verify-cache.json`) & Smart Sticky Mirror:** Caches verified mod digests by `(size, mtime)` for sub-second launches and automatically sticks to the fast mirror after primary CDN timeouts.
- **2-Atlas `SkinViewer3D`:** Reduced 78 per-face materials to 2 frozen texture atlases and paused rendering when minimized.
- **Squad HQ (`J`) Keybinding Fix & UI Mod Filter:** Migrated `voice_chat_group` from `J` to `U` to eliminate Squad HQ collisions, added the **Interface** mod filter chip, and enabled silent catalog refresh before launch.

### Изменения (RU)
- Внедрён быстрый `.verify-cache.json`, **Smart Sticky Mirror**, 2-атласный `SkinViewer3D`, фильтр модов «Интерфейс» и исправлен конфликт клавиши `J` для «Штаба Отряда».

---

## [2.2.0] - 2026-12-05

### Added (EN)
- **Dark Glass Fluent 2.0 UI:** Windows 11 Mica Alt backdrop, native Snap Layouts (`HTMAXBUTTON`), adaptive resizable window (`CanResize`, `1180×720`), crisp vector icons, and fully custom dark controls (`ScrollBar`, `Slider`, `ComboBox`, `ToolTip`).
- **Interactive 3D Skin & Cape Viewer (`Viewport3D`):** Pure WPF hardware-accelerated 3D character preview with Classic/Slim arm models, outer overlay layer, Authlib-Injector 3D capes, drag-to-rotate, and framerate-independent animation.
- **Multi-Account Switcher:** Manage and switch between multiple `world404.ru` accounts with Windows DPAPI (`CurrentUser`) encrypted sessions.
- **Native DXGI GPU Detection & Shader Presets:** Reads 64-bit dedicated VRAM via `dxgi.dll`, classifies GPUs into `Ultra` / `Fast` / `Off` Iris shader tiers, and configures Windows `GpuPreference=2` for hybrid-graphics laptops.
- **Dual-Mirror CDN & HTTP Range Resume:** Resilient downloads with automatic fallback and cryptographic `SHA-256`/`SHA-512` verification for mods, shaders, and Eclipse Temurin JRE 21.
- **Per-User Inno Setup Installer (`MajorCraft-Setup-2.2.0.exe`):** Installs cleanly into `%LOCALAPPDATA%\MajorCraft` without UAC elevation, registers `majorcraft://`, and preserves worlds/screenshots on uninstall.
- **System Tray, Discord Rich Presence & DevTools Console:** Minimize-to-tray while playing, zero-dependency C# Discord IPC status, live batched log console with syntax coloring, and redacted ZIP diagnostics export.

### Changed & Fixed (EN)
- **Adaptive Java 21–25+ GC Flags:** Enables `-XX:+ZGenerational` only on HotSpot Java 21–22 (prevents crashes on Java 24/25+ where generational ZGC is default).
- **Non-Destructive Modpack Migrations:** Versioned `.pack-state.json` preserves user shader/minimap/UI configs across updates; `servers.dat` NBT merge keeps custom server entries intact.
- **Hardened IPC & Extraction:** User-SID ACL on `NamedPipe` IPC for `majorcraft://`, canonical Zip Slip path guard, and retry-backoff for antivirus file locks.
- Expanded headless self-test suite (`MajorCraft.exe --self-test`) to `18` automated checks.

### Изменения (RU)
- **Интерфейс Dark Glass Fluent 2.0:** поддержка Windows 11 Mica Alt, нативные Snap Layouts, адаптивное масштабируемое окно, чёткие векторные иконки и кастомные тёмные контролы.
- **Интерактивный 3D-манекен скина и плащей:** чистый WPF `Viewport3D` с поддержкой Classic/Slim, второго слоя и 3D-плащей Authlib-Injector.
- **Мультиаккаунт и нативный DXGI GPU-детект:** автоподбор пресета шейдеров Iris (`Ultra` / `Fast` / `Off`) и привязка дискретной видеокарты для ноутбуков.
- **Dual-Mirror CDN с HTTP Range-докачкой:** надёжная загрузка модов, шейдеров и портативной Temurin JRE 21 по `SHA-256`, безопасная миграция `.pack-state.json`, адаптивные GC-флаги Java 21–25+, системный трей, Discord RPC, DevTools-консоль и per-user установщик `MajorCraft-Setup-2.2.0.exe`.

---

## [2.1.0] - 2026-12-05

### Added
- **Protected Self-Updater:** Manifest polling, `SHA-256` verification, Authenticode (`WinVerifyTrust`) checks, and atomic `--apply-update` replacement with rollback.
- **One-Click Web Integration:** User-scoped `majorcraft://` URI scheme and profile installation into `%LOCALAPPDATA%\MajorCraft`.
- **Crash Analyzer & Privacy Redaction:** Human-readable diagnostics for common Minecraft/JVM crashes with automatic `[REDACTED]` scrubbing of tokens and paths.
- **Zero Embedded Third-Party Binaries:** External `authlib-injector` verification by `SHA-256` and deterministic GitHub Actions CI (`--self-test`).

---

## [2.0.0] - 2026-11-28

### Added
- Initial standalone native C# / WPF launcher (`MajorCraft.exe`, `.NET Framework 4.7.1+`, zero external DLLs) replacing third-party launcher wrappers for Minecraft `1.21.1` Fabric.
