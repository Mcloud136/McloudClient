using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace McloudClient.Panel;

/// <summary>
/// 面板中间件加密协议（v4 §0.4，从 g2a-probe 实测代码提取）。
/// PBKDF2-HMAC-SHA256(password, salt=password, 10000) → AES-128-GCM；
/// 路径 SHA-1(pathname+"#"+password)；随机 12B IV。
/// 密钥编译期嵌入（sec-password.txt，gitignore 排除）。
/// </summary>
public static class PanelCrypto
{
    private static readonly byte[] Key = DeriveKey(LoadEmbeddedPassword());

    private static string LoadEmbeddedPassword()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("sec-password.txt", StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                "嵌入密钥缺失：请放置 Panel/sec-password.txt（见 docs/g2a-login-plan.md §2）");
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        var pwd = reader.ReadToEnd().Trim();
        if (pwd.Length == 0)
            throw new InvalidOperationException("嵌入密钥为空");
        return pwd;
    }

    private static byte[] DeriveKey(string password)
    {
        var pwd = Encoding.UTF8.GetBytes(password);
        return Rfc2898DeriveBytes.Pbkdf2(pwd, pwd, 10_000, HashAlgorithmName.SHA256, 16);
    }

    /// <summary>路径混淆：SHA-1(pathname + "#" + password) → "/hex"。</summary>
    public static string HashPath(string pathname)
    {
        var pwd = LoadEmbeddedPassword();
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes($"{pathname}#{pwd}"));
        return "/" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>加密请求体：AES-128-GCM → base64(ciphertext||tag)。返回 (密文b64, IV b64)。</summary>
    public static (string cipherB64, string ivB64) EncryptBody(string json)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(json);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(iv, plain, cipher, tag);
        var combined = new byte[cipher.Length + 16];
        cipher.CopyTo(combined, 0);
        tag.CopyTo(combined, cipher.Length);
        return (Convert.ToBase64String(combined), Convert.ToBase64String(iv));
    }

    /// <summary>解密响应体：base64(ciphertext||tag) + IV b64 → 明文 JSON。失败抛 CryptographicException。</summary>
    public static string DecryptBody(string cipherB64, string ivB64)
    {
        var iv = Convert.FromBase64String(ivB64);
        var combined = Convert.FromBase64String(cipherB64.Trim().Trim('"'));
        if (combined.Length < 16)
            throw new CryptographicException("响应密文过短");
        var plain = new byte[combined.Length - 16];
        using var aes = new AesGcm(Key, 16);
        aes.Decrypt(iv, combined.AsSpan(0, combined.Length - 16), combined.AsSpan(combined.Length - 16), plain);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>生成随机 12B IV 的 base64（GET 请求无 body 时用）。</summary>
    public static string NewIvB64() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(12));

    /// <summary>
    /// 加密 GET query：AES-128-GCM(JSON) → base64，中间件经 ?q= 透传解密。
    /// 必须与 x-salt 使用同一 IV（与 body 加密同约束）。
    /// </summary>
    public static string EncryptQuery(string json, string ivB64)
    {
        var iv = Convert.FromBase64String(ivB64);
        var plain = Encoding.UTF8.GetBytes(json);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(iv, plain, cipher, tag);
        var combined = new byte[cipher.Length + 16];
        cipher.CopyTo(combined, 0);
        tag.CopyTo(combined, cipher.Length);
        return Convert.ToBase64String(combined);
    }
}