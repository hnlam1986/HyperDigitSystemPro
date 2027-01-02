import { getAuthToken } from "./authApi";
import type {
  HoSoMetadata,
  HoSoQueueItem,
  HoSoWorkspaceResponse,
  LockInfo,
  MetadataFieldDefinition,
  MetadataLevel,
  OcrDocumentDetail,
  PhongMetadata,
  QcDetailResponse,
  QcQueueItem,
  UpsertFieldDefinitionRequest,
  VanBanMetadata,
} from "../types/indexing";

const API_BASE = (import.meta.env.VITE_API_BASE_URL as string | undefined) || "";

export class IndexingApiError extends Error {
  status: number;
  errors: string[];
  constructor(status: number, message: string, errors: string[] = []) {
    super(message);
    this.status = status;
    this.errors = errors;
  }
}

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getAuthToken();
  const res = await fetch(`${API_BASE}${path}`, {
    ...init,
    headers: {
      "Content-Type": "application/json",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers || {}),
    },
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) {
    throw new IndexingApiError(
      res.status,
      data?.error || `HTTP ${res.status}`,
      Array.isArray(data?.errors) ? data.errors : []
    );
  }
  return data as T;
}

export const indexingApi = {
  listQueue(state = "ALL"): Promise<HoSoQueueItem[]> {
    const q = state && state !== "ALL" ? `?state=${encodeURIComponent(state)}` : "";
    return requestJson<HoSoQueueItem[]>(`/api/v1/ho-so/queue${q}`);
  },
  getWorkspace(hosoCode: string): Promise<HoSoWorkspaceResponse> {
    return requestJson<HoSoWorkspaceResponse>(
      `/api/v1/ho-so/${encodeURIComponent(hosoCode)}/workspace`
    );
  },
  acquireLock(hosoCode: string, userId: string): Promise<LockInfo> {
    return requestJson<LockInfo>(`/api/v1/ho-so/${encodeURIComponent(hosoCode)}/lock`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ userId }),
    });
  },
  renewLock(hosoCode: string, userId: string): Promise<LockInfo> {
    return requestJson<LockInfo>(
      `/api/v1/ho-so/${encodeURIComponent(hosoCode)}/lock/heartbeat`,
      {
        method: "POST",
        headers: { "X-Actor-Id": userId },
        body: JSON.stringify({ userId }),
      }
    );
  },
  releaseLock(hosoCode: string, userId: string): Promise<{ released: boolean }> {
    return requestJson<{ released: boolean }>(
      `/api/v1/ho-so/${encodeURIComponent(hosoCode)}/lock?userId=${encodeURIComponent(userId)}`,
      { method: "DELETE", headers: { "X-Actor-Id": userId } }
    );
  },
  updatePhong(
    phongCode: string,
    dto: PhongMetadata,
    rowVersion: number,
    userId: string
  ): Promise<{ phong_code: string; row_version: number }> {
    return requestJson(`/api/v1/phong/${encodeURIComponent(phongCode)}`, {
      method: "PUT",
      headers: { "If-Match": String(rowVersion), "X-Actor-Id": userId },
      body: JSON.stringify(dto),
    });
  },
  updateHoSo(
    hosoCode: string,
    dto: HoSoMetadata,
    rowVersion: number,
    userId: string
  ): Promise<{ hoso_code: string; row_version: number }> {
    return requestJson(`/api/v1/ho-so/${encodeURIComponent(hosoCode)}`, {
      method: "PUT",
      headers: { "If-Match": String(rowVersion), "X-Actor-Id": userId },
      body: JSON.stringify(dto),
    });
  },
  updateVanBan(
    documentId: string,
    dto: VanBanMetadata,
    rowVersion: number,
    userId: string
  ): Promise<{ document_id: string; row_version: number }> {
    return requestJson(`/api/v1/van-ban/${encodeURIComponent(documentId)}/metadata`, {
      method: "PUT",
      headers: { "If-Match": String(rowVersion), "X-Actor-Id": userId },
      body: JSON.stringify(dto),
    });
  },
  submitQc(
    documentId: string,
    userId: string
  ): Promise<{ document_id: string; workflow_state: string }> {
    return requestJson(`/api/v1/van-ban/${encodeURIComponent(documentId)}/submit-qc`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ actorId: userId }),
    });
  },
  confirmSplit(
    documentId: string,
    userId: string,
    note?: string
  ): Promise<{ document_id: string; low_confidence_flag: boolean; split_confidence: number; row_version: number }> {
    return requestJson(`/api/v1/van-ban/${encodeURIComponent(documentId)}/confirm-split`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ actorId: userId, note }),
    });
  },
  mergeIntoPrevious(
    documentId: string,
    userId: string
  ): Promise<{
    target_document_id: string;
    removed_document_id: string;
    hoso_code: string;
    page_start: number;
    page_end: number;
    total_pages: number;
  }> {
    return requestJson(`/api/v1/van-ban/${encodeURIComponent(documentId)}/merge-prev`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ actorId: userId }),
    });
  },
  splitAtPage(
    documentId: string,
    splitAtPage: number,
    userId: string
  ): Promise<{
    source_document_id: string;
    new_document_id: string;
    hoso_code: string;
    first_pages: number;
    second_pages: number;
  }> {
    return requestJson(`/api/v1/van-ban/${encodeURIComponent(documentId)}/split-at-page`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ splitAtPage, actorId: userId }),
    });
  },
  renumberHoSo(
    hosoCode: string,
    orderedDocumentIds: string[],
    userId: string
  ): Promise<{ hoso_code: string; renumbered_count: number }> {
    return requestJson(`/api/v1/ho-so/${encodeURIComponent(hosoCode)}/renumber`, {
      method: "POST",
      headers: { "X-Actor-Id": userId },
      body: JSON.stringify({ orderedDocumentIds, actorId: userId }),
    });
  },
  getPdfUrl(documentId: string, reloadNonce?: number): string {
    const base = `${API_BASE}/api/v1/van-ban/${encodeURIComponent(documentId)}/pdf`;
    return reloadNonce ? `${base}?v=${reloadNonce}` : base;
  },
  getOcrJson(documentId: string): Promise<OcrDocumentDetail> {
    return requestJson<OcrDocumentDetail>(
      `/api/v1/van-ban/${encodeURIComponent(documentId)}/ocr-json`
    );
  },

  // --- Admin Metadata Field Schema ---
  listFieldSchemas(level?: MetadataLevel): Promise<MetadataFieldDefinition[]> {
    const q = level ? `?level=${encodeURIComponent(level)}` : "";
    return requestJson<MetadataFieldDefinition[]>(`/api/v1/lookups/field-schema${q}`);
  },
  createCustomField(
    req: UpsertFieldDefinitionRequest,
    actorId: string
  ): Promise<MetadataFieldDefinition> {
    return requestJson<MetadataFieldDefinition>("/api/v1/lookups/field-schema", {
      method: "POST",
      headers: { "X-Actor-Id": actorId },
      body: JSON.stringify(req),
    });
  },
  updateFieldSchema(
    level: MetadataLevel,
    fieldKey: string,
    req: UpsertFieldDefinitionRequest,
    actorId: string
  ): Promise<MetadataFieldDefinition> {
    return requestJson<MetadataFieldDefinition>(
      `/api/v1/lookups/field-schema/${encodeURIComponent(level)}/${encodeURIComponent(fieldKey)}`,
      {
        method: "PUT",
        headers: { "X-Actor-Id": actorId },
        body: JSON.stringify(req),
      }
    );
  },
  deleteCustomField(
    level: MetadataLevel,
    fieldKey: string,
    actorId: string
  ): Promise<{ deleted: boolean }> {
    return requestJson<{ deleted: boolean }>(
      `/api/v1/lookups/field-schema/${encodeURIComponent(level)}/${encodeURIComponent(fieldKey)}`,
      {
        method: "DELETE",
        headers: { "X-Actor-Id": actorId },
      }
    );
  },

  // --- MOD-05 QC / KCS ---
  listQcQueue(state = "ALL"): Promise<QcQueueItem[]> {
    const q = state && state !== "ALL" ? `?state=${encodeURIComponent(state)}` : "";
    return requestJson<QcQueueItem[]>(`/api/v1/qc/queue${q}`);
  },
  getQcDetail(documentId: string): Promise<QcDetailResponse> {
    return requestJson<QcDetailResponse>(
      `/api/v1/qc/van-ban/${encodeURIComponent(documentId)}`
    );
  },
  submitQcReview(
    documentId: string,
    reviewerId: string,
    fieldChecks: Array<{ fieldKey: string; status: "PASSED" | "FAILED"; comment?: string }>,
    overallNote?: string
  ): Promise<{ document_id: string; workflow_state: string; snapshot_hash?: string | null }> {
    return requestJson(`/api/v1/qc/van-ban/${encodeURIComponent(documentId)}/review`, {
      method: "POST",
      headers: { "X-Actor-Id": reviewerId },
      body: JSON.stringify({ reviewerId, fieldChecks, overallNote }),
    });
  },

  // --- MOD-06 Digital Signature (Server HSM/PFX + Local USB Token Agent) ---
  getServerSigningStatus(): Promise<{
    ready: boolean;
    mode: string;
    subject: string;
    issuer: string;
    thumbprint: string;
    validFrom: string;
    validTo: string;
    isStagingTestCert: boolean;
  }> {
    return requestJson("/api/v1/signing/status");
  },
  listSigningQueue(state = "ALL"): Promise<Array<Record<string, unknown>>> {
    const q = state && state !== "ALL" ? `?state=${encodeURIComponent(state)}` : "";
    return requestJson(`/api/v1/signing/queue${q}`);
  },
  signServerSingle(
    documentId: string,
    actorId: string,
    signerOrg: string
  ): Promise<{
    document_id: string;
    workflow_state: string;
    signed_object_key: string;
    signed_sha256: string;
    signature_verified: boolean;
  }> {
    return requestJson(`/api/v1/signing/van-ban/${encodeURIComponent(documentId)}/sign-server`, {
      method: "POST",
      headers: { "X-Actor-Id": actorId },
      body: JSON.stringify({ actorId, signerOrg }),
    });
  },
  batchSignServer(
    documentIds: string[],
    actorId: string,
    signerOrg: string
  ): Promise<{ signed_count: number; failed_count: number; succeeded: string[]; failed: unknown[] }> {
    return requestJson("/api/v1/signing/batch-sign-server", {
      method: "POST",
      headers: { "X-Actor-Id": actorId },
      body: JSON.stringify({ documentIds, actorId, signerOrg }),
    });
  },
  commitLocalTokenSigned(
    documentId: string,
    signedPdfBase64: string,
    actorId: string,
    signerOrg: string,
    certificateSubject: string
  ): Promise<{ document_id: string; workflow_state: string; signed_sha256: string }> {
    return requestJson(
      `/api/v1/signing/van-ban/${encodeURIComponent(documentId)}/commit-local-signed`,
      {
        method: "POST",
        headers: { "X-Actor-Id": actorId },
        body: JSON.stringify({ signedPdfBase64, actorId, signerOrg, certificateSubject }),
      }
    );
  },
  getSignedPdfUrl(documentId: string): string {
    return `${API_BASE}/api/v1/signing/van-ban/${encodeURIComponent(documentId)}/signed-pdf`;
  },

  // --- MOD-07 SIP / DIP / AIP Packager & Sync ---
  precheckHoSoPackage(hosoCode: string): Promise<{
    hoso_code: string;
    phong_code: string;
    total_docs: number;
    signed_docs: number;
    verified_docs: number;
    ready_to_package: boolean;
    blockers: string[];
  }> {
    return requestJson(`/api/v1/packaging/ho-so/${encodeURIComponent(hosoCode)}/precheck`);
  },
  buildHoSoPackage(
    hosoCode: string,
    packageType: "AIP_hoso" | "SIP" | "DIP",
    actorId: string
  ): Promise<{
    package_id: string;
    hoso_code: string;
    package_type: string;
    object_key: string;
    package_sha256: string;
    doc_count: number;
    file_count: number;
    size_bytes: number;
  }> {
    return requestJson(`/api/v1/packaging/ho-so/${encodeURIComponent(hosoCode)}/build`, {
      method: "POST",
      headers: { "X-Actor-Id": actorId },
      body: JSON.stringify({ packageType, actorId }),
    });
  },
  listPackages(): Promise<Array<Record<string, unknown>>> {
    return requestJson("/api/v1/packaging/packages");
  },
  getPackageDownloadUrl(packageId: string): string {
    return `${API_BASE}/api/v1/packaging/packages/${encodeURIComponent(packageId)}/download`;
  },
  syncPackageApi(
    packageId: string,
    targetApiUrl: string,
    bearerToken: string,
    dryRun: boolean,
    actorId: string
  ): Promise<{ package_id: string; sync_status: string; report: Record<string, unknown> }> {
    return requestJson(`/api/v1/packaging/packages/${encodeURIComponent(packageId)}/sync-api`, {
      method: "POST",
      headers: { "X-Actor-Id": actorId },
      body: JSON.stringify({ targetApiUrl, bearerToken, dryRun, actorId }),
    });
  },
};

