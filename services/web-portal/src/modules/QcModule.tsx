import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  ArrowLeft,
  CheckCircle2,
  Lock,
  RefreshCw,
  ShieldCheck,
  XCircle,
} from "lucide-react";
import type { AuthUserRecord } from "../api/authApi";
import { IndexingApiError, indexingApi } from "../api/indexingApi";
import { FloatingToast } from "../components/FloatingToast";
import { GlassSelect } from "../components/GlassSelect";
import { PdfBboxViewer } from "../components/PdfBboxViewer";
import { useResizableSplit } from "../hooks/useResizableSplit";
import type { OcrDocumentDetail, QcDetailResponse, QcQueueItem } from "../types/indexing";
import { parseSavedFieldBoxes } from "../utils/fieldBoxes";
import { navigatePortal } from "../utils/router";

const QC_FIELDS: Array<{ key: string; label: string; getter: (d: QcDetailResponse["document"]) => string }> = [
  { key: "loai_van_ban", label: "Loại văn bản", getter: (d) => d.loaiVanBan || "(trống)" },
  { key: "so_ky_hieu", label: "Số & ký hiệu", getter: (d) => d.soKyHieu || "(trống)" },
  { key: "ngay_ban_hanh", label: "Ngày ban hành", getter: (d) => d.ngayBanHanh || "(trống)" },
  { key: "co_quan_ban_hanh", label: "Cơ quan ban hành", getter: (d) => d.coQuanBanHanh || "(trống)" },
  { key: "trich_yeu", label: "Trích yếu nội dung", getter: (d) => d.trichYeu || "(trống)" },
  { key: "nguoi_ky", label: "Người ký", getter: (d) => d.nguoiKy || "(trống)" },
  { key: "so_trang", label: "Số trang / tờ", getter: (d) => `${d.soTrang || "-"} (${d.soTo} tờ)` },
];

interface QcModuleProps {
  initialDocId?: string | null;
  currentUser?: AuthUserRecord | null;
}

