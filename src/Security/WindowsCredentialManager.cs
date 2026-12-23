using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AntigravitySwitcher.Security
{
    public interface ICredentialBackend
    {
        byte[] Read(string targetName);
        void Write(string targetName, string userName, byte[] secretBytes);
        void Delete(string targetName);
    }

    /// <summary>
    /// Native Windows Credential Manager wrapper (advapi32.dll) for generic credentials.
    /// Uses Persist = CRED_PERSIST_LOCAL_MACHINE (2) to match Go's zalando/go-keyring / Antigravity Desktop App.
    /// Never logs or prints credential bytes.
    /// </summary>
    public sealed class WindowsCredentialManager : ICredentialBackend
    {
        private const uint CRED_TYPE_GENERIC = 1;
        private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
        private const int ERROR_NOT_FOUND = 1168;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NATIVE_CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredWrite([In] ref NATIVE_CREDENTIAL userCredential, [In] uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern void CredFree([In] IntPtr buffer);

        public byte[] Read(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
            {
                throw new ArgumentException("Target name is required.", "targetName");
            }

            IntPtr ptr;
            if (!CredRead(targetName, CRED_TYPE_GENERIC, 0, out ptr))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_NOT_FOUND)
                {
                    return null;
                }
                throw new Win32Exception(err, string.Format("Windows Credential Manager read failed (error {0}).", err));
            }

            try
            {
                NATIVE_CREDENTIAL cred = (NATIVE_CREDENTIAL)Marshal.PtrToStructure(ptr, typeof(NATIVE_CREDENTIAL));
                int len = (int)cred.CredentialBlobSize;
                if (len <= 0 || cred.CredentialBlob == IntPtr.Zero)
                {
                    return new byte[0];
                }
                byte[] copy = new byte[len];
                Marshal.Copy(cred.CredentialBlob, copy, 0, len);
                return copy;
            }
            finally
            {
                CredFree(ptr);
            }
        }

        public void Write(string targetName, string userName, byte[] secretBytes)
        {
            if (string.IsNullOrWhiteSpace(targetName))
            {
                throw new ArgumentException("Target name is required.", "targetName");
            }
            if (secretBytes == null || secretBytes.Length == 0)
            {
                throw new ArgumentException("Credential payload cannot be empty.", "secretBytes");
            }

            IntPtr blobPtr = Marshal.AllocCoTaskMem(secretBytes.Length);
            try
            {
                Marshal.Copy(secretBytes, 0, blobPtr, secretBytes.Length);

                NATIVE_CREDENTIAL cred = new NATIVE_CREDENTIAL();
                cred.Flags = 0;
                cred.Type = CRED_TYPE_GENERIC;
                cred.TargetName = targetName;
                cred.Comment = null;
                cred.CredentialBlobSize = (uint)secretBytes.Length;
                cred.CredentialBlob = blobPtr;
                cred.Persist = CRED_PERSIST_LOCAL_MACHINE;
                cred.AttributeCount = 0;
                cred.Attributes = IntPtr.Zero;
                cred.TargetAlias = null;
                cred.UserName = userName ?? string.Empty;

                if (!CredWrite(ref cred, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, string.Format("Windows Credential Manager write failed (error {0}).", err));
                }
            }
            finally
            {
                // Zero-wipe unmanaged memory before releasing.
                for (int i = 0; i < secretBytes.Length; i++)
                {
                    Marshal.WriteByte(blobPtr, i, 0);
                }
                Marshal.FreeCoTaskMem(blobPtr);
            }
        }

        public void Delete(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
            {
                return;
            }
            if (!CredDelete(targetName, CRED_TYPE_GENERIC, 0))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_NOT_FOUND)
                {
                    throw new Win32Exception(err, string.Format("Windows Credential Manager delete failed (error {0}).", err));
                }
            }
        }
    }
}
