using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Services;
using Npgsql;

namespace Mod04.IndexingApi.Controllers;

public sealed class ServerSignRequest
{
    public string? ActorId { get; set; }
    public string? SignerOrg { get; set; }
    public string? Reason { get; set; }
}

public sealed class BatchSignRequest
{
    public List<string> DocumentIds { get; set; } = [];
    public string? ActorId { get; set; }
    public string? SignerOrg { get; set; }
}

public sealed class CommitLocalSignedRequest
{
    public required string SignedPdfBase64 { get; init; }
    public string? ActorId { get; init; }
    public string? SignerOrg { get; init; }
    public string? CertificateSubject { get; init; }
}

/// <summary>
/// MOD-06 Digital Signature API (SRS 5.6):
///   - Mode 1: Centralized Server HSM/PFX signing (`sign-server`, `batch-sign-server`).
///   - Mode 2: Workstation Windows USB Token via Local Signer Agent 127.0.0.1:5060 (`commit-local-signed`).
///   - Preserves original PDF/A in `pdfa-clean`, stores signed PDF in `signed` bucket after verification.
/// </summary>
[ApiController]
[Route("api/v1/signing")]
public sealed class SigningController(
    IndexingRepository indexingRepository,
    RustFsStorageService storage,
    PadesSignatureService padesService,
    IOptions<IndexingApiOptions> options,
    ILogger<SigningController> logger) : ControllerBase
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    [HttpGet("status")]
    public IActionResult GetServerSigningStatus() => Ok(padesService.GetServerCertificateStatus());

    [HttpGet("queue")]
    public async Task<IActionResult> ListSigningQueueAsync([FromQuery] string? state = null, [FromQuery] int limit = 100)
    {
        await indexingRepository.SyncFromOcrDocumentsAsync();
        limit = Math.Clamp(limit, 1, 200);
        const string sql = """
            SELECT
                v.document_id AS DocumentId,
                v.doc_code AS DocCode,
                v.hoso_code AS HosoCode,
                v.phong_code AS PhongCode,
                v.loai_van_ban AS LoaiVanBan,
                v.so_ky_hieu AS SoKyHieu,
                v.ngay_ban_hanh AS NgayBanHanh,
                v.co_quan_ban_hanh AS CoQuanBanHanh,
                v.trich_yeu AS TrichYeu,
                v.workflow_state AS WorkflowState,
                v.snapshot_hash AS SnapshotHash,
                v.signed_object_key AS SignedObjectKey,
                v.signed_sha256 AS SignedSha256,
                v.signed_by AS SignedBy,
                v.signed_org AS SignedOrg,
                v.signed_at AS SignedAt,
                v.signature_mode AS SignatureMode,
                v.signature_verified AS SignatureVerified,
                v.updated_at AS UpdatedAt
            FROM tt05_van_bans v
            WHERE (@State IS NULL AND v.workflow_state IN ('APPROVED_QC', 'SIGNED'))
               OR (@State IS NOT NULL AND v.workflow_state = @State)
            ORDER BY
                CASE v.workflow_state WHEN 'APPROVED_QC' THEN 1 ELSE 2 END,
                v.updated_at DESC
            LIMIT @Limit;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync(sql, new
        {
            State = string.IsNullOrWhiteSpace(state) || state == "ALL" ? null : state,
            Limit = limit
        });
        return Ok(rows);
    }

    [HttpPost("van-ban/{documentId}/sign-server")]
    public async Task<IActionResult> SignWithServerAsync(
        [FromRoute] string documentId,
        [FromBody] ServerSignRequest? request,
        CancellationToken ct)
    {
        var doc = await indexingRepository.GetVanBanAsync(documentId);
        if (doc is null) return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        if (!string.Equals(doc.WorkflowState, "APPROVED_QC", StringComparison.OrdinalIgnoreCase))
        {
            return UnprocessableEntity(new
            {
                error = $"Chỉ được ký số văn bản ở trạng thái APPROVED_QC (hiện tại: {doc.WorkflowState})."
            });
        }

        var (sourceBytes, _) = await storage.DownloadCleanObjectAsync(doc.PdfaObjectKey, ct);
        var outcome = padesService.SignPdfWithServerCertificate(sourceBytes, request?.SignerOrg, request?.Reason);

        var signedKey = BuildSignedObjectKey(doc.PhongCode, doc.HosoCode, doc.SeqNo);
        await storage.UploadSignedPdfAsync(signedKey, outcome.SignedPdfBytes, ct);

        var actor = request?.ActorId ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "signer-server";
        await CommitSignedMetadataAsync(
            documentId, signedKey, outcome.SignedSha256, actor, outcome.SignerOrg, outcome.Mode, outcome.Verified);

        logger.LogInformation("MOD-06 signed {DocId} via SERVER_PFX_HSM -> signed/{Key}", documentId, signedKey);
        return Ok(new
        {
            document_id = documentId,
            workflow_state = "SIGNED",
            signed_object_key = signedKey,
            signed_sha256 = outcome.SignedSha256,
            signature_verified = outcome.Verified,
            signature_mode = outcome.Mode,
            signed_at = outcome.IsoTimestamp
        });
    }

    [HttpPost("batch-sign-server")]
    public async Task<IActionResult> BatchSignServerAsync([FromBody] BatchSignRequest request, CancellationToken ct)
    {
        var succeeded = new List<string>();
        var failed = new List<object>();

        foreach (var docId in request.DocumentIds.Distinct())
        {
            try
            {
                var doc = await indexingRepository.GetVanBanAsync(docId);
                if (doc is null || !string.Equals(doc.WorkflowState, "APPROVED_QC", StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add(new { document_id = docId, error = "Không ở trạng thái APPROVED_QC." });
                    continue;
                }

                var (sourceBytes, _) = await storage.DownloadCleanObjectAsync(doc.PdfaObjectKey, ct);
                var outcome = padesService.SignPdfWithServerCertificate(sourceBytes, request.SignerOrg);
                var signedKey = BuildSignedObjectKey(doc.PhongCode, doc.HosoCode, doc.SeqNo);
                await storage.UploadSignedPdfAsync(signedKey, outcome.SignedPdfBytes, ct);

                var actor = request.ActorId ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "signer-server";
                await CommitSignedMetadataAsync(
                    docId, signedKey, outcome.SignedSha256, actor, outcome.SignerOrg, outcome.Mode, outcome.Verified);
                succeeded.Add(docId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "CRIT: MOD-06 batch sign failed for {DocId}; original preserved.", docId);
                failed.Add(new { document_id = docId, error = ex.Message });
            }
        }

        return Ok(new
        {
            signed_count = succeeded.Count,
            failed_count = failed.Count,
            succeeded,
            failed
        });
    }

    [HttpPost("van-ban/{documentId}/commit-local-signed")]
    public async Task<IActionResult> CommitLocalTokenSignedAsync(
        [FromRoute] string documentId,
        [FromBody] CommitLocalSignedRequest request,
        CancellationToken ct)
    {
        var doc = await indexingRepository.GetVanBanAsync(documentId);
        if (doc is null) return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        if (!string.Equals(doc.WorkflowState, "APPROVED_QC", StringComparison.OrdinalIgnoreCase))
        {
            return UnprocessableEntity(new
            {
                error = $"Văn bản '{documentId}' không ở trạng thái APPROVED_QC (hiện tại: {doc.WorkflowState})."
            });
        }

        byte[] signedBytes;
        try
        {
            signedBytes = Convert.FromBase64String(request.SignedPdfBase64);
        }
        catch
        {
            return BadRequest(new { error = "SignedPdfBase64 không hợp lệ." });
        }

        bool verified = PadesSignatureService.VerifyPdfSignature(signedBytes);
        if (!verified)
        {
            return UnprocessableEntity(new
            {
                error = "CRIT: Xác minh chữ ký PAdES từ USB Token thất bại — giữ nguyên bản gốc!"
            });
        }

        var signedSha256 = Convert.ToHexString(SHA256.HashData(signedBytes)).ToLowerInvariant();
        var signedKey = BuildSignedObjectKey(doc.PhongCode, doc.HosoCode, doc.SeqNo);
        await storage.UploadSignedPdfAsync(signedKey, signedBytes, ct);

        var actor = request.ActorId ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "signer-usb-token";
        var org = request.SignerOrg ?? request.CertificateSubject ?? options.Value.DefaultSignerOrg;
        await CommitSignedMetadataAsync(
            documentId, signedKey, signedSha256, actor, org, "LOCAL_USB_TOKEN", verified);

        logger.LogInformation("MOD-06 committed LOCAL_USB_TOKEN signed PDF for {DocId} -> signed/{Key}", documentId, signedKey);
        return Ok(new
        {
            document_id = documentId,
            workflow_state = "SIGNED",
            signed_object_key = signedKey,
            signed_sha256 = signedSha256,
            signature_verified = verified,
            signature_mode = "LOCAL_USB_TOKEN"
        });
    }

    [HttpGet("van-ban/{documentId}/signed-pdf")]
    public async Task<IActionResult> GetSignedPdfAsync([FromRoute] string documentId, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var signedKey = await conn.ExecuteScalarAsync<string?>(
            "SELECT signed_object_key FROM tt05_van_bans WHERE document_id = @DocumentId;",
            new { DocumentId = documentId });
        if (string.IsNullOrWhiteSpace(signedKey))
        {
            return NotFound(new { error = $"Văn bản '{documentId}' chưa được ký số." });
        }

        var (data, _) = await storage.DownloadSignedObjectAsync(signedKey, ct);
        return File(data, "application/pdf", enableRangeProcessing: true);
    }

    private static string BuildSignedObjectKey(string phongCode, string hosoCode, int seqNo) =>
        $"{phongCode}/{hosoCode}/{seqNo:D7}.signed.pdf";

    private async Task CommitSignedMetadataAsync(
        string documentId,
        string signedObjectKey,
        string signedSha256,
        string actorId,
        string signerOrg,
        string mode,
        bool verified)
    {
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync("""
            UPDATE tt05_van_bans
            SET workflow_state = 'SIGNED',
                signed_object_key = @SignedObjectKey,
                signed_sha256 = @SignedSha256,
                signed_by = @ActorId,
                signed_org = @SignerOrg,
                signed_at = NOW(),
                signature_mode = @Mode,
                signature_verified = @Verified,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new
        {
            DocumentId = documentId,
            SignedObjectKey = signedObjectKey,
            SignedSha256 = signedSha256,
            ActorId = actorId,
            SignerOrg = signerOrg,
            Mode = mode,
            Verified = verified
        }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET workflow_state = 'SIGNED',
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @DocumentId, 'PADES_SIGNED', @ActorId, @ActorIp, CAST(@Payload AS jsonb));
            """, new
        {
            DocumentId = documentId,
            ActorId = actorId,
            ActorIp = actorIp,
            Payload = JsonSerializer.Serialize(new
            {
                workflow_state = "SIGNED",
                signed_object_key = signedObjectKey,
                signed_sha256 = signedSha256,
                signature_mode = mode,
                signer_org = signerOrg,
                signature_verified = verified
            })
        }, tx);

        await tx.CommitAsync();
    }
}

