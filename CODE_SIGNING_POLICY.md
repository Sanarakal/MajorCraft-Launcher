# Code Signing Policy / Политика подписи кода

> **Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).**

## 1. Scope / Область действия

Настоящая политика распространяется на официальные исполняемые файлы Windows-лаунчера **МайорКрафт (MajorCraft Launcher)** (`MajorCraft.exe`, `MajorCraft-<version>.exe` и будущий установщик `MajorCraft-Setup.exe`), собираемые из публичного репозитория [`Sanarakal/MajorCraft-Launcher`](https://github.com/Sanarakal/MajorCraft-Launcher) (лицензия [GNU GPL v3.0](LICENSE)).

## 2. Team Roles / Роли команды

В соответствии с требованиями **SignPath Foundation** определены следующие роли:

- **Authors / Committers:** `Sanarakal` (а также внешние контрибьюторы через Pull Requests).
- **Reviewers:** `Sanarakal` — все изменения перед слиянием в `main` проходят ревью и обязательный прогон CI.
- **Approvers:** `Sanarakal` — уполномоченный мейнтейнер, вручную подтверждающий запросы на подпись релизов в панели SignPath.

## 3. Build Integrity & Signing Process / Целостность сборки и процесс подписи

1. **Только воспроизводимая облачная сборка (Zero-Trust CI):**
   - Все официальные релизы собираются исключительно на GitHub-hosted раннерах (`windows-latest`) через GitHub Actions с флагом `/p:Deterministic=true`.
   - Приватные ключи подписи никогда не покидают аппаратный модуль безопасности (HSM) SignPath и недоступны на локальных машинах или в GitHub Actions.
2. **Отсутствие сторонних закрытых бинарников внутри `.exe`:**
   - `MajorCraft.exe` компилируется целиком из открытого кода `windows/`.
   - Внешние компоненты (`authlib-injector`, Java 21 Temurin, официальные файлы Minecraft/Fabric и моды Modrinth) не вшиваются в подписываемый исполняемый файл, а загружаются при работе клиента с обязательной проверкой контрольных сумм (`SHA-256` / `SHA-1` / `SHA-512`).
   - Встроенный тест `MajorCraft.exe --self-test` в CI автоматически проверяет отсутствие встроенных сторонних `.jar`-ресурсов перед подписью.
3. **Верификация и контрольные суммы:**
   - После подписи CI автоматически проверяет валидность подписи Authenticode и наличие метки времени (`TimeStamperCertificate`), а затем публикует файлы и `SHA256SUMS.txt` в [GitHub Releases](https://github.com/Sanarakal/MajorCraft-Launcher/releases).
4. **Защита самообновления:**
   - Встроенный механизм обновления (`Core/UpdaterService.cs`) проверяет `SHA-256` скачанного файла и валидность цифровой подписи `WinVerifyTrust`. Если текущий бинарник подписан доверенным сертификатом, обновление без валидной подписи того же издателя автоматически отклоняется.

## 4. Security Practices / Практики безопасности

- Для учётных записей мейнтейнеров в GitHub и SignPath включена обязательная двухфакторная аутентификация (**2FA / MFA**).
- Ветка `main` защищена от `force-push`; релизы выпускаются только с проверенных тегов `launcher-v*`.
- Уязвимости безопасности можно сообщить через **Security Advisories** репозитория GitHub или через контакты на [world404.ru](https://world404.ru).

## 5. Privacy Policy & Trademark / Конфиденциальность и бренд

- Политика конфиденциальности: [PRIVACY.md](PRIVACY.md).
- Правила использования бренда: [TRADEMARK.md](TRADEMARK.md).
