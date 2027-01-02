export interface WorkerCapabilities {
  max_cpu_cores: number;
  cpu_allowed_list: number[];
  ram_total_gb: number;
  ram_safe_limit_gb: number;
  nvme_free_gb: number;
  recommended_max_processes: number;
  cgroup_v2_detected: boolean;
  gpu_available?: boolean;
  gpu_name?: string | null;
  gpu_vram_total_mb?: number;
  gpu_recommended_max_concurrent?: number;
}

export interface WorkerConfig {
  max_processes: number;
  cpu_cores_affinity: string;
  queue_prefetch: number;
  schedule_window: string;
  accept_new_jobs: boolean;
  gpu_max_concurrent?: number;
  hybrid_cpu_slots?: number;
  gpu_max_temp_c?: number;
  cpu_ocr_max_percent?: number;
  rec_batch_size?: number;
  config_version?: number;
  updated_by?: string | null;
  updated_at?: string | null;
}

export interface WorkerRuntimeMetrics {
  active_jobs: number;
  pages_per_min: number;
  cpu_percent: number;
  ram_used_gb: number;
  cpu_temp_c?: number | null;
  gpu_temp_c?: number | null;
  gpu_util_percent?: number | null;
  gpu_vram_used_mb?: number | null;
  verapdf_available: boolean;
  onnx_models_loaded: string[];
}

export interface WorkerHeartbeat {
  node_id: string;
  hostname?: string;
  status: "ONLINE" | "DRAIN" | "PAUSED_SCHEDULE" | "OFFLINE" | string;
  timestamp: string;
  capabilities: WorkerCapabilities;
  active_config: WorkerConfig;
  runtime_metrics: WorkerRuntimeMetrics;
}

export interface WorkersHealthResponse {
  timestamp: string;
  online_count: number;
  workers: WorkerHeartbeat[];
}

export interface PipelineStageSummary {
  queuedJobs: number;
  processingJobs: number;
  completedJobs: number;
  cancelRequestedJobs: number;
  cancelledJobs: number;
  failedJobs: number;
  totalPages: number;
  processedPages: number;
  totalDocuments: number;
  lowConfidenceDocuments: number;
}

export interface QueueDepthSummary {
  high: number;
  normal: number;
  low: number;
  dlq: number;
  results: number;
}

export interface PipelineSummaryResponse {
  timestamp: string;
  pipeline: PipelineStageSummary;
  queues: QueueDepthSummary;
  active_workers: number;
  workers?: WorkerHeartbeat[];
}

export interface OcrJobRecord {
  jobId: string;
  batchId: string;
  phongCode: string;
  hosoCode: string;
  manifestKey: string;
  idempotencyKey: string;
  priorityTier: string;
  priority: number;
  status: string;
  currentStage?: string | null;
  stageDone?: number;
  stageTotal?: number;
  stageUnit?: string | null;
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
}

export interface DlqMessagePreview {
  job_id: string | null;
  batch_id: string | null;
  error_code: string | null;
  error_message: string | null;
  failed_node_id: string | null;
  raw_payload: unknown;
}

export interface DlqPeekResponse {
  count: number;
  items: DlqMessagePreview[];
}

export interface JobProgressEvent {
  job_id: string;
  batch_id: string;
  phong_code: string;
  hoso_code: string;
  node_id: string;
  status: string;
  stage?: string;
  stage_done?: number;
  stage_total?: number;
  stage_unit?: string;
  metrics: {
    total_pages: number;
    processed_pages: number;
    elapsed_ms: number;
    pages_per_min: number;
  };
}

export interface LiveOpsEvent {
  id: string;
  timestamp: string;
  kind: "CONTROL" | "JOB" | "ALERT";
  title: string;
  detail: string;
  severity: "info" | "warn" | "error" | "success";
}

export interface WorkerConfigUpdateResponse {
  node_id: string;
  apply_status: string;
  config: WorkerConfig;
  warnings: string[];
}

