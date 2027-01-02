using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mod04.IndexingApi.Contracts;

namespace Mod04.IndexingApi.Services;

public sealed record PackageFileInput(
    VanBanMetadataDto Metadata,
    byte[]? CleanPdfBytes,
    byte[]? SignedPdfBytes,
    byte[]? OcrJsonBytes,
    string? SignedSha256);

public sealed record BuiltPackageOutcome(
    byte[] ZipBytes,
    string PackageSha256,
    int FileCount,
    Dictionary<string, string> EntryChecksums);

/// <summary>
/// MOD-07 Archival Packager (SRS 5.7): builds TT05/2025/TT-BNV SIP, DIP, and AIP_hoso ZIP packages
/// with UTF-8 BOM Excel-ready CSV metadata, dual PDF/A (clean + signed), OCR JSON, and SHA-256 manifest.
/// </summary>
public static class SipAipDipPackagerService
{
    public static string NormalizePackageType(string? raw)
    {
        var upper = (raw ?? "AIP_hoso").Trim().ToUpperInvariant();
        return upper switch
        {
            "SIP" => "SIP",
            "DIP" => "DIP",
            _ => "AIP_hoso"
        };
    }

    public static byte[] BuildUtf8ExcelCsv(PhongMetadataDto phong, HoSoMetadataDto hoso, IReadOnlyList<VanBanMetadataDto> docs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("STT,Ma_Phong,Ma_Ho_So,Tieu_De_Ho_So,Ma_Van_Ban,Loai_Van_Ban,So_Ky_Hieu,Ngay_Ban_Hanh,Co_Quan_Ban_Hanh,Trich_Yeu,So_Trang,So_To,Ngon_Ngu,Do_Mat,Nguoi_Ky,Trang_Thai");

        foreach (var d in docs.OrderBy(x => x.SeqNo))
        {
            sb.AppendLine(string.Join(",",
                d.SeqNo,
                Csv(phong.PhongCode),
                Csv(hoso.HosoCode),
                Csv(hoso.TieuDeHoSo),
                Csv(d.DocCode),
                Csv(d.LoaiVanBan),
                Csv(d.SoKyHieu),
                Csv(d.NgayBanHanh),
                Csv(d.CoQuanBanHanh),
                Csv(d.TrichYeu),
                Csv(d.SoTrang),
                d.SoTo,
                Csv(d.NgonNgu),
                Csv(d.DoMat),
                Csv(d.NguoiKy),
                Csv(d.WorkflowState)));
        }

        // UTF-8 with BOM so Microsoft Excel on Windows opens Vietnamese UTF-8 cleanly without mojibake
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes(sb.ToString())];
    }

    public static BuiltPackageOutcome BuildZipPackage(
        string packageType,
        PhongMetadataDto phong,
        HoSoMetadataDto hoso,
        IReadOnlyList<PackageFileInput> documents,
        IReadOnlyList<object>? auditTrail = null)
    {
        var normType = NormalizePackageType(packageType);
        var rootFolder = $"{normType}_{SanitizePathSegment(hoso.HosoCode)}";
        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void AddEntry(string relativePath, byte[] data)
            {
                var fullPath = $"{rootFolder}/{relativePath}";
                var entry = zip.CreateEntry(fullPath, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(data, 0, data.Length);
                checksums[relativePath] = ComputeSha256Hex(data);
            }

            // 1. Metadata files (JSON + Excel UTF-8 BOM CSV)
            AddEntry("metadata/phong.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(phong, new JsonSerializerOptions { WriteIndented = true })));
            AddEntry("metadata/hoso.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hoso, new JsonSerializerOptions { WriteIndented = true })));
            AddEntry("metadata/tt05_export.csv", BuildUtf8ExcelCsv(phong, hoso, documents.Select(d => d.Metadata).ToList()));

            if (normType == "AIP_hoso" && auditTrail is not null)
            {
                AddEntry("metadata/audit_trail.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(auditTrail, new JsonSerializerOptions { WriteIndented = true })));
            }

            // 2. Document binaries per OAIS package type (SIP / DIP / AIP_hoso)
            foreach (var item in documents.OrderBy(x => x.Metadata.SeqNo))
            {
                var baseName = SanitizePathSegment(item.Metadata.DocCode);
                if (normType is "SIP" or "AIP_hoso")
                {
                    if (item.CleanPdfBytes is { Length: > 0 })
                        AddEntry($"pdfa_clean/{baseName}.pdf", item.CleanPdfBytes);
                    if (item.OcrJsonBytes is { Length: > 0 })
                        AddEntry($"ocr_json/{baseName}.ocr.json", item.OcrJsonBytes);
                }

                if (normType is "DIP" or "AIP_hoso")
                {
                    if (item.SignedPdfBytes is { Length: > 0 })
                        AddEntry($"signed/{baseName}.pdf", item.SignedPdfBytes);
                }
            }

            // 3. checksums.sha256 & package_manifest.json
            var shaLines = string.Join("\n", checksums.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value}  {kv.Key}")) + "\n";
            var shaBytes = Encoding.UTF8.GetBytes(shaLines);
            var shaEntry = zip.CreateEntry($"{rootFolder}/checksums.sha256", CompressionLevel.Optimal);
            using (var s = shaEntry.Open()) s.Write(shaBytes, 0, shaBytes.Length);

            var manifest = new
            {
                standard = "TT05/2025/TT-BNV",
                package_type = normType,
                phong_code = phong.PhongCode,
                hoso_code = hoso.HosoCode,
                document_count = documents.Count,
                file_count = checksums.Count + 2,
                generated_at = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-ddTHH:mm:ss+07:00"),
                files = checksums
            };
            var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            var mEntry = zip.CreateEntry($"{rootFolder}/package_manifest.json", CompressionLevel.Optimal);
            using (var s = mEntry.Open()) s.Write(manifestBytes, 0, manifestBytes.Length);
        }

        var zipBytes = ms.ToArray();
        return new BuiltPackageOutcome(
            ZipBytes: zipBytes,
            PackageSha256: ComputeSha256Hex(zipBytes),
            FileCount: checksums.Count + 2,
            EntryChecksums: checksums);
    }

    public static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Csv(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "\"\"";
        return $"\"{val.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ")}\"";
    }

    private static string SanitizePathSegment(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }
        return sb.ToString();
    }
}
