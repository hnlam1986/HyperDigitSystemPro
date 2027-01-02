import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import * as signalR from "@microsoft/signalr";
import {
  AlertTriangle,
  ArrowLeft,
  Check,
  CheckCircle2,
  FileText,
  GitMerge,
  Hash,
  Lock,
  RefreshCw,
  Save,
  Scissors,
  Send,
  SlidersHorizontal,
  Sparkles,
  Unlock,
} from "lucide-react";
import { hasPermission, type AuthUserRecord } from "../api/authApi";
import { IndexingApiError, indexingApi } from "../api/indexingApi";
import { DateMaskedInput } from "../components/DateMaskedInput";
import { FieldSchemaAdminModal } from "../components/FieldSchemaAdminModal";
import { FloatingToast } from "../components/FloatingToast";
import { GlassCombobox } from "../components/GlassCombobox";
import { GlassSelect } from "../components/GlassSelect";
import { PdfBboxViewer, type ClickedOcrBox } from "../components/PdfBboxViewer";
import { SlidingPillTabs } from "../components/SlidingPillTabs";
import { useResizableSplit } from "../hooks/useResizableSplit";
import {
  FIELD_BOXES_DYNAMIC_KEY,
  parseSavedFieldBoxes,
  serializeSavedFieldBoxes,
} from "../utils/fieldBoxes";
import type {
  HoSoMetadata,
  HoSoQueueItem,
  HoSoWorkspaceResponse,
  MetadataFieldDefinition,
  OcrDocumentDetail,
  PhongMetadata,
  QcFieldIssue,
  VanBanMetadata,
} from "../types/indexing";
import { clearLocalDraft, loadLocalDraft, saveLocalDraft } from "../utils/draftStorage";
import { navigatePortal } from "../utils/router";

type FormLevel = "vanban" | "hoso" | "phong";

const SUBMITTED_STATES = new Set(["PENDING_QC", "APPROVED_QC", "SIGNED", "PACKAGED"]);
const isDocPendingIndexing = (doc: VanBanMetadata) =>
  !SUBMITTED_STATES.has(doc.workflowState) || Boolean(doc.rescanReviewRequired);

function canonicalizeForDiff(obj: Record<string, unknown> | null | undefined): string {
  if (!obj) return "";
  const ignore = new Set(["rowVersion", "updatedAt", "workflowState", "rescanReviewRequired", "rescanReviewNote"]);
  const keys = Object.keys(obj)
    .filter((k) => !ignore.has(k))
    .sort();
  const norm: Record<string, unknown> = {};
  for (const k of keys) {
    const val = obj[k];
    if (k === "dynamicFields" && val && typeof val === "object") {
      const df = val as Record<string, unknown>;
      const dfNorm: Record<string, string> = {};
      for (const dk of Object.keys(df).sort()) {
        const dv = df[dk];
        if (dv !== null && dv !== undefined && String(dv) !== "") {
          dfNorm[dk] = String(dv);
        }
      }
      norm[k] = dfNorm;
    } else if (val === null || val === undefined) {
      norm[k] = "";
    } else {
      norm[k] = val;
    }
  }
  return JSON.stringify(norm);
}

interface IndexingModuleProps {
  initialHosoCode?: string | null;
  initialDocId?: string | null;
  currentUser?: AuthUserRecord | null;
}

