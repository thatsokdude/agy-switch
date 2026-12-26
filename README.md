<p align="center">
  <img src="assets/banner.png" alt="AGY Switch — Antigravity · Codex · Qoder" width="100%" />
</p>

<h1 align="center">AGY Switch</h1>

<p align="center">
  Fast, rock-solid, zero-dependency native Windows x64 1-click desktop account switcher for <strong>Google Antigravity Desktop</strong>, <strong>OpenAI Codex Desktop</strong>, and <strong>Qoder Desktop</strong> — styled in compact Windows 11 Fluent Light/Dark UI with DPAPI-encrypted local storage and AES-256 encrypted vault backups.
</p>

<p align="center">
  <img src="assets/logo-256.png" alt="AGY Switch Icon" width="84" />
</p>

<p align="center">
  <a href="https://github.com/thatsokdude/agy-switch/releases/latest"><strong>Download v1.1.0 (Windows x64)</strong></a> ·
  <a href="#supported-desktop-apps">Supported Apps</a> ·
  <a href="#whats-new-in-v110">What's New in v1.1.0</a> ·
  <a href="#build-from-source-windows-x64">Build From Source</a> ·
  <a href="LICENSE">MIT License</a>
</p>

---

## Supported Desktop Apps

| Desktop App | Credential Target | Live Quota / Status | Browser / Native Sign-In |
| :--- | :--- | :--- | :--- |
| **Antigravity Desktop** (`v44.9+`) | Windows Credential Manager `gemini:antigravity-unified` | 5h + Weekly bars (Gemini & Claude/GPT via isolated `agy usage --json`) | Isolated browser OAuth (`agy login`) + 1-click Register Current |
| **Codex Desktop** (`OpenAI.Codex` MSIX / standalone) | `%USERPROFILE%\.codex\auth.json` | 5h + Weekly bars + plan badge via isolated `codex.exe app-server` | Isolated browser ChatGPT OAuth (`account/login/start`) + 1-click Register Current |
| **Qoder Desktop** (`v0.6+`) | `%APPDATA%\com.qoder.app.stable\auth.v1.dat` (Electron `safeStorage` v10 AES-256-GCM) | Local session validity & expiry readout (zero unofficial API calls) | Guided native Qoder sign-in with automatic backup, lock cleanup & cancel-restore + 1-click Register Current |

> Built with a modular `IAgentProvider` + `ProviderRegistry` architecture with ready slots for **WorkBuddy** and **OpenCode** in future updates.

---

## What's New in v1.1.0

- **Sub-10ms Startup & Instant Window Open**: Replaced slow PowerShell `Get-AppxPackage` probing for Codex MSIX with native Windows Registry AppModel lookup (<3 ms) and moved all window-activation environment checks off the UI thread.
- **Persistent Quota Cache + 2x Faster Parallel Refresh**: Non-secret `usage-cache.json` displays your last-known quota bars instantly on launch while refreshing the active account first and remaining accounts in bounded parallel batches — with per-provider refresh locks so switching tabs never drops a refresh.
- **Smart Switch ("Best Quota")**: Automatically surfaces a 1-click **Smart Switch** bar (and system tray shortcut) to jump directly to the saved account with the highest remaining quota.
- **Live FileSystemWatchers**: Automatically detects external logins/logouts in `~/.codex/auth.json` and Qoder's `auth.v1.dat` in real time.
- **Instant Search, Right-Click Context Menu & Keyboard Shortcuts**:
  - `Ctrl+1` / `Ctrl+2` / `Ctrl+3` — switch tabs (Antigravity / Codex / Qoder)
  - `Ctrl+F` — instant zero-flicker filter by email, note, or plan (auto-shown at 4+ accounts)
  - `Ctrl+R` / `F5` — refresh all environments & quota
  - `Ctrl+N` — add account
  - `Ctrl+,` — open Settings (`Esc` to go back / clear search)
  - Right-click any account row to **Switch**, **Refresh Quota**, **Copy Email**, **Edit Note**, **Move Up/Down**, or **Remove**.
- **AES-256 Encrypted Portable Vault Backup (`.agybackup`)**: Password-protected Export & Restore using PBKDF2-HMAC-SHA256 (120,000 iterations) + AES-256-CBC + Encrypt-then-MAC HMAC-SHA256 tamper verification.
- **Polished Dark/Light Fluent Controls**: Custom Dark-Mode Fluent `ComboBox`, `ContextMenu`, and slim rounded `ScrollBar` templates (no bright-white WPF popups in Dark Mode).
- **Hardened Reliability & Diagnostics**: Thread-safe controller state locking, antivirus-tolerant atomic file write retries, orphaned temp-folder cleanup, rotating non-secret diagnostic log (`%LOCALAPPDATA%\AntigravityAccountSwitcher\logs\agyswitch.log`), global crash guards, and a built-in GitHub Releases update checker.

---

## Key Features

- **1-Click Desktop Switching (`close → sync-back → write → verify → relaunch`)**:
  - Cleanly stops the target desktop app and its helpers (with a parent-process self-hosting guard so it never terminates its own parent if run from inside an IDE/desktop terminal).
  - Syncs back any refreshed OAuth token of the outgoing account into the encrypted vault before swapping.
  - Atomically writes the target credential, verifies the written identity by reading it back, automatically rolls back on any error, and immediately relaunches the desktop app (including Windows Store MSIX `shell:AppsFolder\OpenAI.Codex_*!App` for Codex) with elapsed timing readout.
- **Separate `agy` CLI from Antigravity Desktop App**:
  - Antigravity Desktop App reads `gemini:antigravity-unified`, while `agy` CLI uses `gemini:antigravity` when `AGY_UNIFIED_LOGIN=0` is set.
  - Toggle **Settings → Separate `agy` CLI from Antigravity Desktop** to isolate CLI and Desktop accounts independently with 1 click.
- **Zero-Compromise Account Safety**:
  - **DPAPI-encrypted local vault** (`%LOCALAPPDATA%\AntigravityAccountSwitcher\vault\*.cred.dpapi`) bound to your Windows user profile.
  - **Zero tokens in metadata or logs** (`profiles.json`, `usage-cache.json`, and `agyswitch.log` never store OAuth tokens).
  - **Verbatim field preservation** (`writer_id`, `oauth_provenance`, `auth.machine-id`, `Local State`, and unknown fields are never stripped or forged).
  - **Unregistered live account guard** prevents overwriting an unsaved desktop login.

---

## Build From Source (Windows x64)

No Visual Studio or .NET SDK install required — compiles natively with Windows' built-in `.NET Framework 4.x` (`csc.exe`):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Outputs a single self-contained native binary at `dist\AGY-Switch.exe` (~485 KB, ~45 MB RAM).

### CLI Verification Flags

- `.\dist\AGY-Switch.exe --self-test` — runs all 15 offline unit & integration tests (DPAPI, AES-256 backup/tamper, usage cache, Smart Switch, concurrency, Antigravity/Codex/Qoder credential & switch sequences).
- `.\dist\AGY-Switch.exe --diagnostics` — strictly read-only live detection and probe timing for Antigravity Desktop, Codex Desktop, and Qoder Desktop (never prints tokens or modifies credentials).
- `.\dist\AGY-Switch.exe --background` — starts quietly in the Windows system tray.

---

## License

[MIT License](LICENSE)
