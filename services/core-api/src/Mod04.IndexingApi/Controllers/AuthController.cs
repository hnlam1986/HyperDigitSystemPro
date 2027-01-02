using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Services;

namespace Mod04.IndexingApi.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class AuthController(
    AuthRepository authRepo,
    AuthService authService) : ControllerBase
{
    private AuthenticatedUser? CurrentUser =>
        HttpContext.Items.TryGetValue("AuthUser", out var u) ? u as AuthenticatedUser : null;

    private IActionResult? RequirePerm(string perm)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized(new { error = "Phiên đăng nhập hết hạn hoặc chưa đăng nhập." });
        if (!user.HasPermission(perm))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"Bạn không có quyền '{perm}' để thực hiện thao tác này." });
        }
        return null;
    }

    [HttpPost("auth/login")]
    public async Task<IActionResult> LoginAsync([FromBody] LoginRequest req)
    {
        var username = (req.Username ?? "").Trim();
        var password = req.Password ?? "";
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return BadRequest(new { error = "Vui lòng nhập đầy đủ tên đăng nhập và mật khẩu." });
        }

        var (user, hash) = await authRepo.FindUserWithHashAsync(username);
        if (user is null || hash is null || !AuthService.VerifyPassword(password, hash))
        {
            return Unauthorized(new { error = "Tên đăng nhập hoặc mật khẩu không chính xác." });
        }
        if (!user.IsActive)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Tài khoản của bạn đã bị khóa. Vui lòng liên hệ Quản trị viên." });
        }

        await authRepo.TouchLastLoginAsync(user.Username);
        var (token, exp) = authService.IssueJwt(user);
        return Ok(new LoginResponse
        {
            AccessToken = token,
            ExpiresAt = exp,
            User = user
        });
    }

    [HttpGet("auth/me")]
    public async Task<IActionResult> MeAsync()
    {
        var cur = CurrentUser;
        if (cur is null) return Unauthorized(new { error = "Chưa đăng nhập." });
        var (user, _) = await authRepo.FindUserWithHashAsync(cur.Username);
        if (user is null || !user.IsActive) return Unauthorized(new { error = "Tài khoản không hợp lệ hoặc đã bị khóa." });
        return Ok(user);
    }

    [HttpPost("auth/change-password")]
    public async Task<IActionResult> ChangePasswordAsync([FromBody] ChangePasswordRequest req)
    {
        var cur = CurrentUser;
        if (cur is null) return Unauthorized(new { error = "Chưa đăng nhập." });
        if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 6)
        {
            return BadRequest(new { error = "Mật khẩu mới phải có tối thiểu 6 ký tự." });
        }

        var (user, hash) = await authRepo.FindUserWithHashAsync(cur.Username);
        if (user is null || hash is null || !AuthService.VerifyPassword(req.CurrentPassword ?? "", hash))
        {
            return BadRequest(new { error = "Mật khẩu hiện tại không đúng." });
        }

        var nextHash = AuthService.HashPassword(req.NewPassword);
        await authRepo.UpdatePasswordAsync(user.Username, nextHash, clearMustChange: true);
        return Ok(new { changed = true });
    }

    // --- Admin RBAC: Permissions catalog ---
    [HttpGet("admin/permissions")]
    public IActionResult ListPermissions()
    {
        var cur = CurrentUser;
        if (cur is null) return Unauthorized(new { error = "Chưa đăng nhập." });
        return Ok(AuthService.AllPermissions);
    }

    // --- Admin RBAC: Roles ---
    [HttpGet("admin/roles")]
    public async Task<IActionResult> ListRolesAsync()
    {
        var cur = CurrentUser;
        if (cur is null) return Unauthorized(new { error = "Chưa đăng nhập." });
        if (!cur.HasPermission("admin.roles") && !cur.HasPermission("admin.users"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Không có quyền xem danh sách vai trò." });
        }
        return Ok(await authRepo.ListRolesAsync());
    }

    [HttpPost("admin/roles")]
    public async Task<IActionResult> CreateRoleAsync([FromBody] UpsertRoleRequest req)
    {
        if (RequirePerm("admin.roles") is { } deny) return deny;
        req.RoleCode = (req.RoleCode ?? "").Trim().ToUpperInvariant();
        req.RoleName = (req.RoleName ?? "").Trim();
        if (!Regex.IsMatch(req.RoleCode, "^[A-Z][A-Z0-9_]{1,40}$"))
        {
            return BadRequest(new { error = "Mã vai trò chỉ gồm chữ in hoa, số, gạch dưới (VD: LEAD_QC)." });
        }
        if (string.IsNullOrWhiteSpace(req.RoleName))
        {
            return BadRequest(new { error = "Tên vai trò không được để trống." });
        }

        var (ok, err, role) = await authRepo.CreateRoleAsync(req);
        return ok ? Ok(role) : Conflict(new { error = err });
    }

    [HttpPut("admin/roles/{roleCode}")]
    public async Task<IActionResult> UpdateRoleAsync([FromRoute] string roleCode, [FromBody] UpsertRoleRequest req)
    {
        if (RequirePerm("admin.roles") is { } deny) return deny;
        req.RoleName = (req.RoleName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(req.RoleName))
        {
            return BadRequest(new { error = "Tên vai trò không được để trống." });
        }
        var (ok, err, role) = await authRepo.UpdateRoleAsync(roleCode.Trim().ToUpperInvariant(), req);
        return ok ? Ok(role) : NotFound(new { error = err });
    }

    [HttpDelete("admin/roles/{roleCode}")]
    public async Task<IActionResult> DeleteRoleAsync([FromRoute] string roleCode)
    {
        if (RequirePerm("admin.roles") is { } deny) return deny;
        var (ok, err) = await authRepo.DeleteRoleAsync(roleCode.Trim().ToUpperInvariant());
        return ok ? Ok(new { deleted = true }) : BadRequest(new { error = err });
    }

    // --- Admin RBAC: Users ---
    [HttpGet("admin/users")]
    public async Task<IActionResult> ListUsersAsync()
    {
        if (RequirePerm("admin.users") is { } deny) return deny;
        return Ok(await authRepo.ListUsersAsync());
    }

    [HttpPost("admin/users")]
    public async Task<IActionResult> CreateUserAsync([FromBody] CreateUserRequest req)
    {
        if (RequirePerm("admin.users") is { } deny) return deny;
        req.Username = (req.Username ?? "").Trim().ToLowerInvariant();
        req.FullName = (req.FullName ?? "").Trim();
        req.RoleCode = (req.RoleCode ?? "").Trim().ToUpperInvariant();
        if (!Regex.IsMatch(req.Username, "^[a-z][a-z0-9._-]{2,40}$"))
        {
            return BadRequest(new { error = "Tên đăng nhập từ 3–41 ký tự (chữ thường, số, ., _, -; bắt đầu bằng chữ cái)." });
        }
        if (string.IsNullOrWhiteSpace(req.FullName))
        {
            return BadRequest(new { error = "Họ tên không được để trống." });
        }
        if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 6)
        {
            return BadRequest(new { error = "Mật khẩu phải có tối thiểu 6 ký tự." });
        }

        var (ok, err, user) = await authRepo.CreateUserAsync(req);
        return ok ? Ok(user) : Conflict(new { error = err });
    }

    [HttpPut("admin/users/{username}")]
    public async Task<IActionResult> UpdateUserAsync([FromRoute] string username, [FromBody] UpdateUserRequest req)
    {
        if (RequirePerm("admin.users") is { } deny) return deny;
        req.FullName = (req.FullName ?? "").Trim();
        req.RoleCode = (req.RoleCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(req.FullName))
        {
            return BadRequest(new { error = "Họ tên không được để trống." });
        }
        if (!string.IsNullOrWhiteSpace(req.NewPassword) && req.NewPassword.Length < 6)
        {
            return BadRequest(new { error = "Mật khẩu mới phải có tối thiểu 6 ký tự." });
        }

        var (ok, err, user) = await authRepo.UpdateUserAsync(username.Trim(), req);
        return ok ? Ok(user) : BadRequest(new { error = err });
    }

    [HttpDelete("admin/users/{username}")]
    public async Task<IActionResult> DeleteUserAsync([FromRoute] string username)
    {
        if (RequirePerm("admin.users") is { } deny) return deny;
        var (ok, err) = await authRepo.DeleteUserAsync(username.Trim());
        return ok ? Ok(new { deleted = true }) : BadRequest(new { error = err });
    }
}