export function IndexingModule({ initialHosoCode, initialDocId, currentUser }: IndexingModuleProps) {
  const canEditSchema = hasPermission(currentUser ?? null, "indexing.schema_admin");
  const [userId, setUserId] = useState(currentUser?.username || "indexer-01");
  const [queue, setQueue] = useState<HoSoQueueItem[]>([]);
  const [queueFilter, setQueueFilter] = useState("ALL");
  const [workspace, setWorkspace] = useState<HoSoWorkspaceResponse | null>(null);
  const [activeDocId, setActiveDocId] = useState<string | null>(null);
  const [formLevel, setFormLevel] = useState<FormLevel>("vanban");

  const [phongDraft, setPhongDraft] = useState<PhongMetadata | null>(null);
  const [hosoDraft, setHosoDraft] = useState<HoSoMetadata | null>(null);
  const [vanBanDraft, setVanBanDraft] = useState<VanBanMetadata | null>(null);
  const [ocrDetail, setOcrDetail] = useState<OcrDocumentDetail | null>(null);
  const [qcIssues, setQcIssues] = useState<QcFieldIssue[]>([]);
  const [activeFieldKey, setActiveFieldKey] = useState<string | null>(null);
  const [activeCustomKey, setActiveCustomKey] = useState<string | null>(null);
  const activeInputRef = useRef<HTMLInputElement | HTMLTextAreaElement | null>(null);
  const [fieldSchemas, setFieldSchemas] = useState<MetadataFieldDefinition[]>([]);
  const [showSchemaAdmin, setShowSchemaAdmin] = useState(false);
  const {
    containerRef: splitRef,
    leftPct: pdfSplitPct,
    isResizing,
    startResize,
    resetSplit,
  } = useResizableSplit(`hyperdigit.indexing.pdfSplitPct:${userId || "default"}`, 50, 24, 76, 360, 460);

  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [sidebarFilter, setSidebarFilter] = useState<"pending" | "all">("pending");
  const [splitBusy, setSplitBusy] = useState(false);
  const [splitWarningPulse, setSplitWarningPulse] = useState(false);
  const [pdfReloadNonce, setPdfReloadNonce] = useState(0);
  const [viewerPage, setViewerPage] = useState(1);
  const [viewerNumPages, setViewerNumPages] = useState(1);
  const [toast, setToast] = useState<{ kind: "info" | "ok" | "err"; text: string } | null>(null);
  const [validationErrors, setValidationErrors] = useState<string[]>([]);
  const [qcRejectionAlert, setQcRejectionAlert] = useState<string | null>(null);

  const handleViewerPageChange = useCallback((page: number, total: number) => {
    setViewerPage(page);
    setViewerNumPages(total);
  }, []);

  const showToast = useCallback((kind: "info" | "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 5000);
  }, []);

  // Listen for real-time SignalR QcRejected notifications from MOD-05
  useEffect(() => {
    const conn = new signalR.HubConnectionBuilder()
      .withUrl("/hubs/qc-events")
      .withAutomaticReconnect()
      .configureLogging(signalR.LogLevel.Warning)
      .build();

    conn.on("QcRejected", (payload: { doc_code?: string; reviewer_id?: string; overall_note?: string }) => {
      setQcRejectionAlert(
        `KCS (${payload.reviewer_id || "qc"}) vừa trả lỗi văn bản ${payload.doc_code || ""}${
          payload.overall_note ? `: ${payload.overall_note}` : ""
        }`
      );
    });

    void conn.start().catch(() => undefined);
    return () => {
      void conn.stop();
    };
  }, []);

  const refreshQueue = useCallback(async () => {
    setLoading(true);
    try {
      const list = await indexingApi.listQueue(queueFilter);
      setQueue(list);
    } catch (err) {
      showToast("err", `Không tải được hàng đợi Hồ sơ: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
  }, [queueFilter, showToast]);

  useEffect(() => {
    void refreshQueue();
  }, [refreshQueue]);

  useEffect(() => {
    indexingApi
      .listFieldSchemas()
      .then(setFieldSchemas)
      .catch(() => undefined);
  }, []);

  const openHoSo = useCallback(async (hosoCode: string, preferredDocId?: string | null) => {
    setLoading(true);
    setValidationErrors([]);
    try {
      try {
        await indexingApi.acquireLock(hosoCode, userId);
      } catch (lockErr) {
        if (lockErr instanceof IndexingApiError && lockErr.status === 423) {
          showToast("err", lockErr.message);
          return;
        }
      }
      const ws = await indexingApi.getWorkspace(hosoCode);
      const pendingDocs = ws.vanBans.filter(isDocPendingIndexing);
      const preferred = preferredDocId
        ? ws.vanBans.find((v) => v.documentId === preferredDocId) || null
        : null;
      const targetDoc =
        (preferred && isDocPendingIndexing(preferred) ? preferred : null) ||
        pendingDocs[0] ||
        preferred ||
        ws.vanBans[0] ||
        null;
      hydratedRouteRef.current = hosoCode;
      if (targetDoc) {
        navigatePortal(
          `/indexing/${encodeURIComponent(hosoCode)}?doc=${encodeURIComponent(targetDoc.documentId)}`,
          Boolean(preferredDocId)
        );
      } else {
        navigatePortal(`/indexing/${encodeURIComponent(hosoCode)}`, Boolean(preferredDocId));
      }
      setWorkspace(ws);
      if (ws.fieldSchemas && ws.fieldSchemas.length > 0) {
        setFieldSchemas(ws.fieldSchemas);
      }
      setPhongDraft(ws.phong);
      setHosoDraft(ws.hoSo);
      setActiveDocId(targetDoc?.documentId || null);
      setFormLevel("vanban");
      if (targetDoc) {
        const local = await loadLocalDraft<VanBanMetadata>(`vb:${targetDoc.documentId}`);
        setVanBanDraft(
          local ? { ...targetDoc, ...local.payload, rowVersion: targetDoc.rowVersion } : targetDoc
        );
      } else {
        setVanBanDraft(null);
      }
    } catch (err) {
      showToast("err", `Mở hồ sơ thất bại: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
  }, [userId, showToast]);

  const hydratedRouteRef = useRef<string | null>(null);
  useEffect(() => {
    if (initialHosoCode) {
      if (hydratedRouteRef.current !== initialHosoCode) {
        hydratedRouteRef.current = initialHosoCode;
        void openHoSo(initialHosoCode, initialDocId);
      }
    } else if (hydratedRouteRef.current !== null) {
      hydratedRouteRef.current = null;
      setWorkspace(null);
      setActiveDocId(null);
      setVanBanDraft(null);
      setOcrDetail(null);
    }
  }, [initialHosoCode, initialDocId, openHoSo]);

  const closeWorkspace = async () => {
    if (workspace) {
      try {
        await indexingApi.releaseLock(workspace.hoSo.hosoCode, userId);
      } catch {
        // Ignore
      }
    }
    hydratedRouteRef.current = null;
    setWorkspace(null);
    setActiveDocId(null);
    setVanBanDraft(null);
    setOcrDetail(null);
    navigatePortal("/indexing");
    void refreshQueue();
  };

  useEffect(() => {
    if (!workspace) return;
    const hosoCode = workspace.hoSo.hosoCode;
    const timer = window.setInterval(() => {
      void indexingApi.renewLock(hosoCode, userId).catch(() => undefined);
    }, 60_000);
    return () => window.clearInterval(timer);
  }, [workspace, userId]);

  useEffect(() => {
    if (!activeDocId) {
      setOcrDetail(null);
      setQcIssues([]);
      return;
    }
    let cancelled = false;
    indexingApi
      .getOcrJson(activeDocId)
      .then((detail) => {
        if (!cancelled) setOcrDetail(detail);
      })
      .catch(() => {
        if (!cancelled) setOcrDetail(null);
      });

    indexingApi
      .getQcDetail(activeDocId)
      .then((qc) => {
        if (!cancelled) {
          const openFailed = (qc.issues || []).filter(
            (i) => !i.resolved && i.status === "FAILED"
          );
          setQcIssues(openFailed);
        }
      })
      .catch(() => {
        if (!cancelled) setQcIssues([]);
      });

    return () => {
      cancelled = true;
    };
  }, [activeDocId, pdfReloadNonce]);

  const selectDocument = async (doc: VanBanMetadata) => {
    setActiveDocId(doc.documentId);
    setViewerPage(1);
    setValidationErrors([]);
    if (workspace) {
      navigatePortal(
        `/indexing/${encodeURIComponent(workspace.hoSo.hosoCode)}?doc=${encodeURIComponent(doc.documentId)}`,
        true
      );
    }
    const local = await loadLocalDraft<VanBanMetadata>(`vb:${doc.documentId}`);
    setVanBanDraft(local ? { ...doc, ...local.payload, rowVersion: doc.rowVersion } : doc);
  };

  const isVanBanDirty = useMemo(() => {
    if (!workspace || !vanBanDraft) return false;
    const saved = workspace.vanBans.find((v) => v.documentId === vanBanDraft.documentId);
    if (!saved) return false;
    return (
      canonicalizeForDiff(vanBanDraft as unknown as Record<string, unknown>) !==
      canonicalizeForDiff(saved as unknown as Record<string, unknown>)
    );
  }, [workspace, vanBanDraft]);

  const isCurrentLevelDirty = useMemo(() => {
    if (!workspace) return false;
    if (formLevel === "phong") {
      return (
        canonicalizeForDiff(phongDraft as unknown as Record<string, unknown>) !==
        canonicalizeForDiff(workspace.phong as unknown as Record<string, unknown>)
      );
    }
    if (formLevel === "hoso") {
      return (
        canonicalizeForDiff(hosoDraft as unknown as Record<string, unknown>) !==
        canonicalizeForDiff(workspace.hoSo as unknown as Record<string, unknown>)
      );
    }
    return isVanBanDirty;
  }, [workspace, formLevel, phongDraft, hosoDraft, isVanBanDirty]);

  const handleSave = useCallback(async () => {
    if (!workspace) return;
    if (!isCurrentLevelDirty) {
      showToast("info", "Dữ liệu chưa có thay đổi so với phiên bản hiện tại.");
      return;
    }
    setSaving(true);
    setValidationErrors([]);
    try {
      if (formLevel === "phong" && phongDraft) {
        const res = await indexingApi.updatePhong(
          phongDraft.phongCode,
          phongDraft,
          phongDraft.rowVersion,
          userId
        );
        const nextPhong = { ...phongDraft, rowVersion: res.row_version };
        setPhongDraft(nextPhong);
        setWorkspace((prev) => (prev ? { ...prev, phong: nextPhong } : prev));
        showToast("ok", `Đã lưu Phông ${phongDraft.phongCode} (v${res.row_version}).`);
      } else if (formLevel === "hoso" && hosoDraft) {
        const res = await indexingApi.updateHoSo(
          hosoDraft.hosoCode,
          hosoDraft,
          hosoDraft.rowVersion,
          userId
        );
        const nextHoSo = { ...hosoDraft, rowVersion: res.row_version };
        setHosoDraft(nextHoSo);
        setWorkspace((prev) => (prev ? { ...prev, hoSo: nextHoSo } : prev));
        showToast("ok", `Đã lưu Hồ sơ ${hosoDraft.hosoCode} (v${res.row_version}).`);
      } else if (formLevel === "vanban" && vanBanDraft) {
        await saveLocalDraft(`vb:${vanBanDraft.documentId}`, vanBanDraft);
        const res = await indexingApi.updateVanBan(
          vanBanDraft.documentId,
          vanBanDraft,
          vanBanDraft.rowVersion,
          userId
        );
        const updatedDoc = {
          ...vanBanDraft,
          rowVersion: res.row_version,
          workflowState:
            vanBanDraft.workflowState === "READY_FOR_INDEXING"
              ? "IN_PROGRESS"
              : vanBanDraft.workflowState,
        };
        setVanBanDraft(updatedDoc);
        setWorkspace((prev) =>
          prev
            ? {
                ...prev,
                vanBans: prev.vanBans.map((v) =>
                  v.documentId === updatedDoc.documentId ? updatedDoc : v
                ),
              }
            : prev
        );
        await clearLocalDraft(`vb:${vanBanDraft.documentId}`);
        showToast("ok", `Đã lưu & đồng bộ Văn bản ${vanBanDraft.docCode} (v${res.row_version}).`);
      }
    } catch (err) {
      if (err instanceof IndexingApiError) {
        setValidationErrors(err.errors);
        showToast(
          "err",
          err.status === 409
            ? "HTTP 409 Xung đột phiên bản — bản ghi đã được sửa bởi người khác."
            : err.message
        );
      } else {
        showToast("err", `Lỗi lưu: ${err instanceof Error ? err.message : String(err)}`);
      }
    } finally {
      setSaving(false);
    }
  }, [workspace, isCurrentLevelDirty, formLevel, phongDraft, hosoDraft, vanBanDraft, userId, showToast]);

  const handleSubmitQc = useCallback(async () => {
    if (!workspace || !vanBanDraft) return;
    if (vanBanDraft.lowConfidenceFlag) {
      setFormLevel("vanban");
      setSplitWarningPulse(true);
      window.setTimeout(() => setSplitWarningPulse(false), 1800);
      setValidationErrors([
        "Văn bản đang có cảnh báo tách bộ (<95%). Hãy kiểm tra hình PDF và bấm 'Xác nhận tách bộ OK' (hoặc Gộp / Tách lại văn bản) trước khi gửi QC.",
      ]);
      showToast(
        "err",
        "Chưa xác nhận tách bộ (<95%). Vui lòng bấm 'Xác nhận tách bộ OK' hoặc sửa tách bộ trước khi gửi QC."
      );
      return;
    }
    setSaving(true);
    setValidationErrors([]);
    const submittedDocId = vanBanDraft.documentId;
    const submittedDocCode = vanBanDraft.docCode;
    const currentHosoCode = workspace.hoSo.hosoCode;
    try {
      let nextRowVer = vanBanDraft.rowVersion;
      if (isVanBanDirty) {
        const saveRes = await indexingApi.updateVanBan(
          submittedDocId,
          vanBanDraft,
          vanBanDraft.rowVersion,
          userId
        );
        nextRowVer = saveRes.row_version;
      }
      await indexingApi.submitQc(submittedDocId, userId);
      await clearLocalDraft(`vb:${submittedDocId}`);

      const updatedDoc: VanBanMetadata = {
        ...vanBanDraft,
        rowVersion: nextRowVer + 1,
        workflowState: "PENDING_QC",
      };
      const nextVanBans = workspace.vanBans.map((v) =>
        v.documentId === submittedDocId ? updatedDoc : v
      );
      const submittedIdx = workspace.vanBans.findIndex((v) => v.documentId === submittedDocId);
      const remainingAfter = nextVanBans
        .slice(submittedIdx + 1)
        .filter(isDocPendingIndexing);
      const remainingAll = nextVanBans.filter(isDocPendingIndexing);
      const nextDoc = remainingAfter[0] || remainingAll[0] || null;

      if (nextDoc) {
        setWorkspace((prev) => (prev ? { ...prev, vanBans: nextVanBans } : prev));
        setActiveDocId(nextDoc.documentId);
        navigatePortal(
          `/indexing/${encodeURIComponent(currentHosoCode)}?doc=${encodeURIComponent(nextDoc.documentId)}`,
          true
        );
        const local = await loadLocalDraft<VanBanMetadata>(`vb:${nextDoc.documentId}`);
        setVanBanDraft(
          local ? { ...nextDoc, ...local.payload, rowVersion: nextDoc.rowVersion } : nextDoc
        );
        showToast(
          "ok",
          `Đã gửi ${submittedDocCode} sang QC — Tự động chuyển sang văn bản tiếp theo: ${nextDoc.docCode}`
        );
      } else {
        // Last document in this Hồ sơ: release lock and auto-load the next Hồ sơ in queue
        try {
          await indexingApi.releaseLock(currentHosoCode, userId);
        } catch {
          // Ignore release lock errors
        }
        const latestQueue = await indexingApi.listQueue("ALL").catch(() => []);
        const nextHoSo = latestQueue.find(
          (item) =>
            item.hosoCode !== currentHosoCode &&
            item.totalDocs > item.pendingQcDocs &&
            (!item.activeLock || item.activeLock.lockedBy === userId)
        );
        if (nextHoSo) {
          showToast(
            "ok",
            `Hoàn tất hồ sơ ${currentHosoCode}! Tự động chuyển sang hồ sơ tiếp theo: ${nextHoSo.hosoCode}`
          );
          await openHoSo(nextHoSo.hosoCode);
        } else {
          hydratedRouteRef.current = null;
          setWorkspace(null);
          setActiveDocId(null);
          setVanBanDraft(null);
          setOcrDetail(null);
          navigatePortal("/indexing");
          void refreshQueue();
          showToast(
            "ok",
            `Hoàn tất hồ sơ ${currentHosoCode}! Đã hết hồ sơ chờ biên mục trong hàng đợi.`
          );
        }
      }
    } catch (err) {
      if (err instanceof IndexingApiError) {
        setValidationErrors(err.errors);
        showToast("err", err.message);
      } else {
        showToast("err", `Gửi QC thất bại: ${err instanceof Error ? err.message : String(err)}`);
      }
    } finally {
      setSaving(false);
    }
  }, [workspace, vanBanDraft, userId, showToast, openHoSo, refreshQueue]);

  const handleRenumber = async () => {
    if (!workspace) return;
    try {
      const ids = workspace.vanBans.map((v) => v.documentId);
      await indexingApi.renumberHoSo(workspace.hoSo.hosoCode, ids, userId);
      const refreshed = await indexingApi.getWorkspace(workspace.hoSo.hosoCode);
      setWorkspace(refreshed);
      const cur = refreshed.vanBans.find((v) => v.documentId === activeDocId);
      if (cur) setVanBanDraft(cur);
      showToast("ok", `Đã đánh lại số thứ tự & mã [Mahoso].[Sothutu_7_so] cho ${ids.length} văn bản.`);
    } catch (err) {
      showToast("err", `Đánh lại số thất bại: ${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const previousDocInHoSo = useMemo(() => {
    if (!workspace || !activeDocId) return null;
    const idx = workspace.vanBans.findIndex((v) => v.documentId === activeDocId);
    return idx > 0 ? workspace.vanBans[idx - 1] : null;
  }, [workspace, activeDocId]);

  const isLockedForSplitEdit = (state?: string) =>
    state === "APPROVED_QC" || state === "SIGNED" || state === "PACKAGED";

  const canMergePrev =
    Boolean(vanBanDraft && previousDocInHoSo) &&
    !isLockedForSplitEdit(vanBanDraft?.workflowState) &&
    !isLockedForSplitEdit(previousDocInHoSo?.workflowState);

  const canEditSplit = Boolean(vanBanDraft) && !isLockedForSplitEdit(vanBanDraft?.workflowState);

  const handleConfirmSplit = async () => {
    if (!workspace || !vanBanDraft) return;
    setSplitBusy(true);
    setValidationErrors([]);
    try {
      const res = await indexingApi.confirmSplit(vanBanDraft.documentId, userId);
      const updatedDoc: VanBanMetadata = {
        ...vanBanDraft,
        lowConfidenceFlag: false,
        splitConfidence: res.split_confidence,
        rowVersion: res.row_version,
      };
      setVanBanDraft(updatedDoc);
      setWorkspace((prev) =>
        prev
          ? {
              ...prev,
              vanBans: prev.vanBans.map((v) =>
                v.documentId === updatedDoc.documentId
                  ? { ...v, lowConfidenceFlag: false, splitConfidence: res.split_confidence, rowVersion: res.row_version }
                  : v
              ),
            }
          : prev
      );
      showToast("ok", `Đã xác nhận tách bộ OK cho ${vanBanDraft.docCode}. Đã xóa cảnh báo <95%.`);
    } catch (err) {
      showToast("err", `Xác nhận tách bộ thất bại: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setSplitBusy(false);
    }
  };

  const handleMergePrev = async () => {
    if (!workspace || !vanBanDraft || !previousDocInHoSo) return;
    const ok = window.confirm(
      `Gộp toàn bộ trang của văn bản #${String(vanBanDraft.seqNo).padStart(3, "0")} (${vanBanDraft.docCode}, trang ${vanBanDraft.pageStart}–${vanBanDraft.pageEnd}) vào cuối văn bản liền trước #${String(previousDocInHoSo.seqNo).padStart(3, "0")} (${previousDocInHoSo.docCode}, trang ${previousDocInHoSo.pageStart}–${previousDocInHoSo.pageEnd})?\n\nVăn bản hiện tại sẽ bị xóa và toàn hồ sơ sẽ tự động đánh lại số thứ tự.`
    );
    if (!ok) return;

    setSplitBusy(true);
    setValidationErrors([]);
    const hosoCode = workspace.hoSo.hosoCode;
    const removedId = vanBanDraft.documentId;
    const targetId = previousDocInHoSo.documentId;
    try {
      const res = await indexingApi.mergeIntoPrevious(removedId, userId);
      await clearLocalDraft(`vb:${removedId}`);
      await clearLocalDraft(`vb:${targetId}`);
      const refreshed = await indexingApi.getWorkspace(hosoCode);
      setWorkspace(refreshed);
      const mergedTarget = refreshed.vanBans.find((v) => v.documentId === res.target_document_id) || refreshed.vanBans[0] || null;
      if (mergedTarget) {
        setActiveDocId(mergedTarget.documentId);
        setVanBanDraft(mergedTarget);
        navigatePortal(
          `/indexing/${encodeURIComponent(hosoCode)}?doc=${encodeURIComponent(mergedTarget.documentId)}`,
          true
        );
      }
      setPdfReloadNonce((n) => n + 1);
      showToast(
        "ok",
        `Đã gộp vào ${mergedTarget?.docCode || res.target_document_id} (tổng ${res.total_pages} trang, trang ${res.page_start}–${res.page_end}).`
      );
    } catch (err) {
      showToast("err", `Gộp văn bản thất bại: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setSplitBusy(false);
    }
  };

  const handleSplitAtPage = async () => {
    if (!workspace || !vanBanDraft) return;
    if (viewerNumPages < 2 || viewerPage < 2) {
      showToast("info", "Hãy cuộn khung PDF tới trang bắt đầu của văn bản mới (từ trang 2 trở đi) rồi bấm Tách.");
      return;
    }
    const ok = window.confirm(
      `Tách văn bản ${vanBanDraft.docCode} (${viewerNumPages} trang) thành 2 văn bản tại trang ${viewerPage}?\n\n• Văn bản 1 giữ trang 1–${viewerPage - 1}\n• Văn bản mới lấy trang ${viewerPage}–${viewerNumPages} (tự động trích xuất gợi ý OCR & đánh lại số thứ tự hồ sơ).`
    );
    if (!ok) return;

    setSplitBusy(true);
    setValidationErrors([]);
    const hosoCode = workspace.hoSo.hosoCode;
    const sourceId = vanBanDraft.documentId;
    try {
      const res = await indexingApi.splitAtPage(sourceId, viewerPage, userId);
      await clearLocalDraft(`vb:${sourceId}`);
      const refreshed = await indexingApi.getWorkspace(hosoCode);
      setWorkspace(refreshed);
      const updatedSource = refreshed.vanBans.find((v) => v.documentId === res.source_document_id) || null;
      const newDoc = refreshed.vanBans.find((v) => v.documentId === res.new_document_id) || null;
      const nextTarget = updatedSource || newDoc;
      if (nextTarget) {
        setActiveDocId(nextTarget.documentId);
        setVanBanDraft(nextTarget);
        navigatePortal(
          `/indexing/${encodeURIComponent(hosoCode)}?doc=${encodeURIComponent(nextTarget.documentId)}`,
          true
        );
      }
      setPdfReloadNonce((n) => n + 1);
      showToast(
        "ok",
        `Đã tách thành công: ${updatedSource?.docCode || sourceId} (${res.first_pages} trang) & văn bản mới ${newDoc?.docCode || res.new_document_id} (${res.second_pages} trang).`
      );
    } catch (err) {
      showToast("err", `Tách văn bản thất bại: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setSplitBusy(false);
    }
  };

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (!workspace) return;
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") {
        e.preventDefault();
        void handleSave();
      } else if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        void handleSubmitQc();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [workspace, handleSave, handleSubmitQc]);

  const OCR_KEY_BY_PROP: Record<string, string> = {
    loaiVanBan: "loai_van_ban",
    soKyHieu: "so_ky_hieu",
    ngayBanHanh: "ngay_ban_hanh",
    coQuanBanHanh: "co_quan_ban_hanh",
    trichYeu: "trich_yeu",
    nguoiKy: "nguoi_ky",
    chucVuNguoiKy: "chuc_vu_nguoi_ky",
    noiNhan: "noi_nhan",
    soTrang: "so_trang",
  };

  const handleFieldFocus = (
    fieldKey: string,
    isSystem: boolean,
    el: HTMLInputElement | HTMLTextAreaElement
  ) => {
    setActiveFieldKey(isSystem ? OCR_KEY_BY_PROP[fieldKey] || fieldKey : fieldKey);
    setActiveCustomKey(fieldKey);
    activeInputRef.current = el;
  };

  const savedFieldBoxes = useMemo(
    () => parseSavedFieldBoxes(vanBanDraft?.dynamicFields),
    [vanBanDraft?.dynamicFields]
  );

  const handleFillFromOcrClick = (text: string, appendShift: boolean, box: ClickedOcrBox) => {
    if (!vanBanDraft || formLevel !== "vanban") return;
    const targetKey = activeCustomKey || "trichYeu";
    const schemaDef = fieldSchemas.find((f) => f.level === "vanban" && f.fieldKey === targetKey);
    const isCustom = schemaDef ? !schemaDef.isSystem : !(targetKey in vanBanDraft);
    const canonicalBoxKey = isCustom ? targetKey : OCR_KEY_BY_PROP[targetKey] || targetKey;

    const insertAtCaret = (currentVal: string): string => {
      const inputEl = activeInputRef.current;
      const start = inputEl?.selectionStart ?? currentVal.length;
      const end = inputEl?.selectionEnd ?? currentVal.length;
      const before = currentVal.slice(0, start);
      const after = currentVal.slice(end);
      const needLeadSpace = before.length > 0 && !/\s$/.test(before);
      const needTrailSpace = after.length > 0 && !/^\s/.test(after);
      const inserted = `${needLeadSpace ? " " : ""}${text}${needTrailSpace ? " " : ""}`;
      const nextVal = `${before}${inserted}${after}`;
      const nextCaret = before.length + (needLeadSpace ? 1 : 0) + text.length;
      if (inputEl) {
        window.requestAnimationFrame(() => {
          inputEl.focus();
          inputEl.setSelectionRange(nextCaret, nextCaret);
        });
      }
      return nextVal;
    };

    // Persist the clicked OCR bounding box(es) in dynamicFields.__field_boxes__
    const curDyn = vanBanDraft.dynamicFields || {};
    const curBoxesMap = parseSavedFieldBoxes(curDyn);
    const newBoxEntry = {
      field_key: canonicalBoxKey,
      page: box.page,
      bbox_norm: box.bbox_norm,
      text,
      confidence: box.confidence,
    };
    const prevList = curBoxesMap[canonicalBoxKey] || [];
    const nextList = appendShift ? [...prevList, newBoxEntry] : [newBoxEntry];
    const nextBoxesJson = serializeSavedFieldBoxes({
      ...curBoxesMap,
      [canonicalBoxKey]: nextList,
    });

    if (isCustom) {
      const curVal = String(curDyn[targetKey] ?? "");
      const nextVal = appendShift ? insertAtCaret(curVal) : text;
      setVanBanDraft({
        ...vanBanDraft,
        dynamicFields: {
          ...curDyn,
          [targetKey]: nextVal,
          [FIELD_BOXES_DYNAMIC_KEY]: nextBoxesJson,
        },
      });
    } else {
      const prop = targetKey as keyof VanBanMetadata;
      const curVal = String(vanBanDraft[prop] ?? "");
      const nextVal = appendShift ? insertAtCaret(curVal) : text;
      setVanBanDraft({
        ...vanBanDraft,
        [prop]: nextVal,
        dynamicFields: {
          ...curDyn,
          [FIELD_BOXES_DYNAMIC_KEY]: nextBoxesJson,
        },
      });
    }

    setActiveFieldKey(canonicalBoxKey);
    const label = schemaDef?.label || targetKey;
    showToast(
      "info",
      `${appendShift ? "Đã chèn thêm (Shift+Click)" : "Đã điền OCR"} vào "${label}": ${text.slice(0, 60)}`
    );
  };

  const visibleFieldsByLevel = useMemo(() => {
    const pick = (lvl: FormLevel) =>
      fieldSchemas
        .filter((f) => f.level === lvl && f.isVisible)
        .sort((a, b) => a.sortOrder - b.sortOrder || a.fieldKey.localeCompare(b.fieldKey));
    return {
      vanban: pick("vanban"),
      hoso: pick("hoso"),
      phong: pick("phong"),
    };
  }, [fieldSchemas]);

  const renderDynamicFormFields = <T extends PhongMetadata | HoSoMetadata | VanBanMetadata>(
    level: FormLevel,
    draft: T,
    setDraft: (next: T) => void
  ) => {
    const fields = visibleFieldsByLevel[level];
    return (
      <div className="grid grid-cols-1 gap-3 @[480px]:grid-cols-2 @[820px]:grid-cols-3">
        {fields.map((f) => {
          const spanClass =
            f.colSpan === 2
              ? "col-span-1 @[480px]:col-span-2 @[820px]:col-span-3"
              : "col-span-1";
          const isReadOnly = f.fieldType === "readonly";
          const lookupItems = f.datalistCat ? workspace?.lookups?.[f.datalistCat] || [] : [];

          let rawVal: string = "";
          if (!f.isSystem) {
            rawVal = String(draft.dynamicFields?.[f.fieldKey] ?? "");
          } else if (level === "vanban" && f.fieldKey === "pageRange") {
            const vb = draft as VanBanMetadata;
            rawVal = `Trang ${vb.pageStart} – ${vb.pageEnd}`;
          } else {
            const v = (draft as unknown as Record<string, unknown>)[f.fieldKey];
            rawVal = v === null || v === undefined ? "" : String(v);
          }

          const handleChange = (val: string) => {
            if (isReadOnly) return;
            if (!f.isSystem) {
              setDraft({
                ...draft,
                dynamicFields: { ...(draft.dynamicFields || {}), [f.fieldKey]: val },
              });
              return;
            }
            if (f.fieldType === "number") {
              const parsed = val === "" ? null : Number(val);
              setDraft({ ...draft, [f.fieldKey]: Number.isNaN(parsed) ? 0 : parsed });
            } else if (f.fieldKey === "soTrang") {
              const sanitized = val.replace(/[^0-9-]/g, "").replace(/-{2,}/g, "-");
              setDraft({ ...draft, [f.fieldKey]: sanitized });
            } else {
              setDraft({ ...draft, [f.fieldKey]: val });
            }
          };

          const qcKey = level === "vanban" ? OCR_KEY_BY_PROP[f.fieldKey] || f.fieldKey : null;
          const fieldIssue =
            level === "vanban" && qcKey
              ? qcIssues.find((i) => i.fieldKey === qcKey || i.fieldKey === f.fieldKey) || null
              : null;

          const baseInputCls = `w-full rounded-xl border px-3 py-1.5 shadow-[0_2px_6px_-2px_rgba(22,48,92,0.06)] transition focus:outline-none ${
            isReadOnly
              ? "cursor-not-allowed border-[#c9d3e0] bg-[#e1e1e1] font-mono text-slate-600 shadow-none"
              : fieldIssue
                ? "border-rose-400 bg-rose-50/60 text-[#13223b] focus:border-rose-500 focus:ring-2 focus:ring-rose-500/15"
                : "border-[#cddcf0] bg-white/95 text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:ring-2 focus:ring-[#376fe4]/15"
          } ${f.fieldType === "date" || f.fieldKey === "soKyHieu" ? "font-mono" : ""}`;

          return (
            <div key={f.fieldKey} className={spanClass}>
              <label className="mb-1 flex items-center gap-1.5 text-slate-700">
                <span>
                  {f.label}
                  {f.isRequired && <span className="ml-0.5 text-rose-400">*</span>}
                </span>
                {!f.isSystem && (
                  <span className="rounded bg-amber-50 px-1.5 py-0.2 text-[9px] font-medium text-amber-700">
                    Tùy chỉnh
                  </span>
                )}
              </label>
              {f.fieldType === "textarea" ? (
                <textarea
                  rows={f.fieldKey === "coQuanBanHanh" ? 2 : 3}
                  readOnly={isReadOnly}
                  tabIndex={isReadOnly ? -1 : undefined}
                  placeholder={f.placeholder || undefined}
                  value={rawVal}
                  onFocus={(e) => {
                    if (level === "vanban" && !isReadOnly) {
                      handleFieldFocus(f.fieldKey, f.isSystem, e.currentTarget);
                    }
                  }}
                  onChange={(e) => handleChange(e.target.value)}
                  className={baseInputCls}
                />
              ) : f.fieldType === "date" ? (
                <DateMaskedInput
                  readOnly={isReadOnly}
                  placeholder={f.placeholder || "dd/MM/yyyy"}
                  value={rawVal}
                  onFocus={(e) => {
                    if (level === "vanban" && !isReadOnly) {
                      handleFieldFocus(f.fieldKey, f.isSystem, e.currentTarget);
                    }
                  }}
                  onChange={handleChange}
                  className={baseInputCls}
                />
              ) : f.fieldType === "text" && lookupItems.length > 0 ? (
                <GlassCombobox
                  readOnly={isReadOnly}
                  placeholder={f.placeholder || undefined}
                  value={rawVal}
                  options={lookupItems.map((opt) => ({ value: opt.code, label: opt.label }))}
                  onFocus={(e) => {
                    if (level === "vanban" && !isReadOnly) {
                      handleFieldFocus(f.fieldKey, f.isSystem, e.currentTarget);
                    }
                  }}
                  onChange={handleChange}
                  className={baseInputCls}
                />
              ) : (
                <input
                  type={f.fieldType === "number" ? "number" : "text"}
                  inputMode={f.fieldKey === "soTrang" ? "numeric" : undefined}
                  readOnly={isReadOnly}
                  tabIndex={isReadOnly ? -1 : undefined}
                  placeholder={f.fieldKey === "soTrang" ? f.placeholder || "VD: 1-5" : f.placeholder || undefined}
                  value={rawVal}
                  onFocus={(e) => {
                    if (level === "vanban" && !isReadOnly) {
                      handleFieldFocus(f.fieldKey, f.isSystem, e.currentTarget);
                    }
                  }}
                  onChange={(e) => handleChange(e.target.value)}
                  className={baseInputCls}
                />
              )}
              {fieldIssue && (
                <div className="mt-1 flex items-start gap-1.5 rounded-md border border-rose-200 bg-rose-50 px-2 py-1 text-[11px] text-rose-700">
                  <AlertTriangle className="mt-0.5 h-3 w-3 shrink-0 text-rose-500" />
                  <span>
                    <strong>QC ({fieldIssue.reviewerId}):</strong>{" "}
                    {fieldIssue.comment || "Trường bị đánh dấu Lỗi — vui lòng kiểm tra lại theo ảnh gốc."}
                  </span>
                </div>
              )}
            </div>
          );
        })}
      </div>
    );
  };

  const applyAllOcrSuggestions = () => {
    if (!vanBanDraft || !ocrDetail?.suggested_fields) return;
    const sf = ocrDetail.suggested_fields;
    setVanBanDraft({
      ...vanBanDraft,
      loaiVanBan: sf.loai_van_ban || vanBanDraft.loaiVanBan,
      soKyHieu: sf.so_ky_hieu || vanBanDraft.soKyHieu,
      ngayBanHanh: sf.ngay_ban_hanh || vanBanDraft.ngayBanHanh,
      coQuanBanHanh: sf.co_quan_ban_hanh || vanBanDraft.coQuanBanHanh,
      trichYeu: sf.trich_yeu || vanBanDraft.trichYeu,
      nguoiKy: sf.nguoi_ky || vanBanDraft.nguoiKy,
      chucVuNguoiKy: sf.chuc_vu_nguoi_ky || vanBanDraft.chucVuNguoiKy,
    });
    showToast("ok", "Đã áp dụng toàn bộ 7 trường gợi ý OCR từ MOD-02 (gồm Người ký & Chức vụ).");
  };

  if (!workspace) {
    return (
      <div className="min-h-0 flex-1 overflow-y-auto">
      <main className="mx-auto max-w-7xl space-y-4 px-4 py-5">
        {qcRejectionAlert && (
          <div className="flex items-center justify-between rounded-lg border border-amber-200 bg-amber-50 px-4 py-2.5 text-xs text-amber-800">
            <span>{qcRejectionAlert}</span>
            <button
              type="button"
              onClick={() => setQcRejectionAlert(null)}
              className="rounded px-2 py-0.5 text-amber-700 hover:bg-amber-500/20"
            >
              Đóng
            </button>
          </div>
        )}

        <FloatingToast toast={toast} onClose={() => setToast(null)} />

        <div className="flex flex-wrap items-center justify-between gap-3">
          <div>
            <h2 className="text-sm font-bold text-[#13223b]">
              MOD-04 — Hàng đợi Hồ sơ biên mục TT05 ({queue.length})
            </h2>
            <p className="text-xs text-[#5d728f]">
              Cây 3 cấp Phông (13) – Hồ sơ (18) – Văn bản (21) • Đối chiếu PDF/A & OCR Bbox 2 chiều
            </p>
          </div>
          <div className="flex items-center gap-2 text-xs">
            <label className="font-medium text-[#5a6f8c]">Biên mục viên:</label>
            <input
              type="text"
              value={userId}
              onChange={(e) => setUserId(e.target.value)}
              className="glass-subcard w-28 rounded-xl px-2.5 py-1.5 font-mono font-semibold text-[#2b5fd4] focus:border-[#376fe4] focus:outline-none"
            />
            <GlassSelect
              value={queueFilter}
              onChange={setQueueFilter}
              className="min-w-[172px] font-medium"
              options={[
                { value: "ALL", label: "Tất cả trạng thái" },
                { value: "READY_FOR_INDEXING", label: "READY_FOR_INDEXING" },
                { value: "IN_PROGRESS", label: "IN_PROGRESS" },
                { value: "PENDING_QC", label: "PENDING_QC" },
              ]}
            />
            {canEditSchema && (
              <button
                type="button"
                onClick={() => setShowSchemaAdmin(true)}
                className="inline-flex items-center gap-1.5 rounded-xl border border-[#f0c97d] bg-gradient-to-b from-[#fffbf0]/95 to-[#fef1d4]/90 px-3 py-1.5 font-semibold text-[#7c4b08] shadow-[0_6px_16px_-5px_rgba(176,110,12,0.22)] transition hover:border-[#e6b454]"
              >
                <SlidersHorizontal className="h-3.5 w-3.5" />
                Cấu hình trường (Admin)
              </button>
            )}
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
                <th className="px-4 py-3">Mã Phông / Hồ sơ</th>
                <th className="px-4 py-3">Đã biên mục / Tổng VB</th>
                <th className="px-4 py-3">Cảnh báo tách bộ</th>
                <th className="px-4 py-3">Trạng thái</th>
                <th className="px-4 py-3">Khóa Redis (10p)</th>
                <th className="px-4 py-3 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-[#e2ebf7]">
              {queue.map((item) => (
                <tr key={item.hosoCode} className="transition hover:bg-white/65">
                  <td className="px-4 py-3">
                    <div className="font-mono font-semibold text-[#2b5fd4]">{item.hosoCode}</div>
                    <div className="text-[11px] text-[#5a6f8c]">Phông: {item.phongCode}</div>
                  </td>
                  <td className="px-4 py-3">
                    {(() => {
                      const indexed = item.indexedDocs ?? item.pendingQcDocs;
                      const total = item.totalDocs || 0;
                      const pct = total > 0 ? Math.min(100, Math.round((indexed / total) * 100)) : 0;
                      return (
                        <div className="w-40">
                          <div className="flex items-center justify-between font-mono text-xs">
                            <span className="font-semibold text-[#13223b]">
                              {indexed}/{total} VB
                            </span>
                            <span className="text-[11px] text-[#5a6f8c]">{pct}%</span>
                          </div>
                          <div className="mt-1 h-1.5 w-full overflow-hidden rounded-full bg-[#dce7f6]">
                            <div
                              className={`h-full rounded-full transition-all ${
                                pct === 100
                                  ? "bg-gradient-to-r from-[#149a70] to-[#22c493]"
                                  : "bg-gradient-to-r from-[#2b5fd4] to-[#528cf8]"
                              }`}
                              style={{ width: `${pct}%` }}
                            />
                          </div>
                        </div>
                      );
                    })()}
                  </td>
                  <td className="px-4 py-3">
                    {item.lowConfidenceDocs > 0 ? (
                      <span className="inline-flex items-center gap-1 rounded-full border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] px-2.5 py-0.5 text-[11px] font-semibold text-[#a56108]">
                        <AlertTriangle className="h-3 w-3" />
                        {item.lowConfidenceDocs} VB &lt;95%
                      </span>
                    ) : (
                      <span className="text-[#788da8]">Không</span>
                    )}
                  </td>
                  <td className="px-4 py-3">
                    <span
                      className={`rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${
                        item.workflowState === "PENDING_QC"
                          ? "badge-mint"
                          : item.workflowState === "IN_PROGRESS"
                            ? "border border-[#c4d5fa] bg-[#edf3ff] text-[#2b5fd4]"
                            : "glass-chip"
                      }`}
                    >
                      {item.workflowState}
                    </span>
                  </td>
                  <td className="px-4 py-3">
                    {item.activeLock ? (
                      <span className="inline-flex items-center gap-1 rounded-full border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] px-2.5 py-0.5 font-mono text-[11px] font-semibold text-[#b82848]">
                        <Lock className="h-3 w-3" /> {item.activeLock.lockedBy}
                      </span>
                    ) : (
                      <span className="inline-flex items-center gap-1 text-[#5a6f8c]">
                        <Unlock className="h-3 w-3" /> Trống
                      </span>
                    )}
                  </td>
                  <td className="px-4 py-3 text-right">
                    <button
                      type="button"
                      onClick={() => void openHoSo(item.hosoCode)}
                      className="btn-brand-active rounded-xl px-3.5 py-1.5 font-semibold transition"
                    >
                      Mở biên mục
                    </button>
                  </td>
                </tr>
              ))}
              {queue.length === 0 && (
                <tr>
                  <td colSpan={6} className="py-12 text-center text-[#5a6f8c]">
                    Chưa có Hồ sơ nào hoàn tất OCR từ MOD-02/MOD-03. Hãy chạy 1 batch OCR trước rồi bấm Làm mới.
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
        {showSchemaAdmin && (
          <FieldSchemaAdminModal
            fields={fieldSchemas}
            actorId={userId}
            onClose={() => setShowSchemaAdmin(false)}
            onChanged={setFieldSchemas}
          />
        )}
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
            onClick={() => void closeWorkspace()}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-semibold transition"
          >
            <ArrowLeft className="h-3.5 w-3.5" /> Hàng đợi
          </button>
          <div>
            <div className="flex items-center gap-2 font-mono text-sm font-bold text-[#13223b]">
              {workspace.hoSo.hosoCode}
              <span className="badge-mint inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 text-[10px] font-semibold">
                <Lock className="h-3 w-3" />
                Locked: {userId}
              </span>
            </div>
            <div className="text-[11px] text-[#5d728f]">
              Phông: <strong className="text-[#364b68]">{workspace.phong.phongCode}</strong> • {workspace.vanBans.length} văn bản •{" "}
              <code className="font-semibold text-[#364b68]">Ctrl+S</code> Lưu nháp • <code className="font-semibold text-[#364b68]">Ctrl+Enter</code> Gửi QC
            </div>
          </div>
        </div>

        <div className="flex items-center gap-2">
          {canEditSchema && (
            <button
              type="button"
              onClick={() => setShowSchemaAdmin(true)}
              className="inline-flex items-center gap-1.5 rounded-xl border border-[#f0c97d] bg-gradient-to-b from-[#fffbf0]/95 to-[#fef1d4]/90 px-3 py-1.5 font-semibold text-[#7c4b08] shadow-[0_6px_16px_-5px_rgba(176,110,12,0.22)] transition hover:border-[#e6b454]"
              title="Admin: Ẩn/hiện trường TT05 hoặc thêm/sửa/xóa trường tùy chỉnh"
            >
              <SlidersHorizontal className="h-3.5 w-3.5" /> Cấu hình trường
            </button>
          )}
          <button
            type="button"
            onClick={() => void handleRenumber()}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-semibold transition"
          >
            <Hash className="h-3.5 w-3.5" /> Đánh lại số
          </button>
          {isCurrentLevelDirty && (
            <button
              type="button"
              disabled={saving}
              onClick={() => void handleSave()}
              className="btn-brand-active inline-flex items-center gap-1.5 rounded-xl px-3.5 py-1.5 font-semibold transition disabled:opacity-50"
            >
              <Save className="h-3.5 w-3.5" /> Lưu (Ctrl+S)
            </button>
          )}
          {formLevel === "vanban" && vanBanDraft && (
            <button
              type="button"
              disabled={saving}
              onClick={() => void handleSubmitQc()}
              className="inline-flex items-center gap-1.5 rounded-xl bg-gradient-to-r from-[#149a70] to-[#1ab385] px-3.5 py-1.5 font-semibold text-white shadow-[0_8px_18px_-4px_rgba(20,154,112,0.5)] transition hover:from-[#108460] hover:to-[#159f75] disabled:opacity-50"
            >
              <Send className="h-3.5 w-3.5" /> Gửi QC (Ctrl+Enter)
            </button>
          )}
        </div>
      </div>

      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      <div className="glass-surface mx-3 mb-3 flex min-h-0 flex-1 overflow-hidden rounded-2xl">
        <aside className="flex h-full w-48 shrink-0 flex-col overflow-hidden border-r border-[#d4e2f3] bg-white/60 xl:w-56">
          <div className="border-b border-[#d4e2f3] bg-white/55 p-2">
            <div className="glass-tabs-track grid grid-cols-2 gap-1 rounded-full p-0.5 text-[10px] font-semibold">
              <button
                type="button"
                onClick={() => setSidebarFilter("pending")}
                className={`rounded-full px-2 py-1 text-center transition ${
                  sidebarFilter === "pending"
                    ? "bg-white/95 text-[#2b5fd4] shadow-[0_3px_10px_-3px_rgba(37,88,196,0.28)]"
                    : "text-[#526785] hover:text-[#13223b]"
                }`}
              >
                Chờ BM ({workspace.vanBans.filter(isDocPendingIndexing).length})
              </button>
              <button
                type="button"
                onClick={() => setSidebarFilter("all")}
                className={`rounded-full px-2 py-1 text-center transition ${
                  sidebarFilter === "all"
                    ? "bg-white/95 text-[#2b5fd4] shadow-[0_3px_10px_-3px_rgba(37,88,196,0.28)]"
                    : "text-[#526785] hover:text-[#13223b]"
                }`}
              >
                Tất cả ({workspace.vanBans.length})
              </button>
            </div>
          </div>
          <div className="flex-1 space-y-1.5 overflow-y-auto p-2.5">
            {(sidebarFilter === "pending"
              ? workspace.vanBans.filter(isDocPendingIndexing)
              : workspace.vanBans
            ).map((doc) => {
              const isSelected = doc.documentId === activeDocId;
              const isSubmitted = SUBMITTED_STATES.has(doc.workflowState);
              return (
                <button
                  key={doc.documentId}
                  type="button"
                  onClick={() => void selectDocument(doc)}
                  className={`w-full rounded-xl border p-2.5 text-left text-xs transition ${
                    isSelected
                      ? "border-[#7ca7ee] bg-gradient-to-b from-[#edf4ff] to-[#dfecff] text-[#13223b] shadow-[0_6px_14px_-4px_rgba(37,88,196,0.28),inset_0_1px_0_rgba(255,255,255,0.95)]"
                      : isSubmitted
                        ? "border-[#d8e6f4] bg-white/55 text-[#5a6f8c] opacity-85 hover:bg-white/85"
                        : "glass-subcard text-[#364b68] hover:border-[#b5cde9] hover:bg-white/95"
                  }`}
                >
                  <div className="flex items-center justify-between gap-1">
                    <span className={`font-mono font-bold ${isSelected ? "text-[#2254c5]" : "text-[#172844]"}`}>
                      #{String(doc.seqNo).padStart(3, "0")}
                    </span>
                    {doc.workflowState === "APPROVED_QC" ? (
                      <CheckCircle2 className="h-3.5 w-3.5 text-emerald-500" />
                    ) : doc.workflowState === "REJECTED_FIELD_LEVEL" ? (
                      <AlertTriangle className="h-3.5 w-3.5 text-rose-500" />
                    ) : doc.workflowState === "PENDING_QC" ? (
                      <CheckCircle2 className="h-3.5 w-3.5 text-blue-600" />
                    ) : doc.lowConfidenceFlag ? (
                      <AlertTriangle className="h-3.5 w-3.5 text-amber-500" />
                    ) : (
                      <FileText className="h-3.5 w-3.5 text-[#7a90ae]" />
                    )}
                  </div>
                  <div className="mt-0.5 truncate text-[11px] font-medium text-[#2c3f5c]">
                    {doc.soKyHieu || doc.loaiVanBan || doc.docCode}
                  </div>
                  <div className="mt-0.5 text-[10px] text-[#5e7390]">
                    Trang {doc.pageStart}–{doc.pageEnd} • {doc.workflowState}
                  </div>
                  {doc.rescanReviewRequired && (
                    <div className="mt-1 inline-flex items-center gap-1 rounded-full border border-sky-300 bg-sky-50 px-1.5 py-0.5 text-[9px] font-semibold text-sky-700">
                      <RefreshCw className="h-2.5 w-2.5" /> Ảnh mới • Kiểm tra lại BM
                    </div>
                  )}
                </button>
              );
            })}
          </div>
        </aside>

        <div ref={splitRef} className="flex min-h-0 min-w-0 flex-1 overflow-hidden">
          <section
            style={{ width: `${pdfSplitPct}%`, maxWidth: "calc(100% - 468px)" }}
            className="h-full min-h-0 min-w-[340px] shrink-0 overflow-hidden"
          >
            {activeDocId ? (
              <PdfBboxViewer
                pdfUrl={indexingApi.getPdfUrl(activeDocId, pdfReloadNonce)}
                ocrDetail={ocrDetail}
                customFieldBoxes={savedFieldBoxes}
                activeFieldKey={activeFieldKey}
                storageUserKey={userId}
                onSelectOcrText={handleFillFromOcrClick}
                onPageChange={handleViewerPageChange}
              />
            ) : (
              <div className="flex h-full items-center justify-center text-sm text-[#5d728f]">
                Chọn một văn bản để xem PDF/A-2b
              </div>
            )}
          </section>

          <div
            role="separator"
            aria-orientation="vertical"
            aria-label="Kéo để thay đổi kích thước khung PDF và khung nhập liệu"
            onMouseDown={startResize}
            onDoubleClick={resetSplit}
            title="Kéo trái/phải để thay đổi kích thước (Double-click đặt lại 50/50)"
            className={`group flex w-2 shrink-0 cursor-col-resize items-center justify-center border-x border-[#d4e2f3] transition-colors ${
              isResizing ? "bg-[#376fe4]/25" : "bg-[#edf4fc]/90 hover:bg-[#d5e5f9]"
            }`}
          >
            <div
              className={`h-12 w-0.5 rounded-full transition-colors ${
                isResizing ? "bg-[#2b5fd4]" : "bg-[#9ab3d4] group-hover:bg-[#2b5fd4]"
              }`}
            />
          </div>

          <section className="@container flex h-full min-h-0 min-w-[460px] flex-1 flex-col overflow-hidden bg-white/45">
          <div className="flex items-center overflow-x-auto border-b border-[#d4e2f3] bg-white/65 px-3 py-2 backdrop-blur-md">
            <SlidingPillTabs
              activeKey={formLevel}
              onChange={(key) => setFormLevel(key)}
              nowrap
              compact
              items={[
                { key: "vanban", label: `Cấp 3: Văn bản (${visibleFieldsByLevel.vanban.length})` },
                { key: "hoso", label: `Cấp 2: Hồ sơ (${visibleFieldsByLevel.hoso.length})` },
                { key: "phong", label: `Cấp 1: Phông (${visibleFieldsByLevel.phong.length})` },
              ]}
            />
          </div>

          <div className="flex-1 space-y-3 overflow-y-auto p-4 text-xs">
            {validationErrors.length > 0 && (
              <div className="rounded-xl border border-rose-200 bg-rose-50/95 p-3 text-rose-800 shadow-sm">
                <div className="font-semibold">Lỗi kiểm tra hợp lệ (TT05):</div>
                <ul className="mt-1 list-disc pl-4">
                  {validationErrors.map((e, i) => (
                    <li key={i}>{e}</li>
                  ))}
                </ul>
              </div>
            )}

            {formLevel === "vanban" && vanBanDraft && (
              <div className="space-y-3">
                {vanBanDraft.rescanReviewRequired && (
                  <div className="rounded-xl border border-[#84bcf7] bg-gradient-to-br from-[#eff7ff]/95 via-[#e6f2ff]/95 to-[#dcecff]/90 p-3.5 text-[#154580] shadow-[0_10px_24px_-8px_rgba(37,99,235,0.22)]">
                    <div className="flex items-start gap-2.5">
                      <RefreshCw className="mt-0.5 h-4 w-4 shrink-0 text-[#2563eb]" />
                      <div className="min-w-0 flex-1">
                        <div className="font-bold text-[#12396b]">
                          Yêu cầu kiểm tra lại Biên mục (Ảnh vừa được cập nhật từ trạm Scan)
                        </div>
                        <p className="mt-0.5 text-[11px] leading-relaxed text-[#25528a]">
                          {vanBanDraft.rescanReviewNote ||
                            "Văn bản này có trang vừa được quét lại hoặc bổ sung. Dữ liệu biên mục bạn đã nhập trước đó vẫn được giữ nguyên — vui lòng đối chiếu lại PDF bên trái và nhấn Gửi QC sau khi kiểm tra."}
                        </p>
                      </div>
                    </div>
                  </div>
                )}
                {vanBanDraft.lowConfidenceFlag && (
                  <div
                    className={`rounded-xl border border-[#efc36f] bg-gradient-to-br from-[#fffaf0]/95 via-[#fff6e0]/95 to-[#fef0cf]/90 p-3.5 text-[#8a4f06] shadow-[0_10px_24px_-8px_rgba(217,138,18,0.32)] transition ${
                      splitWarningPulse ? "ring-2 ring-amber-500 ring-offset-1" : ""
                    }`}
                  >
                    <div className="flex items-start gap-2">
                      <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-[#c77709]" />
                      <div className="min-w-0 flex-1">
                        <div className="font-bold text-[#784304]">
                          Cảnh báo tách bộ tự động ({Math.round((vanBanDraft.splitConfidence || 0) * 100)}% &lt; 95%)
                        </div>
                        <p className="mt-0.5 text-[11px] leading-relaxed text-[#8f5810]">
                          Vui lòng đối chiếu PDF bên trái và xác nhận ranh giới văn bản đã đúng, hoặc gộp/tách lại trước khi gửi QC.
                        </p>
                        <div className="mt-2.5 flex flex-wrap items-center gap-2">
                          <button
                            type="button"
                            disabled={splitBusy}
                            onClick={() => void handleConfirmSplit()}
                            className="inline-flex items-center gap-1.5 rounded-xl bg-gradient-to-br from-[#149a70] to-[#1ab385] px-3 py-1.5 text-[11px] font-semibold text-white shadow-[0_6px_14px_-4px_rgba(20,154,112,0.5)] transition hover:brightness-105 disabled:opacity-50"
                          >
                            <Check className="h-3.5 w-3.5" /> Xác nhận tách bộ OK
                          </button>
                          {canMergePrev && previousDocInHoSo && (
                            <button
                              type="button"
                              disabled={splitBusy}
                              onClick={() => void handleMergePrev()}
                              className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 text-[11px] font-semibold text-[#1c2b45] transition disabled:opacity-50"
                              title={`Gộp toàn bộ trang vào cuối văn bản #${String(previousDocInHoSo.seqNo).padStart(3, "0")} (${previousDocInHoSo.docCode})`}
                            >
                              <GitMerge className="h-3.5 w-3.5 text-[#2b5fd4]" /> Gộp vào VB trước (#
                              {String(previousDocInHoSo.seqNo).padStart(3, "0")})
                            </button>
                          )}
                          {canEditSplit && viewerNumPages >= 2 && (
                            <button
                              type="button"
                              disabled={splitBusy || viewerPage < 2}
                              onClick={() => void handleSplitAtPage()}
                              className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 text-[11px] font-semibold text-[#1c2b45] transition disabled:opacity-50"
                              title={
                                viewerPage < 2
                                  ? "Cuộn khung PDF xuống trang >= 2 để chọn điểm tách văn bản mới"
                                  : `Tách từ trang ${viewerPage}/${viewerNumPages} thành văn bản mới`
                              }
                            >
                              <Scissors className="h-3.5 w-3.5 text-[#c77709]" />
                              {viewerPage >= 2
                                ? `Tách VB mới từ trang ${viewerPage}`
                                : `Tách VB (cuộn tới trang ≥ 2)`}
                            </button>
                          )}
                        </div>
                      </div>
                    </div>
                  </div>
                )}

                <div className="glass-subcard flex flex-wrap items-center justify-between gap-2 rounded-xl px-3.5 py-2.5">
                  <div>
                    <div className="font-mono font-bold text-[#2b5fd4]">{vanBanDraft.docCode}</div>
                    <div className="text-[11px] text-[#5d728f]">
                      Trạng thái: <strong className="text-[#1c2b45]">{vanBanDraft.workflowState}</strong> • v{vanBanDraft.rowVersion}
                    </div>
                  </div>
                  <div className="flex flex-wrap items-center gap-1.5">
                    {!vanBanDraft.lowConfidenceFlag && canMergePrev && previousDocInHoSo && (
                      <button
                        type="button"
                        disabled={splitBusy}
                        onClick={() => void handleMergePrev()}
                        className="btn-glass inline-flex items-center gap-1 rounded-xl px-2.5 py-1.5 text-[11px] font-semibold transition disabled:opacity-50"
                        title={`Gộp vào cuối VB trước (#${String(previousDocInHoSo.seqNo).padStart(3, "0")})`}
                      >
                        <GitMerge className="h-3.5 w-3.5 text-[#2b5fd4]" /> Gộp VB trước
                      </button>
                    )}
                    {!vanBanDraft.lowConfidenceFlag && canEditSplit && viewerNumPages >= 2 && (
                      <button
                        type="button"
                        disabled={splitBusy || viewerPage < 2}
                        onClick={() => void handleSplitAtPage()}
                        className="btn-glass inline-flex items-center gap-1 rounded-xl px-2.5 py-1.5 text-[11px] font-semibold transition disabled:opacity-50"
                        title={
                          viewerPage < 2
                            ? "Cuộn khung PDF xuống trang >= 2 để tách thành văn bản mới"
                            : `Tách từ trang ${viewerPage}/${viewerNumPages} thành văn bản mới`
                        }
                      >
                        <Scissors className="h-3.5 w-3.5 text-[#c77709]" />
                        {viewerPage >= 2 ? `Tách từ tr.${viewerPage}` : "Tách VB (tr.≥2)"}
                      </button>
                    )}
                    {ocrDetail && (
                      <button
                        type="button"
                        onClick={applyAllOcrSuggestions}
                        className="inline-flex items-center gap-1 rounded-xl border border-[#f0c97d] bg-gradient-to-b from-[#fffbf0]/95 to-[#fef1d4]/90 px-3 py-1.5 text-[11px] font-semibold text-[#7c4b08] shadow-[0_4px_12px_-4px_rgba(176,110,12,0.22)] transition hover:border-[#e6b454]"
                      >
                        <Sparkles className="h-3.5 w-3.5" /> Điền gợi ý OCR
                      </button>
                    )}
                  </div>
                </div>

                {renderDynamicFormFields("vanban", vanBanDraft, setVanBanDraft)}
              </div>
            )}

            {formLevel === "hoso" && hosoDraft && renderDynamicFormFields("hoso", hosoDraft, setHosoDraft)}

            {formLevel === "phong" && phongDraft && renderDynamicFormFields("phong", phongDraft, setPhongDraft)}
          </div>
        </section>
        </div>
      </div>

      {showSchemaAdmin && (
        <FieldSchemaAdminModal
          fields={fieldSchemas}
          actorId={userId}
          onClose={() => setShowSchemaAdmin(false)}
          onChanged={setFieldSchemas}
        />
      )}
    </div>
  );
}

