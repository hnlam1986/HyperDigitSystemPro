using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;

namespace Mod04.IndexingApi.Services;

public sealed class AuthService(IOptions<IndexingApiOptions> options)
{
    private const int Pbkdf2Iterations = 100_000;

    public static readonly IReadOnlyList<PermissionDefinitionDto> AllPermissions =
    [
        new() { Code = "ops.view", Label = "Xem Ops Dashboard (MOD-08)", Group = "MOD-08 Ops", Description = "Xem trạng thái Worker, danh sách Job OCR, DLQ và Checklist ca trực" },
        new() { Code = "ops.manage", Label = "Điều khiển Worker & Job", Group = "MOD-08 Ops", Description = "Cấu hình phân tải GPU/CPU Worker, hủy Job và retry DLQ" },
        new() { Code = "indexing.work", Label = "Biên mục TT05 (MOD-04)", Group = "MOD-04 Biên mục", Description = "Mở khóa Hồ sơ, nhập liệu 3 cấp Phông/Hồ sơ/Văn bản và gửi duyệt KCS" },
        new() { Code = "indexing.schema_admin", Label = "Cấu hình trường Biên mục", Group = "MOD-04 Biên mục", Description = "Ẩn/hiện trường TT05, thêm/sửa/xóa trường mở rộng JSONB" },
        new() { Code = "qc.review", Label = "Kiểm duyệt KCS / QC (MOD-05)", Group = "MOD-05 KCS/QC", Description = "Soi ảnh PDF/A, duyệt APPROVED_QC khóa SHA-256 hoặc trả lỗi mức trường" },
        new() { Code = "signing.execute", Label = "Ký số PAdES (MOD-06)", Group = "MOD-06 Ký số", Description = "Ký số tập trung bằng PFX/HSM hoặc ký bằng USB Token cục bộ" },
        new() { Code = "packaging.manage", Label = "Đóng gói OAIS & Đồng bộ (MOD-07)", Group = "MOD-07 Đóng gói", Description = "Đóng gói SIP/DIP/AIP_hoso, tải gói ZIP/CSV và đồng bộ API lưu trữ" },
        new() { Code = "admin.users", Label = "Quản trị Người dùng", Group = "Quản trị Hệ thống", Description = "Tạo mới, sửa thông tin, khóa/mở tài khoản và đặt lại mật khẩu" },
        new() { Code = "admin.roles", Label = "Quản trị Vai trò & Phân quyền", Group = "Quản trị Hệ thống", Description = "Tạo, sửa, xóa Role và gán danh sách quyền chức năng" },
    ];

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);
        return $"PBKDF2${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(storedHash)) return false;
        var parts = storedHash.Split('$');
        if (parts.Length != 4 || parts[0] != "PBKDF2") return false;
        if (!int.TryParse(parts[1], out var iterations)) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expectedKey = Convert.FromBase64String(parts[3]);
            var actualKey = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedKey.Length);
            return CryptographicOperations.FixedTimeEquals(actualKey, expectedKey);
        }
        catch
        {
            return false;
        }
    }

    public (string Token, DateTime ExpiresAt) IssueJwt(UserDto user)
    {
        var now = DateTime.UtcNow;
        var exp = now.AddMinutes(Math.Max(15, options.Value.JwtExpireMinutes));
        var headerJson = JsonSerializer.Serialize(new { alg = "HS256", typ = "JWT" });
        var payloadJson = JsonSerializer.Serialize(new
        {
            sub = user.Username,
            name = user.FullName,
            role = user.RoleCode,
            perms = user.Permissions,
            iat = new DateTimeOffset(now).ToUnixTimeSeconds(),
            exp = new DateTimeOffset(exp).ToUnixTimeSeconds()
        });

        var headerB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = $"{headerB64}.{payloadB64}";
        var sig = ComputeHmacSha256(signingInput);
        return ($"{signingInput}.{Base64UrlEncode(sig)}", exp);
    }

    public AuthenticatedUser? ValidateJwt(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;

        var signingInput = $"{parts[0]}.{parts[1]}";
        var expectedSig = ComputeHmacSha256(signingInput);
        byte[] actualSig;
        try
        {
            actualSig = Base64UrlDecode(parts[2]);
        }
        catch
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(actualSig, expectedSig))
        {
            return null;
        }

        try
        {
            var payloadBytes = Base64UrlDecode(parts[1]);
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;

            var expUnix = root.GetProperty("exp").GetInt64();
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix)
            {
                return null;
            }

            var username = root.GetProperty("sub").GetString() ?? "";
            var fullName = root.TryGetProperty("name", out var n) ? n.GetString() ?? username : username;
            var role = root.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
            var perms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("perms", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pArr.EnumerateArray())
                {
                    var p = item.GetString();
                    if (!string.IsNullOrWhiteSpace(p)) perms.Add(p);
                }
            }

            return new AuthenticatedUser
            {
                Username = username,
                FullName = fullName,
                RoleCode = role,
                Permissions = perms
            };
        }
        catch
        {
            return null;
        }
    }

    private byte[] ComputeHmacSha256(string input)
    {
        var secret = Encoding.UTF8.GetBytes(options.Value.JwtSecret);
        using var hmac = new HMACSHA256(secret);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(input));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}

