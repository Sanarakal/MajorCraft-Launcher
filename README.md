# МайорКрафт — Windows Launcher (`MajorCraft.exe`)

Официальный нативный лаунчер с открытым исходным кодом для подключения к серверу Minecraft Java Edition `1.21.1` (Fabric) проекта **МайорКрафт** (`https://world404.ru`).

## Возможности

- **Ультралёгкий клиент (`< 1 МБ`):** C# / WPF (`.NET Framework 4.7.1+`), работает на Windows 10 и Windows 11 без установки сторонних рантаймов и без тяжёлого Chromium/Electron.
- **Автоустановка всего стека:** портативная Eclipse Temurin Java 21 (Generational ZGC), Minecraft `1.21.1`, Fabric Loader, модпак `.mrpack` и `authlib-injector` 1.2.8 с обязательной криптографической проверкой контрольных сумм (`SHA-256` / `SHA-1` / `SHA-512`).
- **Единый аккаунт `world404.ru`:** авторизация через `Authlib-Injector` (Yggdrasil API v2), локальное шифрование токена через Windows DPAPI (`CurrentUser`), отображение скина и живой мониторинг сервера.
- **Защищённое самообновление:** проверка `/api/launcher/windows-manifest.json`, верификация `SHA-256` и цифровой подписи Authenticode (`WinVerifyTrust`), атомарная замена бинарника с откатом.
- **Запуск с сайта в 1 клик:** регистрация пользовательской URI-схемы `majorcraft://` (без прав администратора) и установка ярлыка в профиль `%LOCALAPPDATA%\MajorCraft`.
- **Умная диагностика сбоев:** анализ типовых ошибок запуска (ОЗУ, OpenGL/Iris, моды, сеть) с автоматическим скрытием секретов (`[REDACTED]`) при копировании лога.

## Сборка из исходного кода (Windows)

Требуется Windows 10/11 и MSBuild (Visual Studio 2022 / Build Tools с .NET Framework 4.7.1 Targeting Pack):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\Build-WindowsLauncher.ps1
```

Скрипт генерирует иконку, выполняет детерминированную сборку `MajorCraft.exe`, прогоняет встроенный тест `MajorCraft.exe --self-test` и упаковывает релизные артефакты + `SHA256SUMS.txt` в папку `dist/`.

## Безопасность, лицензия и подпись кода

- **Лицензия исходного кода:** [GNU General Public License v3.0](LICENSE) (`GPL-3.0`)
- **Правила использования бренда:** [TRADEMARK.md](TRADEMARK.md)
- **Политика конфиденциальности:** [PRIVACY.md](PRIVACY.md)
- **Политика подписи кода:** [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)
- *Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).*

> Не является официальным продуктом Minecraft и не одобрен Mojang или Microsoft.
