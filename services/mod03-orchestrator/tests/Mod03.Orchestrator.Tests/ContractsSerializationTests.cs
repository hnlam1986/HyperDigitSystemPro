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

