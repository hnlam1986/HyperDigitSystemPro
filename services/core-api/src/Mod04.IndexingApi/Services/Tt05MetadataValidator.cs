using System.Globalization;
using System.Text.RegularExpressions;
using Mod04.IndexingApi.Contracts;

namespace Mod04.IndexingApi.Services;

public sealed record MetadataValidationResult(bool IsValid, IReadOnlyList<string> Errors);

/// <summary>
/// Validates TT05/2025/TT-BNV metadata rules: UTF-8 non-control text, dd/MM/yyyy dates,
/// required fields before PENDING_QC submission, and doc_code format [Mahoso].[Sothutu_7_so].
/// </summary>
public static partial class Tt05MetadataValidator
{
    [GeneratedRegex(@"^(0[1-9]|[12][0-9]|3[01])/(0[1-9]|1[0-2])/\d{4}$")]
    private static partial Regex DateDdMmYyyyRegex();

    public static bool IsValidDdMmYyyy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        if (!DateDdMmYyyyRegex().IsMatch(trimmed)) return false;
        return DateTime.TryParseExact(
            trimmed,
            "dd/MM/yyyy",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);
    }

    public static string BuildDocCode(string hosoCode, int seqNo)
    {
        var safeHoso = string.IsNullOrWhiteSpace(hosoCode) ? "HOSO" : hosoCode.Trim();
        var safeSeq = Math.Max(1, seqNo);
        return $"{safeHoso}.{safeSeq:D7}";
    }

    public static MetadataValidationResult ValidateHoSo(HoSoMetadataDto dto)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(dto.HosoCode))
            errors.Add("hoso_code không được để trống.");
        if (!IsValidDdMmYyyy(dto.ThoiGianBatDau))
            errors.Add("thoi_gian_bat_dau phải đúng định dạng dd/MM/yyyy.");
        if (!IsValidDdMmYyyy(dto.ThoiGianKetThuc))
            errors.Add("thoi_gian_ket_thuc phải đúng định dạng dd/MM/yyyy.");
        return new MetadataValidationResult(errors.Count == 0, errors);
    }

    public static MetadataValidationResult ValidateVanBan(VanBanMetadataDto dto, bool requireForQc)
    {
        var errors = new List<string>();

        if (!IsValidDdMmYyyy(dto.NgayBanHanh))
        {
            errors.Add("ngay_ban_hanh phải đúng định dạng dd/MM/yyyy (ví dụ: 08/10/2026).");
        }

        if (requireForQc)
        {
            if (string.IsNullOrWhiteSpace(dto.LoaiVanBan))
                errors.Add("loai_van_ban là trường bắt buộc khi gửi duyệt QC.");
            if (string.IsNullOrWhiteSpace(dto.TrichYeu))
                errors.Add("trich_yeu là trường bắt buộc khi gửi duyệt QC.");
            if (string.IsNullOrWhiteSpace(dto.CoQuanBanHanh))
                errors.Add("co_quan_ban_hanh là trường bắt buộc khi gửi duyệt QC.");
            if (string.IsNullOrWhiteSpace(dto.NgayBanHanh))
                errors.Add("ngay_ban_hanh là trường bắt buộc khi gửi duyệt QC.");
        }

        return new MetadataValidationResult(errors.Count == 0, errors);
    }
}

