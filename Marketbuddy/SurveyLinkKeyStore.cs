using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Marketbuddy
{
    // 本檔契約：不引用 Dalamud（離線測試直接編它）。兩台連線的配對金鑰另存一個檔，內容用 Windows DPAPI（目前使用者範圍）加密：
    // 同一個 Windows 帳號才解得開，檔案被拷到別台或別的帳號＝讀不出來（要重新配對）。
    // 寫入一律先寫暫存檔、讀回解開比對無誤才換上，失敗就擲：呼叫端決定要不要保留舊值。金鑰不進任何 log 字串。

    internal enum KeyFileState
    {
        Missing = 0,
        Ok = 1,
        Unreadable = 2,
    }

    /// <summary>設定檔裡的金鑰欄（明文）與加密檔之間的搬遷結果。</summary>
    internal enum KeyLoadOutcome
    {
        /// <summary>沒有配對（金鑰代號是空的）。</summary>
        NotPaired = 0,
        FromFile = 1,
        /// <summary>設定檔裡還有明文，已寫進加密檔並讀回確認；呼叫端要把設定檔那一欄清掉。</summary>
        Migrated = 2,
        /// <summary>寫加密檔失敗：照舊用設定檔裡的明文，呼叫端要提示。</summary>
        MigrationFailed = 3,
        /// <summary>有金鑰代號但加密檔不見、解不開或代號對不上：當成沒配對，要重新配對。</summary>
        Lost = 4,
    }

    internal static class SurveyLinkKeyStore
    {
        internal const string HostFileName = "survey_link_host_key.dat";
        internal const string ClientFileName = "survey_link_client_key.dat";

        private const byte FormatVersion = 1;
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Marketbuddy.SurveyLinkKey.v1");

        internal static byte[] Seal(string keyId, byte[] key)
        {
            if (!SurveyShare.IsSafeId(keyId) || key.Length != LinkCrypto.KeyBytes)
                throw new ArgumentException("bad key");
            var id = Encoding.ASCII.GetBytes(keyId);
            var plain = new byte[2 + id.Length + key.Length];
            try
            {
                plain[0] = FormatVersion;
                plain[1] = (byte)id.Length;
                id.CopyTo(plain, 2);
                key.CopyTo(plain, 2 + id.Length);
                return Dpapi.Protect(plain, Entropy);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        /// <summary>解不開或格式不對回 null（不擲）。</summary>
        internal static (string KeyId, byte[] Key)? Open(byte[] sealedBytes)
        {
            byte[] plain;
            try
            {
                plain = Dpapi.Unprotect(sealedBytes, Entropy);
            }
            catch (Win32Exception)
            {
                return null;
            }

            try
            {
                if (plain.Length < 2 || plain[0] != FormatVersion || plain.Length != 2 + plain[1] + LinkCrypto.KeyBytes)
                    return null;
                var keyId = Encoding.ASCII.GetString(plain, 2, plain[1]);
                if (!SurveyShare.IsSafeId(keyId))
                    return null;
                return (keyId, plain.AsSpan(2 + plain[1], LinkCrypto.KeyBytes).ToArray());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        internal static KeyFileState Read(string path, out (string KeyId, byte[] Key)? key)
        {
            key = null;
            if (!File.Exists(path))
                return KeyFileState.Missing;
            try
            {
                key = Open(File.ReadAllBytes(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return KeyFileState.Unreadable;
            }

            return key == null ? KeyFileState.Unreadable : KeyFileState.Ok;
        }

        /// <summary>寫入並讀回驗證；任何一步失敗就擲，原本的檔不動。</summary>
        internal static void Write(string path, string keyId, byte[] key)
        {
            var blob = Seal(keyId, key);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, blob);
            var back = Open(File.ReadAllBytes(temp));
            if (back is not { } k || k.KeyId != keyId || !CryptographicOperations.FixedTimeEquals(k.Key, key))
            {
                TryDelete(temp);
                throw new IOException("key file did not read back");
            }

            CryptographicOperations.ZeroMemory(k.Key);
            File.Move(temp, path, true);
        }

        /// <summary>刪掉加密檔（沒有也不擲）。</summary>
        internal static void Delete(string path)
        {
            TryDelete(path);
            TryDelete(path + ".tmp");
        }

        /// <summary>
        /// 啟動時把一個角色（主機／連線端）的金鑰讀出來：設定檔還有明文就搬進加密檔（成功才算 <see cref="KeyLoadOutcome.Migrated"/>），
        /// 否則讀加密檔、代號要跟設定檔裡的一致。<paramref name="error"/> 是失敗原因的型別名（只進 log／提示，不含金鑰）。
        /// </summary>
        internal static (string KeyId, byte[] Key)? Load(string path, string keyId, string plainInConfig,
            out KeyLoadOutcome outcome, out string error)
        {
            error = string.Empty;
            if (!SurveyShare.IsSafeId(keyId))
            {
                outcome = KeyLoadOutcome.NotPaired;
                return null;
            }

            if (!string.IsNullOrEmpty(plainInConfig))
            {
                var plain = DecodePlain(plainInConfig);
                if (plain == null)
                {
                    outcome = KeyLoadOutcome.Lost;
                    error = "bad-config-value";
                    return null;
                }

                try
                {
                    Write(path, keyId, plain);
                    outcome = KeyLoadOutcome.Migrated;
                }
                catch (Exception e)
                {
                    outcome = KeyLoadOutcome.MigrationFailed;
                    error = e.GetType().Name;
                }

                return (keyId, plain);
            }

            var state = Read(path, out var stored);
            if (state == KeyFileState.Ok && stored is { } s && string.Equals(s.KeyId, keyId, StringComparison.Ordinal))
            {
                outcome = KeyLoadOutcome.FromFile;
                return s;
            }

            if (stored is { } wrong)
                CryptographicOperations.ZeroMemory(wrong.Key);
            outcome = KeyLoadOutcome.Lost;
            error = state == KeyFileState.Ok ? "key-id-mismatch" : state == KeyFileState.Missing ? "missing" : "unreadable";
            return null;
        }

        private static byte[]? DecodePlain(string value)
        {
            try
            {
                var bytes = Convert.FromBase64String(value);
                return bytes.Length == LinkCrypto.KeyBytes ? bytes : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception)
            {
                // 暫存檔留著不影響讀取：讀的永遠是正式檔名。
            }
        }

        /// <summary>crypt32 的 CryptProtectData／CryptUnprotectData（目前使用者範圍、不跳任何視窗）。</summary>
        private static class Dpapi
        {
            private const int UiForbidden = 0x1;

            [StructLayout(LayoutKind.Sequential)]
            private struct DataBlob
            {
                public int Size;
                public IntPtr Data;
            }

            [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy,
                IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

            [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
                IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

            [DllImport("kernel32.dll")]
            private static extern IntPtr LocalFree(IntPtr mem);

            internal static byte[] Protect(byte[] plain, byte[] entropy) => Run(plain, entropy, true);

            internal static byte[] Unprotect(byte[] sealedBytes, byte[] entropy) => Run(sealedBytes, entropy, false);

            private static byte[] Run(byte[] input, byte[] entropy, bool protect)
            {
                var inBlob = Alloc(input);
                var entropyBlob = Alloc(entropy);
                var outBlob = default(DataBlob);
                try
                {
                    var ok = protect
                        ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out outBlob)
                        : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out outBlob);
                    if (!ok)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var result = new byte[outBlob.Size];
                    Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
                    return result;
                }
                finally
                {
                    Free(inBlob, input.Length);
                    Free(entropyBlob, entropy.Length);
                    if (outBlob.Data != IntPtr.Zero)
                    {
                        if (!protect)
                            Marshal.Copy(new byte[outBlob.Size], 0, outBlob.Data, outBlob.Size);
                        LocalFree(outBlob.Data);
                    }
                }
            }

            private static DataBlob Alloc(byte[] bytes)
            {
                var blob = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length)) };
                Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
                return blob;
            }

            private static void Free(DataBlob blob, int length)
            {
                Marshal.Copy(new byte[length], 0, blob.Data, length);
                Marshal.FreeHGlobal(blob.Data);
            }
        }
    }
}
