using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Npgsql;

namespace Mod04.IndexingApi.Data;

public sealed class AuthRepository(IOptions<IndexingApiOptions> options, ILogger<AuthRepository> logger)
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    public async Task EnsureDefaultAdminSeededAsync(CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);
        var count = await conn.ExecuteScalarAsync<int>("SELECT COUNT(1) FROM auth_users;");
        if (count > 0) return;

        var hash = AuthService.HashPassword(options.Value.SeedAdminPassword);
        const string sql = """
            INSERT INTO auth_users (username, full_name, email, password_hash, role_code, is_active, must_change_password)
            VALUES ('admin', 'Quản trị viên Hệ thống', 'admin@hyperbpo.local', @Hash, 'ADMIN', TRUE, TRUE)
            ON CONFLICT (username) DO NOTHING;
            """;
        await conn.ExecuteAsync(sql, new { Hash = hash });
        logger.LogInformation("Seeded default 'admin' user in auth_users (role=ADMIN).");
    }

    public async Task<(UserDto? User, string? PasswordHash)> FindUserWithHashAsync(string username)
    {
        const string sql = """
            SELECT u.username AS Username,
                   u.full_name AS FullName,
                   u.email AS Email,
                   u.password_hash AS PasswordHash,
                   u.role_code AS RoleCode,
                   r.role_name AS RoleName,
                   r.permissions_json::text AS PermissionsJson,
                   u.is_active AS IsActive,
                   u.must_change_password AS MustChangePassword,
                   u.last_login_at AS LastLoginAt,
                   u.created_at AS CreatedAt
            FROM auth_users u
            JOIN auth_roles r ON r.role_code = u.role_code
            WHERE LOWER(u.username) = LOWER(@Username);
            """;
        await using var conn = CreateConnection();
        var row = await conn.QuerySingleOrDefaultAsync<dynamic>(sql, new { Username = username });
        if (row is null) return (null, null);
        return (MapUser(row), (string)row.passwordhash);
    }

    public async Task TouchLastLoginAsync(string username)
    {
        await using var conn = CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE auth_users SET last_login_at = NOW() WHERE username = @Username;",
            new { Username = username });
    }

    public async Task<bool> UpdatePasswordAsync(string username, string newHash, bool clearMustChange)
    {
        await using var conn = CreateConnection();
        var affected = await conn.ExecuteAsync(
            """
            UPDATE auth_users
            SET password_hash = @Hash,
                must_change_password = CASE WHEN @ClearMustChange THEN FALSE ELSE must_change_password END,
                updated_at = NOW()
            WHERE username = @Username;
            """,
            new { Username = username, Hash = newHash, ClearMustChange = clearMustChange });
        return affected > 0;
    }

    public async Task<List<UserDto>> ListUsersAsync()
    {
        const string sql = """
            SELECT u.username AS Username,
                   u.full_name AS FullName,
                   u.email AS Email,
                   u.role_code AS RoleCode,
                   r.role_name AS RoleName,
                   r.permissions_json::text AS PermissionsJson,
                   u.is_active AS IsActive,
                   u.must_change_password AS MustChangePassword,
                   u.last_login_at AS LastLoginAt,
                   u.created_at AS CreatedAt
            FROM auth_users u
            JOIN auth_roles r ON r.role_code = u.role_code
            ORDER BY u.created_at ASC, u.username ASC;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync<dynamic>(sql);
        return rows.Select(MapUser).ToList();
    }

    public async Task<(bool Ok, string? Error, UserDto? User)> CreateUserAsync(CreateUserRequest req)
    {
        await using var conn = CreateConnection();
        var exists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM auth_users WHERE LOWER(username) = LOWER(@Username);",
            new { req.Username });
        if (exists > 0) return (false, $"Tên đăng nhập '{req.Username}' đã tồn tại.", null);

        var roleExists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM auth_roles WHERE role_code = @RoleCode;",
            new { req.RoleCode });
        if (roleExists == 0) return (false, $"Vai trò '{req.RoleCode}' không tồn tại.", null);

        var hash = AuthService.HashPassword(req.Password);
        await conn.ExecuteAsync(
            """
            INSERT INTO auth_users (username, full_name, email, password_hash, role_code, is_active, must_change_password)
            VALUES (@Username, @FullName, @Email, @Hash, @RoleCode, @IsActive, FALSE);
            """,
            new { req.Username, req.FullName, req.Email, Hash = hash, req.RoleCode, req.IsActive });

        var (user, _) = await FindUserWithHashAsync(req.Username);
        return (true, null, user);
    }

    public async Task<(bool Ok, string? Error, UserDto? User)> UpdateUserAsync(string username, UpdateUserRequest req)
    {
        await using var conn = CreateConnection();
        var roleExists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM auth_roles WHERE role_code = @RoleCode;",
            new { req.RoleCode });
        if (roleExists == 0) return (false, $"Vai trò '{req.RoleCode}' không tồn tại.", null);

        if (username.Equals("admin", StringComparison.OrdinalIgnoreCase) && (!req.IsActive || req.RoleCode != "ADMIN"))
        {
            return (false, "Không thể khóa tài khoản 'admin' gốc hoặc gỡ vai trò ADMIN khỏi tài khoản 'admin'.", null);
        }

        var newHash = string.IsNullOrWhiteSpace(req.NewPassword) ? null : AuthService.HashPassword(req.NewPassword);
        var affected = await conn.ExecuteAsync(
            """
            UPDATE auth_users
            SET full_name = @FullName,
                email = @Email,
                role_code = @RoleCode,
                is_active = @IsActive,
                password_hash = COALESCE(@NewHash, password_hash),
                updated_at = NOW()
            WHERE username = @Username;
            """,
            new { Username = username, req.FullName, req.Email, req.RoleCode, req.IsActive, NewHash = newHash });

        if (affected == 0) return (false, $"Không tìm thấy người dùng '{username}'.", null);
        var (user, _) = await FindUserWithHashAsync(username);
        return (true, null, user);
    }

    public async Task<(bool Ok, string? Error)> DeleteUserAsync(string username)
    {
        if (username.Equals("admin", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Không thể xóa tài khoản quản trị gốc 'admin'.");
        }
        await using var conn = CreateConnection();
        var affected = await conn.ExecuteAsync("DELETE FROM auth_users WHERE username = @Username;", new { Username = username });
        return affected > 0 ? (true, null) : (false, $"Không tìm thấy người dùng '{username}'.");
    }

    public async Task<List<RoleDto>> ListRolesAsync()
    {
        const string sql = """
            SELECT r.role_code AS RoleCode,
                   r.role_name AS RoleName,
                   r.description AS Description,
                   r.permissions_json::text AS PermissionsJson,
                   r.is_system AS IsSystem,
                   r.updated_at AS UpdatedAt,
                   (SELECT COUNT(1) FROM auth_users u WHERE u.role_code = r.role_code)::int AS UserCount
            FROM auth_roles r
            ORDER BY r.is_system DESC, r.role_code ASC;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync<dynamic>(sql);
        return rows.Select(MapRole).ToList();
    }

    public async Task<(bool Ok, string? Error, RoleDto? Role)> CreateRoleAsync(UpsertRoleRequest req)
    {
        await using var conn = CreateConnection();
        var exists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM auth_roles WHERE role_code = @RoleCode;",
            new { req.RoleCode });
        if (exists > 0) return (false, $"Mã vai trò '{req.RoleCode}' đã tồn tại.", null);

        var permsJson = JsonSerializer.Serialize(req.Permissions.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        await conn.ExecuteAsync(
            """
            INSERT INTO auth_roles (role_code, role_name, description, permissions_json, is_system)
            VALUES (@RoleCode, @RoleName, @Description, CAST(@PermsJson AS jsonb), FALSE);
            """,
            new { req.RoleCode, req.RoleName, req.Description, PermsJson = permsJson });

        var all = await ListRolesAsync();
        return (true, null, all.FirstOrDefault(r => r.RoleCode == req.RoleCode));
    }

    public async Task<(bool Ok, string? Error, RoleDto? Role)> UpdateRoleAsync(string roleCode, UpsertRoleRequest req)
    {
        await using var conn = CreateConnection();
        var perms = req.Permissions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (roleCode.Equals("ADMIN", StringComparison.OrdinalIgnoreCase))
        {
            // Ensure ADMIN always keeps admin.users and admin.roles so the system cannot be locked out
            if (!perms.Contains("admin.users", StringComparer.OrdinalIgnoreCase)) perms.Add("admin.users");
            if (!perms.Contains("admin.roles", StringComparer.OrdinalIgnoreCase)) perms.Add("admin.roles");
        }

        var permsJson = JsonSerializer.Serialize(perms);
        var affected = await conn.ExecuteAsync(
            """
            UPDATE auth_roles
            SET role_name = @RoleName,
                description = @Description,
                permissions_json = CAST(@PermsJson AS jsonb),
                updated_at = NOW()
            WHERE role_code = @RoleCode;
            """,
            new { RoleCode = roleCode, req.RoleName, req.Description, PermsJson = permsJson });

        if (affected == 0) return (false, $"Không tìm thấy vai trò '{roleCode}'.", null);
        var all = await ListRolesAsync();
        return (true, null, all.FirstOrDefault(r => r.RoleCode == roleCode));
    }

    public async Task<(bool Ok, string? Error)> DeleteRoleAsync(string roleCode)
    {
        await using var conn = CreateConnection();
        var isSystem = await conn.ExecuteScalarAsync<bool?>(
            "SELECT is_system FROM auth_roles WHERE role_code = @RoleCode;",
            new { RoleCode = roleCode });
        if (isSystem is null) return (false, $"Không tìm thấy vai trò '{roleCode}'.");
        if (isSystem.Value) return (false, "Không thể xóa vai trò mặc định của hệ thống.");

        var usedCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM auth_users WHERE role_code = @RoleCode;",
            new { RoleCode = roleCode });
        if (usedCount > 0) return (false, $"Vai trò '{roleCode}' đang được gán cho {usedCount} người dùng. Hãy chuyển vai trò họ trước khi xóa.");

        await conn.ExecuteAsync("DELETE FROM auth_roles WHERE role_code = @RoleCode;", new { RoleCode = roleCode });
        return (true, null);
    }

    private static List<string> ParsePerms(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static UserDto MapUser(dynamic r) => new()
    {
        Username = r.username,
        FullName = r.fullname,
        Email = r.email,
        RoleCode = r.rolecode,
        RoleName = r.rolename,
        Permissions = ParsePerms((string?)r.permissionsjson),
        IsActive = r.isactive,
        MustChangePassword = r.mustchangepassword,
        LastLoginAt = r.lastloginat,
        CreatedAt = r.createdat
    };

    private static RoleDto MapRole(dynamic r) => new()
    {
        RoleCode = r.rolecode,
        RoleName = r.rolename,
        Description = r.description,
        Permissions = ParsePerms((string?)r.permissionsjson),
        IsSystem = r.issystem,
        UserCount = r.usercount,
        UpdatedAt = r.updatedat
    };
}