export function QcModule({ initialDocId, currentUser }: QcModuleProps) {
  const [reviewerId, setReviewerId] = useState(currentUser?.username || "qc-01");
  const [stateFilter, setStateFilter] = useState("ALL");
  const [queue, setQueue] = useState<QcQueueItem[]>([]);
  const [detail, setDetail] = useState<QcDetailResponse | null>(null);
  const [ocrDetail, setOcrDetail] = useState<OcrDocumentDetail | null>(null);
  const [activeFieldKey, setActiveFieldKey] = useState<string | null>(QC_FIELDS[0].key);
  const fieldCardRefs = useRef<Map<string, HTMLDivElement>>(new Map());

  const [checks, setChecks] = useState<Record<string, { status: "PASSED" | "FAILED"; comment: string }>>({});
  const [overallNote, setOverallNote] = useState("");
  const [loading, setLoading] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [toast, setToast] = useState<{ kind: "ok" | "err"; text: string } | null>(null);
  const {
    containerRef: splitRef,
    leftPct: pdfSplitPct,
    isResizing,
    startResize,
    resetSplit,
  } = useResizableSplit(`hyperdigit.qc.pdfSplitPct:${reviewerId || "default"}`, 50, 25, 75, 360, 420);

  const showToast = useCallback((kind: "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 5000);
  }, []);

  const refreshQueue = useCallback(async () => {
    setLoading(true);
    try {
      const items = await indexingApi.listQcQueue(stateFilter);
      setQueue(items);
    } catch (err) {
      showToast("err", `Không tải được hàng đợi KCS: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
  }, [stateFilter, showToast]);

  useEffect(() => {
    void refreshQueue();
  }, [refreshQueue]);

  const openDocument = useCallback(async (documentId: string, replaceUrl = false) => {
    setLoading(true);
    try {
      const res = await indexingApi.getQcDetail(documentId);
      hydratedDocRef.current = documentId;
      navigatePortal(`/qc/${encodeURIComponent(documentId)}`, replaceUrl);
      setDetail(res);
      setOverallNote("");
      setActiveFieldKey(QC_FIELDS[0].key);
      const initChecks: Record<string, { status: "PASSED" | "FAILED"; comment: string }> = {};
      for (const f of QC_FIELDS) {
        const existingIssue = res.issues.find((i) => i.fieldKey === f.key && !i.resolved);
        initChecks[f.key] = {
          status: existingIssue?.status === "FAILED" ? "FAILED" : "PASSED",
          comment: existingIssue?.comment || "",
        };
      }
      setChecks(initChecks);

      indexingApi
        .getOcrJson(documentId)
        .then(setOcrDetail)
        .catch(() => setOcrDetail(null));
    } catch (err) {
      showToast("err", `Không tải được chi tiết QC: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
  }, [showToast]);

  const hydratedDocRef = useRef<string | null>(null);
  useEffect(() => {
    if (initialDocId) {
      if (hydratedDocRef.current !== initialDocId) {
        hydratedDocRef.current = initialDocId;
        void openDocument(initialDocId, true);
      }
    } else if (hydratedDocRef.current !== null) {
      hydratedDocRef.current = null;
      setDetail(null);
      setOcrDetail(null);
    }
  }, [initialDocId, openDocument]);

  const handleSubmitReview = useCallback(async () => {
    if (!detail || submitting) return;
    setSubmitting(true);
    const currentDocId = detail.document.documentId;
    const currentDocCode = detail.document.docCode;
    try {
      const payload = QC_FIELDS.map((f) => ({
        fieldKey: f.key,
        status: checks[f.key]?.status || "PASSED",
        comment: checks[f.key]?.comment || undefined,
      }));
      const res = await indexingApi.submitQcReview(
        currentDocId,
        reviewerId,
        payload,
        overallNote || undefined
      );
      const actionLabel =
        res.workflow_state === "APPROVED_QC"
          ? `Đã duyệt APPROVED QC (${currentDocCode})`
          : `Đã Trả về Biên mục (${currentDocCode})`;

      // Auto-advance to the next PENDING_QC document without returning to the queue
      const nextQueue = await indexingApi.listQcQueue("PENDING_QC").catch(() => []);
      const nextItem = nextQueue.find(
        (item) => (item.documentId || item.documentid) && (item.documentId || item.documentid) !== currentDocId
      );
      const nextDocId = nextItem ? nextItem.documentId || nextItem.documentid || null : null;

      if (nextDocId) {
        const nextDocCode = nextItem?.docCode || nextItem?.doccode || nextDocId;
        showToast("ok", `${actionLabel} — Tự động mở văn bản tiếp theo: ${nextDocCode}`);
        await openDocument(nextDocId, true);
      } else {
        showToast("ok", `${actionLabel} — Đã hoàn tất toàn bộ văn bản chờ QC!`);
        hydratedDocRef.current = null;
        setDetail(null);
        setOcrDetail(null);
        navigatePortal("/qc");
        void refreshQueue();
      }
    } catch (err) {
      if (err instanceof IndexingApiError) {
        showToast("err", `${err.message} ${err.errors.join("; ")}`);
      } else {
        showToast("err", `Lỗi gửi KCS: ${err instanceof Error ? err.message : String(err)}`);
      }
    } finally {
      setSubmitting(false);
    }
  }, [detail, submitting, checks, reviewerId, overallNote, openDocument, refreshQueue, showToast]);

  // Keyboard shortcuts on QC screen: ArrowUp/ArrowDown or Tab/Shift+Tab to move between fields, Ctrl+Enter to submit
  useEffect(() => {
    if (!detail) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        void handleSubmitReview();
        return;
      }

      const isNext = e.key === "ArrowDown" || (e.key === "Tab" && !e.shiftKey);
      const isPrev = e.key === "ArrowUp" || (e.key === "Tab" && e.shiftKey);
      if (isNext || isPrev) {
        const target = e.target as HTMLElement | null;
        const tag = target?.tagName?.toUpperCase();
        if (tag === "TEXTAREA" || tag === "SELECT") return;
        e.preventDefault();
        const curIdx = QC_FIELDS.findIndex((f) => f.key === activeFieldKey);
        const nextIdx = isNext
          ? curIdx < 0
            ? 0
            : (curIdx + 1) % QC_FIELDS.length
          : curIdx <= 0
            ? QC_FIELDS.length - 1
            : curIdx - 1;
        const nextKey = QC_FIELDS[nextIdx].key;
        setActiveFieldKey(nextKey);
        const cardEl = fieldCardRefs.current.get(nextKey);
        if (cardEl) {
          cardEl.scrollIntoView({ block: "nearest", behavior: "smooth" });
        }
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [detail, activeFieldKey, handleSubmitReview]);

  const hasAnyFailed = Object.values(checks).some((c) => c.status === "FAILED");
  const savedFieldBoxes = useMemo(
    () => parseSavedFieldBoxes(detail?.document?.dynamicFields),
    [detail?.document?.dynamicFields]
  );

  if (!detail) {
    return (
      <div className="min-h-0 flex-1 overflow-y-auto">
      <main className="mx-auto max-w-7xl space-y-4 px-4 py-5">
        <FloatingToast toast={toast} onClose={() => setToast(null)} />

        <div className="flex flex-wrap items-center justify-between gap-3">
          <div>
            <h2 className="text-sm font-bold text-[#13223b]">
              MOD-05 — Hàng đợi KCS / QC Mức Trường ({queue.length})
            </h2>
            <p className="text-xs text-[#5d728f]">
              Soi PDF/A & Highlight Bbox 2 chiều • Đánh dấu PASSED/FAILED từng trường • Trả lỗi SignalR hoặc Khóa SHA-256
            </p>
          </div>

          <div className="flex items-center gap-2 text-xs">
            <label className="font-medium text-[#5a6f8c]">KCS viên:</label>
            <input
              type="text"
              value={reviewerId}
              onChange={(e) => setReviewerId(e.target.value)}
              className="glass-subcard w-24 rounded-xl px-2.5 py-1.5 font-mono font-semibold text-[#16795c] focus:border-[#376fe4] focus:outline-none"
            />
            <GlassSelect
              value={stateFilter}
              onChange={setStateFilter}
              className="min-w-[205px] font-medium"
              options={[
                { value: "ALL", label: "Tất cả lô KCS" },
                { value: "PENDING_QC", label: "PENDING_QC (Chờ duyệt)" },
                { value: "REJECTED_FIELD_LEVEL", label: "REJECTED_FIELD_LEVEL (Đã trả lỗi)" },
                { value: "APPROVED_QC", label: "APPROVED_QC (Đã khóa SHA-256)" },
              ]}
            />
            <button
              type="button"
              onClick={() => void refreshQueue()}
              disabled={loading}
              className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-medium transition"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`} />
              Làm mới
            </button>
          </div>
        </div>

        <div className="glass-surface overflow-hidden rounded-2xl">
          <table className="w-full text-left text-xs">
            <thead className="border-b border-[#d6e3f2] bg-white/60 text-[#5a6f8c]">
              <tr>
                <th className="px-4 py-3">Mã Văn bản / Hồ sơ</th>
                <th className="px-4 py-3">Số ký hiệu & Trích yếu</th>
                <th className="px-4 py-3">Biên mục viên</th>
                <th className="px-4 py-3">Trạng thái KCS</th>
                <th className="px-4 py-3 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-[#e2ebf7]">
              {queue.map((item) => {
                const docId = item.documentId || item.documentid || "";
                const docCode = item.docCode || item.doccode || docId;
                const hosoCode = item.hosoCode || item.hosocode || "";
                const state = item.workflowState || item.workflowstate || "";
                const assigned = item.assignedToUserId || item.assignedtouserid || "-";
                const soKyHieu = item.soKyHieu || item.sokyhieu || "";
                const trichYeu = item.trichYeu || item.trichyeu || "(chưa có trích yếu)";
                const openIssues = item.openIssueCount ?? item.openissuecount ?? 0;

                return (
                  <tr key={docId} className="transition hover:bg-white/65">
                    <td className="px-4 py-3">
                      <div className="font-mono font-semibold text-[#2b5fd4]">{docCode}</div>
                      <div className="text-[11px] text-[#5a6f8c]">Hồ sơ: {hosoCode}</div>
                    </td>
                    <td className="max-w-md px-4 py-3">
                      <div className="font-mono font-medium text-[#13223b]">{soKyHieu || "(chưa có số)"}</div>
                      <div className="truncate text-[11px] text-[#5a6f8c]">{trichYeu}</div>
                    </td>
                    <td className="px-4 py-3 font-mono text-[#2c405e]">{assigned}</td>
                    <td className="px-4 py-3">
                      <span
                        className={`rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${
                          state === "APPROVED_QC"
                            ? "badge-mint"
                            : state === "REJECTED_FIELD_LEVEL"
                              ? "border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] text-[#b82848]"
                              : "border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] text-[#a56108]"
                        }`}
                      >
                        {state}
                        {openIssues > 0 ? ` (${openIssues} lỗi)` : ""}
                      </span>
                    </td>
                    <td className="px-4 py-3 text-right">
                      <button
                        type="button"
                        onClick={() => void openDocument(docId)}
                        className="rounded-xl bg-gradient-to-br from-[#149a70] to-[#1ab385] px-3.5 py-1.5 font-semibold text-white shadow-[0_8px_18px_-4px_rgba(20,154,112,0.48)] transition hover:brightness-105"
                      >
                        Soi & Duyệt KCS
                      </button>
                    </td>
                  </tr>
                );
              })}
              {queue.length === 0 && (
                <tr>
                  <td colSpan={5} className="py-12 text-center text-[#5a6f8c]">
                    Chưa có văn bản nào ở trạng thái PENDING_QC. Hãy gửi duyệt từ tab Biên mục (MOD-04) trước.
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </main>
      </div>
    );
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-transparent text-[#1c2b45]">
      <div className="mx-auto flex w-full max-w-7xl shrink-0 flex-wrap items-center justify-between gap-2 bg-transparent px-4 py-2.5 text-xs">
        <div className="flex items-center gap-3">
          <button
            type="button"
            onClick={() => {
              hydratedDocRef.current = null;
              setDetail(null);
              setOcrDetail(null);
              navigatePortal("/qc");
              void refreshQueue();
            }}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-semibold transition"
          >
            <ArrowLeft className="h-3.5 w-3.5" /> Hàng đợi KCS
          </button>
          <div>
            <div className="flex items-center gap-2 font-mono text-sm font-bold text-[#13223b]">
              {detail.document.docCode}
              <span className="glass-chip rounded-full px-2.5 py-0.5 text-[10px] font-semibold">
                {detail.document.workflowState}
              </span>
              {detail.snapshot_hash && (
                <span className="badge-mint inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 font-mono text-[10px] font-semibold">
                  <Lock className="h-3 w-3" /> SHA-256: {detail.snapshot_hash.slice(0, 14)}...
                </span>
              )}
            </div>
            <div className="text-[11px] text-[#5d728f]">
              Biên mục bởi: <span className="font-mono font-semibold text-[#364b68]">{detail.assigned_to_user_id || "-"}</span> • Phím tắt: <code className="font-semibold text-[#364b68]">↑↓</code> chuyển trường • <code className="font-semibold text-[#364b68]">Ctrl+Enter</code> xác nhận
            </div>
          </div>
        </div>

        <button
          type="button"
          disabled={submitting}
          onClick={() => void handleSubmitReview()}
          title="Phím tắt: Ctrl + Enter"
          className={`inline-flex items-center gap-1.5 rounded-xl px-4 py-1.5 font-semibold text-white transition disabled:opacity-50 ${
            hasAnyFailed
              ? "bg-gradient-to-r from-rose-500 to-rose-600 shadow-[0_8px_18px_-4px_rgba(225,29,72,0.5)] hover:from-rose-600 hover:to-rose-700"
              : "bg-gradient-to-r from-[#149a70] to-[#1ab385] shadow-[0_8px_18px_-4px_rgba(20,154,112,0.5)] hover:from-[#108460] hover:to-[#159f75]"
          }`}
        >
          {hasAnyFailed ? <XCircle className="h-4 w-4" /> : <ShieldCheck className="h-4 w-4" />}
          {hasAnyFailed ? "Trả về Biên mục" : "APPROVED QC"}
        </button>
      </div>

      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      <div ref={splitRef} className="glass-surface mx-3 mb-3 flex min-h-0 min-w-0 flex-1 overflow-hidden rounded-2xl">
        <section
          style={{ width: `${pdfSplitPct}%`, maxWidth: "calc(100% - 428px)" }}
          className="h-full min-h-0 min-w-[340px] shrink-0 overflow-hidden"
        >
          <PdfBboxViewer
            pdfUrl={indexingApi.getPdfUrl(detail.document.documentId)}
            ocrDetail={ocrDetail}
            customFieldBoxes={savedFieldBoxes}
            activeFieldKey={activeFieldKey}
            storageUserKey={reviewerId}
          />
        </section>

        <div
          role="separator"
          aria-orientation="vertical"
          aria-label="Kéo để thay đổi kích thước khung PDF và khung KCS"
          onMouseDown={startResize}
          onDoubleClick={resetSplit}
          title="Kéo trái/phải để thay đổi kích thước (Double-click đặt lại 50/50)"
          className={`group flex w-2 shrink-0 cursor-col-resize items-center justify-center border-x border-[#d4e2f3] transition-colors ${
            isResizing ? "bg-[#179470]/25" : "bg-[#edf4fc]/90 hover:bg-[#d5e5f9]"
          }`}
        >
          <div
            className={`h-12 w-0.5 rounded-full transition-colors ${
              isResizing ? "bg-[#179470]" : "bg-[#9ab3d4] group-hover:bg-[#179470]"
            }`}
          />
        </div>

        <section className="@container flex h-full min-h-0 min-w-[420px] flex-1 flex-col overflow-hidden bg-white/45">
          <div className="flex items-center justify-between border-b border-[#d4e2f3] bg-white/65 px-4 py-2.5 text-xs backdrop-blur-md">
            <span className="font-bold text-[#16795c]">
              Kiểm duyệt mức trường ({QC_FIELDS.length})
            </span>
          </div>

          <div className="flex-1 space-y-2.5 overflow-y-auto p-4 text-xs">
                {QC_FIELDS.map((field) => {
                  const st = checks[field.key] || { status: "PASSED" as const, comment: "" };
                  const isActive = activeFieldKey === field.key;
                  return (
                    <div
                      key={field.key}
                      ref={(el) => {
                        if (el) fieldCardRefs.current.set(field.key, el);
                        else fieldCardRefs.current.delete(field.key);
                      }}
                      onClick={() => setActiveFieldKey(field.key)}
                      className={`cursor-pointer rounded-xl border p-3 transition ${
                        st.status === "FAILED"
                          ? isActive
                            ? "border-rose-400 bg-gradient-to-b from-[#fff5f7] to-[#fde5e9] shadow-[0_10px_22px_-7px_rgba(180,42,68,0.28)] ring-2 ring-rose-400/30"
                            : "border-[#eea9b6] bg-gradient-to-b from-[#fff6f8]/95 to-[#fde9ed]/85 shadow-[0_6px_16px_-6px_rgba(180,42,68,0.18)] hover:border-rose-400"
                          : isActive
                            ? "border-[#6fa0ec] bg-gradient-to-b from-[#f0f6ff] to-[#e4efff] shadow-[0_10px_22px_-7px_rgba(37,88,196,0.25)] ring-2 ring-[#376fe4]/20"
                            : "glass-subcard hover:border-[#b5cde9]"
                      }`}
                    >
                      <div className="flex items-center justify-between gap-2">
                        <span className="font-bold text-[#172844]">{field.label}</span>
                        <div className="flex items-center gap-1.5">
                          <button
                            type="button"
                            onClick={(e) => {
                              e.stopPropagation();
                              setActiveFieldKey(field.key);
                              setChecks((prev) => ({
                                ...prev,
                                [field.key]: { ...st, status: "PASSED" },
                              }));
                            }}
                            className={`inline-flex items-center gap-1 rounded-lg px-2.5 py-0.5 text-[11px] font-semibold transition ${
                              st.status === "PASSED"
                                ? "bg-gradient-to-r from-[#149a70] to-[#1ab385] text-white shadow-[0_3px_8px_-2px_rgba(20,154,112,0.45)]"
                                : "btn-glass text-[#5b708d]"
                            }`}
                          >
                            <CheckCircle2 className="h-3 w-3" /> Đạt
                          </button>
                          <button
                            type="button"
                            onClick={(e) => {
                              e.stopPropagation();
                              setActiveFieldKey(field.key);
                              setChecks((prev) => ({
                                ...prev,
                                [field.key]: { ...st, status: "FAILED" },
                              }));
                            }}
                            className={`inline-flex items-center gap-1 rounded-lg px-2.5 py-0.5 text-[11px] font-semibold transition ${
                              st.status === "FAILED"
                                ? "bg-gradient-to-r from-rose-500 to-rose-600 text-white shadow-[0_3px_8px_-2px_rgba(225,29,72,0.45)]"
                                : "btn-glass text-[#5b708d]"
                            }`}
                          >
                            <XCircle className="h-3 w-3" /> Lỗi
                          </button>
                        </div>
                      </div>
                      <div className="mt-1.5 rounded-xl border border-[#d6e3f2] bg-white/95 px-3 py-1.5 font-mono text-[#13223b]">
                        {field.getter(detail.document)}
                      </div>
                      {st.status === "FAILED" && (
                        <input
                          type="text"
                          onClick={(e) => e.stopPropagation()}
                          placeholder="Ghi chú lỗi bắt buộc cho biên mục viên sửa..."
                          value={st.comment}
                          onChange={(e) =>
                            setChecks((prev) => ({
                              ...prev,
                              [field.key]: { ...st, comment: e.target.value },
                            }))
                          }
                          className="mt-2 w-full rounded-xl border border-rose-300 bg-white px-3 py-1.5 text-[#13223b] placeholder:text-rose-400 focus:border-rose-500 focus:outline-none focus:ring-2 focus:ring-rose-500/15"
                        />
                      )}
                    </div>
                  );
                })}

                <div className="pt-2">
                  <label className="mb-1 block font-semibold text-[#3f5370]">Ghi chú tổng quát KCS</label>
                  <input
                    type="text"
                    value={overallNote}
                    onChange={(e) => setOverallNote(e.target.value)}
                    placeholder="Ghi chú thêm (tùy chọn)..."
                    className="glass-subcard w-full rounded-xl px-3 py-2 text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
                  />
                </div>
          </div>
        </section>
      </div>
    </div>
  );
}

