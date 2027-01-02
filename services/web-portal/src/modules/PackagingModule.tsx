import { useCallback, useEffect, useState } from "react";
import {
  AlertTriangle,
  Archive,
  CheckCircle2,
  CloudUpload,
  Download,
  PackageCheck,
  RefreshCw,
} from "lucide-react";
import { IndexingApiError, indexingApi } from "../api/indexingApi";
import { FloatingToast } from "../components/FloatingToast";
import { GlassSelect } from "../components/GlassSelect";
import type { HoSoQueueItem } from "../types/indexing";

interface PackageRow {
  packageId: string;
  hosoCode: string;
  phongCode: string;
  packageType: string;
  objectKey: string;
  packageSha256: string;
  docCount: number;
  fileCount: number;
  sizeBytes: number;
  syncStatus: string;
  createdAt: string;
}

function normalizePkg(r: Record<string, unknown>): PackageRow {
  return {
    packageId: String(r.packageId ?? r.packageid ?? ""),
    hosoCode: String(r.hosoCode ?? r.hosocode ?? ""),
    phongCode: String(r.phongCode ?? r.phongcode ?? ""),
    packageType: String(r.packageType ?? r.packagetype ?? ""),
    objectKey: String(r.objectKey ?? r.objectkey ?? ""),
    packageSha256: String(r.packageSha256 ?? r.packagesha256 ?? ""),
    docCount: Number(r.docCount ?? r.doccount ?? 0),
    fileCount: Number(r.fileCount ?? r.filecount ?? 0),
    sizeBytes: Number(r.sizeBytes ?? r.sizebytes ?? 0),
    syncStatus: String(r.syncStatus ?? r.syncstatus ?? "PACKAGED"),
    createdAt: String(r.createdAt ?? r.createdat ?? ""),
  };
}

