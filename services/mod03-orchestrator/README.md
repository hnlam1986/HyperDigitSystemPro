# MOD-03 — Workflow & Queue Orchestrator (.NET 10 / ASP.NET Core)

Dịch vụ điều phối hàng đợi, máy trạng thái lô số hóa và kênh giám sát thời gian thực cho **HyperDigitSystemPro** (SRS v3.3 / SAD v1.0).

## API Endpoints chính (cổng mặc định `5030`)
| Method | Endpoint | Vai trò |
| :--- | :--- | :--- |
| `POST` | `/api/v1/jobs/enqueue` | Tiếp nhận yêu cầu từ **MOD-01** sau khi upload `raw-scan` + `manifest.json`; chống trùng theo `idempotency_key`, lưu PostgreSQL, đẩy vào RabbitMQ `ocr.jobs.direct` (`high`/`normal`/`low`). |
| `GET` | `/api/v1/jobs` & `/api/v1/jobs/{jobId}` | Tra cứu danh sách và trạng thái job OCR. |
| `POST` | `/api/v1/jobs/{jobId}/cancel` | Ghi cờ hủy an toàn `mod02:job:{job_id}:cancel` lên Redis + cập nhật PostgreSQL `CANCEL_REQUESTED`. |
| `GET` | `/api/v1/ops/dlq` | Xem trước (peek an toàn, không xóa) các job lỗi trong `ocr.queue.dlq`. |
| `POST` | `/api/v1/ops/dlq/retry` | Đẩy lại job từ `ocr.queue.dlq` về `ocr.jobs.direct` và ghi `audit_logs`. |
| `GET` | `/api/v1/ops/workers/health` | Đọc heartbeat & capabilities (`cgroup v2`) của toàn bộ node MOD-02 từ Redis. |
| `PUT` | `/api/v1/ops/workers/{nodeId}/config` | Validate giới hạn CPU/RAM (**HTTP 422** nếu vượt trần), lưu PostgreSQL + `audit_logs`, phát hot-reload qua Redis & RabbitMQ `worker.config.{node_id}`. |
| `GET` | `/api/v1/ops/pipeline-summary` | Tổng hợp SQL View `v_ops_pipeline_stage_summary` + queue depth RabbitMQ + số node hoạt động. |
| `WS` | `/hubs/digitization-ops` | SignalR Hub phát sự kiện `StageMetricsUpdated` (5s), `JobResultUpdated`, `WorkerControlEvent`. |
| `GET` | `/health` & `/swagger` | Kiểm tra sức khỏe dịch vụ & tài liệu OpenAPI. |

## Chạy kiểm thử cục bộ
```powershell
cd services/mod03-orchestrator
dotnet test HyperDigit.Mod03.slnx
```

## Triển khai lên Staging (`10.10.10.7`)
```powershell
cd services/mod03-orchestrator\scripts
powershell -ExecutionPolicy Bypass -File .\deploy-staging.ps1 -SshUser lamhn
```

