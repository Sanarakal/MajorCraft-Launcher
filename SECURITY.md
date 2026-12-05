# Security Policy / Политика безопасности

## Supported Versions / Поддерживаемые версии

| Version | Supported |
| :--- | :--- |
| `2.2.x` | Yes (active maintenance) |
| `2.1.x` | Security fixes via upgrade to `2.2.x` |
| `< 2.1.0` | No |

---

## Reporting a Vulnerability / Как сообщить об уязвимости

**Please do not report security vulnerabilities via public GitHub Issues.**  
**Пожалуйста, не публикуйте детали уязвимостей в открытых GitHub Issues.**

Instead, please use **[GitHub Private Security Advisories](https://github.com/Sanarakal/MajorCraft-Launcher/security/advisories/new)** to report the issue confidentially.

Please include:
- Affected launcher version (`MajorCraft.exe` version shown in Settings).
- Reproduction steps or proof of concept.
- Potential impact (e.g., token exposure, path traversal, protocol injection, updater bypass).

We aim to acknowledge reports within **72 hours** and release a verified fix as quickly as possible.

---

## Security Architecture / Архитектура безопасности лаунчера

1. **Token Storage:** Session tokens are encrypted at rest with Windows **DPAPI (`DataProtectionScope.CurrentUser`)** and never written to plain-text logs.
2. **Cryptographic Verification:** Every downloaded component (`authlib-injector`, Temurin JRE 21, Minecraft/Fabric libraries, Modrinth mods, shaderpacks, and launcher updates) is verified against `SHA-256`, `SHA-512`, or `SHA-1` hashes before use.
3. **Path Traversal Protection:** Archive and modpack extraction enforces canonical root-bound checks (`LauncherConfig.SafeCombineUnderRoot`) to block Zip Slip attacks.
4. **Hardened Protocol & IPC:** The `majorcraft://` URI handler applies strict action/profile whitelisting, and single-instance forwarding uses a user-SID ACL `NamedPipe`.
5. **Privacy-Safe Diagnostics:** Built-in crash analysis and ZIP diagnostic exports automatically redact access tokens, bearer headers, session cookies, and Windows user profile paths.
6. **Deterministic Cloud Builds:** Official GitHub Releases are compiled from source on GitHub-hosted `windows-latest` runners with `/p:Deterministic=true` and published with `SHA256SUMS.txt`.
