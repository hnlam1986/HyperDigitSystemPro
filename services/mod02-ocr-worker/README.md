# MOD-02 — OCR, Split & PDF/A-2b MRC Engine

Dịch vụ Worker nền phân tán (Python 3.11 + ONNX Runtime + OpenCV + ReportLab/pikepdf + `veraPDF CLI`) triển khai theo **SRS v3.3** & **SAD v1.0** chuẩn Thông tư 05/2025/TT-BNV.

## Tính năng chính
1. **Xác thực toàn vẹn đầu vào:** Tải `manifest.json` và ảnh từ RustFS (S3) bucket `raw-scan` qua `boto3` (path-style S3), kiểm tra SHA-256 từng trang (sai → DLQ `ERR_CHECKSUM_MISMATCH`).
2. **Tách bộ tự động 3 tầng:**
   - Tầng 1: Barcode / Patch-code / cờ tách thủ công từ `manifest.json` (`0.99`).
   - Tầng 2: Rule/Heuristic trang đầu văn bản hành chính theo NĐ 30/2020/NĐ-CP (Quốc hiệu, Tiêu ngữ, Số ký hiệu, Tên loại văn bản, khối chữ ký cuối trang trước).
   - Tầng 3: Bộ chấm điểm layout + giao diện plugin ONNX `PageClassifierPlugin` (`page_classifier.onnx`). Gắn `low_confidence_flag = true` nếu `split_confidence < 0.95`.
3. **OCR đa ngôn ngữ offline (Việt, Anh, Pháp, Nga):** `PP-OCRv6 Medium Det` ONNX → `LanguageRouter` → `VieSVTR v7` (Việt) / `PP-OCR Latin & Cyrillic` ONNX.
4. **Trích xuất Metadata & Bbox chuẩn MOD-04:** 5 khóa `snake_case` (`so_ky_hieu`, `co_quan_ban_hanh`, `ngay_ban_hanh` `dd/MM/yyyy`, `trich_yeu`, `loai_van_ban`) + `bbox_norm: [x1, y1, x2, y2]` trong `[0.0, 1.0]`.
5. **Nén MRC thích ứng PDF/A-2b & `veraPDF`:** Tách 3 lớp nền/tiền cảnh/mặt nạ (giữ màu ≥24-bit, lớp text UTF-8 ẩn, ICC sRGB OutputIntent & XMP PDF/A-2b), ép `≤ 200 KB/trang A4` (quy đổi diện tích với A3–A0; vượt ngưỡng gắn `SIZE_EXCEEDED_WARN`). Kiểm định bắt buộc `veraPDF --flavour 2b` + thử 1 lần fallback ICC sRGB, nếu vẫn fail → DLQ `ERR_VERAPDF_FAILED`.
6. **Điều khiển phân tải & Hủy job an toàn:** Heartbeat 10s (TTL 30s) đọc cgroup v2 → Host; hot-reload qua RabbitMQ `ops.control.topic` + `os.sched_setaffinity`; self-clamp + cảnh báo `CONFIG_CLAMPED_WARN`; kiểm tra `mod02:job:{job_id}:cancel` trước mỗi trang để dừng sạch, dọn `/var/tmp/ocr-nvme/{job_id}` và xóa object upload dở trên `pdfa-clean`.

## Thư mục Models ONNX offline (`/opt/mod02/models`)
Đặt các tệp model ONNX nội bộ (mount read-only vào container):
- `ppocrv6_medium_det.onnx` — Text line detector (`PP-OCRv6 Medium Det`, hỗ trợ fallback tên tệp `ppocr_det.onnx`)
- `viesvtr_v7_rec.onnx` + `viesvtr_v7_dict.txt` — Nhận dạng tiếng Việt (`VieSVTR v7`)
- `ppocr_latin_rec.onnx` + `ppocr_latin_dict.txt` — Nhận dạng tiếng Anh & Pháp
- `ppocr_cyrillic_rec.onnx` + `ppocr_cyrillic_dict.txt` — Nhận dạng tiếng Nga
- `page_classifier.onnx` *(tùy chọn)* — Tầng 3 phân loại ranh giới trang

## Chạy kiểm thử cục bộ
```powershell
cd services/mod02-ocr-worker
.\.venv\Scripts\pytest.exe -v
```

## Đóng gói & Triển khai LAN Offline 100%
```bash
# Trên máy build staging
docker build -t hyperbpo/mod02-ocr-worker:1.0.0 services/mod02-ocr-worker
docker save hyperbpo/mod02-ocr-worker:1.0.0 -o mod02-ocr-worker-1.0.0.tar
sha256sum mod02-ocr-worker-1.0.0.tar > mod02-ocr-worker-1.0.0.tar.sha256

# Trên Node Worker OCR Ubuntu Server LTS (Air-Gapped)
sha256sum -c mod02-ocr-worker-1.0.0.tar.sha256
docker load -i mod02-ocr-worker-1.0.0.tar
docker compose -f docker-compose.worker.yml up -d
```

