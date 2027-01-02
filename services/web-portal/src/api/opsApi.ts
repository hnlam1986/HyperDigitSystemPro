import type {
  DlqPeekResponse,
  OcrJobRecord,
  PipelineSummaryResponse,
  WorkerConfig,
  WorkerConfigUpdateResponse,
  WorkersHealthResponse,
} from "../types/ops";

const API_BASE = (import.meta.env.VITE_API_BASE_URL || "").replace(/\/+$/, "");

export class ApiValidationError extends Error {
  status: number;
  errors: string[];

  constructor(status: number, message: string, errors: string[] = []) {
    super(message);
    this.status = status;
    this.errors = errors;
  }
}

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(`${API_BASE}${path}`, {
    ...init,
    headers: {
      "Content-Type": "application/json",
      "X-Actor-Id": "mod08-ops-admin",
      ...(init?.headers || {}),
    },
  });

  const text = await res.text();
  let parsed: unknown = null;
  if (text) {
    try {
      parsed = JSON.parse(text);
    } catch {
      parsed = { error: text };
    }
  }

  if (!res.ok) {
    const obj = (parsed ?? {}) as { error?: string; errors?: string[] };
    throw new ApiValidationError(
      res.status,
      obj.error || `HTTP ${res.status} (${res.statusText})`,
      Array.isArray(obj.errors) ? obj.errors : []
    );
  }

  return parsed as T;
}

export const opsApi = {
  getPipelineSummary: () =>
    requestJson<PipelineSummaryResponse>("/api/v1/ops/pipeline-summary"),

  getWorkersHealth: () =>
    requestJson<WorkersHealthResponse>("/api/v1/ops/workers/health"),

  updateWorkerConfig: (nodeId: string, config: WorkerConfig) =>
    requestJson<WorkerConfigUpdateResponse>(
      `/api/v1/ops/workers/${encodeURIComponent(nodeId)}/config`,
      {
        method: "PUT",
        body: JSON.stringify(config),
      }
    ),

  listJobs: (status?: string, limit = 60) => {
    const params = new URLSearchParams({ limit: String(limit) });
    if (status && status !== "ALL") {
      params.set("status", status);
    }
    return requestJson<OcrJobRecord[]>(`/api/v1/jobs?${params.toString()}`);
  },

  cancelJob: (jobId: string, reason: string) =>
    requestJson<{ job_id: string; status: string; reason: string }>(
      `/api/v1/jobs/${encodeURIComponent(jobId)}/cancel`,
      {
        method: "POST",
        body: JSON.stringify({ reason, actor_id: "mod08-ops-admin" }),
      }
    ),

  peekDlq: (limit = 30) =>
    requestJson<DlqPeekResponse>(`/api/v1/ops/dlq?limit=${limit}`),

  retryDlq: (maxMessages: number, targetPriorityTier: string) =>
    requestJson<{ replayed: number; target_priority_tier: string }>(
      "/api/v1/ops/dlq/retry",
      {
        method: "POST",
        body: JSON.stringify({
          max_messages: maxMessages,
          target_priority_tier: targetPriorityTier,
          actor_id: "mod08-ops-admin",
        }),
      }
    ),
};

export function formatCpuCoresToSpec(cores: number[]): string {
  const sorted = Array.from(new Set(cores)).sort((a, b) => a - b);
  if (sorted.length === 0) return "";
  const ranges: string[] = [];
  let start = sorted[0];
  let prev = sorted[0];
  for (let i = 1; i < sorted.length; i++) {
    if (sorted[i] === prev + 1) {
      prev = sorted[i];
    } else {
      ranges.push(start === prev ? `${start}` : `${start}-${prev}`);
      start = prev = sorted[i];
    }
  }
  ranges.push(start === prev ? `${start}` : `${start}-${prev}`);
  return ranges.join(",");
}

export function parseCpuSpecToCores(spec: string): number[] {
  const set = new Set<number>();
  for (const raw of spec.split(",")) {
    const part = raw.trim();
    if (!part) continue;
    if (part.includes("-")) {
      const [aStr, bStr] = part.split("-").map((s) => s.trim());
      const a = Number.parseInt(aStr, 10);
      const b = Number.parseInt(bStr, 10);
      if (!Number.isNaN(a) && !Number.isNaN(b) && b >= a) {
        for (let c = a; c <= b; c++) set.add(c);
      }
    } else {
      const n = Number.parseInt(part, 10);
      if (!Number.isNaN(n)) set.add(n);
    }
  }
  return Array.from(set).sort((a, b) => a - b);
}