export function PackagingModule() {
  const [actorId, setActorId] = useState("packager-01");
  const [hosos, setHosos] = useState<HoSoQueueItem[]>([]);
  const [selectedHoso, setSelectedHoso] = useState("");
  const [packageType, setPackageType] = useState<"AIP_hoso" | "SIP" | "DIP">("AIP_hoso");
  const [precheck, setPrecheck] = useState<{
    total_docs: number;
    signed_docs: number;
    verified_docs: number;
    ready_to_package: boolean;
    blockers: string[];
  } | null>(null);

  const [packages, setPackages] = useState<PackageRow[]>([]);
  const [targetApiUrl, setTargetApiUrl] = useState("https://api-luutru.tinh.gov.vn/api/v1/documents/import");
  const [bearerToken, setBearerToken] = useState("");
  const [dryRun, setDryRun] = useState(true);

  const [loading, setLoading] = useState(false);
  const [building, setBuilding] = useState(false);
  const [toast, setToast] = useState<{ kind: "ok" | "err"; text: string } | null>(null);

  const showToast = useCallback((kind: "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 6000);
  }, []);

  const refreshAll = useCallback(async () => {
    setLoading(true);
    try {
      const [hList, pList] = await Promise.all([
        indexingApi.listQueue("ALL"),
        indexingApi.listPackages(),
      ]);
      setHosos(hList);
      setPackages(pList.map(normalizePkg));
      if (hList.length > 0 && !selectedHoso) {
        setSelectedHoso(hList[0].hosoCode);
      }
    } catch (err) {
      showToast("err", `Lỗi tải dữ liệu MOD-07: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
  }, [selectedHoso, showToast]);

  useEffect(() => {
    void refreshAll();
  }, [refreshAll]);

  const runPrecheck = async (code: string) => {
    if (!code) return;
    try {
      const res = await indexingApi.precheckHoSoPackage(code);
      setPrecheck(res);
    } catch (err) {
      showToast("err", `Pre-check lỗi: ${err instanceof Error ? err.message : String(err)}`);
    }
  };

  useEffect(() => {
    if (selectedHoso) void runPrecheck(selectedHoso);
  }, [selectedHoso]);

  const handleBuildPackage = async () => {
    if (!selectedHoso) return;
    setBuilding(true);
    try {
      const res = await indexingApi.buildHoSoPackage(selectedHoso, packageType, actorId);
      showToast(
        "ok",
        `Đã đóng gói ${res.package_type} (${res.file_count} tệp, ${(res.size_bytes / 1024).toFixed(1)} KB, SHA-256: ${res.package_sha256.slice(0, 12)}...) vào bucket packages-sip-aip-dip!`
      );
      await refreshAll();
    } catch (err) {
      if (err instanceof IndexingApiError) {
        showToast("err", err.message);
      } else {
        showToast("err", `Đóng gói thất bại: ${err instanceof Error ? err.message : String(err)}`);
      }
    } finally {
      setBuilding(false);
    }
  };

  const handleSyncApi = async (packageId: string) => {
    try {
      const res = await indexingApi.syncPackageApi(
        packageId,
        targetApiUrl,
        bearerToken,
        dryRun,
        actorId
      );
      showToast("ok", `Đồng bộ ${packageId} hoàn tất: ${res.sync_status}`);
      await refreshAll();
    } catch (err) {
      showToast("err", `Đồng bộ API thất bại: ${err instanceof Error ? err.message : String(err)}`);
    }
  };

  return (
    <main className="mx-auto max-w-7xl space-y-4 px-4 py-5 text-xs">
      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      {/* Builder & Pre-check Panel */}
      <section className="grid gap-4 lg:grid-cols-12">
        <div className="glass-surface space-y-3.5 rounded-2xl p-5 lg:col-span-7">
          <div className="flex items-center justify-between gap-2">
            <h2 className="flex items-center gap-2.5 text-sm font-semibold text-[#13223b]">
              <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-[#b8d3fa] bg-gradient-to-br from-[#e0edff] to-[#cfe3ff] text-[#285fd1] shadow-sm">
                <Archive className="h-4 w-4" />
              </span>
              MOD-07 — Đóng gói chuẩn OAIS (SIP / DIP / AIP_hoso) & Excel UTF-8
            </h2>
            <button
              type="button"
              onClick={() => void refreshAll()}
              disabled={loading}
              className="btn-glass inline-flex shrink-0 items-center gap-1.5 rounded-xl px-3 py-1.5 font-medium transition"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`} /> Làm mới
            </button>
          </div>

          <div className="grid grid-cols-3 gap-3">
            <div className="col-span-2">
              <label className="mb-1.5 block font-medium text-[#526785]">Chọn Hồ sơ lưu trữ</label>
              <GlassSelect
                size="md"
                value={selectedHoso}
                onChange={setSelectedHoso}
                placeholder="Chọn hồ sơ..."
                className="w-full font-mono"
                options={hosos.map((h) => ({
                  value: h.hosoCode,
                  label: `${h.hosoCode} (${h.phongCode} • ${h.totalDocs} VB)`,
                }))}
              />
            </div>
            <div>
              <label className="mb-1.5 block font-medium text-[#526785]">Loại gói TT05</label>
              <GlassSelect
                size="md"
                value={packageType}
                onChange={(v) => setPackageType(v as "AIP_hoso" | "SIP" | "DIP")}
                className="w-full font-mono font-semibold text-[#2b5fd4]"
                options={[
                  { value: "AIP_hoso", label: "AIP_hoso (Đầy đủ 2 bộ + Audit)" },
                  { value: "DIP", label: "DIP (Bản đã ký + Excel)" },
                  { value: "SIP", label: "SIP (Bản sạch + OCR JSON)" },
                ]}
              />
            </div>
          </div>

          {precheck && (
            <div
              className={`rounded-xl border p-3.5 ${
                precheck.ready_to_package
                  ? "border-[#9fdcc7] bg-gradient-to-b from-[#eefbf6] to-[#e2f7ef] text-[#146c52] shadow-[0_6px_16px_-6px_rgba(20,154,112,0.22)]"
                  : "border-[#f2d08c] bg-gradient-to-b from-[#fffaf0] to-[#fef3dc] text-[#9a5b08] shadow-[0_6px_16px_-6px_rgba(217,138,18,0.2)]"
              }`}
            >
              <div className="flex items-center justify-between font-semibold">
                <span className="inline-flex items-center gap-1.5">
                  {precheck.ready_to_package ? (
                    <CheckCircle2 className="h-4 w-4 text-[#16966d]" />
                  ) : (
                    <AlertTriangle className="h-4 w-4 text-[#d17f08]" />
                  )}
                  Pre-check toàn vẹn: {precheck.signed_docs}/{precheck.total_docs} văn bản SIGNED (
                  {precheck.verified_docs} verified SHA-256)
                </span>
              </div>
              {precheck.blockers.length > 0 && (
                <ul className="mt-1.5 list-disc space-y-0.5 pl-5 text-[11px]">
                  {precheck.blockers.slice(0, 5).map((b, i) => (
                    <li key={i}>{b}</li>
                  ))}
                </ul>
              )}
            </div>
          )}

          <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
            <div className="flex items-center gap-2">
              <label className="font-medium text-[#526785]">Người xuất:</label>
              <input
                type="text"
                value={actorId}
                onChange={(e) => setActorId(e.target.value)}
                className="glass-subcard w-32 rounded-xl px-3 py-1.5 font-mono font-semibold text-[#2b5fd4] focus:border-[#3b72e4] focus:outline-none"
              />
            </div>

            <button
              type="button"
              disabled={building || !selectedHoso || (packageType !== "SIP" && !precheck?.ready_to_package)}
              onClick={() => void handleBuildPackage()}
              className="btn-brand-active inline-flex items-center gap-1.5 rounded-xl px-4 py-2 font-semibold transition disabled:opacity-45"
            >
              <PackageCheck className="h-4 w-4" />
              {building ? "Đang đóng gói ZIP..." : `Đóng gói ${packageType} chuẩn TT05`}
            </button>
          </div>
        </div>

        {/* Province API Sync Settings */}
        <div className="glass-surface space-y-3.5 rounded-2xl p-5 lg:col-span-5">
          <h3 className="flex items-center gap-2.5 text-sm font-semibold text-[#13223b]">
            <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-[#9fdcc7] bg-gradient-to-br from-[#dff8ef] to-[#c9f2e3] text-[#148763] shadow-sm">
              <CloudUpload className="h-4 w-4" />
            </span>
            Cấu hình Đồng bộ API Tỉnh (HTTPS/TLS)
          </h3>
          <div>
            <label className="mb-1.5 block font-medium text-[#526785]">Endpoint API Tỉnh</label>
            <input
              type="text"
              value={targetApiUrl}
              onChange={(e) => setTargetApiUrl(e.target.value)}
              className="glass-subcard w-full rounded-xl px-3 py-2 font-mono text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
            />
          </div>
          <div>
            <label className="mb-1.5 block font-medium text-[#526785]">Bearer Token / OAuth2 (tùy chọn)</label>
            <input
              type="password"
              value={bearerToken}
              onChange={(e) => setBearerToken(e.target.value)}
              placeholder="Nhập Bearer Token khi đồng bộ thật..."
              className="glass-subcard w-full rounded-xl px-3 py-2 font-mono text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
            />
          </div>
          <label className="flex cursor-pointer items-center gap-2 text-[#2c405e]">
            <input
              type="checkbox"
              checked={dryRun}
              onChange={(e) => setDryRun(e.target.checked)}
              className="accent-[#149a70]"
            />
            Chế độ Kiểm thử đối soát (Dry-Run 100% SHA-256 — không gửi mạng ngoài)
          </label>
        </div>
      </section>

      {/* Packaged Archive List */}
      <section className="glass-surface overflow-hidden rounded-2xl">
        <div className="border-b border-[#d6e3f2] bg-white/55 px-4 py-3 text-sm font-semibold text-[#13223b]">
          Danh sách Gói bàn giao (RustFS bucket{" "}
          <code className="rounded bg-[#eaf1fb] px-1.5 py-0.5 font-mono text-xs text-[#2b5fd4]">
            packages-sip-aip-dip
          </code>
          ) — {packages.length} gói
        </div>
        <table className="w-full text-left">
          <thead className="border-b border-[#d6e3f2] bg-white/60 text-[#5a6f8c]">
            <tr>
              <th className="px-4 py-3">Mã Gói / Hồ sơ</th>
              <th className="px-4 py-3">Loại gói</th>
              <th className="px-4 py-3">Nội dung & Dung lượng</th>
              <th className="px-4 py-3">SHA-256 (Đối soát HDD)</th>
              <th className="px-4 py-3">Đồng bộ API</th>
              <th className="px-4 py-3 text-right">Thao tác</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-[#e2ebf7]">
            {packages.map((p) => (
              <tr key={p.packageId} className="transition hover:bg-white/65">
                <td className="px-4 py-3">
                  <div className="font-mono font-semibold text-[#2b5fd4]">{p.packageId}</div>
                  <div className="text-[11px] text-[#5a6f8c]">
                    {p.phongCode} / {p.hosoCode}
                  </div>
                </td>
                <td className="px-4 py-3">
                  <span className="rounded-full border border-[#c4d5fa] bg-[#edf3ff] px-2.5 py-0.5 font-mono text-[11px] font-semibold text-[#3158c4]">
                    {p.packageType}
                  </span>
                </td>
                <td className="px-4 py-3 font-mono text-[#2c405e]">
                  {p.docCount} VB • {p.fileCount} tệp • {(p.sizeBytes / 1024).toFixed(1)} KB
                </td>
                <td className="px-4 py-3 font-mono text-[10px] font-medium text-[#16795c]" title={p.packageSha256}>
                  {p.packageSha256.slice(0, 20)}...
                </td>
                <td className="px-4 py-3">
                  <span
                    className={`rounded-full px-2.5 py-0.5 text-[10px] font-semibold ${
                      p.syncStatus.startsWith("SYNCED")
                        ? "badge-mint"
                        : p.syncStatus === "SYNC_FAILED"
                          ? "border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] text-[#b82848]"
                          : "glass-chip"
                    }`}
                  >
                    {p.syncStatus}
                  </span>
                </td>
                <td className="px-4 py-3 text-right">
                  <div className="inline-flex items-center gap-1.5">
                    <a
                      href={indexingApi.getPackageDownloadUrl(p.packageId)}
                      className="btn-glass inline-flex items-center gap-1 rounded-lg px-2.5 py-1 text-[11px] font-medium transition"
                    >
                      <Download className="h-3.5 w-3.5" /> Tải ZIP
                    </a>
                    <button
                      type="button"
                      onClick={() => void handleSyncApi(p.packageId)}
                      className="inline-flex items-center gap-1 rounded-lg bg-gradient-to-br from-[#149a70] to-[#1ab385] px-2.5 py-1 text-[11px] font-semibold text-white shadow-[0_6px_14px_-4px_rgba(20,154,112,0.45)] transition hover:brightness-105"
                    >
                      <CloudUpload className="h-3.5 w-3.5" /> Đồng bộ API
                    </button>
                  </div>
                </td>
              </tr>
            ))}
            {packages.length === 0 && (
              <tr>
                <td colSpan={6} className="py-12 text-center text-[#5a6f8c]">
                  Chưa có gói SIP/DIP/AIP nào được xuất.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </section>
    </main>
  );
}

