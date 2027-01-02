import { useCallback, useEffect, useState } from "react";
import {
  CheckCircle2,
  FileSignature,
  KeyRound,
  RefreshCw,
  Server,
  ShieldCheck,
  Usb,
} from "lucide-react";
import { IndexingApiError, indexingApi } from "../api/indexingApi";
import { FloatingToast } from "../components/FloatingToast";
import { GlassSelect } from "../components/GlassSelect";
import { PdfBboxViewer } from "../components/PdfBboxViewer";

type SigningMode = "SERVER_PFX_HSM" | "LOCAL_USB_TOKEN";

interface LocalCert {
  thumbprint: string;
  subject: string;
  issuer: string;
  friendly_name: string;
  valid_to: string;
}

interface SigningRow {
  documentId: string;
  docCode: string;
  hosoCode: string;
  soKyHieu: string;
  trichYeu: string;
  workflowState: string;
  signedSha256: string | null;
  signedOrg: string | null;
  signatureMode: string | null;
  signatureVerified: boolean;
}

function normalizeRow(r: Record<string, unknown>): SigningRow {
  return {
    documentId: String(r.documentId ?? r.documentid ?? ""),
    docCode: String(r.docCode ?? r.doccode ?? ""),
    hosoCode: String(r.hosoCode ?? r.hosocode ?? ""),
    soKyHieu: String(r.soKyHieu ?? r.sokyhieu ?? ""),
    trichYeu: String(r.trichYeu ?? r.trichyeu ?? ""),
    workflowState: String(r.workflowState ?? r.workflowstate ?? ""),
    signedSha256: (r.signedSha256 ?? r.signedsha256 ?? null) as string | null,
    signedOrg: (r.signedOrg ?? r.signedorg ?? null) as string | null,
    signatureMode: (r.signatureMode ?? r.signaturemode ?? null) as string | null,
    signatureVerified: Boolean(r.signatureVerified ?? r.signatureverified ?? false),
  };
}

