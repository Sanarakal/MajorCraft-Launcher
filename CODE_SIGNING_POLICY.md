# Code Signing Policy / Политика подписи кода

> **Status / Статус:** Zero-trust CI code-signing pipeline is pre-configured for **[SignPath Foundation](https://signpath.org/)** (awaiting sufficient public community traction for free OSS program approval). Until a trusted certificate is issued, all official GitHub Releases are built deterministically on GitHub Actions (`windows-latest`) and verified via `SHA256SUMS.txt`.

## 1. Scope / Область действия

Настоящая политика распространяется на официальные исполняемые файлы Windows-лаунчера **МайорКрафт (MajorCraft Launcher)** (`MajorCraft.exe`, `MajorCraft-<version>.exe` и установщик `MajorCraft-Setup-<version>.exe`), собираемые из публичного репозитория [`Sanarakal/MajorCraft-Launcher`](https://github.com/Sanarakal/MajorCraft-Launcher) (лицензия [GNU GPL v3.0](LICENSE)).

## 2. Team Roles / Роли команды

В соответствии с требованиями **SignPath Foundation** определены следующие роли:

- **Authors / Committers:** `Sanarakal` (а также внешние контрибьюторы через Pull Requests).
- **Reviewers:** `Sanarakal` — все изменения перед слиянием в `main` проходят ревью и обязательный прогон CI.
- **Approvers:** `Sanarakal` — уполномоченный мейнтейнер, вручную подтверждающий запросы на подпись релизов в панели SignPath (после активации сертификата).

## 3. Build Integrity & Signing Process / Целостность сборки и процесс подписи

1. **Только воспроизводимая облачная сборка (Zero-Trust CI):**
   - Все официальные релизы собираются исключительно на GitHub-hosted раннерах (`windows-latest`) через GitHub Actions с флагом `/p:Deterministic=true`.
   - Приватные ключи подписи (после активации SignPath) никогда не покидают аппаратный модуль безопасности (HSM) и недоступны на локальных машинах или в GitHub Actions.
2. **Отсутствие сторонних закрытых бинарников внутри `.exe`:**
   - `MajorCraft.exe` компилируется целиком из открытого кода `windows/`.
   - Внешние компоненты (`authlib-injector`, Java 21 Temurin, официальные файлы Minecraft/Fabric и моды Modrinth) не вшиваются в исполняемый файл, а загружаются при работе клиента с обязательной проверкой контрольных сумм (`SHA-256` / `SHA-1` / `SHA-512`).
   - Встроенный тест `MajorCraft.exe --self-test` в CI автоматически проверяет отсутствие встроенных сторонних `.jar`-ресурсов перед публикацией/подписью.
3. **Верификация и контрольные суммы:**
   - Каждый релиз публикует `SHA256SUMS.txt` в [GitHub Releases](https://github.com/Sanarakal/MajorCraft-Launcher/releases). При активной подписи CI дополнительно проверяет валидность подписи Authenticode и наличие метки времени (`TimeStamperCertificate`).
4. **Защита самообновления:**
   - Встроенный механизм обновления (`Core/UpdaterService.cs`) проверяет `SHA-256` скачанного файла и валидность цифровой подписи `WinVerifyTrust`. Если текущий бинарник подписан доверенным сертификатом, обновление без валидной подписи того же издателя автоматически отклоняется.

## 4. Security Practices / Практики безопасности

- Для учётных записей мейнтейнеров в GitHub включена обязательная двухфакторная аутентификация (**2FA / MFA**).
- Ветка `main` защищена от `force-push`; релизы выпускаются только с проверенных тегов `launcher-v*`.
- Уязвимости безопасности принимаются конфиденциально через **GitHub Security Advisories** (см. [SECURITY.md](SECURITY.md)).

## 5. Privacy Policy & Trademark / Конфиденциальность и бренд

- Политика конфиденциальности: [PRIVACY.md](PRIVACY.md).
- Правила использования бренда: [TRADEMARK.md](TRADEMARK.md).
