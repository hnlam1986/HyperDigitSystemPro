using System.IO.Compression;
using System.Text;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class SipAipDipPackagerServiceTests
{
    [Fact]
    public void BuildZipPackage_AipHosoContainsDualPdfCsvAndChecksums()
    {
        var phong = new PhongMetadataDto { PhongCode = "PHONG_01", TenPhong = "Phông Sở KH&ĐT" };
        var hoso = new HoSoMetadataDto { HosoCode = "HS001", PhongCode = "PHONG_01", TieuDeHoSo = "Hồ sơ ERP 2026" };
        var vb = new VanBanMetadataDto
        {
            DocumentId = "HS001.0000001",
            DocCode = "HS001.0000001",
            HosoCode = "HS001",
            PhongCode = "PHONG_01",
            SeqNo = 1,
            LoaiVanBan = "Công văn",
            SoKyHieu = "581/CV-VP",
            NgayBanHanh = "08/10/2026",
            CoQuanBanHanh = "Sở Kế hoạch và Đầu tư",
            TrichYeu = "V/v triển khai hệ thống ERP",
            WorkflowState = "SIGNED"
        };

        var input = new PackageFileInput(
            Metadata: vb,
            CleanPdfBytes: Encoding.UTF8.GetBytes("%PDF-1.7 clean"),
            SignedPdfBytes: Encoding.UTF8.GetBytes("%PDF-1.7 signed"),
            OcrJsonBytes: Encoding.UTF8.GetBytes("{\"document_id\":\"HS001.0000001\"}"),
            SignedSha256: "abc");

        var built = SipAipDipPackagerService.BuildZipPackage("AIP_hoso", phong, hoso, [input], []);

        Assert.Equal(64, built.PackageSha256.Length);
        Assert.True(built.ZipBytes.Length > 0);

        using var ms = new MemoryStream(built.ZipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToList();

        Assert.Contains("AIP_hoso_HS001/metadata/tt05_export.csv", names);
        Assert.Contains("AIP_hoso_HS001/pdfa_clean/HS001.0000001.pdf", names);
        Assert.Contains("AIP_hoso_HS001/signed/HS001.0000001.pdf", names);
        Assert.Contains("AIP_hoso_HS001/ocr_json/HS001.0000001.ocr.json", names);
        Assert.Contains("AIP_hoso_HS001/checksums.sha256", names);
        Assert.Contains("AIP_hoso_HS001/package_manifest.json", names);

        // Verify UTF-8 BOM on Excel CSV export
        var csvEntry = zip.GetEntry("AIP_hoso_HS001/metadata/tt05_export.csv")!;
        using var csvStream = csvEntry.Open();
        var bom = new byte[3];
        Assert.Equal(3, csvStream.Read(bom, 0, 3));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bom);
    }
}

