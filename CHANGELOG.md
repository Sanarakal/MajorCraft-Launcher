# Changelog

All notable changes to **MajorCraft Windows Launcher** (`MajorCraft.exe`) are documented in this file.  
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and [Semantic Versioning](https://semver.org/).

---

## [2.5.3] - 2026-12-10

### Security, Supply Chain & Fixed (EN / RU)
- **Memory & Zip-Bomb Hardening:** Added `MinecraftInstaller.ReadStreamWithCap` and bounded `HttpCompletionOption.ResponseHeadersRead` stream readers across `.mrpack` manifest/override extraction (64 MB per file / 256 MB total), metadata fetches (16–32 MB), Auth API responses (1 MB), and skin/cape PNG downloads (4 MB).
- **IPC Robustness:** Added a bounded 2-second read timeout (`SystemIntegrationService.IpcReadTimeoutMs`) on the user-scoped Named Pipe server so a stalled client cannot block `majorcraft://` deep-links.
- **Supply Chain & Self-Tests (`63/63`):** Added CycloneDX 1.5 SBOM generation (`MajorCraft-<ver>.cdx.json`) to release packaging and expanded headless `--self-test` (`#62`–`#63`) covering zip-bomb/stream limits and IPC timeout bounds.

---

## [2.5.2] - 2026-12-10

### Security, Performance & Fixed (EN / RU)
- **Strict Path & Launch Hardening:** Routed all version, asset, modpack, cached texture, and legacy mod cleanup paths through `LauncherConfig.SafeCombineUnderRoot` with strict regex validation (`IsSafeVersionToken`, `IsSafeHexHash`, `IsSafeMainClass`), allowlisted Fabric `ExtraJvmArgs`, validated Mojang/Asset download URLs with `IsAllowedDownloadUrl`, and stripped control characters (`\0`/`\r`/`\n`/`\v`) + null-guarded UUIDs in `GameLauncher`.
- **GPU Snow & Thread-Safe Discord RPC:** Switched `TickWinterSnow` from per-frame `Canvas.SetLeft/Top` layout invalidation to hardware-accelerated `TranslateTransform` + `Stopwatch` (fixing startup visibility and `Environment.TickCount` wrap-around) and freed snow particles when winter theme is disabled; made `DiscordRpcClient` state fields `volatile` with lock-safe shutdown without racing `ClearPresenceAsync()`.
- **Expanded Self-Tests (`61/61`):** Added `#59`–`#61` verifying path traversal protection, `ExtraJvmArgs`/`MainClass` allowlists, and `GameLauncher` control-char sanitization.

---

## [2.5.1] - 2026-12-10

### Security & Fixed (EN / RU)
- **Side-Loading & Trusted Origin Hardening:** Blocked side-loading `launcher.json` / `catalog.json` from untrusted launch directories (`Downloads`, `Desktop`, `Temp`) and stopped copying sidecar JSON during profile installation; enforced strict HTTPS trusted-origin allowlist (`world404.ru`, GitHub Releases for updates) with manual redirect validation (`AllowAutoRedirect = false`) in `AuthService` and `UpdaterService`.
- **SignPath / WinVerifyTrust Precision:** Tightened `UpdaterService.AreSignersCompatible` so unrelated SignPath Foundation projects cannot pass as compatible signers, and fixed offline `WinVerifyTrust` provider flags (`WTD_LIFETIME_SIGNING_FLAG | WTD_CACHE_ONLY_URL_RETRIEVAL`).
- **Build & Self-Tests (`58/58`):** Fixed `app.manifest` version sync in `Build-WindowsLauncher.ps1`, added 3 new security self-tests (`#56`–`#58`), and pinned all GitHub Actions workflows by full commit SHA without script expression injection.

---

## [2.5.0] - 2026-12-09

### Added (EN / RU)
- **Operation "Frost-404" (New Year 2027):** Dark Frost Fluent 2.0 seasonal UI synced with `/api/season`, hardware-friendly `SnowCanvas` (0% CPU while playing), New Year 2027 Moscow countdown, RU/EN winter theme toggle, festive Discord Rich Presence, and `55/55` headless `--self-test`.

---

## [2.4.0] - 2026-12-08

### Added (EN)
- **100% RU / EN Bilingual UI & Installer:** Completed full English and Russian translations across every checkbox, GPU/RAM indicator, mod filter & category pill, Media tab, Crash Banner, system tray menu, and Inno Setup installer (`[CustomMessages]`), backed by automated parity validation (`LocalizationService.ValidateCompleteness`).
- **Portal Ecosystem Integration:** Added quick links to the Community Forum (`/forum`), 3D World Map (`/map/`), and Wiki (`/wiki`) in both the navigation rail and Monitor card; made online player chips and player avatar clickable to open 3D Passports (`/player/<nick>`); added 1-click Forum bug reporting (copies sanitized diagnostics + opens `/forum/new?cat=ideas`) and screenshot sharing from Media.
- **Modpack Update Status & Ergonomics:** Detects local `.pack-state.json` vs `catalog.json` to display `INSTALL & PLAY` / `UPDATE & PLAY` and an update badge; added keyboard shortcuts (`Ctrl+1..5`, `Ctrl+F`, `F5`, `Ctrl+Enter`, `Esc`), filtered mod counter & empty-state filter reset, screenshot deletion with confirmation, and explicit window-size validation (`854×480`–`7680×4320`).
- **Leaner Single-File Binary (`-28%`):** Removed ~314 KB of unused legacy image resources from `MajorCraft.g.resources` (`771 KB` standalone EXE, `0` external DLLs) and expanded headless `--self-test` to `52` automated checks.

### Fixed (EN)
- Fixed progress and monitor fill bars not rescaling on window resize/maximize, initial Mod card width before resize, ZGC CPU-core badge threshold parity (`> 4` cores), and preserved chosen language on Settings reset.

### Изменения (RU)
- **100% локализация RU / EN (интерфейс + установщик Inno Setup):** полностью переведены все чекбоксы, индикаторы GPU/RAM, фильтры и категории модов, вкладка «Медиа», краш-баннер, меню трея и диалоги установщика; паритет словарей проверяется автотестом.
- **Глубокая связка с порталом `world404.ru`:** добавлены быстрые кнопки **Форум**, **3D-Карта** и **Вики** в левой рейке и карточке мониторинга, кликабельные чипы онлайн-игроков и аватар для перехода в 3D-паспорт `/player/<ник>`, кнопка отправки баг-репорта на форум из `CrashBanner` и Настроек с автокопированием санитизированной диагностики, а также кнопка «На форум» и удаление скриншотов в «Медиа».
- **Умный статус сборки, хоткеи и полировка UX:** на кнопке запуска отображаются `УСТАНОВИТЬ И ИГРАТЬ` / `ОБНОВИТЬ И ИГРАТЬ` + бейдж обновления `.pack-state.json`; добавлены горячие клавиши (`Ctrl+1..5`, `Ctrl+F`, `F5`, `Ctrl+Enter`, `Esc`), счётчик и сброс фильтров в «Модах», валидация размеров окна, адаптивный ресайз полосок прогресса и единый порог ZGC (`> 4` ядер).
- **Оптимизация веса EXE (`-28%`, `771 КБ`):** удалены неиспользуемые legacy-ресурсы из `.g.resources`, обновлены витринные скриншоты, а `--self-test` расширен до **`52/52`** проверок.

---

## [2.3.6] - 2026-12-08

### Changed & Fixed (EN / RU)
- Streaming `SHA-256`/`SHA-512` downloads, 24 parallel connections, GZip, parallel mod verification, 0 ms startup without Discord, broken `.part` recovery, 3D skin disk cache, lazy Console rendering, DPI/Win10 button fixes, IPv6 host:port parsing, username-safe `IsWindowsX64NativeJar`, strict Authenticode check, `[OnDeserializing]` in `UserPreferences`, and `46/46` `--self-test`.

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
