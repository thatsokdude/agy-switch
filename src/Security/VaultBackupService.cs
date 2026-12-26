using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AntigravitySwitcher.Models;

namespace AntigravitySwitcher.Security
{
    /// <summary>
    /// Password-protected, tamper-evident portable vault backup & restore (.agybackup).
    /// Format: Magic("AGYBK1", 6B) | Salt(16B) | IV(16B) | Ciphertext(AES-256-CBC) | HMAC-SHA256(32B).
    /// Encrypt-then-MAC using PBKDF2-HMAC-SHA256 (120,000 iterations) with separate encryption & MAC keys.
    /// Note: Qoder auth.v1.dat blobs remain tied to Qoder's Local State DPAPI key on the same Windows account;
    /// Antigravity & Codex OAuth credentials are fully portable across Windows installs.
    /// </summary>
    public static class VaultBackupService
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("AGYBK1");
        private const int SaltBytes = 16;
        private const int IvBytes = 16;
        private const int MacBytes = 32;
        private const int Pbkdf2Iterations = 120000;

        public sealed class BackupBundle
        {
            public int SchemaVersion { get; set; }
            public string CreatedAtUtc { get; set; }
            public List<BackupAccountEntry> Accounts { get; set; }

            public BackupBundle()
            {
                SchemaVersion = 1;
                CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                Accounts = new List<BackupAccountEntry>();
            }
        }

        public sealed class BackupAccountEntry
        {
            public AccountProfile Profile { get; set; }
            public string CredentialBase64 { get; set; }
        }

        public static void ExportEncryptedBackup(string destinationPath, string passphrase, BackupBundle bundle)
        {
            if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 6)
            {
                throw new InvalidOperationException("Backup passphrase must be at least 6 characters.");
            }
            if (bundle == null || bundle.Accounts == null || bundle.Accounts.Count == 0)
            {
                throw new InvalidOperationException("There are no saved accounts to back up.");
            }

            string json = JsonCodec.SerializeModelPretty(bundle);
            byte[] plaintext = new UTF8Encoding(false).GetBytes(json);

            byte[] salt = new byte[SaltBytes];
            byte[] iv = new byte[IvBytes];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(salt);
                rng.GetBytes(iv);
            }

            byte[] encKey;
            byte[] macKey;
            DeriveKeys(passphrase, salt, out encKey, out macKey);

            try
            {
                byte[] ciphertext;
                using (Aes aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;

                    using (MemoryStream ms = new MemoryStream())
                    using (CryptoStream cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        cs.Write(plaintext, 0, plaintext.Length);
                        cs.FlushFinalBlock();
                        ciphertext = ms.ToArray();
                    }
                }

                byte[] headerAndCipher = new byte[Magic.Length + SaltBytes + IvBytes + ciphertext.Length];
                Buffer.BlockCopy(Magic, 0, headerAndCipher, 0, Magic.Length);
                Buffer.BlockCopy(salt, 0, headerAndCipher, Magic.Length, SaltBytes);
                Buffer.BlockCopy(iv, 0, headerAndCipher, Magic.Length + SaltBytes, IvBytes);
                Buffer.BlockCopy(ciphertext, 0, headerAndCipher, Magic.Length + SaltBytes + IvBytes, ciphertext.Length);

                byte[] mac;
                using (HMACSHA256 hmac = new HMACSHA256(macKey))
                {
                    mac = hmac.ComputeHash(headerAndCipher);
                }

                byte[] output = new byte[headerAndCipher.Length + MacBytes];
                Buffer.BlockCopy(headerAndCipher, 0, output, 0, headerAndCipher.Length);
                Buffer.BlockCopy(mac, 0, output, headerAndCipher.Length, MacBytes);

                SecureVault.WriteAtomicBytes(destinationPath, output);
            }
            finally
            {
                SecureVault.ZeroBytes(plaintext);
                SecureVault.ZeroBytes(encKey);
                SecureVault.ZeroBytes(macKey);
            }
        }

        public static BackupBundle ImportEncryptedBackup(string sourcePath, string passphrase)
        {
            if (string.IsNullOrWhiteSpace(passphrase))
            {
                throw new InvalidOperationException("Passphrase is required to decrypt the backup.");
            }
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                throw new InvalidOperationException("Backup file was not found.");
            }

            SecureVault.AssertNoReparsePoint(sourcePath);
            byte[] fileBytes = File.ReadAllBytes(sourcePath);
            int minLen = Magic.Length + SaltBytes + IvBytes + 16 + MacBytes;
            if (fileBytes.Length < minLen)
            {
                throw new InvalidOperationException("Invalid or truncated AGY Switch backup file.");
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (fileBytes[i] != Magic[i])
                {
                    throw new InvalidOperationException("File is not a valid AGY Switch encrypted backup.");
                }
            }

            int payloadLen = fileBytes.Length - MacBytes;
            byte[] salt = new byte[SaltBytes];
            byte[] iv = new byte[IvBytes];
            Buffer.BlockCopy(fileBytes, Magic.Length, salt, 0, SaltBytes);
            Buffer.BlockCopy(fileBytes, Magic.Length + SaltBytes, iv, 0, IvBytes);

            byte[] encKey;
            byte[] macKey;
            DeriveKeys(passphrase, salt, out encKey, out macKey);

            try
            {
                byte[] expectedMac;
                using (HMACSHA256 hmac = new HMACSHA256(macKey))
                {
                    expectedMac = hmac.ComputeHash(fileBytes, 0, payloadLen);
                }

                if (!FixedTimeEquals(expectedMac, 0, fileBytes, payloadLen, MacBytes))
                {
                    throw new CryptographicException("Wrong passphrase or backup file has been tampered with.");
                }

                int cipherOffset = Magic.Length + SaltBytes + IvBytes;
                int cipherLen = payloadLen - cipherOffset;
                byte[] plaintext;
                using (Aes aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;

                    using (MemoryStream ms = new MemoryStream(fileBytes, cipherOffset, cipherLen))
                    using (CryptoStream cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                    using (MemoryStream outMs = new MemoryStream())
                    {
                        cs.CopyTo(outMs);
                        plaintext = outMs.ToArray();
                    }
                }

                try
                {
                    string json = Encoding.UTF8.GetString(plaintext);
                    BackupBundle bundle = JsonCodec.Deserialize<BackupBundle>(json);
                    if (bundle == null || bundle.Accounts == null)
                    {
                        throw new InvalidOperationException("Backup payload is malformed.");
                    }
                    return bundle;
                }
                finally
                {
                    SecureVault.ZeroBytes(plaintext);
                }
            }
            finally
            {
                SecureVault.ZeroBytes(encKey);
                SecureVault.ZeroBytes(macKey);
            }
        }

        private static void DeriveKeys(string passphrase, byte[] salt, out byte[] encKey, out byte[] macKey)
        {
            using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256))
            {
                encKey = kdf.GetBytes(32);
                macKey = kdf.GetBytes(32);
            }
        }

        private static bool FixedTimeEquals(byte[] a, int aOff, byte[] b, int bOff, int len)
        {
            int diff = 0;
            for (int i = 0; i < len; i++)
            {
                diff |= a[aOff + i] ^ b[bOff + i];
            }
            return diff == 0;
        }
    }
}
