using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mod04.IndexingApi.Contracts;

public static class Mod04JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };
}

/// <summary>Cấp 1 — Phông lưu trữ (13 trường chuẩn TT05/2025/TT-BNV + dynamic_fields JSONB).</summary>
public sealed class PhongMetadataDto
{
    public string PhongCode { get; set; } = string.Empty;
    public string? TenPhong { get; set; }
    public string? CoQuanLuuTru { get; set; }
    public string? MaCoQuanLuuTru { get; set; }
    public string? LichSuDonVi { get; set; }
    public string? ThoiGianTaiLieu { get; set; }
    public int? TongSoHoSo { get; set; }
    public int? TongSoVanBan { get; set; }
    public double? SoMetGia { get; set; }
    public string? NgonNguChinh { get; set; } = "Tiếng Việt";
    public string? CongCuTraCuu { get; set; }
    public string? TinhTrangVatLy { get; set; } = "Bình thường";
    public string? GhiChu { get; set; }
    public Dictionary<string, string?> DynamicFields { get; set; } = new();
    public int RowVersion { get; set; } = 1;
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Cấp 2 — Hồ sơ lưu trữ (18 trường chuẩn TT05/2025/TT-BNV + dynamic_fields JSONB).</summary>
public sealed class HoSoMetadataDto
{
    public string HosoCode { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string? MucLucSo { get; set; }
    public string? HopSo { get; set; }
    public string? HoSoSo { get; set; }
    public string? TieuDeHoSo { get; set; }
    public string? ThoiGianBatDau { get; set; }
    public string? ThoiGianKetThuc { get; set; }
    public string? ThoiHanBaoQuan { get; set; } = "Vĩnh viễn";
    public string? CheDoSuDung { get; set; } = "Hạn chế";
    public string? NgonNgu { get; set; } = "Tiếng Việt";
    public int? SoLuongTo { get; set; }
    public int? SoLuongVanBan { get; set; }
    public string? KyHieuThongTin { get; set; }
    public string? TuKhoa { get; set; }
    public string? TinhTrangVatLy { get; set; } = "Bình thường";
    public string? NguoiLapHoSo { get; set; }
    public string? GhiChu { get; set; }
    public Dictionary<string, string?> DynamicFields { get; set; } = new();
    public string WorkflowState { get; set; } = "READY_FOR_INDEXING";
    public int RowVersion { get; set; } = 1;
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Cấp 3 — Văn bản lưu trữ (21 trường chuẩn TT05/2025/TT-BNV + dynamic_fields JSONB).</summary>
public sealed class VanBanMetadataDto
{
    public string DocumentId { get; set; } = string.Empty;
    public string DocCode { get; set; } = string.Empty;
    public string HosoCode { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string JobId { get; set; } = string.Empty;
    public int SeqNo { get; set; }
    public int PageStart { get; set; }
    public int PageEnd { get; set; }
    public int SoTo { get; set; }
    public string? LoaiVanBan { get; set; }
    public string? SoKyHieu { get; set; }
    public string? NgayBanHanh { get; set; }
    public string? CoQuanBanHanh { get; set; }
    public string? TrichYeu { get; set; }
    public string? NgonNgu { get; set; } = "Tiếng Việt";
    public string? SoTrang { get; set; }
    public string? DoMat { get; set; } = "Thường";
    public string? DoKhan { get; set; } = "Thường";
    public string? MucDoTinCay { get; set; } = "Bản chính";
    public string? NguoiKy { get; set; }
    public string? ChucVuNguoiKy { get; set; }
    public string? NoiNhan { get; set; }
    public string? TuKhoa { get; set; }
    public string? TinhTrangVatLy { get; set; } = "Bình thường";
    public string? ButTich { get; set; }
    public string? GhiChu { get; set; }
    public Dictionary<string, string?> DynamicFields { get; set; } = new();
    public string PdfaObjectKey { get; set; } = string.Empty;
    public string OcrJsonKey { get; set; } = string.Empty;
    public bool PdfaValid { get; set; }
    public double SplitConfidence { get; set; }
    public bool LowConfidenceFlag { get; set; }
    public bool RescanReviewRequired { get; set; }
    public string? RescanReviewNote { get; set; }
    public string WorkflowState { get; set; } = "READY_FOR_INDEXING";
    public int RowVersion { get; set; } = 1;
    public DateTime UpdatedAt { get; set; }
}

public sealed class HoSoQueueItemDto
{
    public string HosoCode { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string? TieuDeHoSo { get; set; }
    public int TotalDocs { get; set; }
    public int IndexedDocs { get; set; }
    public int PendingQcDocs { get; set; }
    public int LowConfidenceDocs { get; set; }
    public string WorkflowState { get; set; } = "READY_FOR_INDEXING";
    public LockInfoDto? ActiveLock { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class LockInfoDto
{
    public string HosoCode { get; set; } = string.Empty;
    public string LockedBy { get; set; } = string.Empty;
    public DateTimeOffset AcquiredAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class LockRequest
{
    public string UserId { get; set; } = "indexer-01";
}

public sealed class SubmitQcRequest
{
    public string ActorId { get; set; } = "indexer-01";
    public string? Note { get; set; }
}

public sealed class RenumberRequest
{
    public List<string> OrderedDocumentIds { get; set; } = [];
    public string ActorId { get; set; } = "indexer-01";
}

public sealed class ConfirmSplitRequest
{
    public string? ActorId { get; set; }
    public string? Note { get; set; }
}

public sealed class MergePreviousRequest
{
    public string? ActorId { get; set; }
}

public sealed class SplitAtPageRequest
{
    public int SplitAtPage { get; set; }
    public string? ActorId { get; set; }
}

public sealed class LookupCatalogItemDto
{
    public string Category { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int SortOrder { get; set; }
}

public sealed class MetadataFieldDefinitionDto
{
    public string Level { get; set; } = "vanban"; // phong | hoso | vanban
    public string FieldKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string FieldType { get; set; } = "text"; // text | textarea | number | date | readonly
    public string? DatalistCat { get; set; }
    public string? Placeholder { get; set; }
    public bool IsSystem { get; set; }
    public bool IsRequired { get; set; }
    public bool IsVisible { get; set; } = true;
    public int ColSpan { get; set; } = 1;
    public int SortOrder { get; set; } = 100;
}

public sealed class UpsertFieldDefinitionRequest
{
    public string Level { get; set; } = "vanban";
    public string FieldKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string FieldType { get; set; } = "text";
    public string? DatalistCat { get; set; }
    public string? Placeholder { get; set; }
    public bool IsRequired { get; set; }
    public bool IsVisible { get; set; } = true;
    public int ColSpan { get; set; } = 1;
    public int SortOrder { get; set; } = 220;
}

public sealed class HoSoWorkspaceResponse
{
    public required PhongMetadataDto Phong { get; init; }
    public required HoSoMetadataDto HoSo { get; init; }
    public required List<VanBanMetadataDto> VanBans { get; init; }
    public LockInfoDto? ActiveLock { get; init; }
    public required Dictionary<string, List<LookupCatalogItemDto>> Lookups { get; init; }
    public List<MetadataFieldDefinitionDto> FieldSchemas { get; init; } = [];
}

