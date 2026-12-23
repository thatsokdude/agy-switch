using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Pure Windows CNG (bcrypt.dll) AES-256-GCM reader for Electron safeStorage v10 blobs
    /// used by Qoder Desktop App (%APPDATA%\com.qoder.app.stable\auth.v1.dat).
    /// Zero external dependencies; zero-wipes AES key & plaintext in finally blocks.
    /// </summary>
    public static class QoderSafeStorage
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
        {
            public int cbSize;
            public int dwInfoVersion;
            public IntPtr pbNonce;
            public int cbNonce;
            public IntPtr pbAuthData;
            public int cbAuthData;
            public IntPtr pbTag;
            public int cbTag;
            public IntPtr pbMacContext;
            public int cbMacContext;
            public int cbAAD;
            public long cbData;
            public int dwFlags;
        }

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string pszImplementation, uint dwFlags);

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int BCryptSetProperty(IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, uint dwFlags);

        [DllImport("bcrypt.dll")]
        private static extern int BCryptGenerateSymmetricKey(IntPtr hAlgorithm, out IntPtr phKey, IntPtr pbKeyObject, int cbKeyObject, byte[] pbSecret, int cbSecret, uint dwFlags);

        [DllImport("bcrypt.dll")]
        private static extern int BCryptEncrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO pPaddingInfo, byte[] pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

        [DllImport("bcrypt.dll")]
        private static extern int BCryptDecrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO pPaddingInfo, byte[] pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

        [DllImport("bcrypt.dll")]
        private static extern int BCryptDestroyKey(IntPtr hKey);

        [DllImport("bcrypt.dll")]
        private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);

        public static byte[] ReadOsCryptKey(string localStatePath)
        {
            if (string.IsNullOrWhiteSpace(localStatePath) || !File.Exists(localStatePath))
            {
                throw new InvalidOperationException("Qoder Local State file was not found.");
            }
            SecureVault.AssertNoReparsePoint(localStatePath);
            string json = File.ReadAllText(localStatePath, Encoding.UTF8);
            Dictionary<string, object> root = JsonCodec.DeserializeObject(json);
            Dictionary<string, object> osCrypt = JsonCodec.GetObject(root, "os_crypt");
            string encKeyB64 = JsonCodec.GetString(osCrypt, "encrypted_key");
            if (string.IsNullOrWhiteSpace(encKeyB64))
            {
                throw new InvalidOperationException("Qoder Local State is missing os_crypt.encrypted_key.");
            }

            byte[] raw = Convert.FromBase64String(encKeyB64);
            if (raw.Length <= 5 || raw[0] != (byte)'D' || raw[1] != (byte)'P' || raw[2] != (byte)'A' || raw[3] != (byte)'P' || raw[4] != (byte)'I')
            {
                throw new InvalidOperationException("Unsupported Qoder os_crypt key prefix.");
            }

            byte[] dpapiBlob = new byte[raw.Length - 5];
            Buffer.BlockCopy(raw, 5, dpapiBlob, 0, dpapiBlob.Length);
            return ProtectedData.Unprotect(dpapiBlob, null, DataProtectionScope.CurrentUser);
        }

        public static bool IsV10Blob(byte[] blob)
        {
            return blob != null && blob.Length >= 3 + 12 + 16 &&
                   blob[0] == (byte)'v' && blob[1] == (byte)'1' && blob[2] == (byte)'0';
        }

        public static string DecryptV10String(byte[] aesKey, byte[] blob)
        {
            if (!IsV10Blob(blob))
            {
                throw new InvalidOperationException("Qoder credential is not a valid Electron safeStorage v10 blob.");
            }

            byte[] nonce = new byte[12];
            Buffer.BlockCopy(blob, 3, nonce, 0, 12);
            int ctLen = blob.Length - 3 - 12 - 16;
            byte[] ct = new byte[ctLen];
            Buffer.BlockCopy(blob, 15, ct, 0, ctLen);
            byte[] tag = new byte[16];
            Buffer.BlockCopy(blob, 15 + ctLen, tag, 0, 16);

            IntPtr hAlg = IntPtr.Zero;
            IntPtr hKey = IntPtr.Zero;
            GCHandle hNonce = GCHandle.Alloc(nonce, GCHandleType.Pinned);
            GCHandle hTag = GCHandle.Alloc(tag, GCHandleType.Pinned);
            byte[] pt = new byte[ctLen];
            try
            {
                int st = BCryptOpenAlgorithmProvider(out hAlg, "AES", null, 0);
                if (st != 0) throw new InvalidOperationException("BCryptOpenAlgorithmProvider failed: 0x" + st.ToString("X8"));
                byte[] mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
                st = BCryptSetProperty(hAlg, "ChainingMode", mode, mode.Length, 0);
                if (st != 0) throw new InvalidOperationException("BCryptSetProperty failed: 0x" + st.ToString("X8"));
                st = BCryptGenerateSymmetricKey(hAlg, out hKey, IntPtr.Zero, 0, aesKey, aesKey.Length, 0);
                if (st != 0) throw new InvalidOperationException("BCryptGenerateSymmetricKey failed: 0x" + st.ToString("X8"));

                BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO info = new BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO();
                info.cbSize = Marshal.SizeOf(typeof(BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO));
                info.dwInfoVersion = 1;
                info.pbNonce = hNonce.AddrOfPinnedObject();
                info.cbNonce = nonce.Length;
                info.pbTag = hTag.AddrOfPinnedObject();
                info.cbTag = tag.Length;

                int outLen;
                st = BCryptDecrypt(hKey, ct, ct.Length, ref info, null, 0, pt, pt.Length, out outLen, 0);
                if (st != 0) throw new CryptographicException("Qoder safeStorage decryption failed (0x" + st.ToString("X8") + ").");

                return Encoding.UTF8.GetString(pt, 0, outLen);
            }
            finally
            {
                SecureVault.ZeroBytes(pt);
                if (hNonce.IsAllocated) hNonce.Free();
                if (hTag.IsAllocated) hTag.Free();
                if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
                if (hAlg != IntPtr.Zero) BCryptCloseAlgorithmProvider(hAlg, 0);
            }
        }

        /// <summary>
        /// Encrypts UTF-8 string into Electron safeStorage v10 format (used in offline self-tests).
        /// </summary>
        public static byte[] EncryptV10String(byte[] aesKey, string plaintext)
        {
            byte[] pt = new UTF8Encoding(false).GetBytes(plaintext ?? string.Empty);
            byte[] nonce = new byte[12];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(nonce);
            }
            byte[] tag = new byte[16];
            byte[] ct = new byte[pt.Length];

            IntPtr hAlg = IntPtr.Zero;
            IntPtr hKey = IntPtr.Zero;
            GCHandle hNonce = GCHandle.Alloc(nonce, GCHandleType.Pinned);
            GCHandle hTag = GCHandle.Alloc(tag, GCHandleType.Pinned);
            try
            {
                int st = BCryptOpenAlgorithmProvider(out hAlg, "AES", null, 0);
                if (st != 0) throw new InvalidOperationException("BCryptOpenAlgorithmProvider failed.");
                byte[] mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
                st = BCryptSetProperty(hAlg, "ChainingMode", mode, mode.Length, 0);
                if (st != 0) throw new InvalidOperationException("BCryptSetProperty failed.");
                st = BCryptGenerateSymmetricKey(hAlg, out hKey, IntPtr.Zero, 0, aesKey, aesKey.Length, 0);
                if (st != 0) throw new InvalidOperationException("BCryptGenerateSymmetricKey failed.");

                BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO info = new BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO();
                info.cbSize = Marshal.SizeOf(typeof(BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO));
                info.dwInfoVersion = 1;
                info.pbNonce = hNonce.AddrOfPinnedObject();
                info.cbNonce = nonce.Length;
                info.pbTag = hTag.AddrOfPinnedObject();
                info.cbTag = tag.Length;

                int outLen;
                st = BCryptEncrypt(hKey, pt, pt.Length, ref info, null, 0, ct, ct.Length, out outLen, 0);
                if (st != 0) throw new CryptographicException("BCryptEncrypt failed: 0x" + st.ToString("X8"));

                byte[] result = new byte[3 + 12 + outLen + 16];
                result[0] = (byte)'v';
                result[1] = (byte)'1';
                result[2] = (byte)'0';
                Buffer.BlockCopy(nonce, 0, result, 3, 12);
                Buffer.BlockCopy(ct, 0, result, 15, outLen);
                Buffer.BlockCopy(tag, 0, result, 15 + outLen, 16);
                return result;
            }
            finally
            {
                SecureVault.ZeroBytes(pt);
                if (hNonce.IsAllocated) hNonce.Free();
                if (hTag.IsAllocated) hTag.Free();
                if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
                if (hAlg != IntPtr.Zero) BCryptCloseAlgorithmProvider(hAlg, 0);
            }
        }
    }
}
