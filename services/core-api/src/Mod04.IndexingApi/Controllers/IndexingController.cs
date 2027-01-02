using Microsoft.AspNetCore.Mvc;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Services;

namespace Mod04.IndexingApi.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class IndexingController(
    IndexingRepository repository,
    RedisHoSoLockService lockService,
    RustFsStorageService storage,
    DocumentSplitService splitService,
    ILogger<IndexingController> logger) : ControllerBase
{
    private AuthenticatedUser? CurrentUser =>
        HttpContext.Items.TryGetValue("AuthUser", out var u) ? u as AuthenticatedUser : null;

    private string GetActorId() =>
        CurrentUser?.Username ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "indexer-01";

    private int? ParseIfMatchVersion()
    {
        var raw = Request.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
        return int.TryParse(raw, out var ver) ? ver : null;
    }

    [HttpGet("ho-so/queue")]
    public async Task<IActionResult> ListQueueAsync([FromQuery] string? state = null, [FromQuery] int limit = 100)
    {
        var items = await repository.ListHoSoQueueAsync(string.IsNullOrWhiteSpace(state) || state == "ALL" ? null : state, limit);
        foreach (var item in items)
        {
            item.ActiveLock = await lockService.GetLockAsync(item.HosoCode);
        }
        return Ok(items);
    }

    [HttpGet("ho-so/{hosoCode}/workspace")]
    public async Task<IActionResult> GetWorkspaceAsync([FromRoute] string hosoCode)
    {
        var (phong, hoso, vanBans) = await repository.GetWorkspaceAsync(hosoCode);
        if (hoso is null || phong is null)
        {
            return NotFound(new { error = $"Không tìm thấy hồ sơ '{hosoCode}'." });
        }

        var activeLock = await lockService.GetLockAsync(hosoCode);
        var lookups = await repository.GetLookupsAsync();
        var fieldSchemas = await repository.ListFieldDefinitionsAsync();
        return Ok(new HoSoWorkspaceResponse
        {
            Phong = phong,
            HoSo = hoso,
            VanBans = vanBans,
            ActiveLock = activeLock,
            Lookups = lookups,
            FieldSchemas = fieldSchemas
        });
    }

    [HttpPost("ho-so/{hosoCode}/lock")]
    [HttpPost("ho-so/{hosoCode}/lock/heartbeat")]
    public async Task<IActionResult> AcquireOrRenewLockAsync([FromRoute] string hosoCode, [FromBody] LockRequest? request)
    {
        var userId = request?.UserId ?? GetActorId();
        var (acquired, info) = await lockService.TryAcquireOrRenewAsync(hosoCode, userId);
        if (!acquired)
        {
            return StatusCode(StatusCodes.Status423Locked, new
            {
                error = $"Hồ sơ '{hosoCode}' đang được khóa biên mục bởi '{info.LockedBy}'.",
                active_lock = info
            });
        }
        return Ok(info);
    }

    [HttpDelete("ho-so/{hosoCode}/lock")]
    public async Task<IActionResult> ReleaseLockAsync([FromRoute] string hosoCode, [FromQuery] string? userId = null)
    {
        var actor = userId ?? GetActorId();
        var released = await lockService.ReleaseAsync(hosoCode, actor);
        return released ? Ok(new { released = true }) : StatusCode(StatusCodes.Status423Locked, new { error = "Không thể mở khóa hồ sơ của người khác." });
    }

    [HttpPut("phong/{phongCode}")]
    public async Task<IActionResult> UpdatePhongAsync([FromRoute] string phongCode, [FromBody] PhongMetadataDto dto)
    {
        var (updated, curVer) = await repository.UpdatePhongAsync(
            phongCode, dto, ParseIfMatchVersion(), GetActorId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!updated)
        {
            return Conflict(new
            {
                error = "Xung đột phiên bản (Optimistic Concurrency). Vui lòng tải lại dữ liệu mới nhất.",
                current_row_version = curVer
            });
        }
        return Ok(new { phong_code = phongCode, row_version = curVer });
    }

    [HttpPut("ho-so/{hosoCode}")]
    public async Task<IActionResult> UpdateHoSoAsync([FromRoute] string hosoCode, [FromBody] HoSoMetadataDto dto)
    {
        dto.HosoCode = hosoCode;
        var val = Tt05MetadataValidator.ValidateHoSo(dto);
        if (!val.IsValid)
        {
            return UnprocessableEntity(new { error = "Dữ liệu Hồ sơ không hợp lệ.", errors = val.Errors });
        }

        var (updated, curVer) = await repository.UpdateHoSoAsync(
            hosoCode, dto, ParseIfMatchVersion(), GetActorId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!updated)
        {
            return Conflict(new
            {
                error = "Xung đột phiên bản Hồ sơ (HTTP 409). Vui lòng tải lại.",
                current_row_version = curVer
            });
        }
        return Ok(new { hoso_code = hosoCode, row_version = curVer });
    }

    [HttpPut("van-ban/{documentId}/metadata")]
    public async Task<IActionResult> UpdateVanBanMetadataAsync([FromRoute] string documentId, [FromBody] VanBanMetadataDto dto)
    {
        var val = Tt05MetadataValidator.ValidateVanBan(dto, requireForQc: false);
        if (!val.IsValid)
        {
            return UnprocessableEntity(new { error = "Dữ liệu Văn bản không hợp lệ.", errors = val.Errors });
        }

        var (updated, curVer) = await repository.UpdateVanBanAsync(
            documentId, dto, ParseIfMatchVersion(), GetActorId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!updated)
        {
            return Conflict(new
            {
                error = "Xung đột phiên bản Văn bản (HTTP 409). Vui lòng tải lại.",
                current_row_version = curVer
            });
        }
        return Ok(new { document_id = documentId, row_version = curVer });
    }

    [HttpPost("van-ban/{documentId}/submit-qc")]
    public async Task<IActionResult> SubmitQcAsync([FromRoute] string documentId, [FromBody] SubmitQcRequest? request)
    {
        var existing = await repository.GetVanBanAsync(documentId);
        if (existing is null)
        {
            return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        }

        if (existing.LowConfidenceFlag)
        {
            return UnprocessableEntity(new
            {
                error = "Văn bản đang có cảnh báo tách bộ (<95%). Vui lòng kiểm tra hình PDF và bấm 'Xác nhận tách bộ OK' (hoặc Gộp / Tách lại văn bản) trước khi gửi duyệt QC.",
                errors = new[] { "split_confirmation_required: Cần xác nhận tách bộ (<95%) trước khi gửi QC." }
            });
        }

        var val = Tt05MetadataValidator.ValidateVanBan(existing, requireForQc: true);
        if (!val.IsValid)
        {
            return UnprocessableEntity(new
            {
                error = "Chưa đủ trường bắt buộc theo TT05 để gửi duyệt QC.",
                errors = val.Errors
            });
        }

        var actor = request?.ActorId ?? GetActorId();
        var ok = await repository.SubmitVanBanQcAsync(
            documentId, actor, HttpContext.Connection.RemoteIpAddress?.ToString(), request?.Note);
        if (!ok) return NotFound();

        logger.LogInformation("Submitted document {DocumentId} to PENDING_QC by {Actor}", documentId, actor);
        return Ok(new { document_id = documentId, workflow_state = "PENDING_QC" });
    }

    [HttpPost("van-ban/{documentId}/confirm-split")]
    public async Task<IActionResult> ConfirmSplitAsync(
        [FromRoute] string documentId,
        [FromBody] ConfirmSplitRequest? request,
        CancellationToken ct)
    {
        var existing = await repository.GetVanBanAsync(documentId);
        if (existing is null)
        {
            return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        }

        var actor = request?.ActorId ?? GetActorId();
        var (confirmed, newVer) = await repository.ConfirmSplitAsync(
            documentId, actor, HttpContext.Connection.RemoteIpAddress?.ToString(), request?.Note);
        if (!confirmed) return NotFound();

        // Best-effort sync of OCR JSON flag in RustFS
        if (!string.IsNullOrWhiteSpace(existing.OcrJsonKey))
        {
            try
            {
                var (ocrBytes, _) = await storage.DownloadCleanObjectAsync(existing.OcrJsonKey, ct);
                var updatedOcr = splitService.MarkOcrJsonConfirmed(ocrBytes);
                await storage.UploadCleanObjectAsync(existing.OcrJsonKey, updatedOcr, "application/json; charset=utf-8", ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Non-fatal: failed updating low_confidence_flag in OCR JSON for {DocumentId}", documentId);
            }
        }

        logger.LogInformation("Confirmed split boundary OK for {DocumentId} by {Actor}", documentId, actor);
        return Ok(new
        {
            document_id = documentId,
            low_confidence_flag = false,
            split_confidence = 1.0,
            row_version = newVer
        });
    }

    [HttpPost("van-ban/{documentId}/merge-prev")]
    public async Task<IActionResult> MergeIntoPreviousAsync(
        [FromRoute] string documentId,
        [FromBody] MergePreviousRequest? request,
        CancellationToken ct)
    {
        var (prevDoc, currentDoc) = await repository.GetDocumentWithPreviousAsync(documentId);
        if (currentDoc is null)
        {
            return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        }
        if (prevDoc is null)
        {
            return BadRequest(new { error = "Đây là văn bản đầu tiên trong hồ sơ, không có văn bản liền trước để gộp." });
        }

        static bool IsLockedState(string state) =>
            state is "APPROVED_QC" or "SIGNED" or "PACKAGED";

        if (IsLockedState(currentDoc.WorkflowState) || IsLockedState(prevDoc.WorkflowState))
        {
            return Conflict(new
            {
                error = $"Không thể gộp khi văn bản hiện tại ({currentDoc.WorkflowState}) hoặc văn bản liền trước ({prevDoc.WorkflowState}) đã được duyệt QC / Ký số / Đóng gói."
            });
        }

        var (prevPdf, _) = await storage.DownloadCleanObjectAsync(prevDoc.PdfaObjectKey, ct);
        var (curPdf, _) = await storage.DownloadCleanObjectAsync(currentDoc.PdfaObjectKey, ct);

        byte[] prevOcr = [];
        byte[] curOcr = [];
        try { (prevOcr, _) = await storage.DownloadCleanObjectAsync(prevDoc.OcrJsonKey, ct); } catch { /* fallback empty */ }
        try { (curOcr, _) = await storage.DownloadCleanObjectAsync(currentDoc.OcrJsonKey, ct); } catch { /* fallback empty */ }

        var mergedPdf = splitService.MergePdfBytes(prevPdf, curPdf);
        var mergedOcr = splitService.MergeOcrJsonBytes(
            prevOcr,
            curOcr,
            prevDoc.DocumentId,
            prevDoc.SeqNo.ToString("D7"),
            Math.Min(prevDoc.PageStart, currentDoc.PageStart),
            Math.Max(prevDoc.PageEnd, currentDoc.PageEnd));

        await storage.UploadCleanObjectAsync(prevDoc.PdfaObjectKey, mergedPdf.PdfBytes, "application/pdf", ct);
        await storage.UploadCleanObjectAsync(prevDoc.OcrJsonKey, mergedOcr.JsonBytes, "application/json; charset=utf-8", ct);

        var actor = request?.ActorId ?? GetActorId();
        await repository.CommitMergeIntoPreviousAsync(
            prevDoc,
            currentDoc,
            mergedOcr.PageStart,
            mergedOcr.PageEnd,
            mergedPdf.TotalPages,
            mergedPdf.Sha256,
            mergedOcr.Sha256,
            mergedPdf.AvgPageSizeKb,
            mergedOcr.FallbackNguoiKy,
            mergedOcr.FallbackChucVuNguoiKy,
            actor,
            HttpContext.Connection.RemoteIpAddress?.ToString());

        await storage.TryDeleteCleanObjectAsync(currentDoc.PdfaObjectKey, ct);
        await storage.TryDeleteCleanObjectAsync(currentDoc.OcrJsonKey, ct);

        logger.LogInformation(
            "Merged document {RemovedId} into {TargetId} ({TotalPages} pages) by {Actor}",
            currentDoc.DocumentId, prevDoc.DocumentId, mergedPdf.TotalPages, actor);

        return Ok(new
        {
            target_document_id = prevDoc.DocumentId,
            removed_document_id = currentDoc.DocumentId,
            hoso_code = prevDoc.HosoCode,
            page_start = mergedOcr.PageStart,
            page_end = mergedOcr.PageEnd,
            total_pages = mergedPdf.TotalPages
        });
    }

    [HttpPost("van-ban/{documentId}/split-at-page")]
    public async Task<IActionResult> SplitAtPageAsync(
        [FromRoute] string documentId,
        [FromBody] SplitAtPageRequest request,
        CancellationToken ct)
    {
        var currentDoc = await repository.GetVanBanAsync(documentId);
        if (currentDoc is null)
        {
            return NotFound(new { error = $"Không tìm thấy văn bản '{documentId}'." });
        }
        if (currentDoc.WorkflowState is "APPROVED_QC" or "SIGNED" or "PACKAGED")
        {
            return Conflict(new
            {
                error = $"Không thể tách văn bản đang ở trạng thái {currentDoc.WorkflowState}."
            });
        }
        if (request.SplitAtPage < 2)
        {
            return BadRequest(new { error = "Trang tách phải từ trang 2 trở đi." });
        }

        var (srcPdf, _) = await storage.DownloadCleanObjectAsync(currentDoc.PdfaObjectKey, ct);
        byte[] srcOcr = [];
        try { (srcOcr, _) = await storage.DownloadCleanObjectAsync(currentDoc.OcrJsonKey, ct); } catch { /* fallback empty */ }

        SplitPdfResult splitPdf;
        try
        {
            splitPdf = splitService.SplitPdfBytes(srcPdf, request.SplitAtPage);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        var newDocId = $"{currentDoc.HosoCode}_sp_{uniqueSuffix}";
        if (newDocId.Length > 120) newDocId = $"sp_{uniqueSuffix}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var dirPrefix = currentDoc.PdfaObjectKey.Contains('/')
            ? currentDoc.PdfaObjectKey[..(currentDoc.PdfaObjectKey.LastIndexOf('/') + 1)]
            : $"{currentDoc.PhongCode}/{currentDoc.HosoCode}/";
        var newPdfKey = $"{dirPrefix}{newDocId}.pdf";
        var newOcrKey = $"{dirPrefix}{newDocId}.ocr.json";

        var splitOcr = splitService.SplitOcrJsonBytes(
            srcOcr,
            request.SplitAtPage,
            splitPdf.FirstPages + splitPdf.SecondPages,
            currentDoc.DocumentId,
            currentDoc.SeqNo.ToString("D7"),
            newDocId,
            (currentDoc.SeqNo + 1).ToString("D7"),
            currentDoc.PageStart,
            currentDoc.PageEnd);

        // Upload new second-half objects first so source remains untouched on S3 failure
        await storage.UploadCleanObjectAsync(newPdfKey, splitPdf.SecondPdfBytes, "application/pdf", ct);
        await storage.UploadCleanObjectAsync(newOcrKey, splitOcr.SecondJsonBytes, "application/json; charset=utf-8", ct);
        await storage.UploadCleanObjectAsync(currentDoc.PdfaObjectKey, splitPdf.FirstPdfBytes, "application/pdf", ct);
        await storage.UploadCleanObjectAsync(currentDoc.OcrJsonKey, splitOcr.FirstJsonBytes, "application/json; charset=utf-8", ct);

        var actor = request.ActorId ?? GetActorId();
        await repository.CommitSplitDocumentAsync(
            currentDoc,
            newDocId,
            newPdfKey,
            newOcrKey,
            request.SplitAtPage,
            splitOcr.FirstPageStart,
            splitOcr.FirstPageEnd,
            splitPdf.FirstPages,
            splitPdf.FirstSha256,
            splitOcr.FirstSha256,
            splitPdf.FirstAvgPageSizeKb,
            splitOcr.SecondPageStart,
            splitOcr.SecondPageEnd,
            splitPdf.SecondPages,
            splitPdf.SecondSha256,
            splitOcr.SecondSha256,
            splitPdf.SecondAvgPageSizeKb,
            splitOcr.SecondSuggested,
            actor,
            HttpContext.Connection.RemoteIpAddress?.ToString());

        logger.LogInformation(
            "Split document {SourceId} at page {Page} -> new document {NewId} ({P1}+{P2} pages) by {Actor}",
            currentDoc.DocumentId, request.SplitAtPage, newDocId, splitPdf.FirstPages, splitPdf.SecondPages, actor);

        return Ok(new
        {
            source_document_id = currentDoc.DocumentId,
            new_document_id = newDocId,
            hoso_code = currentDoc.HosoCode,
            first_pages = splitPdf.FirstPages,
            second_pages = splitPdf.SecondPages
        });
    }

    [HttpPost("ho-so/{hosoCode}/renumber")]
    public async Task<IActionResult> RenumberAsync([FromRoute] string hosoCode, [FromBody] RenumberRequest? request)
    {
        var actor = request?.ActorId ?? GetActorId();
        var count = await repository.RenumberHoSoAsync(
            hosoCode, request?.OrderedDocumentIds ?? [], actor, HttpContext.Connection.RemoteIpAddress?.ToString());
        return Ok(new { hoso_code = hosoCode, renumbered_count = count });
    }

    [HttpGet("van-ban/{documentId}/pdf")]
    public async Task<IActionResult> GetVanBanPdfAsync([FromRoute] string documentId, CancellationToken ct)
    {
        var vb = await repository.GetVanBanAsync(documentId);
        if (vb is null || string.IsNullOrWhiteSpace(vb.PdfaObjectKey))
        {
            return NotFound(new { error = $"Không tìm thấy PDF/A cho '{documentId}'." });
        }

        var (data, _) = await storage.DownloadCleanObjectAsync(vb.PdfaObjectKey, ct);
        Response.Headers.CacheControl = "no-store";
        return File(data, "application/pdf", enableRangeProcessing: true);
    }

    [HttpGet("van-ban/{documentId}/ocr-json")]
    public async Task<IActionResult> GetVanBanOcrJsonAsync([FromRoute] string documentId, CancellationToken ct)
    {
        var vb = await repository.GetVanBanAsync(documentId);
        if (vb is null || string.IsNullOrWhiteSpace(vb.OcrJsonKey))
        {
            return NotFound(new { error = $"Không tìm thấy OCR JSON cho '{documentId}'." });
        }

        var (data, _) = await storage.DownloadCleanObjectAsync(vb.OcrJsonKey, ct);
        Response.Headers.CacheControl = "no-store";
        return File(data, "application/json; charset=utf-8");
    }

    [HttpGet("lookups")]
    public async Task<IActionResult> GetLookupsAsync()
    {
        var lookups = await repository.GetLookupsAsync();
        return Ok(lookups);
    }

    [HttpGet("lookups/field-schema")]
    public async Task<IActionResult> ListFieldSchemasAsync([FromQuery] string? level = null)
    {
        var fields = await repository.ListFieldDefinitionsAsync(
            string.IsNullOrWhiteSpace(level) ? null : level.Trim().ToLowerInvariant());
        return Ok(fields);
    }

    [HttpPost("lookups/field-schema")]
    public async Task<IActionResult> CreateCustomFieldAsync([FromBody] UpsertFieldDefinitionRequest req)
    {
        req.Level = (req.Level ?? "").Trim().ToLowerInvariant();
        req.FieldKey = (req.FieldKey ?? "").Trim();
        req.Label = (req.Label ?? "").Trim();
        req.FieldType = string.IsNullOrWhiteSpace(req.FieldType) ? "text" : req.FieldType.Trim().ToLowerInvariant();

        if (req.Level is not ("phong" or "hoso" or "vanban"))
        {
            return BadRequest(new { error = "Level phải là 'phong', 'hoso' hoặc 'vanban'." });
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(req.FieldKey, "^[a-zA-Z][a-zA-Z0-9_]{1,60}$"))
        {
            return BadRequest(new { error = "Mã trường (fieldKey) chỉ được gồm chữ cái, số, dấu gạch dưới (2–61 ký tự, bắt đầu bằng chữ cái)." });
        }
        if (string.IsNullOrWhiteSpace(req.Label))
        {
            return BadRequest(new { error = "Nhãn hiển thị (label) không được để trống." });
        }
        if (req.FieldType is not ("text" or "textarea" or "number" or "date"))
        {
            return BadRequest(new { error = "Kiểu dữ liệu phải là text, textarea, number hoặc date." });
        }

        var (created, error, field) = await repository.CreateCustomFieldAsync(
            req, GetActorId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!created)
        {
            return Conflict(new { error });
        }
        return Ok(field);
    }

    [HttpPut("lookups/field-schema/{level}/{fieldKey}")]
    public async Task<IActionResult> UpdateFieldSchemaAsync(
        [FromRoute] string level,
        [FromRoute] string fieldKey,
        [FromBody] UpsertFieldDefinitionRequest req)
    {
        req.Label = (req.Label ?? "").Trim();
        if (string.IsNullOrWhiteSpace(req.Label))
        {
            return BadRequest(new { error = "Nhãn hiển thị (label) không được để trống." });
        }
        req.FieldType = string.IsNullOrWhiteSpace(req.FieldType) ? "text" : req.FieldType.Trim().ToLowerInvariant();

        var (updated, error, field) = await repository.UpdateFieldDefinitionAsync(
            level.Trim().ToLowerInvariant(),
            fieldKey.Trim(),
            req,
            GetActorId(),
            HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!updated)
        {
            return NotFound(new { error });
        }
        return Ok(field);
    }

    [HttpDelete("lookups/field-schema/{level}/{fieldKey}")]
    public async Task<IActionResult> DeleteCustomFieldAsync([FromRoute] string level, [FromRoute] string fieldKey)
    {
        var (deleted, error) = await repository.DeleteCustomFieldAsync(
            level.Trim().ToLowerInvariant(),
            fieldKey.Trim(),
            GetActorId(),
            HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!deleted)
        {
            return BadRequest(new { error });
        }
        return Ok(new { deleted = true, level, field_key = fieldKey });
    }
}

