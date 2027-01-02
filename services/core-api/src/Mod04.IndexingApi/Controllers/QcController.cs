using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Hubs;
using Mod04.IndexingApi.Services;
using Npgsql;

namespace Mod04.IndexingApi.Controllers;

/// <summary>
/// MOD-05 — QC, Issue &amp; Audit API (SRS 5.5): field-level PASSED/FAILED review,
/// SignalR QcRejected / QcApproved notifications, SHA-256 snapshot lock, and immutable audit trail.
/// </summary>
[ApiController]
[Route("api/v1/qc")]
public sealed class QcController(
    IndexingRepository indexingRepository,
    IOptions<IndexingApiOptions> options,
    IHubContext<QcEventsHub> qcHub,
    ILogger<QcController> logger) : ControllerBase
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    [HttpGet("queue")]
    public async Task<IActionResult> ListQcQueueAsync([FromQuery] string? state = null, [FromQuery] int limit = 100)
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
                v.assigned_to_user_id AS AssignedToUserId,
                v.snapshot_hash AS SnapshotHash,
                v.qc_reviewed_by AS QcReviewedBy,
                v.qc_reviewed_at AS QcReviewedAt,
                v.low_confidence_flag AS LowConfidenceFlag,
                v.updated_at AS UpdatedAt,
                (SELECT COUNT(*)::int FROM qc_field_issues i WHERE i.document_id = v.document_id AND i.status = 'FAILED' AND i.resolved = FALSE) AS OpenIssueCount
            FROM tt05_van_bans v
            WHERE (@State IS NULL AND v.workflow_state IN ('PENDING_QC', 'REJECTED_FIELD_LEVEL', 'APPROVED_QC'))
               OR (@State IS NOT NULL AND v.workflow_state = @State)
            ORDER BY
                CASE v.workflow_state WHEN 'PENDING_QC' THEN 1 WHEN 'REJECTED_FIELD_LEVEL' THEN 2 ELSE 3 END,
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

    [HttpGet("van-ban/{documentId}")]
    public async Task<IActionResult> GetQcDetailAsync([FromRoute] string documentId)
    {
        var doc = await indexingRepository.GetVanBanAsync(documentId);
        if (doc is null) return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });

        await using var conn = CreateConnection();
        var issues = (await conn.QueryAsync<QcFieldIssueRecord>("""
            SELECT issue_id AS IssueId, document_id AS DocumentId, field_key AS FieldKey,
                   status AS Status, comment AS Comment, reviewer_id AS ReviewerId,
                   resolved AS Resolved, created_at AS CreatedAt
            FROM qc_field_issues
            WHERE document_id = @DocumentId
            ORDER BY created_at DESC
            LIMIT 100;
            """, new { DocumentId = documentId })).ToList();

        var metaExtra = await conn.QuerySingleOrDefaultAsync<dynamic>("""
            SELECT assigned_to_user_id AS assignedtouserid, snapshot_hash AS snapshothash,
                   qc_reviewed_by AS qcreviewedby, qc_reviewed_at AS qcreviewedat
            FROM tt05_van_bans
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId });

        var audits = (await conn.QueryAsync<AuditLogRecord>("""
            SELECT audit_id AS AuditId, entity_type AS EntityType, entity_id AS EntityId,
                   action AS Action, actor_id AS ActorId, actor_ip AS ActorIp,
                   new_values::text AS NewValues, created_at AS CreatedAt
            FROM audit_logs
            WHERE entity_id = @DocumentId
            ORDER BY created_at DESC
            LIMIT 50;
            """, new { DocumentId = documentId })).ToList();

        return Ok(new
        {
            document = doc,
            assigned_to_user_id = (string?)metaExtra?.assignedtouserid,
            snapshot_hash = (string?)metaExtra?.snapshothash,
            qc_reviewed_by = (string?)metaExtra?.qcreviewedby,
            qc_reviewed_at = (DateTime?)metaExtra?.qcreviewedat,
            issues,
            audit_logs = audits
        });
    }

    [HttpPost("van-ban/{documentId}/review")]
    public async Task<IActionResult> ReviewVanBanAsync([FromRoute] string documentId, [FromBody] QcReviewRequest request)
    {
        var doc = await indexingRepository.GetVanBanAsync(documentId);
        if (doc is null) return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });

        var reviewerId = string.IsNullOrWhiteSpace(request.ReviewerId)
            ? (Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "qc-01")
            : request.ReviewerId.Trim();
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        bool hasFailed = QcSnapshotService.HasFailedFields(request.FieldChecks);
        string nextState = hasFailed ? "REJECTED_FIELD_LEVEL" : "APPROVED_QC";
        string? snapshotHash = hasFailed ? null : QcSnapshotService.ComputeSnapshotHash(doc);

        if (!hasFailed)
        {
            var val = Tt05MetadataValidator.ValidateVanBan(doc, requireForQc: true);
            if (!val.IsValid)
            {
                return UnprocessableEntity(new
                {
                    error = "Không thể duyệt APPROVED_QC vì văn bản thiếu trường bắt buộc TT05.",
                    errors = val.Errors
                });
            }
        }

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Mark previous open issues as resolved before recording the new review round
        await conn.ExecuteAsync(
            "UPDATE qc_field_issues SET resolved = TRUE WHERE document_id = @DocumentId AND resolved = FALSE;",
            new { DocumentId = documentId }, tx);

        foreach (var check in request.FieldChecks)
        {
            var normalizedStatus = string.Equals(check.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                ? "FAILED"
                : "PASSED";
            if (normalizedStatus == "FAILED" || !string.IsNullOrWhiteSpace(check.Comment))
            {
                await conn.ExecuteAsync("""
                    INSERT INTO qc_field_issues (document_id, field_key, status, comment, reviewer_id, resolved)
                    VALUES (@DocumentId, @FieldKey, @Status, @Comment, @ReviewerId, @Resolved);
                    """, new
                {
                    DocumentId = documentId,
                    FieldKey = check.FieldKey,
                    Status = normalizedStatus,
                    check.Comment,
                    ReviewerId = reviewerId,
                    Resolved = normalizedStatus == "PASSED"
                }, tx);
            }
        }

        await conn.ExecuteAsync("""
            UPDATE tt05_van_bans
            SET workflow_state = @NextState,
                snapshot_hash = COALESCE(@SnapshotHash, snapshot_hash),
                qc_reviewed_by = @ReviewerId,
                qc_reviewed_at = NOW(),
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new
        {
            DocumentId = documentId,
            NextState = nextState,
            SnapshotHash = snapshotHash,
            ReviewerId = reviewerId
        }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET workflow_state = @NextState,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId, NextState = nextState }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @DocumentId, @Action, @ReviewerId, @ActorIp, CAST(@Payload AS jsonb));
            """, new
        {
            DocumentId = documentId,
            Action = hasFailed ? "QC_REJECTED" : "QC_APPROVED",
            ReviewerId = reviewerId,
            ActorIp = actorIp,
            Payload = JsonSerializer.Serialize(new
            {
                workflow_state = nextState,
                snapshot_hash = snapshotHash,
                overall_note = request.OverallNote,
                failed_fields = request.FieldChecks
                    .Where(c => string.Equals(c.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
                    .Select(c => new { c.FieldKey, c.Comment })
                    .ToList()
            })
        }, tx);

        await tx.CommitAsync();

        var signalPayload = new
        {
            document_id = documentId,
            doc_code = doc.DocCode,
            hoso_code = doc.HosoCode,
            workflow_state = nextState,
            snapshot_hash = snapshotHash,
            reviewer_id = reviewerId,
            overall_note = request.OverallNote,
            failed_fields = request.FieldChecks
                .Where(c => string.Equals(c.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
                .ToList(),
            timestamp = DateTimeOffset.UtcNow
        };

        await qcHub.Clients.All.SendAsync(hasFailed ? "QcRejected" : "QcApproved", signalPayload);
        logger.LogInformation("QC review completed for {DocId}: state={State} by {Reviewer}", documentId, nextState, reviewerId);

        return Ok(signalPayload);
    }
}

