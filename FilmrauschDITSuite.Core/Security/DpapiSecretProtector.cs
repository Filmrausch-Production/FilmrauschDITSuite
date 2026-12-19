using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FilmrauschDITSuite.Core.Security
{
    /// <summary>
    /// Encrypts and decrypts application secrets (S3 Secret Access Keys, custom OAuth Client Secrets,
    /// and rclone configuration passphrases) at rest using Windows DPAPI (CurrentUser scope).
    /// Transparently migrates legacy plaintext strings without breaking existing installations.
    /// </summary>
    public static class DpapiSecretProtector
    {
        public const string Prefix = "dpapi:";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FilmrauschDITSuite.CredentialVault.v1");

        public static bool IsProtected(string? value)
            => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

        public static string Protect(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return string.Empty;

            if (IsProtected(plainText))
                return plainText;

            if (!OperatingSystem.IsWindows())
                return plainText;

            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            try
            {
                byte[] cipherBytes = Win32CryptProtect(plainBytes, Entropy);
                return Prefix + Convert.ToBase64String(cipherBytes);
            }
            catch
            {
                return plainText;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        public static string Unprotect(string? storedValue)
        {
            if (string.IsNullOrEmpty(storedValue))
                return string.Empty;

            if (!IsProtected(storedValue))
                return storedValue; // Legacy plaintext value: pass through seamlessly for auto-migration

            if (!OperatingSystem.IsWindows())
                return string.Empty;

            string b64 = storedValue.Substring(Prefix.Length);
            try
            {
                byte[] cipherBytes = Convert.FromBase64String(b64);
                byte[] plainBytes = Win32CryptUnprotect(cipherBytes, Entropy);
                try
                {
                    return Encoding.UTF8.GetString(plainBytes);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// Loads or generates a per-user DPAPI-protected random 256-bit passphrase stored in
        /// %LOCALAPPDATA%\FilmrauschDITSuite\rclone.key for RCLONE_CONFIG_PASS encryption.
        /// </summary>
        public static string GetOrCreateRcloneConfigPassphrase(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            string keyFile = Path.Combine(dataDir, "rclone.key");

            if (File.Exists(keyFile))
            {
                try
                {
                    string raw = File.ReadAllText(keyFile).Trim();
                    string opened = Unprotect(raw);
                    if (!string.IsNullOrEmpty(opened))
                    {
                        if (!IsProtected(raw) && OperatingSystem.IsWindows())
                        {
                            WriteKeyFileAtomically(keyFile, Protect(opened));
                        }
                        return opened;
                    }
                }
                catch { }
            }

            string freshSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            WriteKeyFileAtomically(keyFile, Protect(freshSecret));
            return freshSecret;
        }

        private static void WriteKeyFileAtomically(string keyFile, string content)
        {
            string tmp = $"{keyFile}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, content, Encoding.UTF8);
                File.Move(tmp, keyFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }

        // --- Win32 Crypt32 DPAPI P/Invoke (CRYPTPROTECT_UI_FORBIDDEN = 0x1, CurrentUser scope) ---
        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] Win32CryptProtect(byte[] data, byte[] entropy)
        {
            IntPtr pIn = Marshal.AllocHGlobal(data.Length);
            IntPtr pEnt = Marshal.AllocHGlobal(entropy.Length);
            DATA_BLOB outBlob = default;
            try
            {
                Marshal.Copy(data, 0, pIn, data.Length);
                Marshal.Copy(entropy, 0, pEnt, entropy.Length);

                var inBlob = new DATA_BLOB { cbData = data.Length, pbData = pIn };
                var entBlob = new DATA_BLOB { cbData = entropy.Length, pbData = pEnt };

                if (!CryptProtectData(ref inBlob, "FilmrauschSecret", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                {
                    throw new CryptographicException(Marshal.GetLastWin32Error());
                }

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(pIn);
                Marshal.FreeHGlobal(pEnt);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        private static byte[] Win32CryptUnprotect(byte[] cipher, byte[] entropy)
        {
            IntPtr pIn = Marshal.AllocHGlobal(cipher.Length);
            IntPtr pEnt = Marshal.AllocHGlobal(entropy.Length);
            DATA_BLOB outBlob = default;
            try
            {
                Marshal.Copy(cipher, 0, pIn, cipher.Length);
                Marshal.Copy(entropy, 0, pEnt, entropy.Length);

                var inBlob = new DATA_BLOB { cbData = cipher.Length, pbData = pIn };
                var entBlob = new DATA_BLOB { cbData = entropy.Length, pbData = pEnt };

                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                {
                    throw new CryptographicException(Marshal.GetLastWin32Error());
                }

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(pIn);
                Marshal.FreeHGlobal(pEnt);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }
}
