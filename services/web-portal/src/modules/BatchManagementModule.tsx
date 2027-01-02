import { useCallback, useEffect, useRef, useState } from "react";
import {
  AlertOctagon,
  AlertTriangle,
  CheckCircle2,
  FileText,
  FolderOpen,
  Layers,
  Play,
  RefreshCw,
  RotateCcw,
  Search,
  ShieldAlert,
  Trash2,
  Undo2,
  X,
} from "lucide-react";
import { hasPermission, type AuthUserRecord } from "../api/authApi";
import {
  batchesApi,
  type BatchSummaryItem,
  type BatchSummaryStats,
} from "../api/batchesApi";
import { FloatingToast } from "../components/FloatingToast";
import { GlassSelect } from "../components/GlassSelect";
import type { JobProgressEvent } from "../types/ops";
import { getJobStageStyle } from "../utils/jobStageDisplay";
import { navigatePortal } from "../utils/router";

interface BatchManagementModuleProps {
  currentUser: AuthUserRecord;
  liveTick?: number;
  latestJobProgress?: JobProgressEvent | null;
}

type BatchActionKind = "re-ocr" | "reset-indexing" | "reset-batch" | "delete-batch";

interface PendingAction {
  kind: BatchActionKind;
  batch: BatchSummaryItem;
}

const EMPTY_SUMMARY: BatchSummaryStats = {
  total_batches: 0,
  processing_batches: 0,
  working_batches: 0,
  completed_batches: 0,
  failed_batches: 0,
  reset_batches: 0,
  total_pages: 0,
  processed_pages: 0,
  total_docs: 0,
  pending_indexing_docs: 0,
  pending_qc_docs: 0,
  signed_docs: 0,
};

function getOcrStageBadge(b: BatchSummaryItem) {
  return getJobStageStyle(b.ocrStatus, b.currentStage, { completedLabel: "OCR Completed" });
}

function getOverallStatusPill(status: BatchSummaryItem["overallStatus"]): {
  label: string;
  cls: string;
} {
  switch (status) {
    case "COMPLETED":
      return { label: "Hoàn thành", cls: "badge-mint" };
    case "PROCESSING":
      return {
        label: "Đang chạy OCR",
        cls: "border border-[#b8d3fa] bg-[#ebf3ff] text-[#2254c5]",
      };
    case "WORKING":
      return {
        label: "Đang làm việc",
        cls: "border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] text-[#a56108]",
      };
    case "RESET":
      return {
        label: "Đã Reset",
        cls: "glass-chip text-[#526785]",
      };
    case "FAILED":
      return {
        label: "Lỗi / Đã hủy",
        cls: "border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] text-[#b82848]",
      };
  }
}

