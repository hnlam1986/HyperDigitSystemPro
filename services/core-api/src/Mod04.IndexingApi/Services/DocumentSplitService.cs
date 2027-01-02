using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using iText.Kernel.Pdf;
using iText.Kernel.Utils;
using iText.Kernel.XMP;

namespace Mod04.IndexingApi.Services;

public sealed record MergedPdfResult(byte[] PdfBytes, string Sha256, int TotalPages, double AvgPageSizeKb);

public sealed record SplitPdfResult(
    byte[] FirstPdfBytes,
    string FirstSha256,
    int FirstPages,
    double FirstAvgPageSizeKb,
    byte[] SecondPdfBytes,
    string SecondSha256,
    int SecondPages,
    double SecondAvgPageSizeKb);

public sealed record ExtractedMetadataValues(
    string? LoaiVanBan,
    string? SoKyHieu,
    string? NgayBanHanh,
    string? CoQuanBanHanh,
    string? TrichYeu,
    string? NguoiKy,
    string? ChucVuNguoiKy);

public sealed record MergedOcrJsonResult(
    byte[] JsonBytes,
    string Sha256,
    int PageStart,
    int PageEnd,
    string? FallbackNguoiKy,
    string? FallbackChucVuNguoiKy);

public sealed record SplitOcrJsonResult(
    byte[] FirstJsonBytes,
    string FirstSha256,
    int FirstPageStart,
    int FirstPageEnd,
    byte[] SecondJsonBytes,
    string SecondSha256,
    int SecondPageStart,
    int SecondPageEnd,
    ExtractedMetadataValues SecondSuggested);

