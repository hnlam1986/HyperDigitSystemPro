using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mod04.IndexingApi.Contracts;

namespace Mod04.IndexingApi.Services;

public sealed class QcFieldCheckDto
{
    public string FieldKey { get; set; } = string.Empty;
    public string Status { get; set; } = "PASSED"; // PASSED or FAILED
    public string? Comment { get; set; }
}

public sealed class QcReviewRequest
{
    public string ReviewerId { get; set; } = "qc-01";
    public List<QcFieldCheckDto> FieldChecks { get; set; } = [];
    public string? OverallNote { get; set; }
}

public sealed class QcFieldIssueRecord
{
    public long IssueId { get; set; }
    public string DocumentId { get; set; } = string.Empty;
    public string FieldKey { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Comment { get; set; }
    public string ReviewerId { get; set; } = string.Empty;
    public bool Resolved { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class AuditLogRecord
{
    public long AuditId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string ActorId { get; set; } = string.Empty;
    public string? ActorIp { get; set; }
    public string? NewValues { get; set; }
    public DateTime CreatedAt { get; set; }
}

public static class QcSnapshotService
{
    /// <summary>
    /// Computes deterministic SHA-256 snapshot hash over approved TT05 metadata + PDF/A object key
    /// to lock the document before MOD-06 PAdES digital signing.
    /// </summary>
    public static string ComputeSnapshotHash(VanBanMetadataDto doc)
    {
        var canonical = new
        {
            doc.DocumentId,
            doc.DocCode,
            doc.HosoCode,
            doc.PhongCode,
            doc.SeqNo,
            doc.PageStart,
            doc.PageEnd,
            doc.LoaiVanBan,
            doc.SoKyHieu,
            doc.NgayBanHanh,
            doc.CoQuanBanHanh,
            doc.TrichYeu,
            doc.NgonNgu,
            doc.DoMat,
            doc.DoKhan,
            doc.NguoiKy,
            doc.ChucVuNguoiKy,
            doc.PdfaObjectKey
        };
        var json = JsonSerializer.Serialize(canonical, Mod04JsonDefaults.Options);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool HasFailedFields(IEnumerable<QcFieldCheckDto> checks) =>
        checks.Any(c => string.Equals(c.Status, "FAILED", StringComparison.OrdinalIgnoreCase));
}

