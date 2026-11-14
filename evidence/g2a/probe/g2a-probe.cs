// 补测：/user/info 的鉴权失败语义（checkLogin 不可用的替代验证）
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var secPassword = File.ReadAllText(@"D:\wxmuma\_secrets\mcloud-panel\sec_password.txt").Trim();
var pwdBytes = Encoding.UTF8.GetBytes(secPassword);
var key = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, pwdBytes, 10_000, HashAlgorithmName.SHA256, 16);
using var http = new HttpClient();

async Task<(int, string)> Req(string method, string pathname, object? bodyObj, string? auth)
{
    var iv = RandomNumberGenerator.GetBytes(12);
    var pathHash = SHA1.HashData(Encoding.UTF8.GetBytes($"{pathname}#{secPassword}"));
    using var req = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get,
        "https://origin.wxmuma.cn/" + Convert.ToHexString(pathHash).ToLowerInvariant());
    req.Headers.Add("x-salt", Convert.ToBase64String(iv));
    req.Headers.Add("x-encrypt-response", "1");
    if (auth != null) req.Headers.Add("Authorization", auth);
    if (bodyObj != null)
    {
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bodyObj));
        var cipher = new byte[plain.Length + 16];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(iv, plain, cipher.AsSpan(0, plain.Length), tag);
        tag.CopyTo(cipher, plain.Length);
        req.Content = new StringContent(Convert.ToBase64String(cipher), Encoding.UTF8, "text/plain");
        req.Headers.Add("x-origin-content-type", "application/json");
    }
    var resp = await http.SendAsync(req);
    var body = await resp.Content.ReadAsStringAsync();
    var salt = resp.Headers.TryGetValues("x-salt", out var sv) ? sv.First() : null;
    if (salt != null && resp.Headers.Contains("x-encrypt-response"))
    {
        var ct = Convert.FromBase64String(body.Trim().Trim('"'));
        var pt = new byte[ct.Length - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(Convert.FromBase64String(salt), ct[..^16], ct[^16..], pt);
        return ((int)resp.StatusCode, Encoding.UTF8.GetString(pt));
    }
    return ((int)resp.StatusCode, body);
}

Console.WriteLine("=== P1: /user/info 无鉴权 ===");
var (s1, b1) = await Req("GET", "/api/v1/user/info", null, null);
Console.WriteLine($"status={s1} body={b1[..Math.Min(120, b1.Length)]}");

Console.WriteLine("=== P2: 登录（1 次）取 JWT ===");
var (s2, b2) = await Req("POST", "/api/v1/passport/auth/login", new { email = "<TEST_EMAIL>", password = "<TEST_PASSWORD>" }, null);
var auth = JsonDocument.Parse(b2).RootElement.GetProperty("data").GetProperty("auth_data").GetString()!;
Console.WriteLine($"login status={s2}");

Console.WriteLine("=== P3: /user/info 篡改 JWT ===");
var (s3, b3) = await Req("GET", "/api/v1/user/info", null, auth[..^5] + "XXXXX");
Console.WriteLine($"status={s3} body={b3[..Math.Min(120, b3.Length)]}");

Console.WriteLine("=== P4: /user/info 合法 JWT（确认 200 可作登录态探针）===");
var (s4, _) = await Req("GET", "/api/v1/user/info", null, auth);
Console.WriteLine($"status={s4}");

Console.WriteLine("=== P5: /user/logout（白名单内，验证可用性）===");
var (s5, b5) = await Req("POST", "/api/v1/user/logout", new {}, auth);
Console.WriteLine($"status={s5} body={b5[..Math.Min(120, b5.Length)]}");

Console.WriteLine("=== P6: logout 后旧 JWT 是否仍有效 ===");
var (s6, b6) = await Req("GET", "/api/v1/user/info", null, auth);
Console.WriteLine($"status={s6} body={b6[..Math.Min(120, b6.Length)]}");