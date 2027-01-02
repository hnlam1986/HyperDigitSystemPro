import { getAuthToken } from "./authApi";

const API_BASE = (import.meta.env.VITE_API_BASE_URL as string | undefined) || "";

export interface BatchSummaryStats {
  total_batches: number;
  processing_batches: number;
  working_batches: number;
  completed_batches: number;
  failed_batches: number;
  reset_batches: number;
  total_pages: number;
  processed_pages: number;
  total_docs: number;
  pending_indexing_docs: number;
  pending_qc_docs: number;
  signed_docs: number;
}

export interface BatchSummaryItem {
  batchId: string;
  latestJobId: string;
  phongCode: string;
  hosoCode: string;
  manifestKey: string;
  priorityTier: string;
  ocrStatus: string;
  currentStage: string | null;
  stageDone: number;
  stageTotal: number;
  stageUnit: string | null;
  nodeId: string | null;
  errorCode: string | null;
  errorMessage: string | null;
  totalPages: number;
  processedPages: number;
  elapsedMs: number;
  pagesPerMin: number;
  createdAt: string;
  updatedAt: string;
  completedAt: string | null;
  totalDocs: number;
  lowConfidenceDocs: number;
  pendingIndexingDocs: number;
  pendingQcDocs: number;
  rejectedQcDocs: number;
  approvedQcDocs: number;
  signedDocs: number;
  packagedDocs: number;
  packageCount: number;
  overallStatus: "PROCESSING" | "WORKING" | "COMPLETED" | "FAILED" | "RESET";
}

export interface BatchListResponse {
  summary: BatchSummaryStats;
  items: BatchSummaryItem[];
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
    throw new Error(data?.error || `HTTP ${res.status}`);
  }
  return data as T;
}

export const batchesApi = {
  listBatches(status = "ALL", search = "", limit = 150): Promise<BatchListResponse> {
    const params = new URLSearchParams({ limit: String(limit) });
    if (status && status !== "ALL") params.set("status", status);
    if (search.trim()) params.set("search", search.trim());
    return requestJson<BatchListResponse>(`/api/v1/admin/batches?${params.toString()}`);
  },

  resetIndexing(batchId: string): Promise<{
    batch_id: string;
    hoso_code: string;
    reset_docs: number;
    deleted_signed_objects: number;
    deleted_package_objects: number;
  }> {
    return requestJson(`/api/v1/admin/batches/${encodeURIComponent(batchId)}/reset-indexing`, {
      method: "POST",
    });
  },

  resetBatch(batchId: string): Promise<{
    batch_id: string;
    hoso_code: string;
    deleted_docs: number;
    deleted_clean_objects: number;
    deleted_signed_objects: number;
    deleted_package_objects: number;
  }> {
    return requestJson(`/api/v1/admin/batches/${encodeURIComponent(batchId)}/reset`, {
      method: "POST",
    });
  },

  reOcrBatch(batchId: string, priorityTier?: string): Promise<{
    batch_id: string;
    new_job_id: string | null;
    status: string;
  }> {
    return requestJson(`/api/v1/admin/batches/${encodeURIComponent(batchId)}/re-ocr`, {
      method: "POST",
      body: JSON.stringify({ priorityTier: priorityTier || null }),
    });
  },

  deleteBatch(batchId: string): Promise<{
    batch_id: string;
    hoso_code: string;
    deleted_docs: number;
    deleted_raw_objects: number;
    deleted_clean_objects: number;
    deleted_signed_objects: number;
    deleted_package_objects: number;
  }> {
    return requestJson(`/api/v1/admin/batches/${encodeURIComponent(batchId)}`, {
      method: "DELETE",
    });
  },

  resetAll(confirmText: string): Promise<{
    reset_all: boolean;
    truncated_tables: string[];
    rabbitmq_purged: boolean;
    redis_keys_cleared: number;
    rustfs_deleted: {
      raw_scan: number;
      pdfa_clean: number;
      signed: number;
      packages: number;
    };
  }> {
    return requestJson("/api/v1/admin/batches/reset-all", {
      method: "POST",
      body: JSON.stringify({ confirmText }),
    });
  },
};

