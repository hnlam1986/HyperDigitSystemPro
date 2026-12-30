# MOD-02 Interface Control Document (ICD) & JSON Schemas

Thư mục này là nguồn chuẩn duy nhất (Single Source of Truth) cho toàn bộ hợp đồng dữ liệu giữa **MOD-02 (OCR, Split & PDF/A MRC Engine)** và các module liên quan (**MOD-01, MOD-03, MOD-04, MOD-08**), đồng bộ với `SRS-HYPERBPO-TT05-2026-v3.3` và `SAD-HYPERBPO-TT05-2026-v1.0`.

## 1. Quy ước Topology & Naming

### RustFS Object Storage (S3-Compatible — Apache 2.0)
- **Endpoint tham chiếu:** Staging `http://10.10.10.7:9002` (Web Console `http://10.10.10.7:9001/rustfs/console/`); Production `http://10.10.10.11:9000`.
- **Input (`raw-scan`)**:
  - Ảnh sạch: `{phong_code}/{batch_id}/{page_no}.tif` (hoặc `.png`, RGB 24-bit, ≥200/300 DPI)
  - Manifest lô: `{phong_code}/{batch_id}/manifest.json` → schema: [`manifest.schema.json`](./manifest.schema.json)
- **Output (`pdfa-clean`)**:
  - Văn bản PDF/A-2b 2 lớp: `{phong_code}/{hoso_code}/{doc_seq}.pdf` (`doc_seq` dạng 7 chữ số zero-padded, ví dụ `0000001`)
  - Chi tiết OCR + Bbox JSON: `{phong_code}/{hoso_code}/{doc_seq}.ocr.json` → schema: [`ocr-document-detail.schema.json`](./ocr-document-detail.schema.json)

### RabbitMQ (`vhost: /hyperbpo`, tương thích 3.13 & 4.x)
| Exchange / Queue | Loại | Routing Key / Binding | Schema |
| :--- | :--- | :--- | :--- |
| `ocr.jobs.direct` | direct (durable) | `high`, `normal`, `low` | [`ocr-job-inbound.schema.json`](./ocr-job-inbound.schema.json) |
| `ocr.queue.high` / `normal` / `low` | queue (`x-max-priority: 10`) | bound to `ocr.jobs.direct` | [`ocr-job-inbound.schema.json`](./ocr-job-inbound.schema.json) |
| `ocr.jobs.dlx` → `ocr.queue.dlq` | direct / queue (`x-message-ttl: 604800000`) | `dlq.ocr` | Inbound + header `x-error-code`, `x-error-message` |
| `ops.events.topic` → `ocr.results` | topic / queue (durable) | `ocr.job.completed`, `ocr.job.cancelled`, `ocr.job.failed` | [`ocr-job-result.schema.json`](./ocr-job-result.schema.json) |
| `ops.control.topic` | topic (durable) | `worker.config.{node_id}`, `worker.ack.{node_id}`, `worker.alert.{node_id}` | [`worker-config.schema.json`](./worker-config.schema.json) |

### Redis (`AOF` + `maxmemory-policy noeviction`)
- `mod02:worker:{node_id}:heartbeat` — JSON heartbeat & capabilities cgroup v2, cập nhật mỗi 10s, **TTL 30s** → [`worker-heartbeat.schema.json`](./worker-heartbeat.schema.json)
- `mod02:worker:{node_id}:config` — Cấu hình phân tải hiện hành của node → [`worker-config.schema.json`](./worker-config.schema.json)
- `mod02:job:{job_id}:cancel` — Cờ hủy job (`"1"` hoặc JSON lý do hủy), worker kiểm tra trước mỗi trang.

## 2. Chuẩn Tọa độ & Metadata gợi ý
- `bbox_norm`: `[x1, y1, x2, y2]` với `0.0 <= x1 < x2 <= 1.0`, `0.0 <= y1 < y2 <= 1.0`, gốc tọa độ `(0, 0)` ở góc trên bên trái trang ảnh.
- `suggested_fields`: 5 khóa `snake_case` khớp `dynamic_fields` của MOD-04:
  - `so_ky_hieu`
  - `co_quan_ban_hanh`
  - `ngay_ban_hanh` (định dạng `dd/MM/yyyy`)
  - `trich_yeu`
  - `loai_van_ban`

## 3. Mã lỗi DLQ & Cảnh báo chuẩn
| Mã | Phân loại | Ngữ nghĩa |
| :--- | :--- | :--- |
| `ERR_MANIFEST_INVALID` | DLQ | `manifest.json` thiếu trường bắt buộc hoặc không hợp lệ schema |
| `ERR_CHECKSUM_MISMATCH` | DLQ | SHA-256 ảnh tải từ `raw-scan` không khớp `manifest.json` |
| `ERR_VERAPDF_FAILED` | DLQ | Không đạt chuẩn PDF/A-2b `veraPDF CLI` sau cả lượt chính và 1 lượt fallback ICC sRGB |
| `ERR_STORAGE_IO` | DLQ | Lỗi đọc/ghi RustFS (S3) vượt quá số lần retry |
| `ERR_OCR_RUNTIME` | DLQ | Lỗi ngoại lệ nội bộ trong pipeline tách bộ / OCR / MRC |
| `SIZE_EXCEEDED_WARN` | Warning | Đã tối ưu MRC thích ứng nhưng dung lượng vẫn vượt trần quy đổi A4 (vẫn xuất PDF/A-2b hợp lệ) |
| `LOW_SPLIT_CONFIDENCE_WARN` | Warning | Ranh giới tách bộ có `split_confidence < 0.95` cần biên mục viên kiểm tra lại |
| `CONFIG_CLAMPED_WARN` | Alert (`WARN`) | Cấu hình nhận được vượt trần cgroup v2/host nên worker tự động clamp |

