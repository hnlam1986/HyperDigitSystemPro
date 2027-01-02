using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class Tt05MetadataValidatorTests
{
    [Theory]
    [InlineData("08/10/2026", true)]
    [InlineData("31/12/2026", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("2026-10-08", false)]
    [InlineData("31/02/2026", false)]
    [InlineData("8/10/2026", false)]
    public void IsValidDdMmYyyy_ValidatesExpectedDates(string? input, bool expected)
    {
        Assert.Equal(expected, Tt05MetadataValidator.IsValidDdMmYyyy(input));
    }

    [Fact]
    public void BuildDocCode_FormatsSevenDigitSequence()
    {
        Assert.Equal("HS001.0000001", Tt05MetadataValidator.BuildDocCode("HS001", 1));
        Assert.Equal("HS001.0000042", Tt05MetadataValidator.BuildDocCode("HS001", 42));
    }

    [Fact]
    public void ValidateVanBan_SubmitQcRequiresCoreTt05Fields()
    {
        var incomplete = new VanBanMetadataDto
        {
            DocumentId = "HS001.0000001",
            NgayBanHanh = "08/10/2026"
        };
        var res = Tt05MetadataValidator.ValidateVanBan(incomplete, requireForQc: true);
        Assert.False(res.IsValid);
        Assert.Contains(res.Errors, e => e.Contains("loai_van_ban"));
        Assert.Contains(res.Errors, e => e.Contains("trich_yeu"));
        Assert.Contains(res.Errors, e => e.Contains("co_quan_ban_hanh"));
    }

    [Fact]
    public void ValidateVanBan_CompleteDocumentPassesQcValidation()
    {
        var complete = new VanBanMetadataDto
        {
            DocumentId = "HS001.0000001",
            LoaiVanBan = "Công văn",
            SoKyHieu = "581/CV-VP",
            NgayBanHanh = "08/10/2026",
            CoQuanBanHanh = "SỞ KẾ HOẠCH VÀ ĐẦU TƯ",
            TrichYeu = "V/v cung cấp dịch vụ tư vấn triển khai hệ thống ERP"
        };
        var res = Tt05MetadataValidator.ValidateVanBan(complete, requireForQc: true);
        Assert.True(res.IsValid);
        Assert.Empty(res.Errors);
    }
}

