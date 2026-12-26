using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Providers;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Core
{
    public static class SelfTestRunner
    {
        public static int RunAll(out string report)
        {
            StringBuilder sb = new StringBuilder();
            int passed = 0;
            int failed = 0;

            RunTest(sb, ref passed, ref failed, "DPAPI vault encrypt/decrypt & tamper rejection", TestDpapiVault);
            RunTest(sb, ref passed, ref failed, "Atomic write & secure zero-wipe delete", TestAtomicAndWipe);
            RunTest(sb, ref passed, ref failed, "Antigravity unified credential parsing, writer_id preservation & go-keyring-base64", TestUnifiedCredentialParsing);
            RunTest(sb, ref passed, ref failed, "Antigravity v1.6.3 usage JSON parsing (5h/weekly + disabled bucket)", TestUsageJsonParsing);
            RunTest(sb, ref passed, ref failed, "Codex auth.json JWT parsing, multi-workspace identity & rateLimits/read RPC JSON", TestCodexCredentialAndRateLimits);
            RunTest(sb, ref passed, ref failed, "Qoder Electron safeStorage v10 AES-256-GCM round-trip & auth.v1.dat validation", TestQoderSafeStorageAndAuth);
            RunTest(sb, ref passed, ref failed, "Full 1-click switch lifecycle: close -> sync-back -> write -> verify -> relaunch", TestDesktopSwitchSequence);
            RunTest(sb, ref passed, ref failed, "Unregistered live account guard & write failure rollback", TestGuardsAndRollback);
            RunTest(sb, ref passed, ref failed, "Antigravity Desktop target isolation (never touches legacy gemini:antigravity)", TestDesktopCliSeparation);
            RunTest(sb, ref passed, ref failed, "Multi-agent isolation across Antigravity, Codex & Qoder + upcoming slots", TestMultiAgentProviderSwitching);
            RunTest(sb, ref passed, ref failed, "Notes, drag-reorder, remove safety & settings persistence", TestManagementAndSettings);
            RunTest(sb, ref passed, ref failed, "Encrypted vault backup (.agybackup) export/import, wrong-passphrase & tamper rejection", TestEncryptedBackupRoundTrip);
            RunTest(sb, ref passed, ref failed, "Usage cache persistence across controller restarts & non-secret storage", TestUsageCachePersistence);
            RunTest(sb, ref passed, ref failed, "Smart Switch (FindBestAvailableAccount) selects highest remaining quota & MoveAccountByOffset", TestSmartSwitchAndOffsetReorder);
            RunTest(sb, ref passed, ref failed, "Thread-safe concurrent GetSnapshot/mutations & UpdateChecker SemVer comparison", TestConcurrencyAndSemVer);

            sb.AppendFormat("SUMMARY: {0} passed, {1} failed", passed, failed);
            sb.AppendLine();
            report = sb.ToString();
            return failed == 0 ? 0 : 1;
        }

        private static void RunTest(StringBuilder sb, ref int passed, ref int failed, string name, Action test)
        {
            try
            {
                test();
                passed++;
                sb.AppendLine("PASS: " + name);
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine("FAIL: " + name + " -> " + ex.Message);
            }
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "agyswitch-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static byte[] MakeUnifiedCred(string email, string accessToken, string refreshToken, string writerId, bool unified)
        {
            string json = string.Format(
                "{{\"token\":{{\"access_token\":\"{0}\",\"token_type\":\"Bearer\",\"refresh_token\":\"{1}\",\"expiry\":\"2099-01-01T00:00:00Z\"}},\"auth_method\":\"consumer\",\"unified\":{2},\"id_token_email\":\"{3}\",\"writer_id\":\"{4}\",\"custom_future_field\":\"keep_me\"}}",
                accessToken, refreshToken, unified ? "true" : "false", email, writerId);
            return new UTF8Encoding(false).GetBytes(json);
        }

        private static string Base64Url(string text)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] MakeCodexAuthJson(string email, string accountId, string planType, string accessTok)
        {
            string header = Base64Url("{\"alg\":\"RS256\",\"typ\":\"JWT\"}");
            string payload = Base64Url(string.Format(
                "{{\"email\":\"{0}\",\"name\":\"Test User\",\"https://api.openai.com/auth\":{{\"chatgpt_account_id\":\"{1}\",\"chatgpt_plan_type\":\"{2}\"}}}}",
                email, accountId, planType));
            string jwt = header + "." + payload + ".sig";
            string json = string.Format(
                "{{\"auth_mode\":\"chatgpt\",\"OPENAI_API_KEY\":null,\"tokens\":{{\"id_token\":\"{0}\",\"access_token\":\"{1}\",\"refresh_token\":\"rt_1\",\"account_id\":\"{2}\"}},\"last_refresh\":\"2026-12-23T00:00:00Z\"}}",
                jwt, accessTok, accountId);
            return new UTF8Encoding(false).GetBytes(json);
        }

        private static UsageSnapshot MakeQuotaUsage(int fiveHourPct, int weeklyPct)
        {
            UsageSnapshot u = new UsageSnapshot
            {
                Status = "ok",
                FetchedAtUtc = DateTimeOffset.UtcNow
            };
            QuotaGroup g = new QuotaGroup
            {
                Name = "Gemini Models",
                ShortName = "Gemini",
                FiveHour = new QuotaBucket { Id = "g-5h", Window = "5h", RemainingFraction = fiveHourPct / 100.0 },
                Weekly = new QuotaBucket { Id = "g-wk", Window = "weekly", RemainingFraction = weeklyPct / 100.0 }
            };
            u.Groups.Add(g);
            return u;
        }

        private static void TestDpapiVault()
        {
            string dir = CreateTempDir();
            try
            {
                SecureVault vault = new SecureVault(dir);
                byte[] secret = MakeUnifiedCred("alice@gmail.com", "acc-1", "ref-1", "w-1", true);
                vault.SaveCredentialBytes("acct1", secret);

                byte[] loaded = vault.LoadCredentialBytes("acct1");
                if (Encoding.UTF8.GetString(loaded) != Encoding.UTF8.GetString(secret))
                    throw new Exception("Decrypted bytes did not match plaintext.");

                string p = vault.GetCredentialPath("acct1");
                byte[] cipher = File.ReadAllBytes(p);
                cipher[cipher.Length - 1] ^= 0xFF;
                File.WriteAllBytes(p, cipher);

                bool threw = false;
                try { vault.LoadCredentialBytes("acct1"); }
                catch (CryptographicException) { threw = true; }
                if (!threw) throw new Exception("Tampered DPAPI payload was not rejected.");
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestAtomicAndWipe()
        {
            string dir = CreateTempDir();
            try
            {
                string file = Path.Combine(dir, "state.json");
                SecureVault.WriteAtomicText(file, "{\"v\":1}");
                SecureVault.WriteAtomicText(file, "{\"v\":2}");
                if (File.ReadAllText(file) != "{\"v\":2}") throw new Exception("Atomic replace failed.");
                SecureVault.SecureDeleteFile(file);
                if (File.Exists(file)) throw new Exception("SecureDeleteFile did not remove file.");
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestUnifiedCredentialParsing()
        {
            byte[] raw = MakeUnifiedCred("Alice@Gmail.com", "tok1", "ref1", "desktop-writer-44", true);
            ParsedCredential p = AntigravityUnifiedCredential.ParseAndValidate(raw, true);
            if (p.CanonicalEmail != "alice@gmail.com" || !p.Unified || p.WriterId != "desktop-writer-44")
                throw new Exception("Unified parse mismatch.");
            if (!Encoding.UTF8.GetString(p.NormalizedRawBytes).Contains("custom_future_field"))
                throw new Exception("Unknown JSON field stripped.");

            string b64 = "go-keyring-base64:" + Convert.ToBase64String(raw);
            ParsedCredential p3 = AntigravityUnifiedCredential.ParseAndValidate(Encoding.Unicode.GetBytes(b64), true);
            if (p3.CanonicalEmail != "alice@gmail.com") throw new Exception("go-keyring-base64 UTF-16LE decode failed.");
        }

        private static void TestUsageJsonParsing()
        {
            string sample = "{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":[{\"name\":\"Gemini Models\",\"buckets\":[{\"id\":\"gemini-weekly\",\"window\":\"weekly\",\"remaining_fraction\":0.6187,\"reset_time\":\"2026-12-27T08:50:59Z\"},{\"id\":\"gemini-5h\",\"window\":\"5h\",\"remaining_fraction\":0.9098,\"reset_time\":\"2026-12-23T15:49:20Z\"}]},{\"name\":\"Claude and GPT models\",\"buckets\":[{\"id\":\"3p-weekly\",\"window\":\"weekly\",\"remaining_fraction\":0,\"reset_time\":\"2026-12-27T05:46:06Z\"},{\"id\":\"3p-5h\",\"window\":\"5h\",\"disabled\":true,\"remaining_fraction\":1}]}]}}}";
            UsageSnapshot snap = AntigravityDesktopProvider.ParseUsageJson(sample);
            if (snap.Status != "ok" || snap.Groups.Count != 2) throw new Exception("Failed to parse 2 quota groups.");
            if (snap.Groups[0].FiveHour.RemainingPercent != 91 || snap.Groups[0].Weekly.RemainingPercent != 62)
                throw new Exception("Gemini quota percentages mismatch.");
            if (!snap.Groups[1].FiveHour.Disabled || snap.Groups[1].Weekly.RemainingPercent != 0)
                throw new Exception("Disabled 5h bucket handling failed.");
        }

        private static void TestCodexCredentialAndRateLimits()
        {
            byte[] ws1 = MakeCodexAuthJson("dev@openai.com", "acct-personal-1", "plus", "at-1");
            byte[] ws2 = MakeCodexAuthJson("dev@openai.com", "acct-team-2", "team", "at-2");
            ParsedCredential p1 = CodexCredential.ParseAndValidate(ws1);
            ParsedCredential p2 = CodexCredential.ParseAndValidate(ws2);
            if (p1.CanonicalEmail != "dev@openai.com" || p1.UserTier != "Plus") throw new Exception("Codex JWT parse failed.");
            if (p1.IdentityKey == p2.IdentityKey) throw new Exception("Codex multi-workspace accounts must have distinct identity keys.");

            string rpc = "{\"id\":2,\"result\":{\"rateLimits\":{\"primary\":{\"usedPercent\":12,\"windowDurationMins\":300,\"resetsAt\":1798037289},\"secondary\":{\"usedPercent\":35,\"windowDurationMins\":10080,\"resetsAt\":1798346446},\"planType\":\"plus\"}}}";
            UsageSnapshot snap = CodexDesktopProvider.ParseRateLimitsResponse(rpc);
            if (snap.Status != "ok" || snap.PlanType != "Plus" || snap.Groups.Count != 1)
                throw new Exception("Codex rateLimits parse failed.");
            if (snap.Groups[0].FiveHour.RemainingPercent != 88 || snap.Groups[0].Weekly.RemainingPercent != 65)
                throw new Exception("Codex 5h/weekly remaining percent mismatch.");
        }

        private static void TestQoderSafeStorageAndAuth()
        {
            string dir = CreateTempDir();
            try
            {
                byte[] aesKey = new byte[32];
                for (int i = 0; i < 32; i++) aesKey[i] = (byte)(i + 7);
                byte[] dpapiProtected = ProtectedData.Protect(aesKey, null, DataProtectionScope.CurrentUser);
                byte[] withPrefix = new byte[5 + dpapiProtected.Length];
                Encoding.ASCII.GetBytes("DPAPI").CopyTo(withPrefix, 0);
                Buffer.BlockCopy(dpapiProtected, 0, withPrefix, 5, dpapiProtected.Length);
                string localStateJson = "{\"os_crypt\":{\"encrypted_key\":\"" + Convert.ToBase64String(withPrefix) + "\"}}";
                File.WriteAllText(Path.Combine(dir, "Local State"), localStateJson, new UTF8Encoding(false));

                string qoderAuthJson = "{\"schemaVersion\":1,\"token\":\"qtok-1\",\"refreshToken\":\"qref-1\",\"expiresAt\":\"2027-01-13T17:50:45Z\",\"user\":{\"id\":\"uid-99\",\"name\":\"Hadi\",\"email\":\"hadi@example.com\"}}";
                byte[] encrypted = QoderSafeStorage.EncryptV10String(aesKey, qoderAuthJson);
                File.WriteAllBytes(Path.Combine(dir, "auth.v1.dat"), encrypted);

                QoderDesktopProvider qoder = new QoderDesktopProvider(dir, null);
                byte[] readBack = qoder.ReadActiveCredentialBytes();
                ParsedCredential parsed = qoder.ParseAndValidateCredential(readBack);
                if (parsed.Email != "hadi@example.com" || parsed.IdentityKey != "uid-99" || parsed.DisplayName != "Hadi")
                    throw new Exception("Qoder auth.v1.dat parse mismatch.");

                UsageSnapshot info = qoder.FetchUsageAsync(readBack, parsed.IdentityKey, CancellationToken.None, null).GetAwaiter().GetResult();
                if (info.Status != "info" || string.IsNullOrEmpty(info.InfoLine))
                    throw new Exception("Qoder session info failed.");
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestDesktopSwitchSequence()
        {
            string dir = CreateTempDir();
            try
            {
                List<string> trace = new List<string>();
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", trace);
                agy.SetLive(MakeUnifiedCred("first@gmail.com", "acc-v1", "ref-v1", "w1", true));

                SecureVault vault = new SecureVault(dir);
                using (SwitcherController ctrl = new SwitcherController(vault, MakeRegistry(agy, null, null), false))
                {
                    AccountProfile a1 = ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();
                    string f2 = Path.Combine(dir, "second.json");
                    File.WriteAllBytes(f2, MakeUnifiedCred("second@gmail.com", "acc-2", "ref-2", "w2", true));
                    AccountProfile a2 = ctrl.ImportTokenFileAsync(f2, CancellationToken.None).GetAwaiter().GetResult();

                    agy.OnCloseMutateLive = MakeUnifiedCred("first@gmail.com", "acc-v2-refreshed", "ref-v2-refreshed", "w1", true);

                    SwitchOutcome outcome = ctrl.SwitchAccountAsync(a2.Id, CancellationToken.None).GetAwaiter().GetResult();
                    if (!outcome.Succeeded || !outcome.DesktopRestarted) throw new Exception("Switch failed: " + outcome.Message);

                    string seq = string.Join(" -> ", trace.ToArray());
                    if (seq != "close -> write:second@gmail.com -> launch") throw new Exception("Wrong switch order: " + seq);

                    byte[] syncedA1 = vault.LoadCredentialBytes(a1.Id);
                    if (!Encoding.UTF8.GetString(syncedA1).Contains("acc-v2-refreshed"))
                        throw new Exception("Refreshed outgoing token was not synced back after Desktop close.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestGuardsAndRollback()
        {
            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                SecureVault vault = new SecureVault(dir);
                using (SwitcherController ctrl = new SwitcherController(vault, MakeRegistry(agy, null, null), false))
                {
                    agy.SetLive(MakeUnifiedCred("a@gmail.com", "a1", "ar1", "w", true));
                    ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();

                    string f2 = Path.Combine(dir, "b.json");
                    File.WriteAllBytes(f2, MakeUnifiedCred("b@gmail.com", "b1", "br1", "w", true));
                    AccountProfile b = ctrl.ImportTokenFileAsync(f2, CancellationToken.None).GetAwaiter().GetResult();

                    agy.SetLive(MakeUnifiedCred("c@gmail.com", "c1", "cr1", "w", true));
                    if (ctrl.SwitchAccountAsync(b.Id, CancellationToken.None).GetAwaiter().GetResult().Succeeded)
                        throw new Exception("Unregistered live account guard failed.");

                    agy.SetLive(MakeUnifiedCred("a@gmail.com", "a1", "ar1", "w", true));
                    agy.FailNextWriteAfterSwap = true;
                    if (ctrl.SwitchAccountAsync(b.Id, CancellationToken.None).GetAwaiter().GetResult().Succeeded)
                        throw new Exception("Expected simulated write failure to fail.");
                    ParsedCredential restored = AntigravityUnifiedCredential.ParseAndValidate(agy.ReadActiveCredentialBytes(), true);
                    if (restored.CanonicalEmail != "a@gmail.com") throw new Exception("Rollback failed.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestDesktopCliSeparation()
        {
            MockCredBackend backend = new MockCredBackend();
            byte[] cliCred = MakeUnifiedCred("cli-only@gmail.com", "cli-acc", "cli-ref", "cli", false);
            byte[] deskCred = MakeUnifiedCred("desktop@gmail.com", "desk-acc", "desk-ref", "desk", true);
            backend.Write(AntigravityUnifiedCredential.LegacyCliTargetName, "antigravity", cliCred);

            AntigravityDesktopProvider provider = new AntigravityDesktopProvider(backend, new AntigravityDesktopController(), null);
            provider.WriteActiveCredentialBytes(deskCred);

            if (Encoding.UTF8.GetString(backend.Read(AntigravityUnifiedCredential.LegacyCliTargetName)) != Encoding.UTF8.GetString(cliCred))
                throw new Exception("Desktop provider unexpectedly touched legacy gemini:antigravity.");
        }

        private static void TestMultiAgentProviderSwitching()
        {
            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                MockProvider codex = new MockProvider("codex-desktop", "Codex Desktop", "Codex", new List<string>());
                MockProvider qoder = new MockProvider("qoder-desktop", "Qoder Desktop", "Qoder", new List<string>());
                ProviderRegistry reg = MakeRegistry(agy, codex, qoder);
                if (reg.Implemented.Count != 3 || reg.All.Count != 5)
                    throw new Exception("Expected 3 implemented providers + 2 upcoming slots.");

                agy.SetLive(MakeUnifiedCred("agy@gmail.com", "t1", "r1", "w", true));
                codex.SetLive(MakeUnifiedCred("codex@openai.com", "t2", "r2", "w", true));
                qoder.SetLive(MakeUnifiedCred("qoder@qoder.ai", "t3", "r3", "w", true));

                using (SwitcherController ctrl = new SwitcherController(new SecureVault(dir), reg, false))
                {
                    ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();

                    ctrl.SelectProvider("codex-desktop");
                    ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();

                    ctrl.SelectProvider("qoder-desktop");
                    ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();

                    SwitcherSnapshot snap = ctrl.GetSnapshot();
                    if (snap.ActiveProviderId != "qoder-desktop" || snap.Accounts.Count != 1 || snap.Accounts[0].Profile.Email != "qoder@qoder.ai")
                        throw new Exception("Qoder provider account isolation failed.");
                    if (snap.AllAccounts.Count != 3)
                        throw new Exception("Expected 3 total accounts across all 3 providers.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestManagementAndSettings()
        {
            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                SecureVault vault = new SecureVault(dir);
                using (SwitcherController ctrl = new SwitcherController(vault, MakeRegistry(agy, null, null), false))
                {
                    string f1 = Path.Combine(dir, "1.json");
                    string f2 = Path.Combine(dir, "2.json");
                    File.WriteAllBytes(f1, MakeUnifiedCred("one@gmail.com", "t1", "r1", "w", true));
                    File.WriteAllBytes(f2, MakeUnifiedCred("two@gmail.com", "t2", "r2", "w", true));
                    AccountProfile a1 = ctrl.ImportTokenFileAsync(f1, CancellationToken.None).GetAwaiter().GetResult();
                    AccountProfile a2 = ctrl.ImportTokenFileAsync(f2, CancellationToken.None).GetAwaiter().GetResult();

                    ctrl.SetAccountNote(a1.Id, "Work Ultra");
                    ctrl.MoveAccount(a2.Id, a1.Id);
                    ctrl.UpdateSettings(s => { s.Theme = "dark"; s.StatusBarUsageWindow = "weekly"; s.ConfirmBeforeSwitch = true; });
                }

                using (SwitcherController reloaded = new SwitcherController(new SecureVault(dir), MakeRegistry(agy, null, null), false))
                {
                    SwitcherSnapshot snap = reloaded.GetSnapshot();
                    if (snap.Accounts.Count != 2 || snap.Accounts[0].Profile.Email != "two@gmail.com")
                        throw new Exception("Drag-reorder persistence failed.");
                    if (snap.Accounts[1].Profile.Note != "Work Ultra")
                        throw new Exception("Note persistence failed.");
                    if (snap.Settings.Theme != "dark" || snap.Settings.StatusBarUsageWindow != "weekly" || !snap.Settings.ConfirmBeforeSwitch)
                        throw new Exception("Settings persistence failed.");

                    string indexRaw = File.ReadAllText(vault.IndexPath);
                    if (indexRaw.Contains("access_token")) throw new Exception("Secret token leaked into profiles.json!");

                    reloaded.RemoveAccount(snap.Accounts[1].Profile.Id);
                    if (reloaded.GetSnapshot().Accounts.Count != 1) throw new Exception("Account removal failed.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestEncryptedBackupRoundTrip()
        {
            string srcDir = CreateTempDir();
            string dstDir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                string backupPath = Path.Combine(srcDir, "vault.agybackup");

                using (SwitcherController src = new SwitcherController(new SecureVault(srcDir), MakeRegistry(agy, null, null), false))
                {
                    string f1 = Path.Combine(srcDir, "u1.json");
                    string f2 = Path.Combine(srcDir, "u2.json");
                    File.WriteAllBytes(f1, MakeUnifiedCred("backup1@gmail.com", "tok-b1", "ref-b1", "wb1", true));
                    File.WriteAllBytes(f2, MakeUnifiedCred("backup2@gmail.com", "tok-b2", "ref-b2", "wb2", true));
                    AccountProfile a1 = src.ImportTokenFileAsync(f1, CancellationToken.None).GetAwaiter().GetResult();
                    src.ImportTokenFileAsync(f2, CancellationToken.None).GetAwaiter().GetResult();
                    src.SetAccountNote(a1.Id, "Primary Backup");

                    int exported = src.ExportEncryptedBackup(backupPath, "SuperSecretPass!2026");
                    if (exported != 2) throw new Exception("Expected 2 exported accounts.");
                }

                // Verify backup file is encrypted (no plaintext emails or tokens)
                string rawText = Encoding.UTF8.GetString(File.ReadAllBytes(backupPath));
                if (rawText.Contains("backup1@gmail.com") || rawText.Contains("tok-b1"))
                    throw new Exception("Encrypted backup leaked plaintext data!");

                // Wrong passphrase must throw CryptographicException
                bool wrongPassRejected = false;
                try { VaultBackupService.ImportEncryptedBackup(backupPath, "WrongPassphrase123"); }
                catch (CryptographicException) { wrongPassRejected = true; }
                if (!wrongPassRejected) throw new Exception("Wrong passphrase was not rejected.");

                // Restore into fresh vault
                using (SwitcherController dst = new SwitcherController(new SecureVault(dstDir), MakeRegistry(agy, null, null), false))
                {
                    int restored = dst.ImportEncryptedBackup(backupPath, "SuperSecretPass!2026");
                    if (restored != 2) throw new Exception("Expected 2 restored accounts.");
                    SwitcherSnapshot snap = dst.GetSnapshot();
                    if (snap.Accounts.Count != 2) throw new Exception("Restored vault account count mismatch.");
                    bool foundNote = false;
                    foreach (AccountRowView row in snap.Accounts)
                    {
                        if (row.Profile.Email == "backup1@gmail.com" && row.Profile.Note == "Primary Backup") foundNote = true;
                    }
                    if (!foundNote) throw new Exception("Restored account note was lost.");
                }

                // Tampering single byte in ciphertext must fail HMAC check
                byte[] tampered = File.ReadAllBytes(backupPath);
                tampered[42] ^= 0x5A;
                File.WriteAllBytes(backupPath, tampered);
                bool tamperRejected = false;
                try { VaultBackupService.ImportEncryptedBackup(backupPath, "SuperSecretPass!2026"); }
                catch (CryptographicException) { tamperRejected = true; }
                if (!tamperRejected) throw new Exception("Tampered .agybackup file was not rejected by HMAC.");
            }
            finally
            {
                SecureVault.SecureDeleteDirectory(srcDir);
                SecureVault.SecureDeleteDirectory(dstDir);
            }
        }

        private static void TestUsageCachePersistence()
        {
            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                agy.OnFetchUsage = delegate(byte[] raw, string key) { return MakeQuotaUsage(84, 71); };

                SecureVault vault = new SecureVault(dir);
                using (SwitcherController ctrl = new SwitcherController(vault, MakeRegistry(agy, null, null), false))
                {
                    string f1 = Path.Combine(dir, "c1.json");
                    File.WriteAllBytes(f1, MakeUnifiedCred("cache@gmail.com", "secret-tok-xyz", "ref-xyz", "w", true));
                    ctrl.ImportTokenFileAsync(f1, CancellationToken.None).GetAwaiter().GetResult();
                    ctrl.RefreshUsageAllAsync(true, CancellationToken.None).GetAwaiter().GetResult();
                }

                if (!File.Exists(vault.UsageCachePath)) throw new Exception("usage-cache.json was not written.");
                string cacheRaw = File.ReadAllText(vault.UsageCachePath);
                if (cacheRaw.Contains("secret-tok-xyz")) throw new Exception("Secret leaked into usage-cache.json!");

                // Reload fresh controller — cached usage should appear immediately before any network call
                using (SwitcherController reloaded = new SwitcherController(new SecureVault(dir), MakeRegistry(agy, null, null), false))
                {
                    SwitcherSnapshot snap = reloaded.GetSnapshot();
                    if (snap.Accounts.Count != 1 || snap.Accounts[0].Usage == null || snap.Accounts[0].Usage.Groups.Count != 1)
                        throw new Exception("Cached usage was not loaded on startup.");
                    if (snap.Accounts[0].Usage.Groups[0].FiveHour.RemainingPercent != 84)
                        throw new Exception("Cached 5h percentage mismatch.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestSmartSwitchAndOffsetReorder()
        {
            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                agy.SetLive(MakeUnifiedCred("low@gmail.com", "t1", "r1", "w", true));
                agy.OnFetchUsage = delegate(byte[] raw, string key)
                {
                    if (key == "low@gmail.com") return MakeQuotaUsage(12, 20);
                    if (key == "mid@gmail.com") return MakeQuotaUsage(55, 60);
                    return MakeQuotaUsage(96, 88);
                };

                using (SwitcherController ctrl = new SwitcherController(new SecureVault(dir), MakeRegistry(agy, null, null), false))
                {
                    AccountProfile aLow = ctrl.RegisterCurrentAccountAsync(CancellationToken.None).GetAwaiter().GetResult();
                    string f2 = Path.Combine(dir, "mid.json");
                    string f3 = Path.Combine(dir, "high.json");
                    File.WriteAllBytes(f2, MakeUnifiedCred("mid@gmail.com", "t2", "r2", "w", true));
                    File.WriteAllBytes(f3, MakeUnifiedCred("high@gmail.com", "t3", "r3", "w", true));
                    AccountProfile aMid = ctrl.ImportTokenFileAsync(f2, CancellationToken.None).GetAwaiter().GetResult();
                    AccountProfile aHigh = ctrl.ImportTokenFileAsync(f3, CancellationToken.None).GetAwaiter().GetResult();

                    ctrl.RefreshUsageAllAsync(true, CancellationToken.None).GetAwaiter().GetResult();

                    AccountRowView best = ctrl.FindBestAvailableAccount("antigravity-desktop");
                    if (best == null || best.Profile.Email != "high@gmail.com")
                        throw new Exception("Smart Switch did not select highest-quota account (96%).");

                    ctrl.MoveAccountByOffset(aHigh.Id, -1);
                    SwitcherSnapshot afterMove = ctrl.GetSnapshot();
                    if (afterMove.Accounts[1].Profile.Id != aHigh.Id || afterMove.Accounts[2].Profile.Id != aMid.Id)
                        throw new Exception("MoveAccountByOffset(-1) did not move account up by 1.");

                    if (aLow == null) throw new Exception("Unexpected null active profile.");
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static void TestConcurrencyAndSemVer()
        {
            if (UpdateChecker.CompareSemVer("1.2.0", "1.1.0") <= 0) throw new Exception("SemVer 1.2.0 > 1.1.0 failed.");
            if (UpdateChecker.CompareSemVer("v1.1.0", "1.1.0") != 0) throw new Exception("SemVer equality failed.");
            if (UpdateChecker.CompareSemVer("1.0.9", "1.1.0") >= 0) throw new Exception("SemVer 1.0.9 < 1.1.0 failed.");

            string dir = CreateTempDir();
            try
            {
                MockProvider agy = new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>());
                using (SwitcherController ctrl = new SwitcherController(new SecureVault(dir), MakeRegistry(agy, null, null), false))
                {
                    string f1 = Path.Combine(dir, "t1.json");
                    File.WriteAllBytes(f1, MakeUnifiedCred("thread@gmail.com", "tt1", "rr1", "w", true));
                    AccountProfile a1 = ctrl.ImportTokenFileAsync(f1, CancellationToken.None).GetAwaiter().GetResult();

                    List<Task> workers = new List<Task>();
                    for (int t = 0; t < 4; t++)
                    {
                        int workerId = t;
                        workers.Add(Task.Run(delegate
                        {
                            for (int i = 0; i < 25; i++)
                            {
                                SwitcherSnapshot s = ctrl.GetSnapshot();
                                if (s.Accounts == null) throw new Exception("Null snapshot accounts.");
                                if (workerId == 0 && (i % 5 == 0))
                                {
                                    ctrl.SetAccountNote(a1.Id, "Note-" + i);
                                }
                            }
                        }));
                    }
                    Task.WaitAll(workers.ToArray());
                }
            }
            finally { SecureVault.SecureDeleteDirectory(dir); }
        }

        private static ProviderRegistry MakeRegistry(IAgentProvider a, IAgentProvider c, IAgentProvider q)
        {
            return new ProviderRegistry(
                a ?? new MockProvider("antigravity-desktop", "Antigravity Desktop", "Antigravity", new List<string>()),
                c ?? new MockProvider("codex-desktop", "Codex Desktop", "Codex", new List<string>()),
                q ?? new MockProvider("qoder-desktop", "Qoder Desktop", "Qoder", new List<string>()));
        }

        private sealed class MockCredBackend : ICredentialBackend
        {
            private readonly Dictionary<string, byte[]> _map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            public byte[] Read(string targetName) { byte[] b; return _map.TryGetValue(targetName, out b) ? b : null; }
            public void Write(string targetName, string userName, byte[] secretBytes) { _map[targetName] = (byte[])secretBytes.Clone(); }
            public void Delete(string targetName) { _map.Remove(targetName); }
        }

        private sealed class MockProvider : IAgentProvider
        {
            private readonly string _id;
            private readonly string _display;
            private readonly string _short;
            private readonly List<string> _trace;
            private byte[] _live;
            public byte[] OnCloseMutateLive;
            public bool FailNextWriteAfterSwap;
            public Func<byte[], string, UsageSnapshot> OnFetchUsage;

            public MockProvider(string id, string display, string shortName, List<string> trace)
            {
                _id = id; _display = display; _short = shortName; _trace = trace;
            }
            public void SetLive(byte[] b) { _live = b == null ? null : (byte[])b.Clone(); }

            public string Id { get { return _id; } }
            public string DisplayName { get { return _display; } }
            public string ShortName { get { return _short; } }
            public string ShortTag { get { return "MK"; } }
            public string Description { get { return "Mock"; } }
            public bool IsImplemented { get { return true; } }
            public bool SupportsCliIsolation { get { return _id == "antigravity-desktop"; } }
            public bool RequiresLiveSessionForLogin { get { return _id == "qoder-desktop"; } }
            public string TargetCredentialName { get { return _id + ":target"; } }
            public string WatchFilePath { get { return string.Empty; } }

            public ProviderEnvironmentStatus DetectEnvironment()
            {
                ProviderEnvironmentStatus s = new ProviderEnvironmentStatus { ProviderId = _id, ProviderDisplayName = _display, DesktopAppInstalled = true, DesktopAppRunning = true, DesktopAppVersion = "1.0" };
                if (_live != null)
                {
                    ParsedCredential p = AntigravityUnifiedCredential.ParseAndValidate(_live, true);
                    s.ActiveDesktopCredentialFound = true;
                    s.ActiveDesktopIdentityKey = p.GetEffectiveIdentityKey();
                    s.ActiveDesktopEmail = p.Email;
                    s.ActiveDesktopCanonicalEmail = p.CanonicalEmail;
                }
                return s;
            }

            public byte[] ReadActiveCredentialBytes() { return _live == null ? null : (byte[])_live.Clone(); }
            public void WriteActiveCredentialBytes(byte[] rawBytes)
            {
                if (FailNextWriteAfterSwap) { FailNextWriteAfterSwap = false; throw new IOException("Simulated write failure"); }
                ParsedCredential p = AntigravityUnifiedCredential.ParseAndValidate(rawBytes, true);
                _trace.Add("write:" + p.CanonicalEmail);
                _live = (byte[])p.NormalizedRawBytes.Clone();
            }
            public void ClearActiveCredential() { _live = null; }
            public ParsedCredential ParseAndValidateCredential(byte[] rawBytes) { return AntigravityUnifiedCredential.ParseAndValidate(rawBytes, true); }
            public Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus)
            {
                _trace.Add("close");
                if (OnCloseMutateLive != null) { _live = (byte[])OnCloseMutateLive.Clone(); OnCloseMutateLive = null; }
                return Task.FromResult(true);
            }
            public void LaunchDesktopApp() { _trace.Add("launch"); }
            public Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus) { throw new NotImplementedException(); }
            public Task<UsageSnapshot> FetchUsageAsync(byte[] rawCredentialBytes, string expectedIdentityKey, CancellationToken ct, Action<byte[]> onRefreshedCredential)
            {
                if (OnFetchUsage != null) return Task.FromResult(OnFetchUsage(rawCredentialBytes, expectedIdentityKey));
                return Task.FromResult(new UsageSnapshot());
            }
        }
    }
}
