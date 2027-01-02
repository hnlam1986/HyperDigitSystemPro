using System.Text;
using System.Text.Json.Nodes;
using iText.Kernel.Pdf;
using Mod04.IndexingApi.Services;
using Xunit;

namespace Mod04.IndexingApi.Tests;

public sealed class DocumentSplitServiceTests
{
    private static byte[] CreateBlankPdf(int pageCount)
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            for (int i = 0; i < pageCount; i++)
            {
                doc.AddNewPage();
            }
        }
        return ms.ToArray();
    }

    private static int CountPdfPages(byte[] pdfBytes)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdfBytes)));
        return doc.GetNumberOfPages();
    }

    [Fact]
    public void MergePdfBytes_CombinesPagesAndComputesSha256()
    {
        var svc = new DocumentSplitService();
        var pdf1 = CreateBlankPdf(2);
        var pdf2 = CreateBlankPdf(3);

        var merged = svc.MergePdfBytes(pdf1, pdf2);

        Assert.Equal(5, merged.TotalPages);
        Assert.Equal(5, CountPdfPages(merged.PdfBytes));
        Assert.Equal(64, merged.Sha256.Length);
        Assert.True(merged.AvgPageSizeKb > 0);
    }

    [Fact]
    public void SplitPdfBytes_SplitsCleanlyAtRequestedPage()
    {
        var svc = new DocumentSplitService();
        var pdf = CreateBlankPdf(4);

        var split = svc.SplitPdfBytes(pdf, splitAtPage: 3);

        Assert.Equal(2, split.FirstPages);
        Assert.Equal(2, split.SecondPages);
        Assert.Equal(2, CountPdfPages(split.FirstPdfBytes));
        Assert.Equal(2, CountPdfPages(split.SecondPdfBytes));
        Assert.NotEqual(split.FirstSha256, split.SecondSha256);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SplitPdfBytes_RejectsOutOfRangePage(int badPage)
    {
        var svc = new DocumentSplitService();
        var pdf = CreateBlankPdf(3);

        Assert.Throws<InvalidOperationException>(() => svc.SplitPdfBytes(pdf, badPage));
    }

    [Fact]
    public void MergeOcrJsonBytes_ReindexesPagesShiftsSignerBoxAndClearsLowConfidence()
    {
        var svc = new DocumentSplitService();
        var ocr1 = Encoding.UTF8.GetBytes("""
        {
          "job_id": "job-1",
          "document_id": "doc-1",
          "doc_seq": "0000001",
          "page_range": [1, 2],
          "split_confidence": 0.99,
          "low_confidence_flag": false,
          "full_text_utf8": "Page 1 text",
          "suggested_fields": { "loai_van_ban": "CÔNG VĂN" },
          "field_boxes": [{ "field_key": "loai_van_ban", "page": 1, "bbox_norm": [0.1,0.1,0.4,0.15], "text": "CÔNG VĂN", "confidence": 0.99 }],
          "pages": [
            { "page_no": 1, "doc_page_index": 1, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi", "lines": [] },
            { "page_no": 2, "doc_page_index": 2, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi", "lines": [] }
          ]
        }
        """);
        var ocr2 = Encoding.UTF8.GetBytes("""
        {
          "job_id": "job-1",
          "document_id": "doc-2",
          "doc_seq": "0000002",
          "page_range": [3, 3],
          "split_confidence": 0.82,
          "low_confidence_flag": true,
          "full_text_utf8": "Page 3 signer",
          "suggested_fields": { "nguoi_ky": "Nguyễn Văn A", "chuc_vu_nguoi_ky": "GIÁM ĐỐC" },
          "field_boxes": [{ "field_key": "nguoi_ky", "page": 1, "bbox_norm": [0.5,0.8,0.8,0.85], "text": "Nguyễn Văn A", "confidence": 0.96 }],
          "pages": [
            { "page_no": 3, "doc_page_index": 1, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi", "lines": [] }
          ]
        }
        """);

        var merged = svc.MergeOcrJsonBytes(ocr1, ocr2, "doc-1", "0000001", 1, 3);
        var root = JsonNode.Parse(merged.JsonBytes)!.AsObject();

        Assert.Equal(1, merged.PageStart);
        Assert.Equal(3, merged.PageEnd);
        Assert.Equal("Nguyễn Văn A", merged.FallbackNguoiKy);
        Assert.Equal("GIÁM ĐỐC", merged.FallbackChucVuNguoiKy);
        Assert.False(root["low_confidence_flag"]!.GetValue<bool>());
        Assert.Equal(1.0, root["split_confidence"]!.GetValue<double>());

        var pages = root["pages"]!.AsArray();
        Assert.Equal(3, pages.Count);
        Assert.Equal(3, pages[2]!["doc_page_index"]!.GetValue<int>());

        var signerBox = root["field_boxes"]!.AsArray()
            .First(b => b!["field_key"]!.GetValue<string>() == "nguoi_ky")!;
        Assert.Equal(3, signerBox["page"]!.GetValue<int>());
    }

    [Fact]
    public void SplitOcrJsonBytes_ExtractsSuggestedFieldsForNewSecondDocument()
    {
        var svc = new DocumentSplitService();
        var srcOcr = Encoding.UTF8.GetBytes("""
        {
          "job_id": "job-1",
          "document_id": "doc-10",
          "doc_seq": "0000010",
          "page_range": [19, 21],
          "split_confidence": 0.88,
          "low_confidence_flag": true,
          "full_text_utf8": "First doc text",
          "suggested_fields": { "loai_van_ban": "BÁO CÁO" },
          "field_boxes": [],
          "pages": [
            { "page_no": 19, "doc_page_index": 1, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi",
              "lines": [{ "text": "BÁO CÁO", "bbox_norm": [0.3, 0.2, 0.6, 0.24], "confidence": 0.99 }] },
            { "page_no": 20, "doc_page_index": 2, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi",
              "lines": [
                { "text": "SỞ TÀI NGUYÊN VÀ MÔI TRƯỜNG", "bbox_norm": [0.05, 0.08, 0.45, 0.12], "confidence": 0.98 },
                { "text": "Số: 121/CV-VP", "bbox_norm": [0.08, 0.15, 0.35, 0.18], "confidence": 0.99 },
                { "text": "Bình Dương, ngày 03 tháng 03 năm 2025", "bbox_norm": [0.55, 0.15, 0.90, 0.18], "confidence": 0.98 },
                { "text": "V/v tổ chức tập huấn nghiệp vụ quản lý", "bbox_norm": [0.08, 0.24, 0.65, 0.28], "confidence": 0.97 }
              ] },
            { "page_no": 21, "doc_page_index": 3, "width_px": 1000, "height_px": 1400, "dpi": 300, "language": "vi",
              "lines": [{ "text": "Trang tiếp theo", "bbox_norm": [0.1, 0.1, 0.5, 0.14], "confidence": 0.95 }] }
          ]
        }
        """);

        var res = svc.SplitOcrJsonBytes(srcOcr, 2, 3, "doc-10", "0000010", "doc-10-b", "0000011", 19, 21);

        Assert.Equal(19, res.FirstPageStart);
        Assert.Equal(19, res.FirstPageEnd);
        Assert.Equal(20, res.SecondPageStart);
        Assert.Equal(21, res.SecondPageEnd);
        Assert.Equal("121/CV-VP", res.SecondSuggested.SoKyHieu);
        Assert.Equal("03/03/2025", res.SecondSuggested.NgayBanHanh);
        Assert.Equal("CÔNG VĂN", res.SecondSuggested.LoaiVanBan);
        Assert.Equal("SỞ TÀI NGUYÊN VÀ MÔI TRƯỜNG", res.SecondSuggested.CoQuanBanHanh);
        Assert.Equal("V/v tổ chức tập huấn nghiệp vụ quản lý", res.SecondSuggested.TrichYeu);

        var secondRoot = JsonNode.Parse(res.SecondJsonBytes)!.AsObject();
        Assert.Equal(2, secondRoot["pages"]!.AsArray().Count);
        Assert.Equal(1, secondRoot["pages"]![0]!["doc_page_index"]!.GetValue<int>());
        Assert.Equal(2, secondRoot["pages"]![1]!["doc_page_index"]!.GetValue<int>());
        Assert.False(secondRoot["low_confidence_flag"]!.GetValue<bool>());
    }

    [Fact]
    public void MarkOcrJsonConfirmed_ClearsLowConfidenceFlag()
    {
        var svc = new DocumentSplitService();
        var raw = Encoding.UTF8.GetBytes("""{"document_id":"d1","split_confidence":0.81,"low_confidence_flag":true}""");
        var updated = svc.MarkOcrJsonConfirmed(raw);
        var obj = JsonNode.Parse(updated)!.AsObject();

        Assert.False(obj["low_confidence_flag"]!.GetValue<bool>());
        Assert.Equal(1.0, obj["split_confidence"]!.GetValue<double>());
    }
}

