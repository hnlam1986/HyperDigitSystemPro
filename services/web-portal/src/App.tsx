import { useCallback, useEffect, useState } from "react";
import {
  Activity,
  AlertOctagon,
  Archive,
  CheckCircle2,
  FileSignature,
  FileText,
  FolderOpen,
  Inbox,
  KeyRound,
  Layers,
  LogOut,
  RefreshCw,
  RotateCcw,
  Server,
  Settings,
  ShieldCheck,
  User,
  UserCog,
  XCircle,
} from "lucide-react";
import {
  authApi,
  clearAuthToken,
  getAuthToken,
  hasPermission,
  type AuthUserRecord,
} from "./api/authApi";
import { indexingApi } from "./api/indexingApi";
import { opsApi } from "./api/opsApi";
import { BrandLogo } from "./components/BrandLogo";
import { FloatingToast } from "./components/FloatingToast";
import { GlassSelect } from "./components/GlassSelect";
import { LoginScreen } from "./components/LoginScreen";
import { PipelineStepper } from "./components/PipelineStepper";
import { ShiftChecklistPanel } from "./components/ShiftChecklistPanel";
import { SlidingPillTabs } from "./components/SlidingPillTabs";
import { WorkerConfigDrawer } from "./components/WorkerConfigDrawer";
import { useOpsSignalR } from "./hooks/useOpsSignalR";
import { AdminRbacModule } from "./modules/AdminRbacModule";
import { BatchManagementModule } from "./modules/BatchManagementModule";
import { IndexingModule } from "./modules/IndexingModule";
import { PackagingModule } from "./modules/PackagingModule";
import { QcModule } from "./modules/QcModule";
import { SigningModule } from "./modules/SigningModule";
import {
  navigatePortal,
  parsePortalRoute,
  type ActiveModule,
  type OpsTab,
  type PortalRoute,
} from "./utils/router";
import { getJobStageStyle } from "./utils/jobStageDisplay";
import type {
  DlqMessagePreview,
  JobProgressEvent,
  LiveOpsEvent,
  OcrJobRecord,
  PipelineStageSummary,
  PipelineSummaryResponse,
  QueueDepthSummary,
  WorkerHeartbeat,
} from "./types/ops";

type ActiveTab = OpsTab;

const EMPTY_PIPELINE: PipelineStageSummary = {
  queuedJobs: 0,
  processingJobs: 0,
  completedJobs: 0,
  cancelRequestedJobs: 0,
  cancelledJobs: 0,
  failedJobs: 0,
  totalPages: 0,
  processedPages: 0,
  totalDocuments: 0,
  lowConfidenceDocuments: 0,
};

const EMPTY_QUEUES: QueueDepthSummary = {
  high: 0,
  normal: 0,
  low: 0,
  dlq: 0,
  results: 0,
};

function getJobDisplayStatus(job: OcrJobRecord) {
  return getJobStageStyle(job.status, job.currentStage);
}

