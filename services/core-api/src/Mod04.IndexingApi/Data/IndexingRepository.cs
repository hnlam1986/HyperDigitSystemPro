using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Services;
using Npgsql;

namespace Mod04.IndexingApi.Data;

public sealed class IndexingRepository(IOptions<IndexingApiOptions> options)
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    /// <summary>
    /// Hydrates any newly completed MOD-02 `ocr_documents` rows into MOD-04 3-level TT05 tables
    /// (`tt05_phongs`, `tt05_hosos`, `tt05_van_bans`), pre-filling MOD-02 `suggested_fields`.
    /// </summary>
    public async Task SyncFromOcrDocumentsAsync()
    {
        const string syncSql = """
            INSERT INTO tt05_phongs (phong_code, ten_phong)
            SELECT DISTINCT d.phong_code, d.phong_code
            FROM ocr_documents d
            ON CONFLICT (phong_code) DO NOTHING;

            INSERT INTO tt05_hosos (hoso_code, phong_code, tieu_de_ho_so, so_luong_van_ban, so_luong_to)
            SELECT
                d.hoso_code,
                MIN(d.phong_code),
                d.hoso_code,
                COUNT(*),
                COALESCE(SUM(GREATEST(1, d.page_end - d.page_start + 1)), 0)
            FROM ocr_documents d
            GROUP BY d.hoso_code
            ON CONFLICT (hoso_code) DO UPDATE SET
                so_luong_van_ban = EXCLUDED.so_luong_van_ban,
                so_luong_to = EXCLUDED.so_luong_to,
                updated_at = NOW();

            INSERT INTO tt05_van_bans (
                document_id, doc_code, hoso_code, phong_code, job_id,
                seq_no, page_start, page_end, so_to,
                loai_van_ban, so_ky_hieu, ngay_ban_hanh, co_quan_ban_hanh, trich_yeu,
                nguoi_ky, chuc_vu_nguoi_ky,
                so_trang, pdfa_object_key, ocr_json_key, pdfa_valid,
                split_confidence, low_confidence_flag, workflow_state
            )
            SELECT
                d.document_id,
                d.hoso_code || '.' || LPAD(COALESCE(NULLIF(regexp_replace(d.doc_seq, '[^0-9]', '', 'g'), ''), '1'), 7, '0'),
                d.hoso_code,
                d.phong_code,
                d.job_id,
                COALESCE(NULLIF(regexp_replace(d.doc_seq, '[^0-9]', '', 'g'), '')::int, 1),
                d.page_start,
                d.page_end,
                GREATEST(1, d.page_end - d.page_start + 1),
                NULLIF(d.suggested_fields->>'loai_van_ban', ''),
                NULLIF(d.suggested_fields->>'so_ky_hieu', ''),
                NULLIF(d.suggested_fields->>'ngay_ban_hanh', ''),
                NULLIF(d.suggested_fields->>'co_quan_ban_hanh', ''),
                NULLIF(d.suggested_fields->>'trich_yeu', ''),
                NULLIF(d.suggested_fields->>'nguoi_ky', ''),
                NULLIF(d.suggested_fields->>'chuc_vu_nguoi_ky', ''),
                d.page_start::text || '-' || d.page_end::text,
                d.pdfa_object_key,
                d.ocr_json_key,
                d.pdfa_valid,
                d.split_confidence,
                d.low_confidence_flag,
                d.workflow_state
            FROM ocr_documents d
            ON CONFLICT (document_id) DO NOTHING;
            """;

        await using var conn = CreateConnection();
        await conn.ExecuteAsync(syncSql);
    }

    public async Task<List<HoSoQueueItemDto>> ListHoSoQueueAsync(string? state, int limit = 100)
    {
        await SyncFromOcrDocumentsAsync();
        limit = Math.Clamp(limit, 1, 200);
        const string sql = """
            SELECT
                h.hoso_code AS HosoCode,
                h.phong_code AS PhongCode,
                h.tieu_de_ho_so AS TieuDeHoSo,
                COUNT(v.document_id)::int AS TotalDocs,
                COUNT(v.document_id) FILTER (WHERE v.workflow_state IN ('PENDING_QC', 'APPROVED_QC', 'SIGNED', 'PACKAGED'))::int AS IndexedDocs,
                COUNT(v.document_id) FILTER (WHERE v.workflow_state = 'PENDING_QC')::int AS PendingQcDocs,
                COUNT(v.document_id) FILTER (WHERE v.low_confidence_flag = TRUE)::int AS LowConfidenceDocs,
                h.workflow_state AS WorkflowState,
                h.updated_at AS UpdatedAt
            FROM tt05_hosos h
            LEFT JOIN tt05_van_bans v ON v.hoso_code = h.hoso_code
            WHERE (@State IS NULL OR h.workflow_state = @State)
            GROUP BY h.hoso_code, h.phong_code, h.tieu_de_ho_so, h.workflow_state, h.updated_at
            ORDER BY h.updated_at DESC
            LIMIT @Limit;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync<HoSoQueueItemDto>(sql, new { State = state, Limit = limit });
        return rows.ToList();
    }

    public async Task<(PhongMetadataDto? Phong, HoSoMetadataDto? HoSo, List<VanBanMetadataDto> VanBans)> GetWorkspaceAsync(string hosoCode)
    {
        await SyncFromOcrDocumentsAsync();
        await using var conn = CreateConnection();

        const string hosoSql = """
            SELECT hoso_code AS HosoCode, phong_code AS PhongCode, muc_luc_so AS MucLucSo,
                   hop_so AS HopSo, ho_so_so AS HoSoSo, tieu_de_ho_so AS TieuDeHoSo,
                   thoi_gian_bat_dau AS ThoiGianBatDau, thoi_gian_ket_thuc AS ThoiGianKetThuc,
                   thoi_han_bao_quan AS ThoiHanBaoQuan, che_do_su_dung AS CheDoSuDung,
                   ngon_ngu AS NgonNgu, so_luong_to AS SoLuongTo, so_luong_van_ban AS SoLuongVanBan,
                   ky_hieu_thong_tin AS KyHieuThongTin, tu_khoa AS TuKhoa,
                   tinh_trang_vat_ly AS TinhTrangVatLy, nguoi_lap_ho_so AS NguoiLapHoSo,
                   ghi_chu AS GhiChu, dynamic_fields::text AS DynamicFieldsJson,
                   workflow_state AS WorkflowState, row_version AS RowVersion, updated_at AS UpdatedAt
            FROM tt05_hosos
            WHERE hoso_code = @HosoCode;
            """;
        var hosoRow = await conn.QuerySingleOrDefaultAsync<dynamic>(hosoSql, new { HosoCode = hosoCode });
        if (hosoRow is null) return (null, null, []);

        var hoso = new HoSoMetadataDto
        {
            HosoCode = hosoRow.hosocode,
            PhongCode = hosoRow.phongcode,
            MucLucSo = hosoRow.muclucso,
            HopSo = hosoRow.hopso,
            HoSoSo = hosoRow.hososo,
            TieuDeHoSo = hosoRow.tieudehoso,
            ThoiGianBatDau = hosoRow.thoigianbatdau,
            ThoiGianKetThuc = hosoRow.thoigianketthuc,
            ThoiHanBaoQuan = hosoRow.thoihanbaoquan,
            CheDoSuDung = hosoRow.chedosudung,
            NgonNgu = hosoRow.ngonngu,
            SoLuongTo = hosoRow.soluongto,
            SoLuongVanBan = hosoRow.soluongvanban,
            KyHieuThongTin = hosoRow.kyhieuthongtin,
            TuKhoa = hosoRow.tukhoa,
            TinhTrangVatLy = hosoRow.tinhtrangvatly,
            NguoiLapHoSo = hosoRow.nguoilaphoso,
            GhiChu = hosoRow.ghichu,
            DynamicFields = ParseDynamicFields((string?)hosoRow.dynamicfieldsjson),
            WorkflowState = hosoRow.workflowstate,
            RowVersion = hosoRow.rowversion,
            UpdatedAt = hosoRow.updatedat
        };

        const string phongSql = """
            SELECT phong_code AS PhongCode, ten_phong AS TenPhong, co_quan_luu_tru AS CoQuanLuuTru,
                   ma_co_quan_luu_tru AS MaCoQuanLuuTru, lich_su_don_vi AS LichSuDonVi,
                   thoi_gian_tai_lieu AS ThoiGianTaiLieu, tong_so_ho_so AS TongSoHoSo,
                   tong_so_van_ban AS TongSoVanBan, so_met_gia AS SoMetGia,
                   ngon_ngu_chinh AS NgonNguChinh, cong_cu_tra_cuu AS CongCuTraCuu,
                   tinh_trang_vat_ly AS TinhTrangVatLy, ghi_chu AS GhiChu,
                   dynamic_fields::text AS DynamicFieldsJson,
                   row_version AS RowVersion, updated_at AS UpdatedAt
            FROM tt05_phongs
            WHERE phong_code = @PhongCode;
            """;
        var phongRow = await conn.QuerySingleOrDefaultAsync<dynamic>(phongSql, new { hoso.PhongCode });
        var phong = phongRow is null
            ? new PhongMetadataDto { PhongCode = hoso.PhongCode, TenPhong = hoso.PhongCode }
            : new PhongMetadataDto
            {
                PhongCode = phongRow.phongcode,
                TenPhong = phongRow.tenphong,
                CoQuanLuuTru = phongRow.coquanluutru,
                MaCoQuanLuuTru = phongRow.macoquanluutru,
                LichSuDonVi = phongRow.lichsudonvi,
                ThoiGianTaiLieu = phongRow.thoigiantailieu,
                TongSoHoSo = phongRow.tongsohoso,
                TongSoVanBan = phongRow.tongsovanban,
                SoMetGia = phongRow.sometgia,
                NgonNguChinh = phongRow.ngonnguchinh,
                CongCuTraCuu = phongRow.congcutracuu,
                TinhTrangVatLy = phongRow.tinhtrangvatly,
                GhiChu = phongRow.ghichu,
                DynamicFields = ParseDynamicFields((string?)phongRow.dynamicfieldsjson),
                RowVersion = phongRow.rowversion,
                UpdatedAt = phongRow.updatedat
            };

        const string vbSql = """
            SELECT document_id AS DocumentId, doc_code AS DocCode, hoso_code AS HosoCode,
                   phong_code AS PhongCode, job_id AS JobId, seq_no AS SeqNo,
                   page_start AS PageStart, page_end AS PageEnd, so_to AS SoTo,
                   loai_van_ban AS LoaiVanBan, so_ky_hieu AS SoKyHieu, ngay_ban_hanh AS NgayBanHanh,
                   co_quan_ban_hanh AS CoQuanBanHanh, trich_yeu AS TrichYeu, ngon_ngu AS NgonNgu,
                   so_trang AS SoTrang, do_mat AS DoMat, do_khan AS DoKhan,
                   muc_do_tin_cay AS MucDoTinCay, nguoi_ky AS NguoiKy,
                   chuc_vu_nguoi_ky AS ChucVuNguoiKy, noi_nhan AS NoiNhan, tu_khoa AS TuKhoa,
                   tinh_trang_vat_ly AS TinhTrangVatLy, but_tich AS ButTich, ghi_chu AS GhiChu,
                   dynamic_fields::text AS DynamicFieldsJson,
                   pdfa_object_key AS PdfaObjectKey, ocr_json_key AS OcrJsonKey,
                   pdfa_valid AS PdfaValid, split_confidence AS SplitConfidence,
                   low_confidence_flag AS LowConfidenceFlag,
                   rescan_review_required AS RescanReviewRequired,
                   rescan_review_note AS RescanReviewNote,
                   workflow_state AS WorkflowState,
                   row_version AS RowVersion, updated_at AS UpdatedAt
            FROM tt05_van_bans
            WHERE hoso_code = @HosoCode
            ORDER BY seq_no ASC, document_id ASC;
            """;
        var vbRows = await conn.QueryAsync<dynamic>(vbSql, new { HosoCode = hosoCode });
        var vanBans = vbRows.Select(MapVanBan).ToList();
        return (phong, hoso, vanBans);
    }

    public async Task<VanBanMetadataDto?> GetVanBanAsync(string documentId)
    {
        const string sql = """
            SELECT document_id AS DocumentId, doc_code AS DocCode, hoso_code AS HosoCode,
                   phong_code AS PhongCode, job_id AS JobId, seq_no AS SeqNo,
                   page_start AS PageStart, page_end AS PageEnd, so_to AS SoTo,
                   loai_van_ban AS LoaiVanBan, so_ky_hieu AS SoKyHieu, ngay_ban_hanh AS NgayBanHanh,
                   co_quan_ban_hanh AS CoQuanBanHanh, trich_yeu AS TrichYeu, ngon_ngu AS NgonNgu,
                   so_trang AS SoTrang, do_mat AS DoMat, do_khan AS DoKhan,
                   muc_do_tin_cay AS MucDoTinCay, nguoi_ky AS NguoiKy,
                   chuc_vu_nguoi_ky AS ChucVuNguoiKy, noi_nhan AS NoiNhan, tu_khoa AS TuKhoa,
                   tinh_trang_vat_ly AS TinhTrangVatLy, but_tich AS ButTich, ghi_chu AS GhiChu,
                   dynamic_fields::text AS DynamicFieldsJson,
                   pdfa_object_key AS PdfaObjectKey, ocr_json_key AS OcrJsonKey,
                   pdfa_valid AS PdfaValid, split_confidence AS SplitConfidence,
                   low_confidence_flag AS LowConfidenceFlag,
                   rescan_review_required AS RescanReviewRequired,
                   rescan_review_note AS RescanReviewNote,
                   workflow_state AS WorkflowState,
                   row_version AS RowVersion, updated_at AS UpdatedAt
            FROM tt05_van_bans
            WHERE document_id = @DocumentId;
            """;
        await using var conn = CreateConnection();
        var row = await conn.QuerySingleOrDefaultAsync<dynamic>(sql, new { DocumentId = documentId });
        return row is null ? null : MapVanBan(row);
    }

    public async Task<(bool Updated, int CurrentVersion)> UpdatePhongAsync(
        string phongCode, PhongMetadataDto dto, int? expectedVersion, string actorId, string? actorIp)
    {
        const string sql = """
            UPDATE tt05_phongs
            SET ten_phong = @TenPhong,
                co_quan_luu_tru = @CoQuanLuuTru,
                ma_co_quan_luu_tru = @MaCoQuanLuuTru,
                lich_su_don_vi = @LichSuDonVi,
                thoi_gian_tai_lieu = @ThoiGianTaiLieu,
                tong_so_ho_so = @TongSoHoSo,
                tong_so_van_ban = @TongSoVanBan,
                so_met_gia = @SoMetGia,
                ngon_ngu_chinh = @NgonNguChinh,
                cong_cu_tra_cuu = @CongCuTraCuu,
                tinh_trang_vat_ly = @TinhTrangVatLy,
                ghi_chu = @GhiChu,
                dynamic_fields = CAST(@DynamicFieldsJson AS jsonb),
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE phong_code = @PhongCode
              AND (@ExpectedVersion IS NULL OR row_version = @ExpectedVersion)
              AND (
                    ten_phong IS DISTINCT FROM @TenPhong OR
                    co_quan_luu_tru IS DISTINCT FROM @CoQuanLuuTru OR
                    ma_co_quan_luu_tru IS DISTINCT FROM @MaCoQuanLuuTru OR
                    lich_su_don_vi IS DISTINCT FROM @LichSuDonVi OR
                    thoi_gian_tai_lieu IS DISTINCT FROM @ThoiGianTaiLieu OR
                    tong_so_ho_so IS DISTINCT FROM @TongSoHoSo OR
                    tong_so_van_ban IS DISTINCT FROM @TongSoVanBan OR
                    so_met_gia IS DISTINCT FROM @SoMetGia OR
                    ngon_ngu_chinh IS DISTINCT FROM @NgonNguChinh OR
                    cong_cu_tra_cuu IS DISTINCT FROM @CongCuTraCuu OR
                    tinh_trang_vat_ly IS DISTINCT FROM @TinhTrangVatLy OR
                    ghi_chu IS DISTINCT FROM @GhiChu OR
                    dynamic_fields IS DISTINCT FROM CAST(@DynamicFieldsJson AS jsonb)
              )
            RETURNING row_version;
            """;
        await using var conn = CreateConnection();
        var newVer = await conn.ExecuteScalarAsync<int?>(sql, new
        {
            PhongCode = phongCode,
            dto.TenPhong,
            dto.CoQuanLuuTru,
            dto.MaCoQuanLuuTru,
            dto.LichSuDonVi,
            dto.ThoiGianTaiLieu,
            dto.TongSoHoSo,
            dto.TongSoVanBan,
            dto.SoMetGia,
            dto.NgonNguChinh,
            dto.CongCuTraCuu,
            dto.TinhTrangVatLy,
            dto.GhiChu,
            DynamicFieldsJson = JsonSerializer.Serialize(dto.DynamicFields ?? new()),
            ExpectedVersion = expectedVersion
        });

        if (newVer is null)
        {
            var cur = await conn.ExecuteScalarAsync<int?>(
                "SELECT row_version FROM tt05_phongs WHERE phong_code = @PhongCode;",
                new { PhongCode = phongCode });
            if (cur is not null && (expectedVersion is null || cur.Value == expectedVersion.Value))
            {
                // No fields changed: keep version unchanged
                return (true, cur.Value);
            }
            return (false, cur ?? 0);
        }

        await WriteAuditAsync(conn, "tt05_phong", phongCode, "UPDATE_METADATA", actorId, actorIp, dto);
        return (true, newVer.Value);
    }

    public async Task<(bool Updated, int CurrentVersion)> UpdateHoSoAsync(
        string hosoCode, HoSoMetadataDto dto, int? expectedVersion, string actorId, string? actorIp)
    {
        const string sql = """
            UPDATE tt05_hosos
            SET muc_luc_so = @MucLucSo,
                hop_so = @HopSo,
                ho_so_so = @HoSoSo,
                tieu_de_ho_so = @TieuDeHoSo,
                thoi_gian_bat_dau = @ThoiGianBatDau,
                thoi_gian_ket_thuc = @ThoiGianKetThuc,
                thoi_han_bao_quan = @ThoiHanBaoQuan,
                che_do_su_dung = @CheDoSuDung,
                ngon_ngu = @NgonNgu,
                so_luong_to = @SoLuongTo,
                so_luong_van_ban = @SoLuongVanBan,
                ky_hieu_thong_tin = @KyHieuThongTin,
                tu_khoa = @TuKhoa,
                tinh_trang_vat_ly = @TinhTrangVatLy,
                nguoi_lap_ho_so = @NguoiLapHoSo,
                ghi_chu = @GhiChu,
                dynamic_fields = CAST(@DynamicFieldsJson AS jsonb),
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE hoso_code = @HosoCode
              AND (@ExpectedVersion IS NULL OR row_version = @ExpectedVersion)
              AND (
                    muc_luc_so IS DISTINCT FROM @MucLucSo OR
                    hop_so IS DISTINCT FROM @HopSo OR
                    ho_so_so IS DISTINCT FROM @HoSoSo OR
                    tieu_de_ho_so IS DISTINCT FROM @TieuDeHoSo OR
                    thoi_gian_bat_dau IS DISTINCT FROM @ThoiGianBatDau OR
                    thoi_gian_ket_thuc IS DISTINCT FROM @ThoiGianKetThuc OR
                    thoi_han_bao_quan IS DISTINCT FROM @ThoiHanBaoQuan OR
                    che_do_su_dung IS DISTINCT FROM @CheDoSuDung OR
                    ngon_ngu IS DISTINCT FROM @NgonNgu OR
                    so_luong_to IS DISTINCT FROM @SoLuongTo OR
                    so_luong_van_ban IS DISTINCT FROM @SoLuongVanBan OR
                    ky_hieu_thong_tin IS DISTINCT FROM @KyHieuThongTin OR
                    tu_khoa IS DISTINCT FROM @TuKhoa OR
                    tinh_trang_vat_ly IS DISTINCT FROM @TinhTrangVatLy OR
                    nguoi_lap_ho_so IS DISTINCT FROM @NguoiLapHoSo OR
                    ghi_chu IS DISTINCT FROM @GhiChu OR
                    dynamic_fields IS DISTINCT FROM CAST(@DynamicFieldsJson AS jsonb)
              )
            RETURNING row_version;
            """;
        await using var conn = CreateConnection();
        var newVer = await conn.ExecuteScalarAsync<int?>(sql, new
        {
            HosoCode = hosoCode,
            dto.MucLucSo,
            dto.HopSo,
            dto.HoSoSo,
            dto.TieuDeHoSo,
            dto.ThoiGianBatDau,
            dto.ThoiGianKetThuc,
            dto.ThoiHanBaoQuan,
            dto.CheDoSuDung,
            dto.NgonNgu,
            dto.SoLuongTo,
            dto.SoLuongVanBan,
            dto.KyHieuThongTin,
            dto.TuKhoa,
            dto.TinhTrangVatLy,
            dto.NguoiLapHoSo,
            dto.GhiChu,
            DynamicFieldsJson = JsonSerializer.Serialize(dto.DynamicFields ?? new()),
            ExpectedVersion = expectedVersion
        });

        if (newVer is null)
        {
            var cur = await conn.ExecuteScalarAsync<int?>(
                "SELECT row_version FROM tt05_hosos WHERE hoso_code = @HosoCode;",
                new { HosoCode = hosoCode });
            if (cur is not null && (expectedVersion is null || cur.Value == expectedVersion.Value))
            {
                return (true, cur.Value);
            }
            return (false, cur ?? 0);
        }

        await WriteAuditAsync(conn, "tt05_hoso", hosoCode, "UPDATE_METADATA", actorId, actorIp, dto);
        return (true, newVer.Value);
    }

    public async Task<(bool Updated, int CurrentVersion)> UpdateVanBanAsync(
        string documentId, VanBanMetadataDto dto, int? expectedVersion, string actorId, string? actorIp)
    {
        const string sql = """
            UPDATE tt05_van_bans
            SET loai_van_ban = @LoaiVanBan,
                so_ky_hieu = @SoKyHieu,
                ngay_ban_hanh = @NgayBanHanh,
                co_quan_ban_hanh = @CoQuanBanHanh,
                trich_yeu = @TrichYeu,
                ngon_ngu = @NgonNgu,
                so_trang = @SoTrang,
                so_to = @SoTo,
                do_mat = @DoMat,
                do_khan = @DoKhan,
                muc_do_tin_cay = @MucDoTinCay,
                nguoi_ky = @NguoiKy,
                chuc_vu_nguoi_ky = @ChucVuNguoiKy,
                noi_nhan = @NoiNhan,
                tu_khoa = @TuKhoa,
                tinh_trang_vat_ly = @TinhTrangVatLy,
                but_tich = @ButTich,
                ghi_chu = @GhiChu,
                dynamic_fields = CAST(@DynamicFieldsJson AS jsonb),
                workflow_state = CASE WHEN workflow_state = 'READY_FOR_INDEXING' THEN 'IN_PROGRESS' ELSE workflow_state END,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId
              AND (@ExpectedVersion IS NULL OR row_version = @ExpectedVersion)
              AND (
                    loai_van_ban IS DISTINCT FROM @LoaiVanBan OR
                    so_ky_hieu IS DISTINCT FROM @SoKyHieu OR
                    ngay_ban_hanh IS DISTINCT FROM @NgayBanHanh OR
                    co_quan_ban_hanh IS DISTINCT FROM @CoQuanBanHanh OR
                    trich_yeu IS DISTINCT FROM @TrichYeu OR
                    ngon_ngu IS DISTINCT FROM @NgonNgu OR
                    so_trang IS DISTINCT FROM @SoTrang OR
                    so_to IS DISTINCT FROM @SoTo OR
                    do_mat IS DISTINCT FROM @DoMat OR
                    do_khan IS DISTINCT FROM @DoKhan OR
                    muc_do_tin_cay IS DISTINCT FROM @MucDoTinCay OR
                    nguoi_ky IS DISTINCT FROM @NguoiKy OR
                    chuc_vu_nguoi_ky IS DISTINCT FROM @ChucVuNguoiKy OR
                    noi_nhan IS DISTINCT FROM @NoiNhan OR
                    tu_khoa IS DISTINCT FROM @TuKhoa OR
                    tinh_trang_vat_ly IS DISTINCT FROM @TinhTrangVatLy OR
                    but_tich IS DISTINCT FROM @ButTich OR
                    ghi_chu IS DISTINCT FROM @GhiChu OR
                    dynamic_fields IS DISTINCT FROM CAST(@DynamicFieldsJson AS jsonb)
              )
            RETURNING row_version;
            """;
        await using var conn = CreateConnection();
        var newVer = await conn.ExecuteScalarAsync<int?>(sql, new
        {
            DocumentId = documentId,
            dto.LoaiVanBan,
            dto.SoKyHieu,
            dto.NgayBanHanh,
            dto.CoQuanBanHanh,
            dto.TrichYeu,
            dto.NgonNgu,
            dto.SoTrang,
            dto.SoTo,
            dto.DoMat,
            dto.DoKhan,
            dto.MucDoTinCay,
            dto.NguoiKy,
            dto.ChucVuNguoiKy,
            dto.NoiNhan,
            dto.TuKhoa,
            dto.TinhTrangVatLy,
            dto.ButTich,
            dto.GhiChu,
            DynamicFieldsJson = JsonSerializer.Serialize(dto.DynamicFields ?? new()),
            ExpectedVersion = expectedVersion
        });

        if (newVer is null)
        {
            var cur = await conn.ExecuteScalarAsync<int?>(
                "SELECT row_version FROM tt05_van_bans WHERE document_id = @DocumentId;",
                new { DocumentId = documentId });
            if (cur is not null && (expectedVersion is null || cur.Value == expectedVersion.Value))
            {
                return (true, cur.Value);
            }
            return (false, cur ?? 0);
        }

        await WriteAuditAsync(conn, "tt05_van_ban", documentId, "UPDATE_METADATA", actorId, actorIp, dto);
        return (true, newVer.Value);
    }

    public async Task<bool> SubmitVanBanQcAsync(string documentId, string actorId, string? actorIp, string? note)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var affected = await conn.ExecuteAsync("""
            UPDATE tt05_van_bans
            SET workflow_state = 'PENDING_QC',
                assigned_to_user_id = @ActorId,
                rescan_review_required = FALSE,
                rescan_review_note = NULL,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId, ActorId = actorId }, tx);

        if (affected == 0) return false;

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET workflow_state = 'PENDING_QC',
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId }, tx);

        await conn.ExecuteAsync("""
            UPDATE tt05_hosos h
            SET workflow_state = CASE
                WHEN NOT EXISTS (
                    SELECT 1 FROM tt05_van_bans v
                    WHERE v.hoso_code = h.hoso_code AND v.workflow_state <> 'PENDING_QC'
                ) THEN 'PENDING_QC'
                ELSE 'IN_PROGRESS'
            END,
            updated_at = NOW()
            WHERE h.hoso_code = (SELECT hoso_code FROM tt05_van_bans WHERE document_id = @DocumentId);
            """, new { DocumentId = documentId }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @DocumentId, 'SUBMIT_QC', @ActorId, @ActorIp, CAST(@NewVal AS jsonb));
            """, new
        {
            DocumentId = documentId,
            ActorId = actorId,
            ActorIp = actorIp,
            NewVal = JsonSerializer.Serialize(new { workflow_state = "PENDING_QC", note })
        }, tx);

        await tx.CommitAsync();
        return true;
    }

    public async Task<int> RenumberHoSoAsync(string hosoCode, List<string> orderedDocIds, string actorId, string? actorIp)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var ids = orderedDocIds.Count > 0
            ? orderedDocIds
            : (await conn.QueryAsync<string>(
                "SELECT document_id FROM tt05_van_bans WHERE hoso_code = @HosoCode ORDER BY page_start ASC, page_end ASC, seq_no ASC, document_id ASC;",
                new { HosoCode = hosoCode }, tx)).ToList();

        int seq = 0;
        foreach (var docId in ids)
        {
            seq++;
            var docSeq = seq.ToString("D7");
            var docCode = Tt05MetadataValidator.BuildDocCode(hosoCode, seq);
            await conn.ExecuteAsync("""
                UPDATE tt05_van_bans
                SET seq_no = @SeqNo,
                    doc_code = @DocCode,
                    row_version = row_version + 1,
                    updated_at = NOW()
                WHERE document_id = @DocumentId
                  AND hoso_code = @HosoCode
                  AND workflow_state NOT IN ('APPROVED_QC', 'SIGNED', 'PACKAGED');
                """, new { SeqNo = seq, DocCode = docCode, DocumentId = docId, HosoCode = hosoCode }, tx);

            await conn.ExecuteAsync("""
                UPDATE ocr_documents
                SET doc_seq = @DocSeq,
                    row_version = row_version + 1,
                    updated_at = NOW()
                WHERE document_id = @DocumentId
                  AND hoso_code = @HosoCode
                  AND doc_seq IS DISTINCT FROM @DocSeq;
                """, new { DocSeq = docSeq, DocumentId = docId, HosoCode = hosoCode }, tx);
        }

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_hoso', @HosoCode, 'RENUMBER_DOCS', @ActorId, @ActorIp, CAST(@NewVal AS jsonb));
            """, new
        {
            HosoCode = hosoCode,
            ActorId = actorId,
            ActorIp = actorIp,
            NewVal = JsonSerializer.Serialize(new { count = seq, ordered_document_ids = ids })
        }, tx);

        await tx.CommitAsync();
        return seq;
    }

    public async Task<(bool Confirmed, int RowVersion)> ConfirmSplitAsync(
        string documentId, string actorId, string? actorIp, string? note)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var newVer = await conn.ExecuteScalarAsync<int?>("""
            UPDATE tt05_van_bans
            SET low_confidence_flag = FALSE,
                split_confidence = 1.0,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId
            RETURNING row_version;
            """, new { DocumentId = documentId }, tx);

        if (newVer is null) return (false, 0);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET low_confidence_flag = FALSE,
                split_confidence = 1.0,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @DocumentId;
            """, new { DocumentId = documentId }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @DocumentId, 'CONFIRM_SPLIT', @ActorId, @ActorIp, CAST(@NewVal AS jsonb));
            """, new
        {
            DocumentId = documentId,
            ActorId = actorId,
            ActorIp = actorIp,
            NewVal = JsonSerializer.Serialize(new { low_confidence_flag = false, split_confidence = 1.0, note })
        }, tx);

        await tx.CommitAsync();
        return (true, newVer.Value);
    }

    public async Task<(VanBanMetadataDto? Prev, VanBanMetadataDto? Current)> GetDocumentWithPreviousAsync(string documentId)
    {
        var current = await GetVanBanAsync(documentId);
        if (current is null) return (null, null);

        const string sql = """
            SELECT document_id AS DocumentId, doc_code AS DocCode, hoso_code AS HosoCode,
                   phong_code AS PhongCode, job_id AS JobId, seq_no AS SeqNo,
                   page_start AS PageStart, page_end AS PageEnd, so_to AS SoTo,
                   loai_van_ban AS LoaiVanBan, so_ky_hieu AS SoKyHieu, ngay_ban_hanh AS NgayBanHanh,
                   co_quan_ban_hanh AS CoQuanBanHanh, trich_yeu AS TrichYeu, ngon_ngu AS NgonNgu,
                   so_trang AS SoTrang, do_mat AS DoMat, do_khan AS DoKhan,
                   muc_do_tin_cay AS MucDoTinCay, nguoi_ky AS NguoiKy,
                   chuc_vu_nguoi_ky AS ChucVuNguoiKy, noi_nhan AS NoiNhan, tu_khoa AS TuKhoa,
                   tinh_trang_vat_ly AS TinhTrangVatLy, but_tich AS ButTich, ghi_chu AS GhiChu,
                   dynamic_fields::text AS DynamicFieldsJson,
                   pdfa_object_key AS PdfaObjectKey, ocr_json_key AS OcrJsonKey,
                   pdfa_valid AS PdfaValid, split_confidence AS SplitConfidence,
                   low_confidence_flag AS LowConfidenceFlag,
                   rescan_review_required AS RescanReviewRequired,
                   rescan_review_note AS RescanReviewNote,
                   workflow_state AS WorkflowState,
                   row_version AS RowVersion, updated_at AS UpdatedAt
            FROM tt05_van_bans
            WHERE hoso_code = @HosoCode
            ORDER BY seq_no ASC, document_id ASC;
            """;
        await using var conn = CreateConnection();
        var list = (await conn.QueryAsync<dynamic>(sql, new { current.HosoCode })).Select(MapVanBan).ToList();
        int idx = list.FindIndex(v => v.DocumentId == documentId);
        if (idx <= 0) return (null, current);
        return (list[idx - 1], list[idx]);
    }

    public async Task CommitMergeIntoPreviousAsync(
        VanBanMetadataDto prevDoc,
        VanBanMetadataDto removedDoc,
        int newPageStart,
        int newPageEnd,
        int totalPages,
        string pdfSha256,
        string ocrSha256,
        double avgPageSizeKb,
        string? fallbackNguoiKy,
        string? fallbackChucVu,
        string actorId,
        string? actorIp)
    {
        var soTrang = newPageStart == newPageEnd ? $"{newPageStart}" : $"{newPageStart}-{newPageEnd}";
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync("""
            UPDATE tt05_van_bans
            SET page_start = @NewPageStart,
                page_end = @NewPageEnd,
                so_to = @TotalPages,
                so_trang = @SoTrang,
                nguoi_ky = COALESCE(NULLIF(nguoi_ky, ''), @FallbackNguoiKy),
                chuc_vu_nguoi_ky = COALESCE(NULLIF(chuc_vu_nguoi_ky, ''), @FallbackChucVu),
                low_confidence_flag = FALSE,
                split_confidence = 1.0,
                workflow_state = CASE WHEN workflow_state = 'PENDING_QC' THEN 'IN_PROGRESS' ELSE workflow_state END,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @PrevDocId;
            """, new
        {
            PrevDocId = prevDoc.DocumentId,
            NewPageStart = newPageStart,
            NewPageEnd = newPageEnd,
            TotalPages = totalPages,
            SoTrang = soTrang,
            FallbackNguoiKy = fallbackNguoiKy,
            FallbackChucVu = fallbackChucVu
        }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET page_start = @NewPageStart,
                page_end = @NewPageEnd,
                pdfa_sha256 = @PdfSha256,
                ocr_json_sha256 = @OcrSha256,
                avg_page_size_kb = @AvgPageSizeKb,
                low_confidence_flag = FALSE,
                split_confidence = 1.0,
                workflow_state = CASE WHEN workflow_state = 'PENDING_QC' THEN 'IN_PROGRESS' ELSE workflow_state END,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @PrevDocId;
            """, new
        {
            PrevDocId = prevDoc.DocumentId,
            NewPageStart = newPageStart,
            NewPageEnd = newPageEnd,
            PdfSha256 = pdfSha256,
            OcrSha256 = ocrSha256,
            AvgPageSizeKb = avgPageSizeKb
        }, tx);

        await conn.ExecuteAsync("DELETE FROM tt05_van_bans WHERE document_id = @RemovedId;", new { RemovedId = removedDoc.DocumentId }, tx);
        await conn.ExecuteAsync("DELETE FROM ocr_documents WHERE document_id = @RemovedId;", new { RemovedId = removedDoc.DocumentId }, tx);

        // Re-sequence remaining documents cleanly in the same HoSo
        var remaining = (await conn.QueryAsync<(string DocumentId, int SeqNo, string WorkflowState)>("""
            SELECT document_id, seq_no, workflow_state
            FROM tt05_van_bans
            WHERE hoso_code = @HosoCode
            ORDER BY seq_no ASC, document_id ASC;
            """, new { prevDoc.HosoCode }, tx)).ToList();

        int seq = 0;
        foreach (var row in remaining)
        {
            seq++;
            if (row.SeqNo == seq) continue;
            var docCode = Tt05MetadataValidator.BuildDocCode(prevDoc.HosoCode, seq);
            var docSeq = seq.ToString("D7");
            await conn.ExecuteAsync("""
                UPDATE tt05_van_bans
                SET seq_no = @SeqNo,
                    doc_code = CASE WHEN workflow_state NOT IN ('APPROVED_QC', 'SIGNED', 'PACKAGED') THEN @DocCode ELSE doc_code END,
                    updated_at = NOW()
                WHERE document_id = @DocumentId;
                """, new { SeqNo = seq, DocCode = docCode, row.DocumentId }, tx);

            await conn.ExecuteAsync("""
                UPDATE ocr_documents
                SET doc_seq = @DocSeq,
                    updated_at = NOW()
                WHERE document_id = @DocumentId
                  AND workflow_state NOT IN ('APPROVED_QC', 'SIGNED', 'PACKAGED');
                """, new { DocSeq = docSeq, row.DocumentId }, tx);
        }

        await conn.ExecuteAsync("""
            UPDATE tt05_hosos h
            SET so_luong_van_ban = (SELECT COUNT(*) FROM tt05_van_bans v WHERE v.hoso_code = h.hoso_code),
                so_luong_to = COALESCE((SELECT SUM(GREATEST(1, v.so_to)) FROM tt05_van_bans v WHERE v.hoso_code = h.hoso_code), 0),
                updated_at = NOW()
            WHERE h.hoso_code = @HosoCode;
            """, new { prevDoc.HosoCode }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @PrevDocId, 'MERGE_INTO_PREV', @ActorId, @ActorIp, CAST(@NewVal AS jsonb));
            """, new
        {
            PrevDocId = prevDoc.DocumentId,
            ActorId = actorId,
            ActorIp = actorIp,
            NewVal = JsonSerializer.Serialize(new
            {
                merged_into = prevDoc.DocumentId,
                removed_document_id = removedDoc.DocumentId,
                hoso_code = prevDoc.HosoCode,
                page_start = newPageStart,
                page_end = newPageEnd,
                total_pages = totalPages
            })
        }, tx);

        await tx.CommitAsync();
    }

    public async Task CommitSplitDocumentAsync(
        VanBanMetadataDto sourceDoc,
        string newDocId,
        string newPdfaObjectKey,
        string newOcrJsonKey,
        int splitAtPage,
        int firstPageStart,
        int firstPageEnd,
        int firstPages,
        string firstPdfSha,
        string firstOcrSha,
        double firstAvgKb,
        int secondPageStart,
        int secondPageEnd,
        int secondPages,
        string secondPdfSha,
        string secondOcrSha,
        double secondAvgKb,
        ExtractedMetadataValues secondSuggested,
        string actorId,
        string? actorIp)
    {
        var firstSoTrang = firstPageStart == firstPageEnd ? $"{firstPageStart}" : $"{firstPageStart}-{firstPageEnd}";
        var secondSoTrang = secondPageStart == secondPageEnd ? $"{secondPageStart}" : $"{secondPageStart}-{secondPageEnd}";
        int newSeqNo = sourceDoc.SeqNo + 1;
        var newDocCode = Tt05MetadataValidator.BuildDocCode(sourceDoc.HosoCode, newSeqNo);
        var newDocSeq = newSeqNo.ToString("D7");

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var batchId = await conn.ExecuteScalarAsync<string?>(
            "SELECT batch_id FROM ocr_documents WHERE document_id = @DocumentId;",
            new { sourceDoc.DocumentId }, tx) ?? sourceDoc.JobId;

        var hasJob = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM ocr_jobs WHERE job_id = @JobId);",
            new { sourceDoc.JobId }, tx);

        // Shift seq_no of subsequent documents by +1
        var afterDocs = (await conn.QueryAsync<(string DocumentId, int SeqNo, string WorkflowState)>("""
            SELECT document_id, seq_no, workflow_state
            FROM tt05_van_bans
            WHERE hoso_code = @HosoCode AND seq_no > @SourceSeqNo
            ORDER BY seq_no DESC;
            """, new { sourceDoc.HosoCode, SourceSeqNo = sourceDoc.SeqNo }, tx)).ToList();

        foreach (var row in afterDocs)
        {
            int shiftedSeq = row.SeqNo + 1;
            var shiftedCode = Tt05MetadataValidator.BuildDocCode(sourceDoc.HosoCode, shiftedSeq);
            var shiftedDocSeq = shiftedSeq.ToString("D7");
            await conn.ExecuteAsync("""
                UPDATE tt05_van_bans
                SET seq_no = @SeqNo,
                    doc_code = CASE WHEN workflow_state NOT IN ('APPROVED_QC', 'SIGNED', 'PACKAGED') THEN @DocCode ELSE doc_code END,
                    updated_at = NOW()
                WHERE document_id = @DocumentId;
                """, new { SeqNo = shiftedSeq, DocCode = shiftedCode, row.DocumentId }, tx);

            await conn.ExecuteAsync("""
                UPDATE ocr_documents
                SET doc_seq = @DocSeq,
                    updated_at = NOW()
                WHERE document_id = @DocumentId
                  AND workflow_state NOT IN ('APPROVED_QC', 'SIGNED', 'PACKAGED');
                """, new { DocSeq = shiftedDocSeq, row.DocumentId }, tx);
        }

        // Update first (source) document
        await conn.ExecuteAsync("""
            UPDATE tt05_van_bans
            SET page_start = @FirstPageStart,
                page_end = @FirstPageEnd,
                so_to = @FirstPages,
                so_trang = @FirstSoTrang,
                low_confidence_flag = FALSE,
                split_confidence = 1.0,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @SourceDocId;
            """, new
        {
            SourceDocId = sourceDoc.DocumentId,
            FirstPageStart = firstPageStart,
            FirstPageEnd = firstPageEnd,
            FirstPages = firstPages,
            FirstSoTrang = firstSoTrang
        }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET page_start = @FirstPageStart,
                page_end = @FirstPageEnd,
                pdfa_sha256 = @FirstPdfSha,
                ocr_json_sha256 = @FirstOcrSha,
                avg_page_size_kb = @FirstAvgKb,
                low_confidence_flag = FALSE,
                split_confidence = 1.0,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE document_id = @SourceDocId;
            """, new
        {
            SourceDocId = sourceDoc.DocumentId,
            FirstPageStart = firstPageStart,
            FirstPageEnd = firstPageEnd,
            FirstPdfSha = firstPdfSha,
            FirstOcrSha = firstOcrSha,
            FirstAvgKb = firstAvgKb
        }, tx);

        var suggestedJson = JsonSerializer.Serialize(new
        {
            loai_van_ban = secondSuggested.LoaiVanBan,
            so_ky_hieu = secondSuggested.SoKyHieu,
            ngay_ban_hanh = secondSuggested.NgayBanHanh,
            co_quan_ban_hanh = secondSuggested.CoQuanBanHanh,
            trich_yeu = secondSuggested.TrichYeu,
            nguoi_ky = secondSuggested.NguoiKy,
            chuc_vu_nguoi_ky = secondSuggested.ChucVuNguoiKy
        }, Mod04JsonDefaults.Options);

        // Insert newly split document into ocr_documents (if parent ocr_job exists) and tt05_van_bans
        if (hasJob)
        {
            await conn.ExecuteAsync("""
                INSERT INTO ocr_documents (
                    document_id, job_id, batch_id, phong_code, hoso_code, doc_seq,
                    page_start, page_end, pdfa_object_key, pdfa_sha256,
                    ocr_json_key, ocr_json_sha256, pdfa_valid, avg_page_size_kb,
                    split_confidence, low_confidence_flag, warnings_json, suggested_fields, workflow_state
                ) VALUES (
                    @NewDocId, @JobId, @BatchId, @PhongCode, @HosoCode, @DocSeq,
                    @SecondPageStart, @SecondPageEnd, @NewPdfaKey, @SecondPdfSha,
                    @NewOcrKey, @SecondOcrSha, @PdfaValid, @SecondAvgKb,
                    1.0, FALSE, '[]'::jsonb, CAST(@SuggestedJson AS jsonb), 'READY_FOR_INDEXING'
                );
                """, new
            {
                NewDocId = newDocId,
                sourceDoc.JobId,
                BatchId = batchId,
                sourceDoc.PhongCode,
                sourceDoc.HosoCode,
                DocSeq = newDocSeq,
                SecondPageStart = secondPageStart,
                SecondPageEnd = secondPageEnd,
                NewPdfaKey = newPdfaObjectKey,
                SecondPdfSha = secondPdfSha,
                NewOcrKey = newOcrJsonKey,
                SecondOcrSha = secondOcrSha,
                sourceDoc.PdfaValid,
                SecondAvgKb = secondAvgKb,
                SuggestedJson = suggestedJson
            }, tx);
        }

        await conn.ExecuteAsync("""
            INSERT INTO tt05_van_bans (
                document_id, doc_code, hoso_code, phong_code, job_id,
                seq_no, page_start, page_end, so_to,
                loai_van_ban, so_ky_hieu, ngay_ban_hanh, co_quan_ban_hanh, trich_yeu,
                nguoi_ky, chuc_vu_nguoi_ky,
                so_trang, pdfa_object_key, ocr_json_key, pdfa_valid,
                split_confidence, low_confidence_flag, workflow_state
            ) VALUES (
                @NewDocId, @NewDocCode, @HosoCode, @PhongCode, @JobId,
                @NewSeqNo, @SecondPageStart, @SecondPageEnd, @SecondPages,
                @LoaiVanBan, @SoKyHieu, @NgayBanHanh, @CoQuanBanHanh, @TrichYeu,
                @NguoiKy, @ChucVuNguoiKy,
                @SecondSoTrang, @NewPdfaKey, @NewOcrKey, @PdfaValid,
                1.0, FALSE, 'READY_FOR_INDEXING'
            );
            """, new
        {
            NewDocId = newDocId,
            NewDocCode = newDocCode,
            sourceDoc.HosoCode,
            sourceDoc.PhongCode,
            sourceDoc.JobId,
            NewSeqNo = newSeqNo,
            SecondPageStart = secondPageStart,
            SecondPageEnd = secondPageEnd,
            SecondPages = secondPages,
            secondSuggested.LoaiVanBan,
            secondSuggested.SoKyHieu,
            secondSuggested.NgayBanHanh,
            secondSuggested.CoQuanBanHanh,
            secondSuggested.TrichYeu,
            secondSuggested.NguoiKy,
            secondSuggested.ChucVuNguoiKy,
            SecondSoTrang = secondSoTrang,
            NewPdfaKey = newPdfaObjectKey,
            NewOcrKey = newOcrJsonKey,
            sourceDoc.PdfaValid
        }, tx);

        await conn.ExecuteAsync("""
            UPDATE tt05_hosos h
            SET so_luong_van_ban = (SELECT COUNT(*) FROM tt05_van_bans v WHERE v.hoso_code = h.hoso_code),
                so_luong_to = COALESCE((SELECT SUM(GREATEST(1, v.so_to)) FROM tt05_van_bans v WHERE v.hoso_code = h.hoso_code), 0),
                workflow_state = 'IN_PROGRESS',
                updated_at = NOW()
            WHERE h.hoso_code = @HosoCode;
            """, new { sourceDoc.HosoCode }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('tt05_van_ban', @SourceDocId, 'SPLIT_DOCUMENT', @ActorId, @ActorIp, CAST(@NewVal AS jsonb));
            """, new
        {
            SourceDocId = sourceDoc.DocumentId,
            ActorId = actorId,
            ActorIp = actorIp,
            NewVal = JsonSerializer.Serialize(new
            {
                source_document_id = sourceDoc.DocumentId,
                new_document_id = newDocId,
                new_doc_code = newDocCode,
                hoso_code = sourceDoc.HosoCode,
                split_at_page = splitAtPage,
                first_pages = firstPages,
                second_pages = secondPages
            })
        }, tx);

        await tx.CommitAsync();
    }

    public async Task<Dictionary<string, List<LookupCatalogItemDto>>> GetLookupsAsync()
    {
        const string sql = """
            SELECT category AS Category, code AS Code, label AS Label, sort_order AS SortOrder
            FROM tt05_lookup_catalogs
            ORDER BY category ASC, sort_order ASC, label ASC;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync<LookupCatalogItemDto>(sql);
        return rows
            .GroupBy(r => r.Category)
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    private static async Task WriteAuditAsync(
        NpgsqlConnection conn, string entityType, string entityId, string action, string actorId, string? actorIp, object payload)
    {
        try
        {
            await conn.ExecuteAsync("""
                INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
                VALUES (@EntityType, @EntityId, @Action, @ActorId, @ActorIp, CAST(@NewValues AS jsonb));
                """, new
            {
                EntityType = entityType,
                EntityId = entityId,
                Action = action,
                ActorId = actorId,
                ActorIp = actorIp,
                NewValues = JsonSerializer.Serialize(payload, Mod04JsonDefaults.Options)
            });
        }
        catch
        {
            // Keep metadata save resilient if audit_logs doesn't exist yet in standalone dev DB
        }
    }

    private static Dictionary<string, string?> ParseDynamicFields(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public async Task<List<MetadataFieldDefinitionDto>> ListFieldDefinitionsAsync(string? level = null)
    {
        const string sql = """
            SELECT level AS Level,
                   field_key AS FieldKey,
                   label AS Label,
                   field_type AS FieldType,
                   datalist_cat AS DatalistCat,
                   placeholder AS Placeholder,
                   is_system AS IsSystem,
                   is_required AS IsRequired,
                   is_visible AS IsVisible,
                   col_span AS ColSpan,
                   sort_order AS SortOrder
            FROM tt05_field_definitions
            WHERE (@Level IS NULL OR level = @Level)
            ORDER BY level, sort_order, field_key;
            """;
        await using var conn = CreateConnection();
        return (await conn.QueryAsync<MetadataFieldDefinitionDto>(sql, new { Level = level })).ToList();
    }

    public async Task<(bool Created, string? Error, MetadataFieldDefinitionDto? Field)> CreateCustomFieldAsync(
        UpsertFieldDefinitionRequest req, string actorId, string? actorIp)
    {
        await using var conn = CreateConnection();
        var exists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM tt05_field_definitions WHERE level = @Level AND field_key = @FieldKey;",
            new { req.Level, req.FieldKey });
        if (exists > 0)
        {
            return (false, $"Trường '{req.FieldKey}' đã tồn tại ở cấp '{req.Level}'.", null);
        }

        const string sql = """
            INSERT INTO tt05_field_definitions
                (level, field_key, label, field_type, datalist_cat, placeholder, is_system, is_required, is_visible, col_span, sort_order, updated_at)
            VALUES
                (@Level, @FieldKey, @Label, @FieldType, @DatalistCat, @Placeholder, FALSE, @IsRequired, @IsVisible, @ColSpan, @SortOrder, NOW())
            RETURNING level AS Level, field_key AS FieldKey, label AS Label, field_type AS FieldType,
                      datalist_cat AS DatalistCat, placeholder AS Placeholder, is_system AS IsSystem,
                      is_required AS IsRequired, is_visible AS IsVisible, col_span AS ColSpan, sort_order AS SortOrder;
            """;
        var created = await conn.QuerySingleAsync<MetadataFieldDefinitionDto>(sql, new
        {
            req.Level,
            req.FieldKey,
            req.Label,
            req.FieldType,
            req.DatalistCat,
            req.Placeholder,
            req.IsRequired,
            req.IsVisible,
            ColSpan = req.ColSpan == 2 ? 2 : 1,
            req.SortOrder
        });
        await WriteAuditAsync(conn, "tt05_field_schema", $"{req.Level}.{req.FieldKey}", "CREATE_FIELD", actorId, actorIp, created);
        return (true, null, created);
    }

    public async Task<(bool Updated, string? Error, MetadataFieldDefinitionDto? Field)> UpdateFieldDefinitionAsync(
        string level, string fieldKey, UpsertFieldDefinitionRequest req, string actorId, string? actorIp)
    {
        await using var conn = CreateConnection();
        const string sql = """
            UPDATE tt05_field_definitions
            SET label = @Label,
                field_type = CASE
                    WHEN NOT is_system THEN @FieldType
                    WHEN field_type IN ('text', 'textarea') AND @FieldType IN ('text', 'textarea') THEN @FieldType
                    ELSE field_type
                END,
                datalist_cat = CASE WHEN is_system THEN datalist_cat ELSE @DatalistCat END,
                placeholder = @Placeholder,
                is_required = CASE WHEN field_type = 'readonly' THEN is_required ELSE @IsRequired END,
                is_visible = @IsVisible,
                col_span = @ColSpan,
                sort_order = @SortOrder,
                updated_at = NOW()
            WHERE level = @Level AND field_key = @FieldKey
            RETURNING level AS Level, field_key AS FieldKey, label AS Label, field_type AS FieldType,
                      datalist_cat AS DatalistCat, placeholder AS Placeholder, is_system AS IsSystem,
                      is_required AS IsRequired, is_visible AS IsVisible, col_span AS ColSpan, sort_order AS SortOrder;
            """;
        var updated = await conn.QuerySingleOrDefaultAsync<MetadataFieldDefinitionDto>(sql, new
        {
            Level = level,
            FieldKey = fieldKey,
            req.Label,
            req.FieldType,
            req.DatalistCat,
            req.Placeholder,
            req.IsRequired,
            req.IsVisible,
            ColSpan = req.ColSpan == 2 ? 2 : 1,
            req.SortOrder
        });
        if (updated is null)
        {
            return (false, $"Không tìm thấy trường '{fieldKey}' ở cấp '{level}'.", null);
        }
        await WriteAuditAsync(conn, "tt05_field_schema", $"{level}.{fieldKey}", "UPDATE_FIELD", actorId, actorIp, updated);
        return (true, null, updated);
    }

    public async Task<(bool Deleted, string? Error)> DeleteCustomFieldAsync(
        string level, string fieldKey, string actorId, string? actorIp)
    {
        await using var conn = CreateConnection();
        var isSystem = await conn.ExecuteScalarAsync<bool?>(
            "SELECT is_system FROM tt05_field_definitions WHERE level = @Level AND field_key = @FieldKey;",
            new { Level = level, FieldKey = fieldKey });
        if (isSystem is null)
        {
            return (false, $"Không tìm thấy trường '{fieldKey}' ở cấp '{level}'.");
        }
        if (isSystem.Value)
        {
            return (false, "Không thể xóa trường hệ thống chuẩn TT05. Bạn chỉ có thể ẩn trường này.");
        }
        await conn.ExecuteAsync(
            "DELETE FROM tt05_field_definitions WHERE level = @Level AND field_key = @FieldKey;",
            new { Level = level, FieldKey = fieldKey });
        await WriteAuditAsync(conn, "tt05_field_schema", $"{level}.{fieldKey}", "DELETE_FIELD", actorId, actorIp, new { level, fieldKey });
        return (true, null);
    }

    private static VanBanMetadataDto MapVanBan(dynamic r) => new()
    {
        DocumentId = r.documentid,
        DocCode = r.doccode,
        HosoCode = r.hosocode,
        PhongCode = r.phongcode,
        JobId = r.jobid,
        SeqNo = r.seqno,
        PageStart = r.pagestart,
        PageEnd = r.pageend,
        SoTo = r.soto,
        LoaiVanBan = r.loaivanban,
        SoKyHieu = r.sokyhieu,
        NgayBanHanh = r.ngaybanhanh,
        CoQuanBanHanh = r.coquanbanhanh,
        TrichYeu = r.trichyeu,
        NgonNgu = r.ngonngu,
        SoTrang = r.sotrang,
        DoMat = r.domat,
        DoKhan = r.dokhan,
        MucDoTinCay = r.mucdotincay,
        NguoiKy = r.nguoiky,
        ChucVuNguoiKy = r.chucvunguoiky,
        NoiNhan = r.noinhan,
        TuKhoa = r.tukhoa,
        TinhTrangVatLy = r.tinhtrangvatly,
        ButTich = r.buttich,
        GhiChu = r.ghichu,
        DynamicFields = ParseDynamicFields((string?)r.dynamicfieldsjson),
        PdfaObjectKey = r.pdfaobjectkey,
        OcrJsonKey = r.ocrjsonkey,
        PdfaValid = r.pdfavalid,
        SplitConfidence = r.splitconfidence,
        LowConfidenceFlag = r.lowconfidenceflag,
        RescanReviewRequired = (bool?)(r.rescanreviewrequired) ?? false,
        RescanReviewNote = (string?)r.rescanreviewnote,
        WorkflowState = r.workflowstate,
        RowVersion = r.rowversion,
        UpdatedAt = r.updatedat
    };
}

