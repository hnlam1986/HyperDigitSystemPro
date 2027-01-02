using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class QcSnapshotServiceTests
{
    [Fact]
    public void ComputeSnapshotHash_IsDeterministicSha256Hex()
    {
        var doc = new VanBanMetadataDto
        {
            DocumentId = "HS001.0000001",
            DocCode = "HS001.0000001",
            HosoCode = "HS001",
            PhongCode = "PHONG_01",
            SeqNo = 1,
            PageStart = 1,
            PageEnd = 2,
            LoaiVanBan = "Công văn",
            SoKyHieu = "581/CV-VP",
            NgayBanHanh = "08/10/2026",
            CoQuanBanHanh = "SỞ KẾ HOẠCH VÀ ĐẦU TƯ",
            TrichYeu = "V/v triển khai hệ thống ERP",
            PdfaObjectKey = "PHONG_01/HS001/0000001.pdf"
        };

        var hash1 = QcSnapshotService.ComputeSnapshotHash(doc);
        var hash2 = QcSnapshotService.ComputeSnapshotHash(doc);
        Assert.Equal(64, hash1.Length);
        Assert.Equal(hash1, hash2);

        doc.SoKyHieu = "582/CV-VP";
        var hash3 = QcSnapshotService.ComputeSnapshotHash(doc);
        Assert.NotEqual(hash1, hash3);
    }

    [Fact]
    public void HasFailedFields_DetectsFieldLevelRejection()
    {
        Assert.False(QcSnapshotService.HasFailedFields([
            new QcFieldCheckDto { FieldKey = "so_ky_hieu", Status = "PASSED" },
            new QcFieldCheckDto { FieldKey = "ngay_ban_hanh", Status = "PASSED" }
        ]));

        Assert.True(QcSnapshotService.HasFailedFields([
            new QcFieldCheckDto { FieldKey = "so_ky_hieu", Status = "PASSED" },
            new QcFieldCheckDto { FieldKey = "ngay_ban_hanh", Status = "FAILED", Comment = "Sai ngày" }
        ]));
    }
}