export function BatchManagementModule({
  currentUser,
  liveTick = 0,
  latestJobProgress = null,
}: BatchManagementModuleProps) {
  const canManage =
    currentUser.roleCode === "ADMIN" ||
    hasPermission(currentUser, "ops.manage") ||
    hasPermission(currentUser, "admin.users");
  const isAdmin =
    currentUser.roleCode === "ADMIN" || hasPermission(currentUser, "admin.users");

  const [summary, setSummary] = useState<BatchSummaryStats>(EMPTY_SUMMARY);
  const [items, setItems] = useState<BatchSummaryItem[]>([]);
  const [statusFilter, setStatusFilter] = useState("ALL");
  const [search, setSearch] = useState("");
  const [loading, setLoading] = useState(false);
  const [busyBatchId, setBusyBatchId] = useState<string | null>(null);
  const [toast, setToast] = useState<{ kind: "info" | "ok" | "err"; text: string } | null>(null);

  const [pendingAction, setPendingAction] = useState<PendingAction | null>(null);
  const [showResetAllModal, setShowResetAllModal] = useState(false);
  const [resetAllConfirmText, setResetAllConfirmText] = useState("");
  const [resetAllBusy, setResetAllBusy] = useState(false);

  const showToast = useCallback((kind: "info" | "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 6000);
  }, []);

  const refresh = useCallback(
    async (silent = false) => {
      if (!silent) setLoading(true);
      try {
        const res = await batchesApi.listBatches(statusFilter, search);
        setSummary(res.summary);
        setItems(res.items);
      } catch (err) {
        if (!silent) {
          showToast(
            "err",
            `Không tải được danh sách Batch: ${err instanceof Error ? err.message : String(err)}`
          );
        }
      } finally {
        if (!silent) setLoading(false);
      }
    },
    [statusFilter, search, showToast]
  );

  useEffect(() => {
    void refresh(false);
  }, [refresh]);

  // Instant 0ms SignalR progress patch (identical to Ops Dashboard jobs table)
  useEffect(() => {
    if (!latestJobProgress) return;
    const evt = latestJobProgress;
    let found = false;
    setItems((prev) => {
      const idx = prev.findIndex(
        (b) => b.latestJobId === evt.job_id || b.batchId === evt.batch_id
      );
      if (idx === -1) return prev;
      found = true;
      const cur = prev[idx];
      if (cur.ocrStatus === "COMPLETED" || cur.ocrStatus === "FAILED" || cur.ocrStatus === "CANCELLED") {
        if (cur.latestJobId === evt.job_id) return prev;
      }
      const next = [...prev];
      next[idx] = {
        ...cur,
        latestJobId: evt.job_id || cur.latestJobId,
        ocrStatus: cur.ocrStatus === "CANCEL_REQUESTED" ? "CANCEL_REQUESTED" : "PROCESSING",
        overallStatus: "PROCESSING",
        currentStage: evt.stage || cur.currentStage,
        stageDone: evt.stage_done ?? cur.stageDone,
        stageTotal: evt.stage_total ?? cur.stageTotal,
        stageUnit: evt.stage_unit ?? cur.stageUnit,
        nodeId: evt.node_id || cur.nodeId,
        totalPages: Math.max(cur.totalPages, evt.metrics?.total_pages ?? 0),
        processedPages: Math.max(cur.processedPages, evt.metrics?.processed_pages ?? 0),
        elapsedMs: Math.max(cur.elapsedMs, evt.metrics?.elapsed_ms ?? 0),
        pagesPerMin: evt.metrics?.pages_per_min ?? cur.pagesPerMin,
      };
      return next;
    });
    if (!found) {
      void refresh(true);
    }
  }, [latestJobProgress, refresh]);

  // Trailing-edge coalesced SignalR refresh so final COMPLETED/FAILED/new-job updates are NEVER dropped
  const liveTimerRef = useRef<number | null>(null);
  useEffect(() => {
    if (liveTick === 0) return;
    if (liveTimerRef.current !== null) {
      window.clearTimeout(liveTimerRef.current);
    }
    liveTimerRef.current = window.setTimeout(() => {
      liveTimerRef.current = null;
      void refresh(true);
    }, 450);
  }, [liveTick, refresh]);

  useEffect(() => {
    return () => {
      if (liveTimerRef.current !== null) {
        window.clearTimeout(liveTimerRef.current);
      }
    };
  }, []);

  // Always-on silent background poll: 3s while OCR is running, 8s when idle
  useEffect(() => {
    const hasProcessing = items.some((b) => b.overallStatus === "PROCESSING");
    const intervalMs = hasProcessing ? 3000 : 8000;
    const timer = window.setInterval(() => {
      void refresh(true);
    }, intervalMs);
    return () => window.clearInterval(timer);
  }, [items, refresh]);

  const executePendingAction = async () => {
    if (!pendingAction) return;
    const { kind, batch } = pendingAction;
    setBusyBatchId(batch.batchId);
    setPendingAction(null);
    try {
      if (kind === "re-ocr") {
        const res = await batchesApi.reOcrBatch(batch.batchId);
        showToast(
          "ok",
          `Đã đẩy Re-OCR cho batch ${batch.batchId} (Job mới: ${res.new_job_id || "QUEUED"}).`
        );
      } else if (kind === "reset-indexing") {
        const res = await batchesApi.resetIndexing(batch.batchId);
        showToast(
          "ok",
          `Đã Reset Biên mục cho ${batch.batchId} (${res.reset_docs} VB khôi phục về READY_FOR_INDEXING, giữ nguyên OCR/PDF/A).`
        );
      } else if (kind === "reset-batch") {
        const res = await batchesApi.resetBatch(batch.batchId);
        showToast(
          "ok",
          `Đã Reset Batch ${batch.batchId} (đã xóa ${res.deleted_docs} VB & ${res.deleted_clean_objects} tệp PDF/A, giữ nguyên ảnh gốc raw-scan).`
        );
      } else if (kind === "delete-batch") {
        const res = await batchesApi.deleteBatch(batch.batchId);
        showToast(
          "ok",
          `Đã xóa vĩnh viễn Batch ${batch.batchId} (${res.deleted_raw_objects} ảnh raw-scan, ${res.deleted_clean_objects} tệp PDF/A, ${res.deleted_docs} VB).`
        );
      }
      await refresh();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    } finally {
      setBusyBatchId(null);
    }
  };

  const executeResetAll = async () => {
    if (resetAllConfirmText.trim() !== "RESET ALL") return;
    setResetAllBusy(true);
    try {
      const res = await batchesApi.resetAll(resetAllConfirmText.trim());
      setShowResetAllModal(false);
      setResetAllConfirmText("");
      showToast(
        "ok",
        `Reset All hoàn tất! Đã làm sạch DB, RabbitMQ${res.rabbitmq_purged ? " (OK)" : ""}, Redis (${res.redis_keys_cleared} key) và RustFS (raw:${res.rustfs_deleted.raw_scan}, pdfa:${res.rustfs_deleted.pdfa_clean}, signed:${res.rustfs_deleted.signed}, pkg:${res.rustfs_deleted.packages}).`
      );
      await refresh();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    } finally {
      setResetAllBusy(false);
    }
  };

  return (
    <main className="mx-auto max-w-7xl space-y-5 px-4 py-5 text-xs">
      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      {/* Top 4 KPI Summary Cards */}
      <section className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
          <div className="min-w-0">
            <div className="text-xs font-semibold text-[#3f5370]">Tổng số Batch Scan</div>
            <div className="mt-1.5 flex items-baseline gap-1.5">
              <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                {summary.total_batches}
              </span>
              <span className="text-xs font-semibold text-[#179470]">
                • {summary.completed_batches} xong
              </span>
            </div>
            <div className="mt-1.5 text-[11px] text-[#5d728f]">
              Đang OCR: {summary.processing_batches} • Đang làm: {summary.working_batches} • Lỗi:{" "}
              {summary.failed_batches}
            </div>
          </div>
          <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-blue-200/90 bg-gradient-to-br from-sky-50 to-blue-100/90 text-blue-600 shadow-[0_6px_14px_-4px_rgba(59,130,246,0.3)]">
            <Layers className="h-5 w-5" />
          </span>
        </div>

        <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
          <div className="min-w-0">
            <div className="text-xs font-semibold text-[#3f5370]">Tổng trang Scan & OCR</div>
            <div className="mt-1.5 flex items-baseline gap-1.5">
              <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                {summary.processed_pages}
              </span>
              <span className="text-sm font-medium text-[#5d728f]">/ {summary.total_pages}</span>
            </div>
            <div className="mt-1.5 text-[11px] text-[#5d728f]">
              Đã OCR hoàn tất trên toàn hệ thống
            </div>
          </div>
          <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-indigo-200/90 bg-gradient-to-br from-indigo-50 to-violet-100/90 text-indigo-600 shadow-[0_6px_14px_-4px_rgba(99,102,241,0.3)]">
            <FileText className="h-5 w-5" />
          </span>
        </div>

        <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
          <div className="min-w-0">
            <div className="text-xs font-semibold text-[#3f5370]">Tài liệu theo Pipeline</div>
            <div className="mt-1.5 flex items-baseline gap-1.5">
              <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                {summary.total_docs}
              </span>
              <span className="text-xs font-semibold text-[#179470]">
                • {summary.signed_docs} đã ký
              </span>
            </div>
            <div className="mt-1.5 text-[11px] text-[#5d728f]">
              Chờ BM: {summary.pending_indexing_docs} • Chờ QC: {summary.pending_qc_docs}
            </div>
          </div>
          <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-emerald-200/90 bg-gradient-to-br from-emerald-50 to-teal-100/90 text-emerald-600 shadow-[0_6px_14px_-4px_rgba(16,185,129,0.3)]">
            <CheckCircle2 className="h-5 w-5" />
          </span>
        </div>

        {/* Danger Zone Card — Reset All */}
        <div className="glass-surface flex items-center justify-between gap-3 rounded-2xl !border-[#f1b6c2] !bg-gradient-to-br !from-[#fff5f7]/95 !via-white/90 !to-[#feecef]/90 px-5 py-4">
          <div className="min-w-0">
            <div className="flex items-center gap-1.5 text-xs font-bold text-[#b82848]">
              <ShieldAlert className="h-4 w-4 shrink-0" />
              Vùng nguy hiểm
            </div>
            <p className="mt-1 text-[11px] text-[#7a3a49]">
              Xóa trắng toàn bộ dữ liệu số hóa (như <code>reset-staging-data</code>).
            </p>
            <button
              type="button"
              disabled={!isAdmin}
              onClick={() => {
                setResetAllConfirmText("");
                setShowResetAllModal(true);
              }}
              title={
                isAdmin
                  ? "Xóa toàn bộ dữ liệu hệ thống (giữ nguyên tài khoản, vai trò & cấu hình trường)"
                  : "Chỉ tài khoản ADMIN mới có quyền Reset All"
              }
              className="mt-2 inline-flex items-center gap-1.5 rounded-xl bg-gradient-to-br from-[#e03e52] to-[#be1f36] px-3 py-1.5 text-[11px] font-bold text-white shadow-[0_8px_18px_-4px_rgba(205,38,60,0.5)] transition hover:brightness-105 disabled:cursor-not-allowed disabled:opacity-45"
            >
              <AlertOctagon className="h-3.5 w-3.5" />
              Reset All Hệ thống
            </button>
          </div>
        </div>
      </section>

      {/* Filter & Search Toolbar */}
      <section className="glass-surface flex flex-wrap items-center justify-between gap-3 rounded-2xl p-3.5">
        <div>
          <h2 className="text-sm font-bold text-[#13223b]">
            Quản lý Toàn bộ Batch Scan ({items.length})
          </h2>
          <p className="text-[11px] text-[#5d728f]">
            Theo dõi trạng thái OCR, biên mục, QC, ký số và thao tác Re-OCR / Reset / Xóa từng Batch
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <div className="relative">
            <Search className="pointer-events-none absolute top-1/2 left-2.5 h-3.5 w-3.5 -translate-y-1/2 text-[#6f84a1]" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Tìm Batch, Hồ sơ, Phông..."
              className="glass-subcard w-56 rounded-xl py-1.5 pr-3 pl-8 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
            />
          </div>

          <GlassSelect
            value={statusFilter}
            onChange={setStatusFilter}
            className="min-w-[175px] font-medium"
            options={[
              { value: "ALL", label: "Tất cả trạng thái" },
              { value: "ACTIVE", label: "Đang làm việc / Đang OCR" },
              { value: "PROCESSING", label: "Đang chạy OCR" },
              { value: "WORKING", label: "Đang Biên mục / QC / Ký" },
              { value: "COMPLETED", label: "Đã hoàn thành" },
              { value: "RESET", label: "Đã Reset (chờ Re-OCR)" },
              { value: "FAILED", label: "Lỗi / Đã hủy" },
            ]}
          />

          <button
            type="button"
            onClick={() => void refresh()}
            disabled={loading}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-medium transition"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`} />
            Làm mới
          </button>
        </div>
      </section>

      {/* Batch Table */}
      <section className="glass-surface overflow-hidden rounded-2xl">
        <div className="overflow-x-auto">
          <table className="w-full text-left">
            <thead className="border-b border-[#d6e3f2] bg-white/60 text-[11px] text-[#5a6f8c]">
              <tr>
                <th className="px-4 py-3">Batch Scan / Hồ sơ</th>
                <th className="px-3 py-3">Trạng thái tổng thể</th>
                <th className="px-3 py-3">Tiến độ OCR / Job</th>
                <th className="px-3 py-3">Trang & Tài liệu</th>
                <th className="px-3 py-3">Tiến độ Pipeline</th>
                <th className="px-4 py-3 text-right">Thao tác quản trị</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-[#e2ebf7]">
              {items.map((b) => {
                const ocrBadge = getOcrStageBadge(b);
                const overall = getOverallStatusPill(b.overallStatus);
                const isBusy = busyBatchId === b.batchId;
                const stPct =
                  b.stageTotal > 0 ? Math.min(100, Math.round((b.stageDone / b.stageTotal) * 100)) : 0;
                const pagePct =
                  b.totalPages > 0
                    ? Math.min(100, Math.round((b.processedPages / b.totalPages) * 100))
                    : 0;

                return (
                  <tr key={b.batchId} className="align-top transition hover:bg-white/65">
                    <td className="px-4 py-3">
                      <div className="flex items-center gap-1.5">
                        <span className="font-mono font-bold text-[#13223b]">{b.batchId}</span>
                        {b.totalDocs > 0 && (
                          <button
                            type="button"
                            onClick={() =>
                              navigatePortal(`/indexing/${encodeURIComponent(b.hosoCode)}`)
                            }
                            title={`Mở Hồ sơ ${b.hosoCode} trong màn hình Biên mục`}
                            className="rounded-lg p-0.5 text-[#2b5fd4] transition hover:bg-[#edf5ff]"
                          >
                            <FolderOpen className="h-3.5 w-3.5" />
                          </button>
                        )}
                      </div>
                      <div className="mt-0.5 text-[11px] text-[#5a6f8c]">
                        {b.phongCode} / <span className="font-mono text-[#2b5fd4]">{b.hosoCode}</span>
                      </div>
                      <div className="mt-0.5 font-mono text-[10px] text-[#7a8fa9]">
                        Job: {b.latestJobId}
                        {b.nodeId ? ` • ${b.nodeId}` : ""} •{" "}
                        {new Date(b.createdAt).toLocaleString("vi-VN")}
                      </div>
                    </td>

                    <td className="px-3 py-3">
                      <span
                        className={`inline-flex whitespace-nowrap rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${overall.cls}`}
                      >
                        {overall.label}
                      </span>
                      {b.lowConfidenceDocs > 0 && (
                        <div className="mt-1.5">
                          <span className="inline-flex items-center gap-1 whitespace-nowrap rounded-full border border-[#f2d08c] bg-[#fff8e6] px-2 py-0.5 text-[10px] font-semibold text-[#a56108]">
                            <AlertTriangle className="h-3 w-3" /> {b.lowConfidenceDocs} VB &lt;95%
                          </span>
                        </div>
                      )}
                    </td>

                    <td className="px-3 py-3">
                      <span
                        className={`inline-flex items-center gap-1.5 whitespace-nowrap rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${ocrBadge.badgeClass}`}
                      >
                        {ocrBadge.dotClass && (
                          <span className={`h-1.5 w-1.5 animate-pulse rounded-full ${ocrBadge.dotClass}`} />
                        )}
                        {ocrBadge.label}
                        {b.ocrStatus === "PROCESSING" && b.stageTotal > 0 && (
                          <span className="font-mono text-[10px]">
                            ({b.stageDone}/{b.stageTotal} {b.stageUnit || "tr"} • {stPct}%)
                          </span>
                        )}
                      </span>
                      {b.ocrStatus === "PROCESSING" && b.stageTotal > 0 && (
                        <div className="mt-1.5 h-1.5 w-40 overflow-hidden rounded-full bg-[#dce7f6]">
                          <div
                            className={`h-full rounded-full transition-all duration-300 ${ocrBadge.dotClass || "bg-blue-500"}`}
                            style={{ width: `${stPct}%` }}
                          />
                        </div>
                      )}
                      {b.elapsedMs > 0 && (
                        <div className="mt-1 font-mono text-[10px] text-[#5a6f8c]">
                          {(b.elapsedMs / 1000).toFixed(1)}s
                          {b.pagesPerMin > 0 ? ` • ${b.pagesPerMin.toFixed(1)} ppm` : ""}
                        </div>
                      )}
                      {b.errorCode && (
                        <div className="mt-1 font-mono text-[10px] text-[#b82848]">
                          {b.errorCode}
                        </div>
                      )}
                    </td>

                    <td className="px-3 py-3 font-mono">
                      <div className="font-semibold text-[#13223b]">
                        {b.processedPages}/{b.totalPages} trang
                        {b.ocrStatus === "PROCESSING" && b.totalPages > 0 && (
                          <span className="ml-1 text-[10px] text-[#2b5fd4]">({pagePct}%)</span>
                        )}
                      </div>
                      {b.ocrStatus === "PROCESSING" && b.totalPages > 0 && (
                        <div className="mt-1 h-1.5 w-28 overflow-hidden rounded-full bg-[#dce7f6]">
                          <div
                            className="h-full rounded-full bg-blue-500 transition-all duration-300"
                            style={{ width: `${pagePct}%` }}
                          />
                        </div>
                      )}
                      <div className="mt-0.5 text-[11px] text-[#5a6f8c]">
                        {b.totalDocs} văn bản
                        {b.packageCount > 0 ? ` • ${b.packageCount} gói` : ""}
                      </div>
                    </td>

                    <td className="px-3 py-3">
                      {b.totalDocs > 0 ? (
                        <div className="flex flex-wrap gap-1 text-[10px] font-semibold">
                          <span className="glass-chip rounded-md px-1.5 py-0.5">
                            Chờ BM: {b.pendingIndexingDocs}
                          </span>
                          <span className="rounded-md border border-[#b8d3fa] bg-[#edf4ff] px-1.5 py-0.5 text-[#2254c5]">
                            Chờ QC: {b.pendingQcDocs}
                          </span>
                          {b.rejectedQcDocs > 0 && (
                            <span className="rounded-md border border-[#f1b6c2] bg-[#fef0f3] px-1.5 py-0.5 text-[#b82848]">
                              Trả lỗi: {b.rejectedQcDocs}
                            </span>
                          )}
                          <span className="rounded-md border border-[#f2d08c] bg-[#fff8e6] px-1.5 py-0.5 text-[#a56108]">
                            Chờ ký: {b.approvedQcDocs}
                          </span>
                          <span className="badge-mint rounded-md px-1.5 py-0.5">
                            Đã ký: {b.signedDocs + b.packagedDocs}
                          </span>
                        </div>
                      ) : (
                        <span className="text-[11px] text-[#7a8fa9]">Chưa có văn bản</span>
                      )}
                    </td>

                    <td className="px-4 py-3 text-right">
                      <div className="inline-flex flex-wrap justify-end gap-1.5">
                        <button
                          type="button"
                          disabled={!canManage || isBusy}
                          onClick={() => setPendingAction({ kind: "re-ocr", batch: b })}
                          title="Xóa dữ liệu OCR/BM/QC/Ký cũ và chạy OCR lại từ ảnh gốc raw-scan"
                          className="btn-brand-active inline-flex items-center gap-1 rounded-lg px-2.5 py-1 text-[11px] font-semibold transition disabled:opacity-45"
                        >
                          <Play className="h-3 w-3" /> Re-OCR
                        </button>

                        <button
                          type="button"
                          disabled={!canManage || isBusy || b.totalDocs === 0}
                          onClick={() => setPendingAction({ kind: "reset-indexing", batch: b })}
                          title="Chỉ xóa dữ liệu Biên mục/QC/Ký số — giữ nguyên PDF/A & kết quả OCR"
                          className="inline-flex items-center gap-1 rounded-lg border border-[#f0c97d] bg-gradient-to-b from-[#fffbf0] to-[#fef1d4] px-2.5 py-1 text-[11px] font-semibold text-[#8a5108] transition hover:brightness-95 disabled:opacity-40"
                        >
                          <Undo2 className="h-3 w-3" /> Reset Index Data
                        </button>

                        <button
                          type="button"
                          disabled={!canManage || isBusy}
                          onClick={() => setPendingAction({ kind: "reset-batch", batch: b })}
                          title="Xóa toàn bộ OCR, Biên mục, QC, Ký số — giữ lại Batch & ảnh gốc raw-scan"
                          className="inline-flex items-center gap-1 rounded-lg border border-orange-300/90 bg-gradient-to-b from-orange-50 to-orange-100/80 px-2.5 py-1 text-[11px] font-semibold text-orange-800 transition hover:brightness-95 disabled:opacity-45"
                        >
                          <RotateCcw className="h-3 w-3" /> Reset Batch
                        </button>

                        <button
                          type="button"
                          disabled={!canManage || isBusy}
                          onClick={() => setPendingAction({ kind: "delete-batch", batch: b })}
                          title="Xóa vĩnh viễn toàn bộ Batch & ảnh gốc trên RustFS"
                          className="inline-flex items-center gap-1 rounded-lg border border-[#f1b6c2] bg-gradient-to-b from-[#fff2f4] to-[#fde4e9] px-2.5 py-1 text-[11px] font-semibold text-[#b82848] transition hover:brightness-95 disabled:opacity-45"
                        >
                          <Trash2 className="h-3 w-3" /> Xóa
                        </button>
                      </div>
                    </td>
                  </tr>
                );
              })}

              {items.length === 0 && (
                <tr>
                  <td colSpan={6} className="py-12 text-center text-[#5a6f8c]">
                    {loading
                      ? "Đang tải danh sách Batch Scan..."
                      : "Chưa có Batch Scan nào trên hệ thống."}
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </section>

      {/* Per-Batch Action Confirmation Modal */}
      {pendingAction && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-[#0f1f3d]/40 p-4 backdrop-blur-sm">
          <div className="glass-surface w-full max-w-md space-y-4 rounded-2xl p-5 text-xs">
            <div className="flex items-start justify-between gap-2">
              <div className="flex items-center gap-2.5">
                <span
                  className={`flex h-9 w-9 shrink-0 items-center justify-center rounded-xl border ${
                    pendingAction.kind === "delete-batch"
                      ? "border-rose-200 bg-rose-50 text-rose-600"
                      : pendingAction.kind === "reset-batch"
                        ? "border-orange-200 bg-orange-50 text-orange-600"
                        : pendingAction.kind === "reset-indexing"
                          ? "border-amber-200 bg-amber-50 text-amber-600"
                          : "border-blue-200 bg-blue-50 text-blue-600"
                  }`}
                >
                  {pendingAction.kind === "delete-batch" ? (
                    <Trash2 className="h-4 w-4" />
                  ) : pendingAction.kind === "re-ocr" ? (
                    <Play className="h-4 w-4" />
                  ) : (
                    <RotateCcw className="h-4 w-4" />
                  )}
                </span>
                <div>
                  <h3 className="text-sm font-bold text-[#13223b]">
                    {pendingAction.kind === "re-ocr" && "Xác nhận chạy lại OCR (Re-OCR)"}
                    {pendingAction.kind === "reset-indexing" && "Xác nhận Reset Index Data"}
                    {pendingAction.kind === "reset-batch" && "Xác nhận Reset Batch"}
                    {pendingAction.kind === "delete-batch" && "Xác nhận Xóa vĩnh viễn Batch"}
                  </h3>
                  <div className="font-mono text-[11px] text-[#2b5fd4]">
                    {pendingAction.batch.batchId} ({pendingAction.batch.hosoCode})
                  </div>
                </div>
              </div>
              <button
                type="button"
                onClick={() => setPendingAction(null)}
                className="btn-glass rounded-lg p-1"
              >
                <X className="h-4 w-4" />
              </button>
            </div>

            <div className="glass-subcard space-y-1.5 rounded-xl p-3.5 text-[#2c405e]">
              {pendingAction.kind === "re-ocr" && (
                <>
                  <p>• Xóa kết quả OCR, Biên mục, QC, Ký số và Gói cũ của batch này.</p>
                  <p>• Giữ nguyên toàn bộ ảnh gốc trong <code>raw-scan</code> và đẩy Job OCR mới vào hàng đợi MOD-03.</p>
                </>
              )}
              {pendingAction.kind === "reset-indexing" && (
                <>
                  <p>• <strong>Chỉ xóa</strong> dữ liệu biên mục, kết quả KCS/QC, bản đã ký số và gói đóng gói.</p>
                  <p>• <strong>Giữ nguyên 100%</strong> tệp PDF/A và OCR JSON (khôi phục về gợi ý OCR ban đầu, trạng thái <code>READY_FOR_INDEXING</code>).</p>
                </>
              )}
              {pendingAction.kind === "reset-batch" && (
                <>
                  <p>• Xóa toàn bộ dữ liệu OCR, Biên mục, QC, Ký số và Đóng gói (cả DB & RustFS <code>pdfa-clean/signed/packages</code>).</p>
                  <p>• <strong>Giữ nguyên</strong> danh mục Batch và ảnh gốc <code>raw-scan</code> để có thể bấm <strong>Re-OCR</strong> bất kỳ lúc nào.</p>
                </>
              )}
              {pendingAction.kind === "delete-batch" && (
                <>
                  <p className="font-semibold text-[#b82848]">
                    • Xóa VĨNH VIỄN toàn bộ Batch khỏi cơ sở dữ liệu và xóa sạch tất cả tệp trên cả 4 bucket RustFS (gồm cả ảnh gốc <code>raw-scan</code>).
                  </p>
                  <p>• Thao tác này không thể hoàn tác.</p>
                </>
              )}
            </div>

            <div className="flex justify-end gap-2">
              <button
                type="button"
                onClick={() => setPendingAction(null)}
                className="btn-glass rounded-xl px-3.5 py-1.5 font-medium"
              >
                Hủy
              </button>
              <button
                type="button"
                onClick={() => void executePendingAction()}
                className={`rounded-xl px-4 py-1.5 font-semibold text-white transition hover:brightness-105 ${
                  pendingAction.kind === "delete-batch"
                    ? "bg-gradient-to-br from-[#e03e52] to-[#be1f36] shadow-[0_8px_18px_-4px_rgba(205,38,60,0.45)]"
                    : pendingAction.kind === "reset-batch"
                      ? "bg-gradient-to-br from-orange-500 to-orange-600 shadow-[0_8px_18px_-4px_rgba(234,88,12,0.45)]"
                      : pendingAction.kind === "reset-indexing"
                        ? "bg-gradient-to-br from-amber-500 to-amber-600 shadow-[0_8px_18px_-4px_rgba(217,119,6,0.45)]"
                        : "btn-brand-active"
                }`}
              >
                Xác nhận thực hiện
              </button>
            </div>
          </div>
        </div>
      )}

      {/* DANGER Modal — Reset All */}
      {showResetAllModal && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-[#0f1f3d]/50 p-4 backdrop-blur-sm">
          <div className="glass-surface w-full max-w-lg space-y-4 rounded-2xl !border-[#f1b6c2] p-5 text-xs">
            <div className="flex items-start justify-between gap-2">
              <div className="flex items-center gap-2.5">
                <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-rose-200 bg-rose-50 text-rose-600">
                  <AlertOctagon className="h-5 w-5" />
                </span>
                <div>
                  <h3 className="text-sm font-bold text-[#b82848]">
                    NGUY HIỂM — RESET ALL TOÀN BỘ DỮ LIỆU HỆ THỐNG
                  </h3>
                  <p className="text-[11px] text-[#7a3a49]">
                    Tương đương chạy <code>reset-staging-data.ps1</code> trên toàn bộ cụm máy chủ
                  </p>
                </div>
              </div>
              <button
                type="button"
                disabled={resetAllBusy}
                onClick={() => setShowResetAllModal(false)}
                className="btn-glass rounded-lg p-1"
              >
                <X className="h-4 w-4" />
              </button>
            </div>

            <div className="space-y-1.5 rounded-xl border border-[#f1b6c2] bg-[#fff4f6] p-3.5 text-[#7a2033]">
              <div className="font-bold">Sẽ XÓA TRẮNG vĩnh viễn:</div>
              <ul className="list-disc space-y-0.5 pl-4">
                <li>PostgreSQL: toàn bộ Batch, Job OCR, Phông, Hồ sơ, Văn bản, Lỗi QC, Gói bàn giao & Audit log.</li>
                <li>RustFS S3: toàn bộ tệp trong cả 4 bucket <code>raw-scan</code>, <code>pdfa-clean</code>, <code>signed</code>, <code>packages-sip-aip-dip</code>.</li>
                <li>RabbitMQ: xóa sạch hàng đợi OCR & DLQ. Redis: xóa cờ cancel & khóa hồ sơ.</li>
              </ul>
              <div className="pt-1 text-[11px] font-semibold text-[#16795c]">
                Giữ nguyên: tài khoản người dùng, vai trò phân quyền RBAC, cấu hình trường TT05, danh mục chuẩn và heartbeat Worker.
              </div>
            </div>

            <div>
              <label className="mb-1.5 block font-semibold text-[#13223b]">
                Nhập chính xác <code className="rounded bg-rose-100 px-1.5 py-0.5 font-mono text-[#b82848]">RESET ALL</code> để mở khóa nút xác nhận:
              </label>
              <input
                type="text"
                autoComplete="off"
                value={resetAllConfirmText}
                onChange={(e) => setResetAllConfirmText(e.target.value)}
                placeholder="Gõ RESET ALL..."
                className="glass-subcard w-full rounded-xl !border-[#f1b6c2] px-3 py-2 font-mono font-bold text-[#b82848] focus:border-rose-500 focus:outline-none"
              />
            </div>

            <div className="flex justify-end gap-2">
              <button
                type="button"
                disabled={resetAllBusy}
                onClick={() => setShowResetAllModal(false)}
                className="btn-glass rounded-xl px-4 py-2 font-medium"
              >
                Hủy bỏ
              </button>
              <button
                type="button"
                disabled={resetAllBusy || resetAllConfirmText.trim() !== "RESET ALL"}
                onClick={() => void executeResetAll()}
                className="inline-flex items-center gap-1.5 rounded-xl bg-gradient-to-br from-[#e03e52] to-[#be1f36] px-4 py-2 font-bold text-white shadow-[0_8px_18px_-4px_rgba(205,38,60,0.5)] transition hover:brightness-105 disabled:cursor-not-allowed disabled:opacity-40"
              >
                <AlertOctagon className="h-4 w-4" />
                {resetAllBusy ? "Đang xóa toàn bộ dữ liệu..." : "Xác nhận Reset All"}
              </button>
            </div>
          </div>
        </div>
      )}
    </main>
  );
}