export default function App() {
  const [authUser, setAuthUser] = useState<AuthUserRecord | null>(null);
  const [authChecking, setAuthChecking] = useState(true);
  const [showChangePwd, setShowChangePwd] = useState(false);
  const [curPwd, setCurPwd] = useState("");
  const [nextPwd, setNextPwd] = useState("");
  const [pwdMsg, setPwdMsg] = useState<string | null>(null);

  const [route, setRoute] = useState<PortalRoute>(() =>
    parsePortalRoute(window.location.pathname, window.location.search)
  );
  const activeModule: ActiveModule = route.module;
  const activeTab: ActiveTab = route.opsTab;

  useEffect(() => {
    const token = getAuthToken();
    if (!token) {
      setAuthChecking(false);
      return;
    }
    authApi
      .me()
      .then((u) => setAuthUser(u))
      .catch(() => {
        clearAuthToken();
        setAuthUser(null);
      })
      .finally(() => setAuthChecking(false));
  }, []);

  const canAccessModule = useCallback(
    (mod: ActiveModule, user: AuthUserRecord | null): boolean => {
      if (!user) return false;
      switch (mod) {
        case "ops":
          return hasPermission(user, "ops.view");
        case "batches":
          return (
            hasPermission(user, "ops.view") ||
            hasPermission(user, "ops.manage") ||
            hasPermission(user, "admin.users")
          );
        case "indexing":
          return hasPermission(user, "indexing.work");
        case "qc":
          return hasPermission(user, "qc.review");
        case "signing":
          return hasPermission(user, "signing.execute");
        case "packaging":
          return hasPermission(user, "packaging.manage");
        case "admin":
          return hasPermission(user, "admin.users") || hasPermission(user, "admin.roles");
      }
    },
    []
  );

  // Redirect user to their first permitted module if current route is forbidden
  useEffect(() => {
    if (!authUser) return;
    if (!canAccessModule(activeModule, authUser)) {
      const order: ActiveModule[] = ["ops", "batches", "indexing", "qc", "signing", "packaging", "admin"];
      const firstAllowed = order.find((m) => canAccessModule(m, authUser));
      if (firstAllowed) {
        navigatePortal(firstAllowed === "ops" ? "/ops" : `/${firstAllowed}`, true);
      }
    }
  }, [authUser, activeModule, canAccessModule]);

  const handleLogout = () => {
    clearAuthToken();
    setAuthUser(null);
  };

  const handleChangePassword = async (e: React.FormEvent) => {
    e.preventDefault();
    setPwdMsg(null);
    try {
      await authApi.changePassword(curPwd, nextPwd);
      setCurPwd("");
      setNextPwd("");
      setPwdMsg("Đã đổi mật khẩu thành công!");
      window.setTimeout(() => {
        setShowChangePwd(false);
        setPwdMsg(null);
      }, 1200);
    } catch (err) {
      setPwdMsg(err instanceof Error ? err.message : "Đổi mật khẩu thất bại.");
    }
  };

  useEffect(() => {
    const syncRoute = () => {
      setRoute(parsePortalRoute(window.location.pathname, window.location.search));
    };
    window.addEventListener("popstate", syncRoute);
    window.addEventListener("portal:navigate", syncRoute);
    if (window.location.pathname === "/") {
      navigatePortal("/ops", true);
    }
    return () => {
      window.removeEventListener("popstate", syncRoute);
      window.removeEventListener("portal:navigate", syncRoute);
    };
  }, []);

  const goModule = (mod: ActiveModule) => {
    navigatePortal(mod === "ops" ? `/ops/${activeTab}` : `/${mod}`);
  };

  const goOpsTab = (tab: ActiveTab) => {
    navigatePortal(`/ops/${tab}`);
  };
  const [pipeline, setPipeline] = useState<PipelineStageSummary>(EMPTY_PIPELINE);
  const [queues, setQueues] = useState<QueueDepthSummary>(EMPTY_QUEUES);
  const [workers, setWorkers] = useState<WorkerHeartbeat[]>([]);
  const [jobs, setJobs] = useState<OcrJobRecord[]>([]);
  const [jobStatusFilter, setJobStatusFilter] = useState<string>("ALL");
  const [dlqItems, setDlqItems] = useState<DlqMessagePreview[]>([]);
  const [retryTier, setRetryTier] = useState<string>("normal");
  const [events, setEvents] = useState<LiveOpsEvent[]>([]);
  const [editingWorker, setEditingWorker] = useState<WorkerHeartbeat | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [, setLastUpdated] = useState<string>("-");
  const [clockTime, setClockTime] = useState<string>(() =>
    new Date().toLocaleTimeString("vi-VN", { hour12: false })
  );
  const [pendingIndexingCount, setPendingIndexingCount] = useState(0);
  const [pendingQcCount, setPendingQcCount] = useState(0);
  const [pendingSignCount, setPendingSignCount] = useState(0);
  const [signedCount, setSignedCount] = useState(0);
  const [batchesLiveTick, setBatchesLiveTick] = useState(0);
  const [latestJobProgress, setLatestJobProgress] = useState<JobProgressEvent | null>(null);

  // Smooth 1-second live system clock in header
  useEffect(() => {
    const timer = window.setInterval(() => {
      setClockTime(new Date().toLocaleTimeString("vi-VN", { hour12: false }));
    }, 1000);
    return () => window.clearInterval(timer);
  }, []);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
    window.setTimeout(() => {
      setToast((cur) => (cur === msg ? null : cur));
    }, 5000);
  }, []);

  const refreshAll = useCallback(async () => {
    setLoading(true);
    try {
      const [summary, health, jobList, dlq, hosoQueue, qcPending, signQueue] = await Promise.all([
        opsApi.getPipelineSummary(),
        opsApi.getWorkersHealth(),
        opsApi.listJobs(jobStatusFilter, 60),
        opsApi.peekDlq(30),
        indexingApi.listQueue("ALL").catch(() => []),
        indexingApi.listQcQueue("PENDING_QC").catch(() => []),
        indexingApi.listSigningQueue("ALL").catch(() => []),
      ]);
      setPipeline(summary.pipeline);
      setQueues(summary.queues);
      setWorkers(health.workers);
      setJobs(jobList);
      setDlqItems(dlq.items);
      const qcPendingNum = Array.isArray(qcPending) ? qcPending.length : 0;
      setPendingQcCount(qcPendingNum);
      let pendingSign = 0;
      let doneSign = 0;
      if (Array.isArray(signQueue)) {
        pendingSign = signQueue.filter(
          (x) => (x.workflowState || x.workflowstate) === "APPROVED_QC"
        ).length;
        doneSign = signQueue.filter(
          (x) => (x.workflowState || x.workflowstate) === "SIGNED"
        ).length;
      }
      setPendingSignCount(pendingSign);
      setSignedCount(doneSign);
      const totalDocs =
        Array.isArray(hosoQueue) && hosoQueue.length > 0
          ? hosoQueue.reduce((acc, h) => acc + (h.totalDocs || 0), 0)
          : summary.pipeline.totalDocuments;
      setPendingIndexingCount(Math.max(0, totalDocs - qcPendingNum - pendingSign - doneSign));
      setLastUpdated(new Date().toLocaleTimeString("vi-VN"));
    } catch (err) {
      showToast(
        `Không thể kết nối MOD-03 API: ${err instanceof Error ? err.message : String(err)}`
      );
    } finally {
      setLoading(false);
    }
  }, [jobStatusFilter, showToast]);

  useEffect(() => {
    if (!authUser || activeModule !== "ops") return;
    void refreshAll();
    const timer = window.setInterval(() => {
      void refreshAll();
    }, 10_000);
    return () => window.clearInterval(timer);
  }, [authUser, activeModule, refreshAll]);

  const handleStageMetrics = useCallback((payload: PipelineSummaryResponse) => {
    if (payload.pipeline) setPipeline(payload.pipeline);
    if (payload.queues) setQueues(payload.queues);
    if (Array.isArray(payload.workers)) setWorkers(payload.workers);
    setBatchesLiveTick((n) => n + 1);
    setLastUpdated(new Date().toLocaleTimeString("vi-VN"));
  }, []);

  const handleJobProgress = useCallback((evt: JobProgressEvent) => {
    setJobs((prev) => {
      const idx = prev.findIndex((j) => j.jobId === evt.job_id);
      if (idx === -1) {
        void opsApi.listJobs(jobStatusFilter, 60).then(setJobs).catch(() => undefined);
        return prev;
      }
      const next = [...prev];
      const cur = next[idx];
      if (cur.status === "COMPLETED" || cur.status === "FAILED" || cur.status === "CANCELLED") {
        return prev;
      }
      next[idx] = {
        ...cur,
        status: cur.status === "CANCEL_REQUESTED" ? "CANCEL_REQUESTED" : "PROCESSING",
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
    setLatestJobProgress(evt);
    setBatchesLiveTick((n) => n + 1);
    setLastUpdated(new Date().toLocaleTimeString("vi-VN"));
  }, [jobStatusFilter]);

  const handleJobUpdated = useCallback(() => {
    void opsApi.listJobs(jobStatusFilter, 60).then(setJobs).catch(() => undefined);
    void opsApi.peekDlq(30).then((r) => setDlqItems(r.items)).catch(() => undefined);
    setBatchesLiveTick((n) => n + 1);
  }, [jobStatusFilter]);

  const handleLiveEvent = useCallback((evt: LiveOpsEvent) => {
    setEvents((prev) => [evt, ...prev].slice(0, 50));
  }, []);

  const signalRState = useOpsSignalR({
    onStageMetrics: handleStageMetrics,
    onJobProgress: handleJobProgress,
    onJobUpdated: handleJobUpdated,
    onEvent: handleLiveEvent,
  });

  const handleCancelJob = async (jobId: string) => {
    if (!window.confirm(`Xác nhận gửi cờ CANCEL_JOB cho ${jobId}?`)) return;
    try {
      await opsApi.cancelJob(jobId, "Cancelled from MOD-08 Ops Dashboard");
      showToast(`Đã gửi lệnh CANCEL_JOB cho ${jobId}.`);
      await refreshAll();
    } catch (err) {
      showToast(`Hủy job thất bại: ${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const handleRetryDlq = async () => {
    try {
      const res = await opsApi.retryDlq(Math.max(1, dlqItems.length || 10), retryTier);
      showToast(`Đã đẩy lại ${res.replayed} job từ DLQ vào queue "${res.target_priority_tier}".`);
      await refreshAll();
    } catch (err) {
      showToast(`Retry DLQ thất bại: ${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const totalQueued = queues.high + queues.normal + queues.low;

  if (authChecking) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-gradient-to-br from-[#eef3f9] via-[#f2f5fa] to-[#e9eff6] text-sm text-slate-500">
        Đang kiểm tra phiên đăng nhập...
      </div>
    );
  }

  if (!authUser) {
    return <LoginScreen onLoggedIn={(u) => setAuthUser(u)} />;
  }

  const primaryWorker = workers[0] || null;
  const detModel = primaryWorker?.runtime_metrics.onnx_models_loaded?.[0] || "ppocrv6_medium_det_onnx";
  const recModel = primaryWorker?.runtime_metrics.onnx_models_loaded?.[1] || "viesvtr_v7";

  const isFullViewportWorkspace = activeModule === "indexing" || activeModule === "qc";

  return (
    <div
      className={`${
        isFullViewportWorkspace
          ? "flex h-screen flex-col overflow-hidden"
          : "min-h-screen"
      } app-canvas text-[#1c2b45]`}
    >
      {/* Floating Unified Top Bar — fixed max-w-7xl width across all tabs */}
      <div className="mx-auto w-full max-w-7xl shrink-0 px-4 pt-3">
        <header className="glass-surface rounded-2xl px-5 py-3">
          <div className="flex flex-wrap items-center justify-between gap-3">
            {/* Left: Brand + Inline Navigation */}
            <div className="flex items-center gap-3.5">
              <BrandLogo size="md" />
              <div className="space-y-1.5">
                <div className="flex flex-wrap items-center gap-2">
                  <h1 className="text-base font-bold tracking-tight text-[#13223b]">
                    HyperDigitSystemPro
                  </h1>
                  <span className="glass-chip rounded-full px-2.5 py-0.5 text-[11px] font-semibold text-[#4e6380]">
                    TT05/2025/TT-BNV
                  </span>
                </div>

                <nav aria-label="Điều hướng phân hệ">
                  <SlidingPillTabs
                    variant="brand"
                    activeKey={activeModule}
                    onChange={(mod) => goModule(mod)}
                    items={(
                      [
                        { key: "ops" as ActiveModule, label: "Ops", icon: <Activity className="h-3.5 w-3.5" /> },
                        { key: "batches" as ActiveModule, label: "Batch Scan", icon: <Layers className="h-3.5 w-3.5" /> },
                        { key: "indexing" as ActiveModule, label: "Biên mục", icon: <FolderOpen className="h-3.5 w-3.5" /> },
                        { key: "qc" as ActiveModule, label: "KCS / QC", icon: <ShieldCheck className="h-3.5 w-3.5" /> },
                        { key: "signing" as ActiveModule, label: "Ký số", icon: <FileSignature className="h-3.5 w-3.5" /> },
                        { key: "packaging" as ActiveModule, label: "Đóng gói", icon: <Archive className="h-3.5 w-3.5" /> },
                        { key: "admin" as ActiveModule, label: "Quản trị", icon: <UserCog className="h-3.5 w-3.5" /> },
                      ]
                    ).filter((m) => canAccessModule(m.key, authUser))}
                  />
                </nav>
              </div>
            </div>

            {/* Right: SignalR Pill + Clock + Actions + User */}
            <div className="flex flex-wrap items-center gap-2.5">
              <span
                className={`inline-flex items-center gap-1.5 rounded-full px-3 py-1 text-xs font-semibold ${
                  signalRState === "CONNECTED"
                    ? "badge-mint"
                    : signalRState === "RECONNECTING"
                      ? "border border-amber-200 bg-amber-50/90 text-amber-700"
                      : "border border-rose-200 bg-rose-50/90 text-rose-700"
                }`}
              >
                <span
                  className={`h-2 w-2 rounded-full ${
                    signalRState === "CONNECTED"
                      ? "bg-[#1fa77c]"
                      : signalRState === "RECONNECTING"
                        ? "animate-pulse bg-amber-500"
                        : "bg-rose-500"
                  }`}
                />
                {signalRState}
              </span>

              <span className="font-mono text-sm font-bold tabular-nums text-[#172844]">
                {clockTime}
              </span>

              {activeModule === "ops" && (
                <button
                  type="button"
                  onClick={() => void refreshAll()}
                  disabled={loading}
                  title="Làm mới dữ liệu"
                  className="btn-glass rounded-xl p-2 transition disabled:opacity-50"
                >
                  <RefreshCw className={`h-4 w-4 ${loading ? "animate-spin" : ""}`} />
                </button>
              )}

              <button
                type="button"
                onClick={() => setShowChangePwd(true)}
                title="Đổi mật khẩu"
                className="btn-glass rounded-xl p-2 transition"
              >
                <KeyRound className="h-4 w-4" />
              </button>

              <div className="glass-subcard flex items-center gap-2 rounded-xl px-3 py-1.5">
                <User className="h-4 w-4 text-[#587091]" />
                <div className="leading-tight">
                  <div className="text-xs font-bold text-[#14233c]">{authUser.username}</div>
                  <div className="font-mono text-[10px] text-[#5c718f]">({authUser.roleCode})</div>
                </div>
              </div>

              <button
                type="button"
                onClick={handleLogout}
                title="Đăng xuất"
                className="btn-glass rounded-xl p-2 transition hover:!border-rose-200 hover:!bg-rose-50/90 hover:!text-rose-600"
              >
                <LogOut className="h-4 w-4" />
              </button>
            </div>
          </div>
        </header>
      </div>

      {showChangePwd && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/40 p-4 backdrop-blur-xs">
          <form
            onSubmit={(e) => void handleChangePassword(e)}
            className="w-full max-w-sm space-y-3 rounded-2xl border border-slate-200 bg-white p-5 text-xs shadow-2xl"
          >
            <h3 className="text-sm font-bold text-slate-900">Đổi mật khẩu ({authUser.username})</h3>
            {pwdMsg && (
              <div className="rounded-xl border border-blue-200 bg-blue-50 px-3 py-2 text-blue-700">
                {pwdMsg}
              </div>
            )}
            <input
              type="password"
              required
              value={curPwd}
              onChange={(e) => setCurPwd(e.target.value)}
              placeholder="Mật khẩu hiện tại"
              className="w-full rounded-xl border border-slate-200 bg-slate-50 px-3 py-2 text-slate-900 focus:border-blue-500 focus:bg-white focus:outline-none"
            />
            <input
              type="password"
              required
              minLength={6}
              value={nextPwd}
              onChange={(e) => setNextPwd(e.target.value)}
              placeholder="Mật khẩu mới (>= 6 ký tự)"
              className="w-full rounded-xl border border-slate-200 bg-slate-50 px-3 py-2 text-slate-900 focus:border-blue-500 focus:bg-white focus:outline-none"
            />
            <div className="flex justify-end gap-2 pt-1">
              <button
                type="button"
                onClick={() => {
                  setShowChangePwd(false);
                  setPwdMsg(null);
                }}
                className="rounded-xl border border-slate-200 bg-slate-100 px-3 py-1.5 font-medium text-slate-700 hover:bg-slate-200"
              >
                Đóng
              </button>
              <button
                type="submit"
                className="rounded-xl bg-blue-600 px-3.5 py-1.5 font-semibold text-white hover:bg-blue-700"
              >
                Lưu mật khẩu
              </button>
            </div>
          </form>
        </div>
      )}

      {activeModule === "batches" && canAccessModule("batches", authUser) && (
        <BatchManagementModule
          currentUser={authUser}
          liveTick={batchesLiveTick}
          latestJobProgress={latestJobProgress}
        />
      )}
      {activeModule === "indexing" && canAccessModule("indexing", authUser) && (
        <IndexingModule
          initialHosoCode={route.hosoCode}
          initialDocId={route.docId}
          currentUser={authUser}
        />
      )}
      {activeModule === "qc" && canAccessModule("qc", authUser) && (
        <QcModule initialDocId={route.docId} currentUser={authUser} />
      )}
      {activeModule === "signing" && canAccessModule("signing", authUser) && <SigningModule />}
      {activeModule === "packaging" && canAccessModule("packaging", authUser) && <PackagingModule />}
      {activeModule === "admin" && canAccessModule("admin", authUser) && (
        <AdminRbacModule currentUser={authUser} />
      )}

      {activeModule === "ops" && canAccessModule("ops", authUser) && (
      <main className="mx-auto max-w-7xl space-y-5 px-4 py-5">
        <FloatingToast
          toast={toast ? { kind: "info", text: toast } : null}
          onClose={() => setToast(null)}
        />

        {/* KPI Cards */}
        <section className="grid grid-cols-2 gap-4 lg:grid-cols-4">
          <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
            <div className="min-w-0">
              <div className="text-xs font-semibold text-[#3f5370]">Jobs Hoàn Thành / Lỗi</div>
              <div className="mt-1.5 flex items-baseline gap-1.5">
                <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                  {pipeline.completedJobs}
                </span>
                <span className="text-sm font-semibold text-[#c54c5c]">
                  / {pipeline.failedJobs} lỗi
                </span>
              </div>
              <div className="mt-1.5 text-xs text-[#5d728f]">
                Đang chạy: {pipeline.processingJobs} • Chờ: {pipeline.queuedJobs}
              </div>
            </div>
            <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-emerald-200/90 bg-gradient-to-br from-emerald-50 to-teal-100/90 text-emerald-600 shadow-[0_6px_14px_-4px_rgba(16,185,129,0.3)]">
              <CheckCircle2 className="h-5 w-5" />
            </span>
          </div>

          <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
            <div className="min-w-0">
              <div className="text-xs font-semibold text-[#3f5370]">Trang OCR & Văn Bản PDF/A</div>
              <div className="mt-1.5 flex items-baseline gap-1.5">
                <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                  {pipeline.processedPages}
                </span>
                <span className="text-sm font-medium text-[#5d728f]">trang</span>
              </div>
              <div className="mt-1.5 text-xs text-[#5d728f]">
                {pipeline.totalDocuments} văn bản • {pipeline.lowConfidenceDocuments} tách bộ &lt;95%
              </div>
            </div>
            <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-blue-200/90 bg-gradient-to-br from-sky-50 to-blue-100/90 text-blue-600 shadow-[0_6px_14px_-4px_rgba(59,130,246,0.3)]">
              <FileText className="h-5 w-5" />
            </span>
          </div>

          <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
            <div className="min-w-0">
              <div className="text-xs font-semibold text-[#3f5370]">Cụm Worker OCR</div>
              <div className="mt-1.5 flex items-baseline gap-1.5">
                <span className="text-3xl font-bold leading-none tracking-tight text-[#179470]">
                  {workers.length}
                </span>
                <span className="text-sm font-semibold text-[#179470]">online</span>
              </div>
              <div className="mt-1.5 text-xs text-[#5d728f]">
                Tổng CPU cấp phép:{" "}
                {workers.reduce((acc, w) => acc + w.capabilities.max_cpu_cores, 0)} cores
              </div>
            </div>
            <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border border-indigo-200/90 bg-gradient-to-br from-indigo-50 to-violet-100/90 text-indigo-600 shadow-[0_6px_14px_-4px_rgba(99,102,241,0.3)]">
              <Server className="h-5 w-5" />
            </span>
          </div>

          <div className="glass-surface flex items-start justify-between gap-3 rounded-2xl px-5 py-4">
            <div className="min-w-0">
              <div className="text-xs font-semibold text-[#3f5370]">Hàng Đợi RabbitMQ & DLQ</div>
              <div className="mt-1.5 flex items-baseline gap-1.5">
                <span className="text-3xl font-bold leading-none tracking-tight text-[#13223b]">
                  {totalQueued}
                </span>
                <span className="text-sm font-semibold text-[#c54c5c]">
                  • DLQ: {queues.dlq}
                </span>
              </div>
              <div className="mt-1.5 text-xs text-[#5d728f]">
                High: {queues.high} • Normal: {queues.normal} • Low: {queues.low}
              </div>
            </div>
            <span
              className={`flex h-10 w-10 shrink-0 items-center justify-center rounded-xl border ${
                queues.dlq > 0
                  ? "border-rose-200/90 bg-gradient-to-br from-rose-50 to-pink-100/90 text-rose-600 shadow-[0_6px_14px_-4px_rgba(244,63,94,0.3)]"
                  : "border-amber-200/90 bg-gradient-to-br from-amber-50 to-orange-100/90 text-amber-600 shadow-[0_6px_14px_-4px_rgba(245,158,11,0.3)]"
              }`}
            >
              {queues.dlq > 0 ? (
                <AlertOctagon className="h-5 w-5" />
              ) : (
                <Inbox className="h-5 w-5" />
              )}
            </span>
          </div>
        </section>

        {/* 8-Stage Stepper */}
        <PipelineStepper
          pipeline={pipeline}
          queues={queues}
          activeWorkers={workers.length}
          pendingIndexingCount={pendingIndexingCount}
          pendingQcCount={pendingQcCount}
          pendingSignCount={pendingSignCount}
          signedCount={signedCount}
        />

        {/* Pill Navigation Tabs — gliding pointer-tracking active pill */}
        <div>
          <SlidingPillTabs
            activeKey={activeTab}
            onChange={(key) => goOpsTab(key)}
            items={[
              { key: "workers", label: `Workers OCR (${workers.length})` },
              { key: "jobs", label: `Danh sách Jobs (${jobs.length})` },
              { key: "dlq", label: `DLQ & Cảnh báo (${dlqItems.length})` },
              { key: "checklist", label: "Checklist Giám sát 3 Ca" },
            ]}
          />
        </div>

        {/* TAB 1: Workers + Cấu hình & Model */}
        {activeTab === "workers" && (
          <section className="grid gap-4 lg:grid-cols-12">
            <div className="space-y-4 lg:col-span-8">
              {workers.length === 0 ? (
                <div className="glass-surface rounded-2xl p-8 text-center text-sm text-[#5b708d]">
                  Chưa phát hiện Worker MOD-02 nào gửi heartbeat trong 30 giây gần nhất.
                </div>
              ) : (
                workers.map((w) => {
                  const cpuPct = Math.min(100, Math.max(0, w.runtime_metrics.cpu_percent));
                  const ramPct =
                    w.capabilities.ram_safe_limit_gb > 0
                      ? Math.min(
                          100,
                          Math.round(
                            (w.runtime_metrics.ram_used_gb / w.capabilities.ram_safe_limit_gb) * 100
                          )
                        )
                      : 0;
                  const nvmePct = Math.min(100, Math.round((w.capabilities.nvme_free_gb / 500) * 100));

                  return (
                    <div
                      key={w.node_id}
                      className="glass-surface rounded-2xl p-5"
                    >
                      <div className="flex items-start justify-between gap-2">
                        <div>
                          <div className="flex items-center gap-2.5">
                            <span className="text-base font-bold text-[#13223b]">
                              {w.node_id}
                            </span>
                            <span
                              className={`rounded-full px-2.5 py-0.5 text-[11px] font-bold ${
                                w.status === "ONLINE"
                                  ? "badge-mint"
                                  : "border border-amber-200 bg-amber-50/90 text-amber-700"
                              }`}
                            >
                              {w.status}
                            </span>
                          </div>
                          <div className="mt-0.5 text-xs text-[#5d728f]">
                            Container: <span className="font-mono">{w.hostname || "-"}</span> • Tốc độ:{" "}
                            <strong className="text-[#1f3252]">
                              {w.runtime_metrics.pages_per_min.toFixed(1)} tr/phút
                            </strong>
                          </div>
                        </div>

                        <button
                          type="button"
                          onClick={() => setEditingWorker(w)}
                          className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3.5 py-1.5 text-xs font-semibold transition"
                        >
                          <Settings className="h-3.5 w-3.5 text-[#546c8c]" />
                          Phân tải
                        </button>
                      </div>

                      {/* 3-Column Metrics with Progress Bars */}
                      <div className="glass-subcard mt-4 grid gap-4 rounded-xl p-3.5 sm:grid-cols-3">
                        <div>
                          <div className="flex items-center justify-between text-xs">
                            <span className="font-medium text-[#5d728f]">CPU</span>
                            <span className="font-bold text-[#172844]">
                              {cpuPct.toFixed(1)}% ({w.active_config.cpu_cores_affinity} cores)
                            </span>
                          </div>
                          <div className="mt-2 h-1.5 w-full overflow-hidden rounded-full bg-[#dbe7f6]">
                            <div
                              className="h-full rounded-full bg-gradient-to-r from-[#2c62d6] to-[#599bf6] transition-all"
                              style={{ width: `${Math.max(4, cpuPct)}%` }}
                            />
                          </div>
                        </div>

                        <div>
                          <div className="flex items-center justify-between text-xs">
                            <span className="font-medium text-[#5d728f]">RAM</span>
                            <span className="font-bold text-[#172844]">
                              {w.runtime_metrics.ram_used_gb.toFixed(1)} /{" "}
                              {w.capabilities.ram_safe_limit_gb.toFixed(1)} GB
                            </span>
                          </div>
                          <div className="mt-2 h-1.5 w-full overflow-hidden rounded-full bg-[#dbe7f6]">
                            <div
                              className="h-full rounded-full bg-gradient-to-r from-[#2c62d6] to-[#599bf6] transition-all"
                              style={{ width: `${Math.max(4, ramPct)}%` }}
                            />
                          </div>
                        </div>

                        <div>
                          <div className="flex items-center justify-between text-xs">
                            <span className="font-medium text-[#5d728f]">NVMe trống</span>
                            <span className="font-bold text-[#172844]">
                              {w.capabilities.nvme_free_gb.toFixed(1)} GB
                            </span>
                          </div>
                          <div className="mt-2 h-1.5 w-full overflow-hidden rounded-full bg-[#dbe7f6]">
                            <div
                              className="h-full rounded-full bg-gradient-to-r from-[#1f9e7a] to-[#46c9a2] transition-all"
                              style={{ width: `${Math.max(8, nvmePct)}%` }}
                            />
                          </div>
                        </div>
                      </div>

                      {/* Telemetry Pills */}
                      <div className="mt-3.5 flex flex-wrap items-center gap-1.5 text-[11px]">
                        <span className="glass-chip rounded-full px-3 py-1 font-medium">
                          {w.active_config.max_processes} proc • prefetch {w.active_config.queue_prefetch}
                        </span>
                        <span
                          className={`rounded-full px-3 py-1 font-medium ${
                            w.runtime_metrics.verapdf_available
                              ? "badge-mint"
                              : "border border-rose-200 bg-rose-50/90 text-rose-700"
                          }`}
                        >
                          veraPDF: {w.runtime_metrics.verapdf_available ? "OK" : "MISSING"}
                        </span>
                        <span className="glass-chip rounded-full px-3 py-1 font-mono">
                          CPU Temp:{" "}
                          {w.runtime_metrics.cpu_temp_c != null
                            ? `${w.runtime_metrics.cpu_temp_c.toFixed(0)}°C`
                            : "N/A"}
                        </span>
                        {w.capabilities.gpu_available && (
                          <span className="glass-chip rounded-full px-3 py-1 font-mono">
                            GPU: {w.runtime_metrics.gpu_util_percent ?? 0}% •{" "}
                            {w.runtime_metrics.gpu_temp_c != null
                              ? `${w.runtime_metrics.gpu_temp_c}°C`
                              : "N/A"}{" "}
                            • {w.runtime_metrics.gpu_vram_used_mb ?? 0}/
                            {w.capabilities.gpu_vram_total_mb ?? 0}MB
                          </span>
                        )}
                        {w.runtime_metrics.onnx_models_loaded.map((m) => (
                          <span
                            key={m}
                            className="glass-chip rounded-full px-3 py-1 font-mono"
                          >
                            {m}
                          </span>
                        ))}
                      </div>
                    </div>
                  );
                })
              )}
            </div>

            {/* Right Summary Card: Cấu hình & Model */}
            <div className="lg:col-span-4">
              <div className="glass-surface rounded-2xl p-5">
                <div className="flex items-center justify-between">
                  <h3 className="text-base font-bold text-[#13223b]">Cấu hình & Model</h3>
                  <span
                    className={`inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-[10px] font-bold tracking-wider ${
                      primaryWorker
                        ? "badge-mint"
                        : "glass-chip text-[#5b708d]"
                    }`}
                  >
                    {primaryWorker && (
                      <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-[#1fa77c]" />
                    )}
                    {primaryWorker ? "ACTIVE" : "IDLE"}
                  </span>
                </div>

                <div className="mt-4 divide-y divide-[#dce7f5]/80 text-xs">
                  <div className="flex items-center justify-between py-2.5">
                    <span className="text-[#5d728f]">Model OCR</span>
                    <span className="font-mono font-semibold text-[#13223b]">{detModel}</span>
                  </div>
                  <div className="flex items-center justify-between py-2.5">
                    <span className="text-[#5d728f]">Text Recog</span>
                    <span className="font-mono font-semibold text-[#13223b]">{recModel}</span>
                  </div>
                  <div className="flex items-center justify-between py-2.5">
                    <span className="text-[#5d728f]">Container</span>
                    <span className="font-semibold text-[#13223b]">
                      {primaryWorker?.capabilities.cgroup_v2_detected ? "cgroup v2" : "Docker"}
                    </span>
                  </div>
                  <div className="flex items-center justify-between py-2.5">
                    <span className="text-[#5d728f]">Environment</span>
                    <span className="font-semibold text-[#13223b]">
                      {primaryWorker?.node_id || "Staging-01"}
                    </span>
                  </div>
                </div>
              </div>
            </div>
          </section>
        )}

        {/* TAB 2: Jobs */}
        {activeTab === "jobs" && (
          <section className="glass-surface rounded-2xl p-5">
            <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
              <h3 className="text-sm font-bold text-[#13223b]">
                Lịch sử & Trạng thái Job OCR (PostgreSQL)
              </h3>
              <GlassSelect
                value={jobStatusFilter}
                onChange={setJobStatusFilter}
                className="min-w-[172px] rounded-full font-medium"
                options={[
                  { value: "ALL", label: "Tất cả trạng thái" },
                  { value: "QUEUED", label: "QUEUED" },
                  { value: "PROCESSING", label: "PROCESSING" },
                  { value: "COMPLETED", label: "COMPLETED" },
                  { value: "FAILED", label: "FAILED" },
                  { value: "CANCEL_REQUESTED", label: "CANCEL_REQUESTED" },
                  { value: "CANCELLED", label: "CANCELLED" },
                ]}
              />
            </div>

            <div className="overflow-x-auto">
              <table className="w-full text-left text-xs">
                <thead className="border-b border-[#d6e3f2] text-[#5a6f8c]">
                  <tr>
                    <th className="py-2.5 pr-3">Job ID</th>
                    <th className="py-2.5 pr-3">Batch / Hồ sơ</th>
                    <th className="py-2.5 pr-3">Trạng thái</th>
                    <th className="py-2.5 pr-3">Node</th>
                    <th className="py-2.5 pr-3">Trang</th>
                    <th className="py-2.5 pr-3">Thời gian</th>
                    <th className="py-2.5 text-right">Thao tác</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#e2ebf7]">
                  {jobs.map((j) => (
                    <tr key={j.jobId} className="transition hover:bg-white/65">
                      <td className="py-2.5 pr-3 font-mono font-semibold text-blue-600">{j.jobId}</td>
                      <td className="py-2.5 pr-3">
                        <div className="font-semibold text-slate-900">{j.batchId}</div>
                        <div className="text-[11px] text-slate-500">
                          {j.phongCode} / {j.hosoCode}
                        </div>
                      </td>
                      <td className="py-2.5 pr-3">
                        {(() => {
                          const badge = getJobDisplayStatus(j);
                          const stTotal = j.stageTotal ?? 0;
                          const stDone = j.stageDone ?? 0;
                          const stPct =
                            stTotal > 0 ? Math.min(100, Math.round((stDone / stTotal) * 100)) : 0;
                          const stUnit = j.stageUnit || "trang";
                          return (
                            <div>
                              <span
                                className={`inline-flex items-center gap-1.5 whitespace-nowrap rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${badge.badgeClass}`}
                              >
                                {badge.dotClass && (
                                  <span
                                    className={`h-1.5 w-1.5 animate-pulse rounded-full ${badge.dotClass}`}
                                  />
                                )}
                                {badge.label}
                                {j.status === "PROCESSING" && stTotal > 0 && (
                                  <span className="font-mono text-[10px] opacity-90">
                                    ({stDone}/{stTotal} {stUnit} • {stPct}%)
                                  </span>
                                )}
                              </span>
                              {j.status === "PROCESSING" && stTotal > 0 && (
                                <div className="mt-1.5 h-1.5 w-40 overflow-hidden rounded-full bg-[#dce7f6]">
                                  <div
                                    className={`h-full rounded-full transition-all duration-300 ${badge.dotClass || "bg-blue-500"}`}
                                    style={{ width: `${stPct}%` }}
                                  />
                                </div>
                              )}
                            </div>
                          );
                        })()}
                        {j.errorCode && (
                          <div className="mt-0.5 font-mono text-[10px] text-rose-600">
                            {j.errorCode}
                          </div>
                        )}
                      </td>
                      <td className="py-2.5 pr-3 font-mono text-slate-600">
                        {j.nodeId || "-"}
                      </td>
                      <td className="py-2.5 pr-3">
                        <div className="flex items-center gap-2">
                          <span className="font-mono font-semibold text-slate-800">
                            {j.processedPages}/{j.totalPages}
                          </span>
                          {j.status === "PROCESSING" && j.totalPages > 0 && (
                            <span className="text-[11px] font-semibold text-blue-600">
                              ({Math.min(100, Math.round((j.processedPages / j.totalPages) * 100))}%)
                            </span>
                          )}
                        </div>
                        {j.status === "PROCESSING" && j.totalPages > 0 && (
                          <div className="mt-1 h-1.5 w-28 overflow-hidden rounded-full bg-slate-200">
                            <div
                              className="h-full rounded-full bg-blue-500 transition-all duration-300"
                              style={{
                                width: `${Math.min(100, Math.round((j.processedPages / j.totalPages) * 100))}%`,
                              }}
                            />
                          </div>
                        )}
                      </td>
                      <td className="py-2.5 pr-3 text-slate-500">
                        {j.elapsedMs > 0 ? `${(j.elapsedMs / 1000).toFixed(1)}s` : "-"}
                      </td>
                      <td className="py-2.5 text-right">
                        {(j.status === "QUEUED" || j.status === "PROCESSING") && (
                          <button
                            type="button"
                            onClick={() => void handleCancelJob(j.jobId)}
                            className="inline-flex items-center gap-1 rounded-lg border border-rose-200 bg-rose-50 px-2.5 py-1 text-[11px] font-semibold text-rose-600 hover:bg-rose-100"
                          >
                            <XCircle className="h-3.5 w-3.5" />
                            Hủy Job
                          </button>
                        )}
                      </td>
                    </tr>
                  ))}
                  {jobs.length === 0 && (
                    <tr>
                      <td colSpan={7} className="py-8 text-center text-slate-500">
                        Không có job nào khớp bộ lọc.
                      </td>
                    </tr>
                  )}
                </tbody>
              </table>
            </div>
          </section>
        )}

        {/* TAB 3: DLQ & Live Alerts */}
        {activeTab === "dlq" && (
          <section className="grid gap-4 lg:grid-cols-5">
            <div className="glass-surface rounded-2xl p-5 lg:col-span-3">
              <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
                <h3 className="text-sm font-bold text-slate-900">
                  Hàng đợi lỗi Dead-Letter Queue (<code>ocr.queue.dlq</code>)
                </h3>
                <div className="flex items-center gap-2">
                  <GlassSelect
                    value={retryTier}
                    onChange={setRetryTier}
                    className="min-w-[136px] font-medium"
                    options={[
                      { value: "high", label: "Queue: high" },
                      { value: "normal", label: "Queue: normal" },
                      { value: "low", label: "Queue: low" },
                    ]}
                  />
                  <button
                    type="button"
                    onClick={() => void handleRetryDlq()}
                    disabled={dlqItems.length === 0}
                    className="inline-flex items-center gap-1.5 rounded-xl bg-amber-500 px-3 py-1.5 text-xs font-semibold text-white hover:bg-amber-600 disabled:opacity-45"
                  >
                    <RotateCcw className="h-3.5 w-3.5" />
                    Retry tất cả DLQ ({dlqItems.length})
                  </button>
                </div>
              </div>

              {dlqItems.length === 0 ? (
                <div className="rounded-xl border border-emerald-200 bg-emerald-50 p-6 text-center text-xs font-medium text-emerald-700">
                  Hàng đợi DLQ đang sạch (0 job lỗi).
                </div>
              ) : (
                <div className="space-y-2.5">
                  {dlqItems.map((item, idx) => (
                    <div
                      key={`${item.job_id}-${idx}`}
                      className="rounded-xl border border-rose-200 bg-rose-50/70 p-3 text-xs"
                    >
                      <div className="flex items-center justify-between">
                        <span className="font-mono font-bold text-rose-700">
                          {item.error_code || "ERR_UNKNOWN"}
                        </span>
                        <span className="font-mono text-slate-500">
                          {item.job_id} • {item.failed_node_id}
                        </span>
                      </div>
                      <div className="mt-1 text-slate-800">{item.error_message}</div>
                      <div className="mt-1 text-[11px] text-slate-500">
                        Batch: {item.batch_id}
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>

            <div className="glass-surface rounded-2xl p-5 lg:col-span-2">
              <h3 className="mb-3 text-sm font-bold text-slate-900">
                Sự kiện & Cảnh báo trực tiếp
              </h3>
              {events.length === 0 ? (
                <p className="text-xs text-slate-500">
                  Chưa có sự kiện mới trong phiên hiện tại.
                </p>
              ) : (
                <div className="max-h-96 space-y-2 overflow-y-auto">
                  {events.map((ev) => (
                    <div
                      key={ev.id}
                      className="rounded-xl border border-slate-200 bg-slate-50/80 p-2.5 text-xs"
                    >
                      <div className="flex items-center justify-between">
                        <span
                          className={`font-semibold ${
                            ev.severity === "error"
                              ? "text-rose-600"
                              : ev.severity === "warn"
                                ? "text-amber-600"
                                : ev.severity === "success"
                                  ? "text-emerald-600"
                                  : "text-blue-600"
                          }`}
                        >
                          {ev.title}
                        </span>
                        <span className="font-mono text-[10px] text-slate-400">
                          {new Date(ev.timestamp).toLocaleTimeString("vi-VN")}
                        </span>
                      </div>
                      <div className="mt-1 text-slate-600">{ev.detail}</div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          </section>
        )}

        {/* TAB 4: Shift Checklist */}
        {activeTab === "checklist" && <ShiftChecklistPanel />}
      </main>
      )}

      {/* Worker Hot-Reload Config Drawer */}
      <WorkerConfigDrawer
        worker={editingWorker}
        onClose={() => setEditingWorker(null)}
        onSaved={(nodeId, warnings) => {
          const warnText = warnings.length > 0 ? ` (Cảnh báo: ${warnings.join("; ")})` : "";
          showToast(`Đã gửi lệnh hot-reload cấu hình cho ${nodeId}${warnText}.`);
          void refreshAll();
        }}
      />
    </div>
  );
}

