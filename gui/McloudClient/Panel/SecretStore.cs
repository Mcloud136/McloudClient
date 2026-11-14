using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McloudClient.Core;

namespace McloudClient.Panel;

/// <summary>
/// 凭据存储（v4 §3.3）：Win32 Credential Manager + CryptProtectData 二次加密。
/// 存 email+password（不存 JWT）；CRED_PERSIST_LOCAL_MACHINE；DPAPI 当前用户 scope。
/// 同用户进程等价信任是 Windows 平台边界（P2）；二次加密提高门槛。
/// </summary>
public static class SecretStore
{
    /// <summary>保存凭据（二次加密）。RememberMe=开时调用。</summary>
    public static void Save(string email, string password)
    {
        var blob = JsonSerializer.SerializeToUtf8Bytes(new CredentialBlob(email, password));
        var protectedBlob = Protect(blob);
        WriteCredential(AppConfig.CredentialTarget, protectedBlob);
    }

    /// <summary>读取凭据。不存在返回 null。</summary>
    public static (string email, string password)? Load()
    {
        var protectedBlob = ReadCredential(AppConfig.CredentialTarget);
        if (protectedBlob == null) return null;
        try
        {
            var blob = Unprotect(protectedBlob);
            var cred = JsonSerializer.Deserialize<CredentialBlob>(blob);
            if (cred == null || string.IsNullOrEmpty(cred.Email)) return null;
            return (cred.Email, cred.Password);
        }
        catch (CryptographicException)
        {
            // DPAPI 解密失败（用户 profile 损坏/迁移）→ 视为无凭据
            return null;
        }
    }

    /// <summary>删除凭据。登出/清除凭据/卸载时调用。</summary>
    public static void Delete() => DeleteCredential(AppConfig.CredentialTarget);

    /// <summary>是否存在已保存凭据。</summary>
    public static bool Exists() => ReadCredential(AppConfig.CredentialTarget) != null;

    // ── DPAPI 二次加密（当前用户 scope）──

    private static byte[] Protect(byte[] data)
    {
        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, inBlob.pbData, data.Length);
        try
        {
            if (!CryptProtectData(ref inBlob, "McloudClient", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new CryptographicException($"CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    private static byte[] Unprotect(byte[] data)
    {
        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, inBlob.pbData, data.Length);
        try
        {
            if (!CryptUnprotectData(ref inBlob, out _, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new CryptographicException($"CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    // ── Win32 Credential Manager P/Invoke ──

    private static void WriteCredential(string target, byte[] blob)
    {
        var cred = new CREDENTIAL
        {
            Type = CRED_TYPE_GENERIC,
            TargetName = target,
            CredentialBlobSize = blob.Length,
            CredentialBlob = Marshal.AllocHGlobal(blob.Length),
            Persist = CRED_PERSIST_LOCAL_MACHINE,
            UserName = "McloudClient",
        };
        Marshal.Copy(blob, 0, cred.CredentialBlob, blob.Length);
        try
        {
            if (!CredWrite(ref cred, 0))
                throw new InvalidOperationException($"CredWrite failed: {Marshal.GetLastWin32Error()}");
        }
        finally { Marshal.FreeHGlobal(cred.CredentialBlob); }
    }

    private static byte[]? ReadCredential(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var credPtr))
            return null; // 不存在
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return null;
            var blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
            return blob;
        }
        finally { CredFree(credPtr); }
    }

    private static void DeleteCredential(string target)
    {
        CredDelete(target, CRED_TYPE_GENERIC, 0); // 不存在时静默
    }

    private sealed record CredentialBlob(string Email, string Password);

    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x01;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref DATA_BLOB dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved, IntPtr promptStruct, int flags, out DATA_BLOB dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB dataIn, out string? description, IntPtr optionalEntropy, IntPtr reserved, IntPtr promptStruct, int flags, out DATA_BLOB dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}