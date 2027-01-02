using Dapper;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Npgsql;

namespace Mod04.IndexingApi.Data;

/// <summary>
/// Idempotently creates MOD-04 TT05 3-level metadata tables (Phông 13, Hồ sơ 18, Văn bản 21)
/// and seeds standard Vietnamese archival lookup catalogs.
/// </summary>
public sealed class DatabaseInitializer(
    IOptions<IndexingApiOptions> options,
    ILogger<DatabaseInitializer> logger)
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS tt05_phongs (
            phong_code          VARCHAR(128) PRIMARY KEY,
            ten_phong           TEXT,
            co_quan_luu_tru     TEXT,
            ma_co_quan_luu_tru  VARCHAR(64),
            lich_su_don_vi      TEXT,
            thoi_gian_tai_lieu  VARCHAR(64),
            tong_so_ho_so       INT DEFAULT 0,
            tong_so_van_ban     INT DEFAULT 0,
            so_met_gia          DOUBLE PRECISION DEFAULT 0,
            ngon_ngu_chinh      VARCHAR(128) DEFAULT 'Tiếng Việt',
            cong_cu_tra_cuu     TEXT,
            tinh_trang_vat_ly   VARCHAR(128) DEFAULT 'Bình thường',
            ghi_chu             TEXT,
            dynamic_fields      JSONB NOT NULL DEFAULT '{}'::jsonb,
            row_version         INT NOT NULL DEFAULT 1,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE TABLE IF NOT EXISTS tt05_hosos (
            hoso_code           VARCHAR(256) PRIMARY KEY,
            phong_code          VARCHAR(128) NOT NULL REFERENCES tt05_phongs(phong_code) ON DELETE CASCADE,
            muc_luc_so          VARCHAR(64),
            hop_so              VARCHAR(64),
            ho_so_so            VARCHAR(64),
            tieu_de_ho_so       TEXT,
            thoi_gian_bat_dau   VARCHAR(32),
            thoi_gian_ket_thuc  VARCHAR(32),
            thoi_han_bao_quan   VARCHAR(64) DEFAULT 'Vĩnh viễn',
            che_do_su_dung      VARCHAR(64) DEFAULT 'Hạn chế',
            ngon_ngu            VARCHAR(128) DEFAULT 'Tiếng Việt',
            so_luong_to         INT DEFAULT 0,
            so_luong_van_ban    INT DEFAULT 0,
            ky_hieu_thong_tin   VARCHAR(128),
            tu_khoa             TEXT,
            tinh_trang_vat_ly   VARCHAR(128) DEFAULT 'Bình thường',
            nguoi_lap_ho_so     VARCHAR(128),
            ghi_chu             TEXT,
            dynamic_fields      JSONB NOT NULL DEFAULT '{}'::jsonb,
            workflow_state      VARCHAR(32) NOT NULL DEFAULT 'READY_FOR_INDEXING',
            row_version         INT NOT NULL DEFAULT 1,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_tt05_hosos_phong ON tt05_hosos(phong_code);
        CREATE INDEX IF NOT EXISTS idx_tt05_hosos_state ON tt05_hosos(workflow_state);

        CREATE TABLE IF NOT EXISTS tt05_van_bans (
            document_id         VARCHAR(128) PRIMARY KEY,
            doc_code            VARCHAR(256) NOT NULL,
            hoso_code           VARCHAR(256) NOT NULL REFERENCES tt05_hosos(hoso_code) ON DELETE CASCADE,
            phong_code          VARCHAR(128) NOT NULL,
            job_id              VARCHAR(64) NOT NULL,
            seq_no              INT NOT NULL DEFAULT 1,
            page_start          INT NOT NULL DEFAULT 1,
            page_end            INT NOT NULL DEFAULT 1,
            so_to               INT NOT NULL DEFAULT 1,
            loai_van_ban        VARCHAR(128),
            so_ky_hieu          VARCHAR(128),
            ngay_ban_hanh       VARCHAR(32),
            co_quan_ban_hanh    TEXT,
            trich_yeu           TEXT,
            ngon_ngu            VARCHAR(128) DEFAULT 'Tiếng Việt',
            so_trang            VARCHAR(64),
            do_mat              VARCHAR(64) DEFAULT 'Thường',
            do_khan             VARCHAR(64) DEFAULT 'Thường',
            muc_do_tin_cay      VARCHAR(64) DEFAULT 'Bản chính',
            nguoi_ky            VARCHAR(128),
            chuc_vu_nguoi_ky    VARCHAR(128),
            noi_nhan            TEXT,
            tu_khoa             TEXT,
            tinh_trang_vat_ly   VARCHAR(128) DEFAULT 'Bình thường',
            but_tich            TEXT,
            ghi_chu             TEXT,
            dynamic_fields      JSONB NOT NULL DEFAULT '{}'::jsonb,
            pdfa_object_key     TEXT NOT NULL,
            ocr_json_key        TEXT NOT NULL,
            pdfa_valid          BOOLEAN NOT NULL DEFAULT FALSE,
            split_confidence    DOUBLE PRECISION NOT NULL DEFAULT 0,
            low_confidence_flag BOOLEAN NOT NULL DEFAULT FALSE,
            workflow_state      VARCHAR(32) NOT NULL DEFAULT 'READY_FOR_INDEXING',
            row_version         INT NOT NULL DEFAULT 1,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_tt05_van_bans_hoso ON tt05_van_bans(hoso_code, seq_no);
        CREATE INDEX IF NOT EXISTS idx_tt05_van_bans_state ON tt05_van_bans(workflow_state);

        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS assigned_to_user_id VARCHAR(128);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS snapshot_hash CHAR(64);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS qc_reviewed_by VARCHAR(128);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS qc_reviewed_at TIMESTAMPTZ;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signed_object_key TEXT;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signed_sha256 CHAR(64);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signed_by VARCHAR(128);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signed_org TEXT;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signed_at TIMESTAMPTZ;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signature_mode VARCHAR(32);
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS signature_verified BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS rescan_review_required BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS rescan_review_note TEXT;

        CREATE TABLE IF NOT EXISTS qc_field_issues (
            issue_id            BIGSERIAL PRIMARY KEY,
            document_id         VARCHAR(128) NOT NULL REFERENCES tt05_van_bans(document_id) ON DELETE CASCADE,
            field_key           VARCHAR(64) NOT NULL,
            status              VARCHAR(16) NOT NULL,
            comment             TEXT,
            reviewer_id         VARCHAR(128) NOT NULL,
            resolved            BOOLEAN NOT NULL DEFAULT FALSE,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_qc_field_issues_doc ON qc_field_issues(document_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS tt05_packages (
            package_id          VARCHAR(64) PRIMARY KEY,
            hoso_code           VARCHAR(256) NOT NULL REFERENCES tt05_hosos(hoso_code) ON DELETE CASCADE,
            phong_code          VARCHAR(128) NOT NULL,
            package_type        VARCHAR(32) NOT NULL,
            object_key          TEXT NOT NULL,
            package_sha256      CHAR(64) NOT NULL,
            doc_count           INT NOT NULL DEFAULT 0,
            file_count          INT NOT NULL DEFAULT 0,
            size_bytes          BIGINT NOT NULL DEFAULT 0,
            sync_status         VARCHAR(32) NOT NULL DEFAULT 'PACKAGED',
            sync_target_url     TEXT,
            sync_log_json       JSONB,
            created_by          VARCHAR(128) NOT NULL DEFAULT 'packager',
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            synced_at           TIMESTAMPTZ
        );

        CREATE INDEX IF NOT EXISTS idx_tt05_packages_hoso ON tt05_packages(hoso_code, created_at DESC);

        CREATE TABLE IF NOT EXISTS tt05_lookup_catalogs (
            category            VARCHAR(64) NOT NULL,
            code                VARCHAR(64) NOT NULL,
            label               TEXT NOT NULL,
            sort_order          INT NOT NULL DEFAULT 0,
            PRIMARY KEY (category, code)
        );

        INSERT INTO tt05_lookup_catalogs (category, code, label, sort_order) VALUES
            ('LOAI_VAN_BAN', 'QD', 'Quyết định', 1),
            ('LOAI_VAN_BAN', 'CV', 'Công văn', 2),
            ('LOAI_VAN_BAN', 'TB', 'Thông báo', 3),
            ('LOAI_VAN_BAN', 'BC', 'Báo cáo', 4),
            ('LOAI_VAN_BAN', 'TTr', 'Tờ trình', 5),
            ('LOAI_VAN_BAN', 'KH', 'Kế hoạch', 6),
            ('LOAI_VAN_BAN', 'BB', 'Biên bản', 7),
            ('LOAI_VAN_BAN', 'HD', 'Hợp đồng', 8),
            ('LOAI_VAN_BAN', 'NQ', 'Nghị quyết', 9),
            ('LOAI_VAN_BAN', 'CT', 'Chỉ thị', 10),
            ('LOAI_VAN_BAN', 'HDON', 'Hóa đơn', 11),
            ('THOI_HAN_BAO_QUAN', 'VV', 'Vĩnh viễn', 1),
            ('THOI_HAN_BAO_QUAN', '70N', '70 năm', 2),
            ('THOI_HAN_BAO_QUAN', '50N', '50 năm', 3),
            ('THOI_HAN_BAO_QUAN', '20N', '20 năm', 4),
            ('THOI_HAN_BAO_QUAN', '10N', '10 năm', 5),
            ('THOI_HAN_BAO_QUAN', '5N', '5 năm', 6),
            ('DO_MAT', 'THUONG', 'Thường', 1),
            ('DO_MAT', 'MAT', 'Mật', 2),
            ('DO_MAT', 'TOI_MAT', 'Tối mật', 3),
            ('DO_MAT', 'TUYET_MAT', 'Tuyệt mật', 4),
            ('DO_KHAN', 'THUONG', 'Thường', 1),
            ('DO_KHAN', 'KHAN', 'Khẩn', 2),
            ('DO_KHAN', 'THUONG_KHAN', 'Thượng khẩn', 3),
            ('DO_KHAN', 'HOA_TOC', 'Hỏa tốc', 4),
            ('TINH_TRANG_VAT_LY', 'BT', 'Bình thường', 1),
            ('TINH_TRANG_VAT_LY', 'MO', 'Mờ chữ', 2),
            ('TINH_TRANG_VAT_LY', 'RACH', 'Rách / ố vàng', 3),
            ('TINH_TRANG_VAT_LY', 'HONG_NANG', 'Hư hỏng nặng', 4),
            ('NGON_NGU', 'VI', 'Tiếng Việt', 1),
            ('NGON_NGU', 'EN', 'Tiếng Anh', 2),
            ('NGON_NGU', 'FR', 'Tiếng Pháp', 3),
            ('NGON_NGU', 'RU', 'Tiếng Nga', 4),
            ('NGON_NGU', 'VI_EN', 'Song ngữ Việt - Anh', 5),
            ('CHE_DO_SU_DUNG', 'HAN_CHE', 'Hạn chế', 1),
            ('CHE_DO_SU_DUNG', 'RONG_RAI', 'Rộng rãi', 2),
            ('MUC_DO_TIN_CAY', 'BAN_CHINH', 'Bản chính', 1),
            ('MUC_DO_TIN_CAY', 'BAN_SAO', 'Bản sao y bản chính', 2),
            ('MUC_DO_TIN_CAY', 'TRICH_SAO', 'Bản trích sao', 3)
        ON CONFLICT (category, code) DO NOTHING;

        CREATE TABLE IF NOT EXISTS tt05_field_definitions (
            level               VARCHAR(16) NOT NULL,
            field_key           VARCHAR(64) NOT NULL,
            label               VARCHAR(200) NOT NULL,
            field_type          VARCHAR(32) NOT NULL DEFAULT 'text',
            datalist_cat        VARCHAR(64),
            placeholder         TEXT,
            is_system           BOOLEAN NOT NULL DEFAULT FALSE,
            is_required         BOOLEAN NOT NULL DEFAULT FALSE,
            is_visible          BOOLEAN NOT NULL DEFAULT TRUE,
            col_span            INT NOT NULL DEFAULT 1,
            sort_order          INT NOT NULL DEFAULT 100,
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            PRIMARY KEY (level, field_key)
        );

        INSERT INTO tt05_field_definitions
            (level, field_key, label, field_type, datalist_cat, placeholder, is_system, is_required, is_visible, col_span, sort_order)
        VALUES
            -- Cấp 1: Phông (13 trường)
            ('phong', 'phongCode',      'Mã phông',                       'readonly', NULL,                NULL, TRUE, TRUE,  TRUE, 1, 10),
            ('phong', 'tenPhong',       'Tên phông lưu trữ',              'text',     NULL,                NULL, TRUE, FALSE, TRUE, 2, 20),
            ('phong', 'coQuanLuuTru',   'Cơ quan lưu trữ',                'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 30),
            ('phong', 'maCoQuanLuuTru', 'Mã cơ quan lưu trữ',             'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 40),
            ('phong', 'lichSuDonVi',    'Lịch sử đơn vị hình thành phông','textarea', NULL,                NULL, TRUE, FALSE, TRUE, 2, 50),
            ('phong', 'thoiGianTaiLieu','Thời gian tài liệu',             'text',     NULL,                'VD: 2020-2026', TRUE, FALSE, TRUE, 1, 60),
            ('phong', 'tongSoHoSo',     'Tổng số hồ sơ',                  'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 70),
            ('phong', 'tongSoVanBan',   'Tổng số văn bản',                'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 80),
            ('phong', 'soMetGia',       'Số mét giá tài liệu',            'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 90),
            ('phong', 'ngonNguChinh',   'Ngôn ngữ chính',                 'text',     'NGON_NGU',          NULL, TRUE, FALSE, TRUE, 1, 100),
            ('phong', 'congCuTraCuu',   'Công cụ tra cứu',                'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 110),
            ('phong', 'tinhTrangVatLy', 'Tình trạng vật lý',              'text',     'TINH_TRANG_VAT_LY', NULL, TRUE, FALSE, TRUE, 1, 120),
            ('phong', 'ghiChu',         'Ghi chú phông',                  'textarea', NULL,                NULL, TRUE, FALSE, TRUE, 2, 130),

            -- Cấp 2: Hồ sơ (18 trường)
            ('hoso', 'hosoCode',        'Mã hồ sơ',                       'readonly', NULL,                NULL, TRUE, TRUE,  TRUE, 1, 10),
            ('hoso', 'phongCode',       'Mã phông',                       'readonly', NULL,                NULL, TRUE, TRUE,  TRUE, 1, 20),
            ('hoso', 'tieuDeHoSo',      'Tiêu đề hồ sơ',                  'text',     NULL,                NULL, TRUE, FALSE, TRUE, 2, 30),
            ('hoso', 'mucLucSo',        'Mục lục số',                     'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 40),
            ('hoso', 'hopSo',           'Hộp số',                         'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 50),
            ('hoso', 'hoSoSo',          'Hồ sơ số',                       'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 60),
            ('hoso', 'thoiGianBatDau',  'Thời gian bắt đầu',              'date',     NULL,                'dd/MM/yyyy', TRUE, FALSE, TRUE, 1, 70),
            ('hoso', 'thoiGianKetThuc', 'Thời gian kết thúc',             'date',     NULL,                'dd/MM/yyyy', TRUE, FALSE, TRUE, 1, 80),
            ('hoso', 'thoiHanBaoQuan',  'Thời hạn bảo quản',              'text',     'THOI_HAN_BAO_QUAN', NULL, TRUE, FALSE, TRUE, 1, 90),
            ('hoso', 'cheDoSuDung',     'Chế độ sử dụng',                 'text',     'CHE_DO_SU_DUNG',    NULL, TRUE, FALSE, TRUE, 1, 100),
            ('hoso', 'ngonNgu',         'Ngôn ngữ',                       'text',     'NGON_NGU',          NULL, TRUE, FALSE, TRUE, 1, 110),
            ('hoso', 'soLuongTo',       'Số lượng tờ',                    'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 120),
            ('hoso', 'soLuongVanBan',   'Số lượng văn bản',               'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 130),
            ('hoso', 'kyHieuThongTin',  'Ký hiệu thông tin',              'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 140),
            ('hoso', 'tuKhoa',          'Từ khóa',                        'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 150),
            ('hoso', 'tinhTrangVatLy',  'Tình trạng vật lý',              'text',     'TINH_TRANG_VAT_LY', NULL, TRUE, FALSE, TRUE, 1, 160),
            ('hoso', 'nguoiLapHoSo',    'Người lập hồ sơ',                'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 170),
            ('hoso', 'ghiChu',          'Ghi chú hồ sơ',                  'textarea', NULL,                NULL, TRUE, FALSE, TRUE, 2, 180),

            -- Cấp 3: Văn bản (21 trường)
            ('vanban', 'docCode',        'Mã định danh văn bản',          'readonly', NULL,                NULL, TRUE, TRUE,  TRUE, 1, 10),
            ('vanban', 'seqNo',          'Số thứ tự văn bản',             'readonly', NULL,                NULL, TRUE, TRUE,  TRUE, 1, 20),
            ('vanban', 'loaiVanBan',     'Loại văn bản',                  'text',     'LOAI_VAN_BAN',      NULL, TRUE, TRUE,  TRUE, 1, 30),
            ('vanban', 'soKyHieu',       'Số và ký hiệu',                 'text',     NULL,                'VD: 570/2024/HĐDV', TRUE, FALSE, TRUE, 1, 40),
            ('vanban', 'ngayBanHanh',    'Ngày ban hành (dd/MM/yyyy)',    'date',     NULL,                '08/10/2026', TRUE, TRUE,  TRUE, 1, 50),
            ('vanban', 'soTrang',        'Số trang',                      'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 60),
            ('vanban', 'soTo',           'Số tờ',                         'number',   NULL,                NULL, TRUE, FALSE, TRUE, 1, 70),
            ('vanban', 'pageRange',      'Vị trí trang trong hồ sơ',      'readonly', NULL,                NULL, TRUE, FALSE, TRUE, 1, 80),
            ('vanban', 'coQuanBanHanh',  'Cơ quan ban hành',              'textarea', NULL,                NULL, TRUE, TRUE,  TRUE, 2, 90),
            ('vanban', 'trichYeu',       'Trích yếu nội dung',            'textarea', NULL,                NULL, TRUE, TRUE,  TRUE, 2, 100),
            ('vanban', 'ngonNgu',        'Ngôn ngữ',                      'text',     'NGON_NGU',          NULL, TRUE, FALSE, TRUE, 1, 110),
            ('vanban', 'doMat',          'Độ mật',                        'text',     'DO_MAT',            NULL, TRUE, FALSE, TRUE, 1, 120),
            ('vanban', 'doKhan',         'Độ khẩn',                       'text',     'DO_KHAN',           NULL, TRUE, FALSE, TRUE, 1, 130),
            ('vanban', 'mucDoTinCay',    'Mức độ tin cậy',                'text',     'MUC_DO_TIN_CAY',    NULL, TRUE, FALSE, TRUE, 1, 140),
            ('vanban', 'nguoiKy',        'Người ký',                      'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 150),
            ('vanban', 'chucVuNguoiKy',  'Chức vụ người ký',              'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 160),
            ('vanban', 'noiNhan',        'Nơi nhận',                      'textarea', NULL,                '- Như Điều 3;\n- Lưu: VT...', TRUE, FALSE, TRUE, 2, 170),
            ('vanban', 'tinhTrangVatLy', 'Tình trạng vật lý',             'text',     'TINH_TRANG_VAT_LY', NULL, TRUE, FALSE, TRUE, 1, 180),
            ('vanban', 'tuKhoa',         'Từ khóa',                       'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 190),
            ('vanban', 'butTich',        'Bút tích',                      'text',     NULL,                NULL, TRUE, FALSE, TRUE, 1, 200),
            ('vanban', 'ghiChu',         'Ghi chú văn bản',               'textarea', NULL,                NULL, TRUE, FALSE, TRUE, 2, 210)
        ON CONFLICT (level, field_key) DO NOTHING;

        CREATE TABLE IF NOT EXISTS tt05_schema_migrations (
            migration_id        VARCHAR(128) PRIMARY KEY,
            applied_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        DO $$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM tt05_schema_migrations WHERE migration_id = '20270101_coquanbanhanh_textarea') THEN
                UPDATE tt05_field_definitions
                SET field_type = 'textarea', updated_at = NOW()
                WHERE level = 'vanban' AND field_key = 'coQuanBanHanh';
                INSERT INTO tt05_schema_migrations (migration_id) VALUES ('20270101_coquanbanhanh_textarea');
            END IF;
        END $$;

        CREATE TABLE IF NOT EXISTS auth_roles (
            role_code           VARCHAR(64) PRIMARY KEY,
            role_name           VARCHAR(128) NOT NULL,
            description         TEXT,
            permissions_json    JSONB NOT NULL DEFAULT '[]'::jsonb,
            is_system           BOOLEAN NOT NULL DEFAULT FALSE,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        INSERT INTO auth_roles (role_code, role_name, description, permissions_json, is_system) VALUES
            ('ADMIN', 'Quản trị hệ thống', 'Toàn quyền quản trị người dùng, vai trò, cấu hình trường và mọi phân hệ',
             '["ops.view","ops.manage","indexing.work","indexing.schema_admin","qc.review","signing.execute","packaging.manage","admin.users","admin.roles"]'::jsonb, TRUE),
            ('OPS_OPERATOR', 'Vận hành Ops (MOD-08)', 'Giám sát tiến trình OCR, điều khiển worker và xử lý DLQ',
             '["ops.view","ops.manage"]'::jsonb, TRUE),
            ('INDEXER', 'Biên mục viên (MOD-04)', 'Biên mục hồ sơ, văn bản TT05 và gửi duyệt KCS',
             '["indexing.work"]'::jsonb, TRUE),
            ('QC_REVIEWER', 'Kiểm duyệt KCS (MOD-05)', 'Soi ảnh, duyệt APPROVED_QC hoặc trả lỗi mức trường',
             '["qc.review"]'::jsonb, TRUE),
            ('SIGNER', 'Cán bộ Ký số (MOD-06)', 'Thực hiện ký số PAdES bằng PFX/HSM hoặc USB Token',
             '["signing.execute"]'::jsonb, TRUE),
            ('PACKAGER', 'Cán bộ Đóng gói (MOD-07)', 'Đóng gói SIP/DIP/AIP chuẩn OAIS và đồng bộ kho lưu trữ',
             '["packaging.manage"]'::jsonb, TRUE)
        ON CONFLICT (role_code) DO NOTHING;

        CREATE TABLE IF NOT EXISTS auth_users (
            username            VARCHAR(64) PRIMARY KEY,
            full_name           VARCHAR(200) NOT NULL,
            email               VARCHAR(200),
            password_hash       TEXT NOT NULL,
            role_code           VARCHAR(64) NOT NULL REFERENCES auth_roles(role_code),
            is_active           BOOLEAN NOT NULL DEFAULT TRUE,
            must_change_password BOOLEAN NOT NULL DEFAULT FALSE,
            last_login_at       TIMESTAMPTZ,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );
        """;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(options.Value.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(SchemaSql);
        logger.LogInformation("MOD-04 PostgreSQL TT05 tables & lookup catalogs verified.");
    }
}

