<p align="center">
  <img src="assets/banner.png" alt="AGY Switch — Antigravity · Codex · Qoder" width="100%" />
</p>

<h1 align="center">AGY Switch</h1>

<p align="center">
  Lightweight, zero-dependency native Windows x64 1-click desktop account switcher for <strong>Google Antigravity Desktop</strong>, <strong>OpenAI Codex Desktop</strong>, and <strong>Qoder Desktop</strong> — styled in compact Windows 11 Fluent Light/Dark UI with DPAPI-encrypted local storage.
</p>

<p align="center">
  <img src="assets/logo-256.png" alt="AGY Switch Icon" width="84" />
</p>

<p align="center">
  <a href="https://github.com/thatsokdude/agy-switch/releases/latest"><strong>Download v1.0.0 (Windows x64)</strong></a> ·
  <a href="#supported-desktop-apps">Supported Apps</a> ·
  <a href="#build-from-source-windows-x64">Build From Source</a> ·
  <a href="LICENSE">MIT License</a>
</p>

---

## Supported Desktop Apps

| Desktop App | Credential Target | Live Quota / Status | Browser / Native Sign-In |
| :--- | :--- | :--- | :--- |
| **Antigravity Desktop** (`v44.9+`) | Windows Credential Manager `gemini:antigravity-unified` | 5h + Weekly bars (Gemini & Claude/GPT via isolated `agy usage --json`) | Isolated browser OAuth (`agy login`) + 1-click Register Current |
| **Codex Desktop** (`OpenAI.Codex` MSIX / standalone) | `%USERPROFILE%\.codex\auth.json` | 5h + Weekly bars + plan badge via isolated `codex.exe app-server` | Isolated browser ChatGPT OAuth (`account/login/start`) + 1-click Register Current |
| **Qoder Desktop** (`v0.6+`) | `%APPDATA%\com.qoder.app.stable\auth.v1.dat` (Electron `safeStorage` v10 AES-256-GCM) | Local session validity & expiry readout (zero unofficial API calls) | Guided native Qoder sign-in with automatic backup & cancel-restore + 1-click Register Current |

> Built with a modular `IAgentProvider` + `ProviderRegistry` architecture with ready slots for **WorkBuddy** and **OpenCode** in future updates.

---

## Key Features

- **1-Click Desktop Switching (`close → sync-back → write → verify → relaunch`)**:
  - Cleanly stops the target desktop app and its helpers (with a parent-process self-hosting guard so it never terminates its own parent if run from inside an IDE/desktop terminal).
  - Syncs back any refreshed OAuth token of the outgoing account into the encrypted vault before swapping.
  - Atomically writes the target credential, verifies the written identity by reading it back, automatically rolls back on any error, and immediately relaunches the desktop app (including Windows Store MSIX `shell:AppsFolder\OpenAI.Codex_*!App` for Codex).
- **Separate `agy` CLI from Antigravity Desktop App**:
  - Antigravity Desktop App reads `gemini:antigravity-unified`, while `agy` CLI uses `gemini:antigravity` when `AGY_UNIFIED_LOGIN=0` is set.
  - Toggle **Settings → Separate `agy` CLI from Antigravity Desktop** to isolate CLI and Desktop accounts independently with 1 click.
- **Compact Windows 11 Fluent UI & System Tray**:
  - `420px` adaptive Light/Dark window with native DWM dark titlebar, 3-way segmented provider bar (`Antigravity | Codex | Qoder`), drag-to-reorder accounts, custom notes, and a live quota percentage system tray icon with 1-click quick-switch across all 3 apps.
- **Zero-Compromise Account Safety**:
  - **DPAPI-encrypted local vault** (`%LOCALAPPDATA%\AntigravityAccountSwitcher\vault\*.cred.dpapi`) bound to your Windows user profile.
  - **Zero tokens in metadata** (`profiles.json` holds only non-secret labels, emails, and sort order).
  - **Verbatim field preservation** (`writer_id`, `oauth_provenance`, `auth.machine-id`, `Local State`, and unknown fields are never stripped or forged).
  - **Unregistered live account guard** prevents overwriting an unsaved desktop login.

---

## Build From Source (Windows x64)

No Visual Studio or .NET SDK install required — compiles natively with Windows' built-in `.NET Framework 4.x` (`csc.exe`):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Outputs a single self-contained native binary at `dist\AGY-Switch.exe` (~260 KB, ~35 MB RAM).

### CLI Verification Flags

- `.\dist\AGY-Switch.exe --self-test` — runs all 11 offline unit & integration tests.
- `.\dist\AGY-Switch.exe --diagnostics` — strictly read-only live detection for Antigravity Desktop, Codex Desktop, and Qoder Desktop (never prints tokens or modifies credentials).
- `.\dist\AGY-Switch.exe --background` — starts quietly in the Windows system tray.

---

## License

[MIT License](LICENSE)
