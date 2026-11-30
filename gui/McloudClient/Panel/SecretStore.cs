using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McloudClient.Core;

namespace McloudClient.Panel;

/// <summary>
/// 单节点 capability 秘密。默认 ToString 不输出秘密；仅受控 IPC 注入时序列化。
/// </summary>
public sealed class CapabilitySecretRecord
{
    public required string SecretRef { get; init; }
    public required string Kid { get; init; }
    public required string Secret { get; init; }

    public override string ToString() => "CapabilitySecretRecord([REDACTED])";
}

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

    /// <summary>保存 capability 秘密快照（DPAPI + Credential Manager，不写 profile）。</summary>
    public static void SaveCapabilitySecrets(IEnumerable<CapabilitySecretRecord> secrets) =>
        SaveCapabilitySecrets(secrets, CapabilityTarget);

    internal static void SaveCapabilitySecrets(IEnumerable<CapabilitySecretRecord> secrets, string target)
    {
        var list = secrets.ToList();
        if (list.Count > 256 || list.Select(s => s.SecretRef).Distinct(StringComparer.Ordinal).Count() != list.Count)
            throw new InvalidOperationException("Invalid capability secret snapshot");
        foreach (var secret in list)
        {
            if (string.IsNullOrWhiteSpace(secret.SecretRef) || secret.SecretRef.Length > 128
                || string.IsNullOrWhiteSpace(secret.Kid) || secret.Kid.Length > 64)
                throw new InvalidOperationException("Invalid capability secret metadata");
            var bytes = DecodeSecret(secret.Secret);
            if (bytes.Length != 32) throw new InvalidOperationException("Invalid capability secret length");
        }

        var blob = JsonSerializer.SerializeToUtf8Bytes(list);
        try
        {
            var protectedBlob = Protect(blob);
            // CRED_MAX_CREDENTIAL_BLOB_SIZE = 2560；超限时失败关闭，不截断秘密。
            if (protectedBlob.Length > 2560)
                throw new InvalidOperationException("Capability secret snapshot exceeds Credential Manager limit");
            WriteCredential(target, protectedBlob);
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    /// <summary>读取 capability 秘密快照；不存在或解密失败返回空列表。</summary>
    public static IReadOnlyList<CapabilitySecretRecord> LoadCapabilitySecrets() =>
        LoadCapabilitySecrets(CapabilityTarget);

    internal static IReadOnlyList<CapabilitySecretRecord> LoadCapabilitySecrets(string target)
    {
        var protectedBlob = ReadCredential(target);
        if (protectedBlob == null) return Array.Empty<CapabilitySecretRecord>();
        byte[]? blob = null;
        try
        {
            blob = Unprotect(protectedBlob);
            return JsonSerializer.Deserialize<List<CapabilitySecretRecord>>(blob)
                ?? [];
        }
        catch (CryptographicException) { return Array.Empty<CapabilitySecretRecord>(); }
        catch (JsonException) { return Array.Empty<CapabilitySecretRecord>(); }
        finally
        {
            if (blob != null) CryptographicOperations.ZeroMemory(blob);
        }
    }

    /// <summary>删除 capability 秘密快照。登出/清除凭据/卸载时调用。</summary>
    public static void DeleteCapabilitySecrets() => DeleteCapabilitySecrets(CapabilityTarget);

    internal static void DeleteCapabilitySecrets(string target) => DeleteCredential(target);

    /// <summary>删除登录凭据与 capability 秘密。登出/清除凭据/卸载时调用。</summary>
    public static void Delete()
    {
        DeleteCredential(AppConfig.CredentialTarget);
        DeleteCapabilitySecrets();
    }

    /// <summary>是否存在已保存登录凭据。</summary>
    public static bool Exists() => ReadCredential(AppConfig.CredentialTarget) != null;

    private const string CapabilityTarget = "McloudClient:Capability";

    private static byte[] DecodeSecret(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
        return Convert.FromBase64String(base64);
    }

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