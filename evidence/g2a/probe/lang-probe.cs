// 验证 content-language 头能否强制面板语言（错误分类稳定性关键）
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
var secPassword = File.ReadAllText(@"D:\wxmuma\_secrets\mcloud-panel\sec_password.txt").Trim();
var pwdBytes = Encoding.UTF8.GetBytes(secPassword);
var key = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, pwdBytes, 10_000, HashAlgorithmName.SHA256, 16);
using var http = new HttpClient();
async Task<(int, string)> Req(string lang, string pwd)
{
    var iv = RandomNumberGenerator.GetBytes(12);
    var ph = SHA1.HashData(Encoding.UTF8.GetBytes($"/api/v1/passport/auth/login#{secPassword}"));
    using var req = new HttpRequestMessage(HttpMethod.Post, "https://origin.wxmuma.cn/" + Convert.ToHexString(ph).ToLowerInvariant());
    req.Headers.Add("x-salt", Convert.ToBase64String(iv));
    req.Headers.Add("x-encrypt-response", "1");
    req.Headers.TryAddWithoutValidation("content-language", lang);
    var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email = "<TEST_EMAIL>", password = pwd }));
    var cipher = new byte[plain.Length + 16]; var tag = new byte[16];
    using var aes = new AesGcm(key, 16);
    aes.Encrypt(iv, plain, cipher.AsSpan(0, plain.Length), tag); tag.CopyTo(cipher, plain.Length);
    req.Content = new StringContent(Convert.ToBase64String(cipher), Encoding.UTF8, "text/plain");
    req.Headers.Add("x-origin-content-type", "application/json");
    var resp = await http.SendAsync(req);
    var body = await resp.Content.ReadAsStringAsync();
    var salt = resp.Headers.TryGetValues("x-salt", out var sv) ? sv.First() : null;
    if (salt != null) { var ct = Convert.FromBase64String(body.Trim().Trim('"')); var pt = new byte[ct.Length - 16]; using var a2 = new AesGcm(key, 16); a2.Decrypt(Convert.FromBase64String(salt), ct[..^16], ct[^16..], pt); return ((int)resp.StatusCode, Encoding.UTF8.GetString(pt)); }
    return ((int)resp.StatusCode, body);
}
// 错密码 en-US（仅 1 次，验证语言头生效）
var (s1, b1) = await Req("en-US", "<WRONG_PASSWORD>");
Console.WriteLine($"en-US wrong-pass: status={s1} body={b1[..Math.Min(120, b1.Length)]}");
// 正确密码 zh-CN（1 次，确认正常路径）
var (s2, _) = await Req("zh-CN", "<TEST_PASSWORD>");
Console.WriteLine($"zh-CN correct-pass: status={s2}");