export function SigningModule() {
  const [mode, setMode] = useState<SigningMode>("SERVER_PFX_HSM");
  const [actorId, setActorId] = useState("signer-01");
  const [signerOrg, setSignerOrg] = useState("CÔNG TY TNHH HYPERBPO");
  const [stateFilter, setStateFilter] = useState("ALL");

  const [serverStatus, setServerStatus] = useState<{
    ready: boolean;
    subject: string;
    validTo: string;
    isStagingTestCert: boolean;
  } | null>(null);

  const [localAgentOnline, setLocalAgentOnline] = useState(false);
  const [localCerts, setLocalCerts] = useState<LocalCert[]>([]);
  const [selectedThumbprint, setSelectedThumbprint] = useState("");

  const [rows, setRows] = useState<SigningRow[]>([]);
  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [previewDoc, setPreviewDoc] = useState<SigningRow | null>(null);
  const [loading, setLoading] = useState(false);
  const [signing, setSigning] = useState(false);
  const [toast, setToast] = useState<{ kind: "ok" | "err"; text: string } | null>(null);

  const showToast = useCallback((kind: "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 6000);
  }, []);

  const probeLocalAgent = useCallback(async () => {
    try {
      const h = await fetch("http://127.0.0.1:5060/health");
      if (!h.ok) throw new Error("offline");
      setLocalAgentOnline(true);
      const cRes = await fetch("http://127.0.0.1:5060/certificates");
      if (cRes.ok) {
        const list = (await cRes.json()) as LocalCert[];
        setLocalCerts(list);
        if (list.length > 0 && !selectedThumbprint) {
          setSelectedThumbprint(list[0].thumbprint);
        }
      }
    } catch {
      setLocalAgentOnline(false);
      setLocalCerts([]);
    }
  }, [selectedThumbprint]);

  const refreshAll = useCallback(async () => {
    setLoading(true);
    try {
      const [status, list] = await Promise.all([
        indexingApi.getServerSigningStatus(),
        indexingApi.listSigningQueue(stateFilter),
      ]);
      setServerStatus(status);
      setRows(list.map(normalizeRow));
    } catch (err) {
      showToast("err", `Không tải được hàng đợi Ký số: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoading(false);
    }
    void probeLocalAgent();
  }, [stateFilter, probeLocalAgent, showToast]);

  useEffect(() => {
    void refreshAll();
  }, [refreshAll]);

  const toggleSelect = (docId: string) => {
    setSelectedIds((prev) =>
      prev.includes(docId) ? prev.filter((id) => id !== docId) : [...prev, docId]
    );
  };

  const selectAllApproved = () => {
    const approved = rows.filter((r) => r.workflowState === "APPROVED_QC").map((r) => r.documentId);
    setSelectedIds(approved);
  };

  const signOneWithLocalToken = async (docId: string) => {
    const pdfRes = await fetch(indexingApi.getPdfUrl(docId));
    if (!pdfRes.ok) throw new Error(`Không tải được PDF gốc cho ${docId}`);
    const buf = await pdfRes.arrayBuffer();
    const bytes = new Uint8Array(buf);
    let binary = "";
    for (let i = 0; i < bytes.length; i += 0x8000) {
      binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    }
    const pdfBase64 = btoa(binary);

    const localRes = await fetch("http://127.0.0.1:5060/sign-pdf", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        thumbprint: selectedThumbprint,
        pdfBase64,
        signerOrg,
      }),
    });
    const localJson = await localRes.json();
    if (!localRes.ok) throw new Error(localJson?.error || "Local USB Token ký thất bại.");

    await indexingApi.commitLocalTokenSigned(
      docId,
      localJson.signed_pdf_base64,
      actorId,
      localJson.signer_org || signerOrg,
      localJson.certificate_subject || ""
    );
  };

  const handleSignSelected = async () => {
    if (selectedIds.length === 0) {
      showToast("err", "Hãy chọn ít nhất 1 văn bản ở trạng thái APPROVED_QC để ký số.");
      return;
    }
    setSigning(true);
    try {
      if (mode === "SERVER_PFX_HSM") {
        const res = await indexingApi.batchSignServer(selectedIds, actorId, signerOrg);
        showToast(
          res.failed_count > 0 ? "err" : "ok",
          `Ký số Server hoàn tất: ${res.signed_count} thành công, ${res.failed_count} lỗi (đã xác minh PAdES & lưu bucket signed).`
        );
      } else {
        if (!localAgentOnline || !selectedThumbprint) {
          showToast("err", "Chưa kết nối Local Signer Agent (127.0.0.1:5060) hoặc chưa chọn chứng thư số USB Token.");
          return;
        }
        let okCount = 0;
        let failCount = 0;
        for (const docId of selectedIds) {
          try {
            await signOneWithLocalToken(docId);
            okCount++;
          } catch {
            failCount++;
          }
        }
        showToast(
          failCount > 0 ? "err" : "ok",
          `Ký USB Token hoàn tất: ${okCount} thành công, ${failCount} lỗi.`
        );
      }
      setSelectedIds([]);
      await refreshAll();
    } catch (err) {
      if (err instanceof IndexingApiError) {
        showToast("err", err.message);
      } else {
        showToast("err", `Ký số thất bại: ${err instanceof Error ? err.message : String(err)}`);
      }
    } finally {
      setSigning(false);
    }
  };

  return (
    <main className="mx-auto max-w-7xl space-y-4 px-4 py-5 text-xs">
      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      {/* Dual Signing Mode Selector */}
      <section className="grid gap-4 md:grid-cols-2">
        <div
          onClick={() => setMode("SERVER_PFX_HSM")}
          className={`glass-surface cursor-pointer rounded-2xl p-5 transition-all ${
            mode === "SERVER_PFX_HSM"
              ? "!border-[#5c94f5] !bg-gradient-to-br !from-[#eaf2ff]/95 !via-white/95 !to-[#f3f8ff]/95 ring-1 ring-[#356de2]/25 !shadow-[0_18px_36px_-10px_rgba(37,88,196,0.34),0_4px_12px_-2px_rgba(22,48,92,0.1)]"
              : "hover:-translate-y-0.5 hover:border-[#b7d0f2]"
          }`}
        >
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2.5 text-sm font-semibold text-[#13223b]">
              <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-[#b8d3fa] bg-gradient-to-br from-[#e0edff] to-[#cfe3ff] text-[#285fd1] shadow-sm">
                <Server className="h-4 w-4" />
              </span>
              Chế độ 1: Ký tập trung Server (HSM / PFX)
            </div>
            <span
              className={`shrink-0 rounded-full px-2.5 py-0.5 text-[10px] font-semibold ${
                serverStatus?.ready
                  ? "badge-mint"
                  : "border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] text-[#b82848]"
              }`}
            >
              {serverStatus?.ready
                ? serverStatus.isStagingTestCert
                  ? "STAGING TEST CA READY"
                  : "HSM/PFX READY"
                : "NOT CONFIGURED"}
            </span>
          </div>
          <p className="mt-2 text-[#5a6f8c]">
            Ký PAdES trực tiếp trên Server tốc độ cao (góc trên phải trang 1, Times New Roman 10pt đen, ISO 8601 +07:00).
          </p>
          {serverStatus?.subject && (
            <div className="glass-chip mt-2.5 truncate rounded-lg px-2.5 py-1 font-mono text-[11px] font-medium text-[#2b5fd4]">
              {serverStatus.subject}
            </div>
          )}
        </div>

        <div
          onClick={() => setMode("LOCAL_USB_TOKEN")}
          className={`glass-surface cursor-pointer rounded-2xl p-5 transition-all ${
            mode === "LOCAL_USB_TOKEN"
              ? "!border-[#efc36f] !bg-gradient-to-br !from-[#fff9eb]/95 !via-white/95 !to-[#fff4dc]/95 ring-1 ring-amber-400/30 !shadow-[0_18px_36px_-10px_rgba(217,138,18,0.28),0_4px_12px_-2px_rgba(22,48,92,0.08)]"
              : "hover:-translate-y-0.5 hover:border-[#b7d0f2]"
          }`}
        >
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2.5 text-sm font-semibold text-[#13223b]">
              <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-[#f5d388] bg-gradient-to-br from-[#fef3d6] to-[#fde6b2] text-[#c77709] shadow-sm">
                <Usb className="h-4 w-4" />
              </span>
              Chế độ 2: USB Token Máy trạm (127.0.0.1:5060)
            </div>
            <span
              className={`shrink-0 rounded-full px-2.5 py-0.5 text-[10px] font-semibold ${
                localAgentOnline ? "badge-mint" : "glass-chip"
              }`}
            >
              {localAgentOnline ? `ONLINE (${localCerts.length} cert)` : "AGENT OFFLINE"}
            </span>
          </div>
          <p className="mt-2 text-[#5a6f8c]">
            Ký bằng USB Token (Ban Cơ yếu, VNPT-CA, Viettel-CA...) cắm tại máy trạm Windows qua{" "}
            <code className="rounded bg-[#eaf1fb] px-1.5 py-0.5 font-mono text-[11px] text-[#2b5fd4]">
              Mod06.LocalSigner
            </code>
            .
          </p>
          {localAgentOnline && localCerts.length > 0 && (
            <GlassSelect
              stopPropagation
              value={selectedThumbprint}
              onChange={setSelectedThumbprint}
              className="mt-2.5 w-full font-mono text-[11px] text-[#9b5b08]"
              options={localCerts.map((c) => ({
                value: c.thumbprint,
                label: `${c.friendly_name} — ${c.subject}`,
              }))}
            />
          )}
        </div>
      </section>

      {/* Toolbar */}
      <section className="glass-surface flex flex-wrap items-center justify-between gap-2.5 rounded-2xl p-3.5">
        <div className="flex flex-wrap items-center gap-2">
          <label className="font-medium text-[#526785]">Đơn vị ký:</label>
          <input
            type="text"
            value={signerOrg}
            onChange={(e) => setSignerOrg(e.target.value)}
            className="glass-subcard w-56 rounded-xl px-3 py-1.5 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
          />
          <label className="font-medium text-[#526785]">Người thao tác:</label>
          <input
            type="text"
            value={actorId}
            onChange={(e) => setActorId(e.target.value)}
            className="glass-subcard w-28 rounded-xl px-3 py-1.5 font-mono font-semibold text-[#2b5fd4] focus:border-[#3b72e4] focus:outline-none"
          />
          <GlassSelect
            value={stateFilter}
            onChange={setStateFilter}
            className="min-w-[188px] font-medium text-[#2c405e]"
            options={[
              { value: "ALL", label: "Tất cả (Chờ ký & Đã ký)" },
              { value: "APPROVED_QC", label: "APPROVED_QC (Chờ ký)" },
              { value: "SIGNED", label: "SIGNED (Đã ký số)" },
            ]}
          />
        </div>

        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={selectAllApproved}
            className="btn-glass rounded-xl px-3 py-1.5 font-medium transition"
          >
            Chọn tất cả chờ ký
          </button>
          <button
            type="button"
            onClick={() => void refreshAll()}
            disabled={loading}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3 py-1.5 font-medium transition"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`} />
            Làm mới
          </button>
          <button
            type="button"
            disabled={signing || selectedIds.length === 0}
            onClick={() => void handleSignSelected()}
            className="inline-flex items-center gap-1.5 rounded-xl bg-gradient-to-br from-[#149a70] to-[#1ab385] px-4 py-1.5 font-semibold text-white shadow-[0_8px_18px_-4px_rgba(20,154,112,0.5)] transition hover:brightness-105 disabled:opacity-45"
          >
            <FileSignature className="h-4 w-4" />
            {signing ? "Đang ký PAdES..." : `Ký số PAdES (${selectedIds.length})`}
          </button>
        </div>
      </section>

      {/* Queue + Preview Split */}
      <section className="grid gap-4 lg:grid-cols-12">
        <div className="glass-surface overflow-hidden rounded-2xl lg:col-span-7">
          <table className="w-full text-left">
            <thead className="border-b border-[#d6e3f2] bg-white/60 text-[#5a6f8c]">
              <tr>
                <th className="w-8 px-3 py-3"></th>
                <th className="px-3 py-3">Mã Văn bản</th>
                <th className="px-3 py-3">Trạng thái</th>
                <th className="px-3 py-3">Chế độ / SHA-256</th>
                <th className="px-3 py-3 text-right">Xem</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-[#e2ebf7]">
              {rows.map((r) => {
                const isApproved = r.workflowState === "APPROVED_QC";
                const isPreviewing = previewDoc?.documentId === r.documentId;
                return (
                  <tr
                    key={r.documentId}
                    className={`transition ${
                      isPreviewing ? "bg-[#e7f1ff]/75" : "hover:bg-white/65"
                    }`}
                  >
                    <td className="px-3 py-2.5">
                      {isApproved && (
                        <input
                          type="checkbox"
                          checked={selectedIds.includes(r.documentId)}
                          onChange={() => toggleSelect(r.documentId)}
                          className="accent-[#149a70]"
                        />
                      )}
                    </td>
                    <td className="px-3 py-2.5">
                      <div className="font-mono font-semibold text-[#2b5fd4]">{r.docCode}</div>
                      <div className="truncate text-[11px] text-[#5a6f8c]">
                        {r.soKyHieu || r.trichYeu || r.hosoCode}
                      </div>
                    </td>
                    <td className="px-3 py-2.5">
                      <span
                        className={`inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${
                          r.workflowState === "SIGNED"
                            ? "badge-mint"
                            : "border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] text-[#a56108]"
                        }`}
                      >
                        {r.workflowState === "SIGNED" ? (
                          <ShieldCheck className="h-3 w-3" />
                        ) : (
                          <KeyRound className="h-3 w-3" />
                        )}
                        {r.workflowState}
                      </span>
                    </td>
                    <td className="px-3 py-2.5 font-mono text-[10px] text-[#5a6f8c]">
                      {r.signatureMode ? (
                        <div>
                          <div className="font-medium text-[#2c405e]">{r.signatureMode}</div>
                          <div>{r.signedSha256?.slice(0, 14)}...</div>
                        </div>
                      ) : (
                        "-"
                      )}
                    </td>
                    <td className="px-3 py-2.5 text-right">
                      <button
                        type="button"
                        onClick={() => setPreviewDoc(r)}
                        className={`rounded-lg px-2.5 py-1 text-[11px] font-medium transition ${
                          isPreviewing ? "btn-brand-active" : "btn-glass"
                        }`}
                      >
                        Xem PDF
                      </button>
                    </td>
                  </tr>
                );
              })}
              {rows.length === 0 && (
                <tr>
                  <td colSpan={5} className="py-12 text-center text-[#5a6f8c]">
                    Chưa có văn bản APPROVED_QC nào chờ ký. Hãy duyệt KCS ở tab MOD-05 trước.
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>

        <div className="glass-surface flex h-[560px] flex-col overflow-hidden rounded-2xl lg:col-span-5">
          <div className="flex items-center justify-between border-b border-[#d6e3f2] bg-white/65 px-4 py-2.5">
            <span className="truncate font-semibold text-[#13223b]">
              {previewDoc
                ? previewDoc.workflowState === "SIGNED"
                  ? `Bản đã ký số (bucket signed): ${previewDoc.docCode}`
                  : `Xem trước vị trí ký (góc trên phải trang 1): ${previewDoc.docCode}`
                : "Xem trước PDF/A & Khung chữ ký"}
            </span>
            {previewDoc?.signatureVerified && (
              <span className="badge-mint inline-flex shrink-0 items-center gap-1 rounded-full px-2.5 py-0.5 text-[10px] font-semibold">
                <CheckCircle2 className="h-3 w-3" /> PAdES Verified
              </span>
            )}
          </div>
          <div className="min-h-0 flex-1">
            {previewDoc ? (
              <PdfBboxViewer
                pdfUrl={
                  previewDoc.workflowState === "SIGNED"
                    ? indexingApi.getSignedPdfUrl(previewDoc.documentId)
                    : indexingApi.getPdfUrl(previewDoc.documentId)
                }
                ocrDetail={null}
                activeFieldKey={null}
              />
            ) : (
              <div className="flex h-full items-center justify-center bg-white/30 px-6 text-center text-[#5a6f8c]">
                Chọn 1 văn bản bên trái để xem trước PDF/A hoặc kiểm tra bản đã ký số.
              </div>
            )}
          </div>
        </div>
      </section>
    </main>
  );
}