/// <summary>
/// Pure PDF/A & OCR JSON manipulation service (iText7 8.x) for MOD-04 split-remediation:
///   - Merge two consecutive documents (PDF pages + OCR JSON pages/boxes) without re-running OCR
///   - Split a multi-page document at page K (1-based) into two documents with recalculated OCR JSON & metadata hints
///   - Update split_confidence / low_confidence_flag inside OCR JSON
/// </summary>
public sealed class DocumentSplitService
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = false
    };

    private static readonly Regex SoKyHieuRegex = new(
        @"(?:S[ốo]\s*[:.]?\s*)([0-9]{1,5}\s*/\s*[\p{L}0-9\-–\.]+(?:\s*/\s*[\p{L}0-9\-–\.]+)*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NgayThangNamRegex = new(
        @"ng[àa]y\s+([0-3]?\d)\s+th[áa]ng\s+([01]?\d)\s+n[ăa]m\s+((?:19|20)\d{2})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DocTypeExactRegex = new(
        @"^(QUY[ẾE]T\s+[ĐD][ỊI]NH|C[ÔO]NG\s+V[ĂA]N|TH[ÔO]NG\s+B[ÁA]O|B[ÁA]O\s+C[ÁA]O|T[ỜO]\s+TR[ÌI]NH|K[ẾE]\s+HO[ẠA]CH|BI[ÊE]N\s+B[ẢA]N|H[ỢO]P\s+[ĐD][ỒO]NG|NGH[ỊI]\s+QUY[ẾE]T|CH[ỈI]\s+TH[ỊI]|GI[ẤA]Y\s+M[ỜO]I|GI[ẤA]Y\s+GI[ỚO]I\s+THI[ỆE]U|GI[ẤA]Y\s+CH[ỨU]NG\s+NH[ẬA]N|TH[ÔO]NG\s+T[ƯU]|PH[ƯU][ƠO]NG\s+[ÁA]N)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public MergedPdfResult MergePdfBytes(byte[] firstPdf, byte[] secondPdf)
    {
        if (firstPdf.Length == 0 || secondPdf.Length == 0)
            throw new InvalidOperationException("Không thể gộp tệp PDF rỗng.");

        using var outMs = new MemoryStream();
        int totalPages;
        using (var outDoc = new PdfDocument(new PdfWriter(outMs)))
        {
            var merger = new PdfMerger(outDoc);
            using (var firstDoc = new PdfDocument(new PdfReader(new MemoryStream(firstPdf))))
            {
                CopyPdfaMetadataIfPresent(firstDoc, outDoc);
                merger.Merge(firstDoc, 1, firstDoc.GetNumberOfPages());
            }
            using (var secondDoc = new PdfDocument(new PdfReader(new MemoryStream(secondPdf))))
            {
                merger.Merge(secondDoc, 1, secondDoc.GetNumberOfPages());
            }
            totalPages = outDoc.GetNumberOfPages();
        }

        var mergedBytes = outMs.ToArray();
        var avgKb = Math.Round(mergedBytes.Length / 1024.0 / Math.Max(1, totalPages), 2);
        return new MergedPdfResult(mergedBytes, ComputeSha256Hex(mergedBytes), totalPages, avgKb);
    }

    public SplitPdfResult SplitPdfBytes(byte[] sourcePdf, int splitAtPage)
    {
        if (sourcePdf.Length == 0)
            throw new InvalidOperationException("Tệp PDF nguồn bị rỗng.");

        using var srcDoc = new PdfDocument(new PdfReader(new MemoryStream(sourcePdf)));
        int totalPages = srcDoc.GetNumberOfPages();
        if (totalPages < 2)
            throw new InvalidOperationException("Văn bản chỉ có 1 trang, không thể tách thêm.");
        if (splitAtPage < 2 || splitAtPage > totalPages)
            throw new InvalidOperationException($"Trang tách phải nằm trong khoảng từ 2 đến {totalPages}.");

        byte[] firstBytes;
        using (var ms1 = new MemoryStream())
        {
            using (var doc1 = new PdfDocument(new PdfWriter(ms1)))
            {
                CopyPdfaMetadataIfPresent(srcDoc, doc1);
                var merger1 = new PdfMerger(doc1);
                merger1.Merge(srcDoc, 1, splitAtPage - 1);
            }
            firstBytes = ms1.ToArray();
        }

        byte[] secondBytes;
        using (var ms2 = new MemoryStream())
        {
            using (var doc2 = new PdfDocument(new PdfWriter(ms2)))
            {
                CopyPdfaMetadataIfPresent(srcDoc, doc2);
                var merger2 = new PdfMerger(doc2);
                merger2.Merge(srcDoc, splitAtPage, totalPages);
            }
            secondBytes = ms2.ToArray();
        }

        int firstPages = splitAtPage - 1;
        int secondPages = totalPages - firstPages;
        return new SplitPdfResult(
            FirstPdfBytes: firstBytes,
            FirstSha256: ComputeSha256Hex(firstBytes),
            FirstPages: firstPages,
            FirstAvgPageSizeKb: Math.Round(firstBytes.Length / 1024.0 / Math.Max(1, firstPages), 2),
            SecondPdfBytes: secondBytes,
            SecondSha256: ComputeSha256Hex(secondBytes),
            SecondPages: secondPages,
            SecondAvgPageSizeKb: Math.Round(secondBytes.Length / 1024.0 / Math.Max(1, secondPages), 2));
    }

    public byte[] MarkOcrJsonConfirmed(byte[] sourceJsonBytes)
    {
        var root = ParseObjectOrDefault(sourceJsonBytes);
        root["split_confidence"] = 1.0;
        root["low_confidence_flag"] = false;
        return Encoding.UTF8.GetBytes(root.ToJsonString(IndentedJson));
    }

    public MergedOcrJsonResult MergeOcrJsonBytes(
        byte[] firstJsonBytes,
        byte[] secondJsonBytes,
        string targetDocId,
        string targetDocSeq,
        int fallbackStartPage,
        int fallbackEndPage)
    {
        var first = ParseObjectOrDefault(firstJsonBytes);
        var second = ParseObjectOrDefault(secondJsonBytes);

        var pages1 = (first["pages"] as JsonArray) ?? new JsonArray();
        var pages2 = (second["pages"] as JsonArray) ?? new JsonArray();
        int firstPageCount = pages1.Count;

        var mergedPages = new JsonArray();
        var pageNos = new List<int>();

        int docIdx = 0;
        foreach (var node in pages1)
        {
            if (node is not JsonObject obj) continue;
            docIdx++;
            var cloned = (JsonObject)obj.DeepClone();
            cloned["doc_page_index"] = docIdx;
            if (cloned["page_no"]?.GetValue<int>() is int pno && pno > 0) pageNos.Add(pno);
            mergedPages.Add(cloned);
        }
        foreach (var node in pages2)
        {
            if (node is not JsonObject obj) continue;
            docIdx++;
            var cloned = (JsonObject)obj.DeepClone();
            cloned["doc_page_index"] = docIdx;
            if (cloned["page_no"]?.GetValue<int>() is int pno && pno > 0) pageNos.Add(pno);
            mergedPages.Add(cloned);
        }

        int pageStart = pageNos.Count > 0 ? pageNos.Min() : fallbackStartPage;
        int pageEnd = pageNos.Count > 0 ? pageNos.Max() : fallbackEndPage;

        var mergedBoxes = new JsonArray();
        var firstFieldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (first["field_boxes"] is JsonArray fb1)
        {
            foreach (var b in fb1)
            {
                if (b is not JsonObject bObj) continue;
                var key = bObj["field_key"]?.GetValue<string>() ?? "";
                if (!string.IsNullOrEmpty(key)) firstFieldKeys.Add(key);
                mergedBoxes.Add(bObj.DeepClone());
            }
        }

        // Carry over closing signer/title boxes from the second doc (now the tail of the merged doc)
        if (second["field_boxes"] is JsonArray fb2)
        {
            foreach (var b in fb2)
            {
                if (b is not JsonObject bObj) continue;
                var key = bObj["field_key"]?.GetValue<string>() ?? "";
                if ((key is "nguoi_ky" or "chuc_vu_nguoi_ky") && !firstFieldKeys.Contains(key))
                {
                    var shifted = (JsonObject)bObj.DeepClone();
                    int oldPage = shifted["page"]?.GetValue<int>() ?? 1;
                    shifted["page"] = oldPage + Math.Max(1, firstPageCount);
                    mergedBoxes.Add(shifted);
                }
            }
        }

        var suggested1 = (first["suggested_fields"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        var suggested2 = second["suggested_fields"] as JsonObject;
        string? fallbackNguoiKy = GetNonEmpty(suggested2, "nguoi_ky");
        string? fallbackChucVu = GetNonEmpty(suggested2, "chuc_vu_nguoi_ky");

        if (string.IsNullOrWhiteSpace(GetNonEmpty(suggested1, "nguoi_ky")) && fallbackNguoiKy is not null)
            suggested1["nguoi_ky"] = fallbackNguoiKy;
        if (string.IsNullOrWhiteSpace(GetNonEmpty(suggested1, "chuc_vu_nguoi_ky")) && fallbackChucVu is not null)
            suggested1["chuc_vu_nguoi_ky"] = fallbackChucVu;

        var full1 = first["full_text_utf8"]?.GetValue<string>() ?? "";
        var full2 = second["full_text_utf8"]?.GetValue<string>() ?? "";
        var fullMerged = string.IsNullOrWhiteSpace(full1) ? full2
            : string.IsNullOrWhiteSpace(full2) ? full1
            : $"{full1}\n\n{full2}";

        var merged = new JsonObject
        {
            ["job_id"] = first["job_id"]?.DeepClone() ?? second["job_id"]?.DeepClone() ?? "",
            ["document_id"] = targetDocId,
            ["doc_seq"] = targetDocSeq,
            ["page_range"] = new JsonArray(pageStart, pageEnd),
            ["split_confidence"] = 1.0,
            ["low_confidence_flag"] = false,
            ["languages_detected"] = first["languages_detected"]?.DeepClone() ?? new JsonArray("vi"),
            ["full_text_utf8"] = fullMerged,
            ["suggested_fields"] = suggested1,
            ["field_boxes"] = mergedBoxes,
            ["pages"] = mergedPages
        };

        var bytes = Encoding.UTF8.GetBytes(merged.ToJsonString(IndentedJson));
        return new MergedOcrJsonResult(bytes, ComputeSha256Hex(bytes), pageStart, pageEnd, fallbackNguoiKy, fallbackChucVu);
    }

    public SplitOcrJsonResult SplitOcrJsonBytes(
        byte[] sourceJsonBytes,
        int splitAtPage,
        int totalPdfPages,
        string firstDocId,
        string firstDocSeq,
        string secondDocId,
        string secondDocSeq,
        int origPageStart,
        int origPageEnd)
    {
        var source = ParseObjectOrDefault(sourceJsonBytes);
        var srcPages = (source["pages"] as JsonArray) ?? new JsonArray();

        var pages1 = new JsonArray();
        var pages2 = new JsonArray();
        var pageNos1 = new List<int>();
        var pageNos2 = new List<int>();

        for (int i = 0; i < srcPages.Count; i++)
        {
            if (srcPages[i] is not JsonObject obj) continue;
            int oneBased = i + 1;
            var cloned = (JsonObject)obj.DeepClone();
            int pno = cloned["page_no"]?.GetValue<int>() ?? (origPageStart + i);
            if (oneBased < splitAtPage)
            {
                cloned["doc_page_index"] = pages1.Count + 1;
                pages1.Add(cloned);
                pageNos1.Add(pno);
            }
            else
            {
                cloned["doc_page_index"] = pages2.Count + 1;
                pages2.Add(cloned);
                pageNos2.Add(pno);
            }
        }

        int firstStart = pageNos1.Count > 0 ? pageNos1.Min() : origPageStart;
        int firstEnd = pageNos1.Count > 0 ? pageNos1.Max() : (origPageStart + splitAtPage - 2);
        int secondStart = pageNos2.Count > 0 ? pageNos2.Min() : (firstEnd + 1);
        int secondEnd = pageNos2.Count > 0 ? pageNos2.Max() : Math.Max(secondStart, origPageEnd);
        if (totalPdfPages > 0 && pageNos2.Count == 0)
        {
            secondEnd = Math.Max(secondStart, secondStart + (totalPdfPages - splitAtPage));
        }

        var boxes1 = new JsonArray();
        if (source["field_boxes"] is JsonArray srcBoxes)
        {
            foreach (var b in srcBoxes)
            {
                if (b is not JsonObject bObj) continue;
                int p = bObj["page"]?.GetValue<int>() ?? 1;
                if (p < splitAtPage)
                {
                    boxes1.Add(bObj.DeepClone());
                }
            }
        }

        var (secondSuggested, boxes2) = ExtractMetadataAndBoxesFromPages(pages2);
        var suggested1 = (source["suggested_fields"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        var suggested2Json = new JsonObject
        {
            ["so_ky_hieu"] = secondSuggested.SoKyHieu,
            ["co_quan_ban_hanh"] = secondSuggested.CoQuanBanHanh,
            ["ngay_ban_hanh"] = secondSuggested.NgayBanHanh,
            ["trich_yeu"] = secondSuggested.TrichYeu,
            ["loai_van_ban"] = secondSuggested.LoaiVanBan,
            ["nguoi_ky"] = secondSuggested.NguoiKy,
            ["chuc_vu_nguoi_ky"] = secondSuggested.ChucVuNguoiKy
        };

        var doc1Json = new JsonObject
        {
            ["job_id"] = source["job_id"]?.DeepClone() ?? "",
            ["document_id"] = firstDocId,
            ["doc_seq"] = firstDocSeq,
            ["page_range"] = new JsonArray(firstStart, firstEnd),
            ["split_confidence"] = 1.0,
            ["low_confidence_flag"] = false,
            ["languages_detected"] = source["languages_detected"]?.DeepClone() ?? new JsonArray("vi"),
            ["full_text_utf8"] = JoinPagesText(pages1),
            ["suggested_fields"] = suggested1,
            ["field_boxes"] = boxes1,
            ["pages"] = pages1
        };

        var doc2Json = new JsonObject
        {
            ["job_id"] = source["job_id"]?.DeepClone() ?? "",
            ["document_id"] = secondDocId,
            ["doc_seq"] = secondDocSeq,
            ["page_range"] = new JsonArray(secondStart, secondEnd),
            ["split_confidence"] = 1.0,
            ["low_confidence_flag"] = false,
            ["languages_detected"] = source["languages_detected"]?.DeepClone() ?? new JsonArray("vi"),
            ["full_text_utf8"] = JoinPagesText(pages2),
            ["suggested_fields"] = suggested2Json,
            ["field_boxes"] = boxes2,
            ["pages"] = pages2
        };

        var bytes1 = Encoding.UTF8.GetBytes(doc1Json.ToJsonString(IndentedJson));
        var bytes2 = Encoding.UTF8.GetBytes(doc2Json.ToJsonString(IndentedJson));

        return new SplitOcrJsonResult(
            FirstJsonBytes: bytes1,
            FirstSha256: ComputeSha256Hex(bytes1),
            FirstPageStart: firstStart,
            FirstPageEnd: firstEnd,
            SecondJsonBytes: bytes2,
            SecondSha256: ComputeSha256Hex(bytes2),
            SecondPageStart: secondStart,
            SecondPageEnd: secondEnd,
            SecondSuggested: secondSuggested);
    }

    private static void CopyPdfaMetadataIfPresent(PdfDocument srcDoc, PdfDocument destDoc)
    {
        try
        {
            var xmp = srcDoc.GetXmpMetadata();
            if (xmp is { Length: > 0 })
            {
                destDoc.SetXmpMetadata(XMPMetaFactory.ParseFromBuffer(xmp));
            }

            var srcIntents = srcDoc.GetCatalog().GetPdfObject().GetAsArray(PdfName.OutputIntents);
            if (srcIntents is not null && !srcIntents.IsEmpty())
            {
                var destIntents = new PdfArray();
                for (int i = 0; i < srcIntents.Size(); i++)
                {
                    var intentObj = srcIntents.Get(i);
                    if (intentObj is not null)
                    {
                        destIntents.Add(intentObj.CopyTo(destDoc));
                    }
                }
                if (!destIntents.IsEmpty())
                {
                    destDoc.GetCatalog().Put(PdfName.OutputIntents, destIntents);
                }
            }
        }
        catch
        {
            // Keep merge/split resilient even if source PDF has non-standard XMP/OutputIntent
        }
    }

    private static JsonObject ParseObjectOrDefault(byte[] jsonBytes)
    {
        if (jsonBytes.Length == 0) return new JsonObject();
        try
        {
            return JsonNode.Parse(jsonBytes) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static string? GetNonEmpty(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is null) return null;
        try
        {
            var val = obj[key]!.GetValue<string>()?.Trim();
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        catch
        {
            return null;
        }
    }

    private static string JoinPagesText(JsonArray pages)
    {
        var sb = new StringBuilder();
        foreach (var pNode in pages)
        {
            if (pNode is not JsonObject pObj || pObj["lines"] is not JsonArray lines) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            bool firstLine = true;
            foreach (var lNode in lines)
            {
                var t = lNode?["text"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (!firstLine) sb.Append('\n');
                sb.Append(t);
                firstLine = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Lightweight NĐ 30/2020 metadata hint extractor for a newly split second document
    /// using its page-1 OCR lines so the indexer gets instant pre-filled fields & clickable highlights.
    /// </summary>
    private static (ExtractedMetadataValues Values, JsonArray FieldBoxes) ExtractMetadataAndBoxesFromPages(JsonArray pages)
    {
        var boxes = new JsonArray();
        if (pages.Count == 0 || pages[0] is not JsonObject firstPage || firstPage["lines"] is not JsonArray lines)
        {
            return (new ExtractedMetadataValues(null, null, null, null, null, null, null), boxes);
        }

        string? soKyHieu = null;
        string? ngayBanHanh = null;
        string? loaiVanBan = null;
        string? trichYeu = null;
        var orgLines = new List<(string Text, JsonArray Bbox, double Conf)>();

        foreach (var lNode in lines)
        {
            if (lNode is not JsonObject ln) continue;
            var text = ln["text"]?.GetValue<string>()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text)) continue;
            var bbox = (ln["bbox_norm"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray(0, 0, 1, 0.05);
            double x1 = bbox.Count >= 4 ? bbox[0]!.GetValue<double>() : 0;
            double y1 = bbox.Count >= 4 ? bbox[1]!.GetValue<double>() : 0;
            double x2 = bbox.Count >= 4 ? bbox[2]!.GetValue<double>() : 1;
            double conf = ln["confidence"]?.GetValue<double>() ?? 0.95;

            if (soKyHieu is null)
            {
                var m = SoKyHieuRegex.Match(text);
                if (m.Success)
                {
                    soKyHieu = Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", "");
                    boxes.Add(MakeFieldBox("so_ky_hieu", 1, bbox, text, conf));
                }
            }

            if (ngayBanHanh is null)
            {
                var m = NgayThangNamRegex.Match(text);
                if (m.Success &&
                    int.TryParse(m.Groups[1].Value, out int d) &&
                    int.TryParse(m.Groups[2].Value, out int mo) &&
                    int.TryParse(m.Groups[3].Value, out int y))
                {
                    ngayBanHanh = string.Format(CultureInfo.InvariantCulture, "{0:D2}/{1:D2}/{2:D4}", d, mo, y);
                    boxes.Add(MakeFieldBox("ngay_ban_hanh", 1, bbox, text, conf));
                }
            }

            if (loaiVanBan is null && y1 >= 0.14 && y1 <= 0.42 && DocTypeExactRegex.IsMatch(text))
            {
                loaiVanBan = text.ToUpperInvariant();
                boxes.Add(MakeFieldBox("loai_van_ban", 1, bbox, text, conf));
            }

            if (trichYeu is null && y1 >= 0.18 && y1 <= 0.48 &&
                (text.StartsWith("V/v", StringComparison.OrdinalIgnoreCase) ||
                 text.StartsWith("Về việc", StringComparison.OrdinalIgnoreCase)))
            {
                trichYeu = text;
                boxes.Add(MakeFieldBox("trich_yeu", 1, bbox, text, conf));
            }

            // Left-top agency header lines (x2 <= 0.54, y1 <= 0.22, excluding Số:)
            if (y1 <= 0.22 && x2 <= 0.54 && x1 <= 0.25 &&
                !text.StartsWith("Số", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("CỘNG HÒA", StringComparison.OrdinalIgnoreCase))
            {
                orgLines.Add((text, bbox, conf));
            }
        }

        string? coQuan = null;
        if (orgLines.Count > 0)
        {
            coQuan = string.Join(" - ", orgLines.Select(x => x.Text).Distinct());
            boxes.Add(MakeFieldBox("co_quan_ban_hanh", 1, orgLines[0].Bbox, coQuan, orgLines[0].Conf));
        }

        if (loaiVanBan is null && trichYeu is not null && trichYeu.StartsWith("V/v", StringComparison.OrdinalIgnoreCase))
        {
            loaiVanBan = "CÔNG VĂN";
        }

        return (
            new ExtractedMetadataValues(loaiVanBan, soKyHieu, ngayBanHanh, coQuan, trichYeu, null, null),
            boxes);
    }

    private static JsonObject MakeFieldBox(string fieldKey, int page, JsonArray bbox, string text, double conf) => new()
    {
        ["field_key"] = fieldKey,
        ["page"] = page,
        ["bbox_norm"] = bbox.DeepClone(),
        ["text"] = text,
        ["confidence"] = Math.Round(Math.Clamp(conf, 0.0, 1.0), 4)
    };
}
