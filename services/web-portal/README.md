# MOD-08 — Pipeline Stage Monitor & Ops Dashboard (React + TypeScript)

Giao diện điều hành thời gian thực cho **HyperDigitSystemPro** (SRS v3.3 mục 5.8, 5.8.1, 5.8.2), kết nối trực tiếp tới **MOD-03 Orchestrator** (`:5030`, REST API + SignalR `/hubs/digitization-ops`).

## Tính năng
- **KPI & Stepper 8 giai đoạn TT05** cập nhật real-time mỗi 5 giây qua SignalR `StageMetricsUpdated`.
- **Quản lý cụm Worker OCR (`MOD-02`) & Drawer Cấu hình Phân tải Hot-Reload:**
  - Thanh trượt `max_processes` khóa biên `[1, max_cpu_cores]` theo `cgroup v2`.
  - Cảnh báo cam khi vượt `recommended_max_processes`, cảnh báo đỏ khi ước tính RAM vượt `ram_safe_limit_gb`, xử lý chi tiết **HTTP 422**.
  - Chọn nhân CPU trong `cpu_allowed_list`, cấu hình `queue_prefetch`, `schedule_window`, chế độ **Drain** (`accept_new_jobs = false`).
- **Danh sách Jobs & Hủy Job an toàn (`CANCEL_JOB`).**
- **Quản lý DLQ (`ocr.queue.dlq`)** xem trước không xóa, **Retry DLQ** theo độ ưu tiên, và luồng cảnh báo trực tiếp từ SignalR.
- **Checklist Giám sát 3 Ca (Sáng / Chiều / Tối — UC-08.4).**

## Chạy Dev Local (nối thẳng MOD-03 Staging `10.10.10.7:5030`)
```powershell
cd services/mod08-ops-dashboard
npm.cmd run dev
# Mở trình duyệt: http://localhost:5173
```

## Deploy lên Staging (`http://10.10.10.7:8080`)
```powershell
cd services/mod08-ops-dashboard\scripts
powershell -ExecutionPolicy Bypass -File .\deploy-staging.ps1 -SshUser lamhn
```

