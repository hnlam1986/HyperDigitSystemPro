using Dapper;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Npgsql;

namespace Mod03.Orchestrator.Data;

/// <summary>
/// Idempotently creates MOD-03 PostgreSQL tables and ops monitoring view on startup.
/// </summary>
public sealed class DatabaseInitializer(
    IOptions<OrchestratorOptions> options,
    ILogger<DatabaseInitializer> logger)
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ocr_jobs (
            job_id              VARCHAR(64) PRIMARY KEY,
            batch_id            VARCHAR(128) NOT NULL,
            phong_code          VARCHAR(128) NOT NULL,
            hoso_code           VARCHAR(256) NOT NULL,
            manifest_key        TEXT NOT NULL,
            idempotency_key     VARCHAR(256) NOT NULL UNIQUE,
            priority_tier       VARCHAR(16) NOT NULL DEFAULT 'normal',
            priority            INT NOT NULL DEFAULT 5,
            status              VARCHAR(32) NOT NULL DEFAULT 'QUEUED',
            current_stage       VARCHAR(64),
            stage_done          INT NOT NULL DEFAULT 0,
            stage_total         INT NOT NULL DEFAULT 0,
            stage_unit          VARCHAR(16),
            node_id             VARCHAR(128),
            error_code          VARCHAR(64),
            error_message       TEXT,
            total_pages         INT NOT NULL DEFAULT 0,
            processed_pages     INT NOT NULL DEFAULT 0,
            elapsed_ms          BIGINT NOT NULL DEFAULT 0,
            pages_per_min       DOUBLE PRECISION NOT NULL DEFAULT 0,
            payload_json        JSONB NOT NULL,
            row_version         INT NOT NULL DEFAULT 1,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            completed_at        TIMESTAMPTZ
        );

        ALTER TABLE ocr_jobs ADD COLUMN IF NOT EXISTS current_stage VARCHAR(64);
        ALTER TABLE ocr_jobs ADD COLUMN IF NOT EXISTS stage_done INT NOT NULL DEFAULT 0;
        ALTER TABLE ocr_jobs ADD COLUMN IF NOT EXISTS stage_total INT NOT NULL DEFAULT 0;
        ALTER TABLE ocr_jobs ADD COLUMN IF NOT EXISTS stage_unit VARCHAR(16);
        ALTER TABLE ocr_jobs ADD COLUMN IF NOT EXISTS sync_mode VARCHAR(24) NOT NULL DEFAULT 'NEW';

        CREATE INDEX IF NOT EXISTS idx_ocr_jobs_status ON ocr_jobs(status);
        CREATE INDEX IF NOT EXISTS idx_ocr_jobs_batch_id ON ocr_jobs(batch_id);
        CREATE INDEX IF NOT EXISTS idx_ocr_jobs_created_at ON ocr_jobs(created_at DESC);

        CREATE TABLE IF NOT EXISTS ocr_documents (
            document_id         VARCHAR(128) PRIMARY KEY,
            job_id              VARCHAR(64) NOT NULL REFERENCES ocr_jobs(job_id) ON DELETE CASCADE,
            batch_id            VARCHAR(128) NOT NULL,
            phong_code          VARCHAR(128) NOT NULL,
            hoso_code           VARCHAR(256) NOT NULL,
            doc_seq             VARCHAR(16) NOT NULL,
            page_start          INT NOT NULL,
            page_end            INT NOT NULL,
            pdfa_object_key     TEXT NOT NULL,
            pdfa_sha256         CHAR(64) NOT NULL,
            ocr_json_key        TEXT NOT NULL,
            ocr_json_sha256     CHAR(64) NOT NULL,
            pdfa_valid          BOOLEAN NOT NULL DEFAULT FALSE,
            avg_page_size_kb    DOUBLE PRECISION NOT NULL DEFAULT 0,
            split_confidence    DOUBLE PRECISION NOT NULL DEFAULT 0,
            low_confidence_flag BOOLEAN NOT NULL DEFAULT FALSE,
            warnings_json       JSONB NOT NULL DEFAULT '[]'::jsonb,
            suggested_fields    JSONB NOT NULL DEFAULT '{}'::jsonb,
            workflow_state      VARCHAR(32) NOT NULL DEFAULT 'READY_FOR_INDEXING',
            row_version         INT NOT NULL DEFAULT 1,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_ocr_documents_job_id ON ocr_documents(job_id);
        CREATE INDEX IF NOT EXISTS idx_ocr_documents_state ON ocr_documents(workflow_state);

        CREATE TABLE IF NOT EXISTS worker_configs (
            node_id             VARCHAR(128) PRIMARY KEY,
            config_json         JSONB NOT NULL,
            capabilities_json   JSONB,
            config_version      INT NOT NULL DEFAULT 1,
            apply_status        VARCHAR(32) NOT NULL DEFAULT 'PENDING_APPLY',
            updated_by          VARCHAR(128),
            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE TABLE IF NOT EXISTS audit_logs (
            audit_id            BIGSERIAL PRIMARY KEY,
            entity_type         VARCHAR(64) NOT NULL,
            entity_id           VARCHAR(128) NOT NULL,
            action              VARCHAR(64) NOT NULL,
            actor_id            VARCHAR(128) NOT NULL DEFAULT 'system',
            actor_ip            VARCHAR(64),
            old_values          JSONB,
            new_values          JSONB,
            created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS idx_audit_logs_entity ON audit_logs(entity_type, entity_id);
        CREATE INDEX IF NOT EXISTS idx_audit_logs_created_at ON audit_logs(created_at DESC);

        CREATE OR REPLACE VIEW v_ops_pipeline_stage_summary AS
        SELECT
            COUNT(*) FILTER (WHERE status = 'QUEUED')           AS queued_jobs,
            COUNT(*) FILTER (WHERE status = 'PROCESSING')       AS processing_jobs,
            COUNT(*) FILTER (WHERE status = 'COMPLETED')        AS completed_jobs,
            COUNT(*) FILTER (WHERE status = 'CANCEL_REQUESTED') AS cancel_requested_jobs,
            COUNT(*) FILTER (WHERE status = 'CANCELLED')        AS cancelled_jobs,
            COUNT(*) FILTER (WHERE status = 'FAILED')           AS failed_jobs,
            COALESCE(SUM(total_pages) FILTER (WHERE status NOT IN ('SUPERSEDED', 'RESET') AND sync_mode NOT IN ('REPLACE_DOC', 'SMART_SYNC')), 0) AS total_pages,
            COALESCE(SUM(processed_pages) FILTER (WHERE status NOT IN ('SUPERSEDED', 'RESET') AND sync_mode NOT IN ('REPLACE_DOC', 'SMART_SYNC')), 0) AS processed_pages,
            (SELECT COUNT(*) FROM ocr_documents)                AS total_documents,
            (SELECT COUNT(*) FROM ocr_documents WHERE low_confidence_flag = TRUE) AS low_confidence_documents
        FROM ocr_jobs;

        DO $$
        BEGIN
            IF to_regclass('public.tt05_van_bans') IS NOT NULL THEN
                ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS rescan_review_required BOOLEAN NOT NULL DEFAULT FALSE;
                ALTER TABLE tt05_van_bans ADD COLUMN IF NOT EXISTS rescan_review_note TEXT;
            END IF;
        END $$;
        """;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(options.Value.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(SchemaSql);
        logger.LogInformation("MOD-03 PostgreSQL schema & v_ops_pipeline_stage_summary verified.");
    }
}

