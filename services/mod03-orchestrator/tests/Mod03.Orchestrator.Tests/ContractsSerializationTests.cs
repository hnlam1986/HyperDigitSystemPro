using System.Text.Json;
using Mod03.Orchestrator.Contracts;
using Xunit;

namespace Mod03.Orchestrator.Tests;

public sealed class ContractsSerializationTests
{
    [Fact]
    public void OcrJobInboundMessage_SerializesWithExactSnakeCaseContractKeys()
    {
        var msg = new OcrJobInboundMessage
        {
            JobId = "job-1234567890ab",
            BatchId = "BATCH_001",
            PhongCode = "PHONG_01",
            HosoCode = "HS_0001",
            ManifestKey = "PHONG_01/BATCH_001/manifest.json",
            IdempotencyKey = "BATCH_001-abcdef0123456789",
            Languages = ["vi", "en"],
            DpiMode = "ADMIN_300",
            TargetMaxKb = 200,
            Priority = 5
        };

        var json = JsonSerializer.Serialize(msg, Mod03JsonDefaults.Options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("job-1234567890ab", root.GetProperty("job_id").GetString());
        Assert.Equal("PHONG_01/BATCH_001/manifest.json", root.GetProperty("manifest_key").GetString());
        Assert.Equal("ADMIN_300", root.GetProperty("dpi_mode").GetString());
        Assert.Equal(200, root.GetProperty("target_max_kb").GetInt32());
        Assert.Equal("NEW", root.GetProperty("sync_mode").GetString());
        Assert.Equal(0, root.GetProperty("doc_seq_offset").GetInt32());
    }

    [Fact]
    public void OcrJobInboundMessage_ReplaceDocAndAppend_SerializesTargetsAndOffset()
    {
        var msg = new OcrJobInboundMessage
        {
            JobId = "job-replace-01",
            BatchId = "BATCH_001",
            PhongCode = "PHONG_01",
            HosoCode = "HS_0001",
            ManifestKey = "PHONG_01/BATCH_001/manifest_replace_20270102.json",
            IdempotencyKey = "BATCH_001-rdoc-1234",
            SyncMode = "REPLACE_DOC",
            DocSeqOffset = 12,
            ReplaceTargets =
            [
                new ReplaceDocTargetDto
                {
                    DocumentId = "HS_0001.0000004",
                    DocSeq = "0000004",
                    PageStart = 11,
                    PageEnd = 13,
                    PdfaObjectKey = "PHONG_01/HS_0001/0000004.pdf",
                    OcrJsonKey = "PHONG_01/HS_0001/0000004.ocr.json"
                }
            ]
        };

        var json = JsonSerializer.Serialize(msg, Mod03JsonDefaults.Options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("REPLACE_DOC", root.GetProperty("sync_mode").GetString());
        Assert.Equal(12, root.GetProperty("doc_seq_offset").GetInt32());
        var targets = root.GetProperty("replace_targets");
        Assert.Equal(1, targets.GetArrayLength());
        Assert.Equal("HS_0001.0000004", targets[0].GetProperty("document_id").GetString());
        Assert.Equal(11, targets[0].GetProperty("page_start").GetInt32());
        Assert.Equal(13, targets[0].GetProperty("page_end").GetInt32());
    }

    [Fact]
    public void OcrJobInboundMessage_SmartSync_SerializesTargetsAndAppendPages()
    {
        var msg = new OcrJobInboundMessage
        {
            JobId = "job-smart-01",
            BatchId = "BATCH_001",
            PhongCode = "PHONG_01",
            HosoCode = "HS_0001",
            ManifestKey = "PHONG_01/BATCH_001/manifest_smart_20270102.json",
            IdempotencyKey = "BATCH_001-smart-1234",
            SyncMode = "SMART_SYNC",
            DocSeqOffset = 37,
            ReplaceTargets =
            [
                new ReplaceDocTargetDto
                {
                    DocumentId = "HS_0001.0000005",
                    DocSeq = "0000005",
                    PageStart = 14,
                    PageEnd = 17,
                    PdfaObjectKey = "PHONG_01/HS_0001/0000005.pdf",
                    OcrJsonKey = "PHONG_01/HS_0001/0000005.ocr.json"
                }
            ],
            AppendPages = [201, 202]
        };

        var json = JsonSerializer.Serialize(msg, Mod03JsonDefaults.Options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("SMART_SYNC", root.GetProperty("sync_mode").GetString());
        Assert.Equal(37, root.GetProperty("doc_seq_offset").GetInt32());
        Assert.Equal(1, root.GetProperty("replace_targets").GetArrayLength());
        var app = root.GetProperty("append_pages");
        Assert.Equal(2, app.GetArrayLength());
        Assert.Equal(201, app[0].GetInt32());
        Assert.Equal(202, app[1].GetInt32());
    }

    [Fact]
    public void EnqueueJobRequest_SmartSyncReorder_DeserializesNewSeqNo()
    {
        const string payload = """
            {
              "batch_id": "BATCH_001",
              "phong_code": "PHONG_01",
              "hoso_code": "HS_0001",
              "manifest_key": "PHONG_01/BATCH_001/manifest_smart_20270102.json",
              "idempotency_key": "BATCH_001-smart-reorder",
              "sync_mode": "SMART_SYNC",
              "shifted_docs": [
                { "document_id": "HS_0001.0000003", "page_start": 3, "page_end": 4, "new_seq_no": 2 },
                { "document_id": "HS_0001.0000002", "page_start": 5, "page_end": 5, "new_seq_no": 3 }
              ]
            }
            """;

        var req = JsonSerializer.Deserialize<EnqueueJobRequest>(payload, Mod03JsonDefaults.Options);
        Assert.NotNull(req);
        Assert.Equal("SMART_SYNC", req!.SyncMode);
        Assert.NotNull(req.ShiftedDocs);
        Assert.Equal(2, req.ShiftedDocs!.Count);
        Assert.Equal(2, req.ShiftedDocs[0].NewSeqNo);
        Assert.Equal(3, req.ShiftedDocs[1].NewSeqNo);
    }

    [Fact]
    public void OcrJobResultEvent_DeserializesMod02OutboundPayload()
    {
        const string sample = """
            {
              "job_id": "job-73331d3467bb",
              "batch_id": "BATCH_20261230_204026_928",
              "phong_code": "PHONG_01",
              "hoso_code": "Ho_so_dang",
              "node_id": "ocr-node-staging-01",
              "status": "COMPLETED",
              "error_code": null,
              "error_message": null,
              "completed_at": "2026-12-30T15:03:20+00:00",
              "documents": [
                {
                  "document_id": "Ho_so_dang.0000001",
                  "doc_seq": "0000001",
                  "page_range": [1, 2],
                  "pdfa_object_key": "PHONG_01/Ho_so_dang/0000001.pdf",
                  "pdfa_sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "ocr_json_key": "PHONG_01/Ho_so_dang/0000001.ocr.json",
                  "ocr_json_sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "pdfa_valid": true,
                  "avg_page_size_kb": 189.5,
                  "split_confidence": 0.99,
                  "low_confidence_flag": false,
                  "warnings": [],
                  "suggested_fields": {
                    "so_ky_hieu": "01/QĐ-SNV",
                    "co_quan_ban_hanh": "SỞ NỘI VỤ",
                    "ngay_ban_hanh": "30/12/2026",
                    "trich_yeu": "Quyết định lưu trữ",
                    "loai_van_ban": "Quyết định"
                  }
                }
              ],
              "metrics": {
                "total_pages": 2,
                "processed_pages": 2,
                "elapsed_ms": 1850,
                "pages_per_min": 64.8
              }
            }
            """;

        var evt = JsonSerializer.Deserialize<OcrJobResultEvent>(sample, Mod03JsonDefaults.Options);
        Assert.NotNull(evt);
        Assert.Equal("COMPLETED", evt!.Status);
        Assert.Single(evt.Documents);
        Assert.Equal("01/QĐ-SNV", evt.Documents[0].SuggestedFields.SoKyHieu);
        Assert.Equal(2, evt.Metrics.ProcessedPages);
    }
}

