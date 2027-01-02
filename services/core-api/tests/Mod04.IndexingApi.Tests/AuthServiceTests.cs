using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class AuthServiceTests
{
    private static AuthService CreateService() =>
        new(Options.Create(new IndexingApiOptions
        {
            JwtSecret = "UnitTest-Super-Secret-Key-1234567890!",
            JwtExpireMinutes = 60
        }));

    [Fact]
    public void HashAndVerifyPassword_SucceedsForCorrectPasswordAndRejectsWrong()
    {
        var hash = AuthService.HashPassword("Admin@123456");
        Assert.StartsWith("PBKDF2$100000$", hash);
        Assert.True(AuthService.VerifyPassword("Admin@123456", hash));
        Assert.False(AuthService.VerifyPassword("WrongPass!", hash));
    }

    [Fact]
    public void IssueAndValidateJwt_PreservesRoleAndPermissionsAndRejectsTamperedToken()
    {
        var svc = CreateService();
        var user = new UserDto
        {
            Username = "indexer01",
            FullName = "Biên mục viên 01",
            RoleCode = "INDEXER",
            Permissions = ["indexing.work"]
        };

        var (token, exp) = svc.IssueJwt(user);
        Assert.True(exp > DateTime.UtcNow.AddMinutes(50));

        var parsed = svc.ValidateJwt(token);
        Assert.NotNull(parsed);
        Assert.Equal("indexer01", parsed!.Username);
        Assert.Equal("INDEXER", parsed.RoleCode);
        Assert.True(parsed.HasPermission("indexing.work"));
        Assert.False(parsed.HasPermission("admin.users"));

        // Tamper signature
        var tampered = token[..^2] + "XX";
        Assert.Null(svc.ValidateJwt(tampered));
    }
}

