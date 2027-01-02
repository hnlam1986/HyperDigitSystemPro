---
description: Quy tắc tự động cập nhật tài liệu SAD & SRS cho Dự án Số hóa (HyperDigitSystemPro) khi có thay đổi kiến trúc, hạ tầng hoặc cấu hình triển khai.
---

# Quy tắc đồng bộ Tài liệu Kiến trúc (SAD & SRS) — HyperDigitSystemPro

Mọi thay đổi liên quan đến **kiến trúc kỹ thuật, hạ tầng máy chủ, quy hoạch IP/cổng, Docker Compose/Portainer, CSDL (PostgreSQL), Object Storage S3 (RustFS), Message Queue (RabbitMQ), Cache (Redis/Redis Insight), hợp đồng dữ liệu (`contracts/`) hoặc quy trình triển khai/vận hành** của Dự án Số hóa (`HyperDigitSystemPro`) **BẮT BUỘC** phải tự động cập nhật đồng bộ vào cả 2 tài liệu chính thức sau:

1. **SAD (Software Architecture Document):**
   `D:\HYPERBPO\InternalTool\HyperDigitSystemPro\Documents\SAD_He_Thong_So_Hoa_TT05_v1_0.docx`
2. **SRS (Software Requirements Specification):**
   `D:\HYPERBPO\InternalTool\HyperDigitSystemPro\Documents\SRS_He_Thong_So_Hoa_TT05_v3_3.docx`

## Yêu cầu khi cập nhật 2 file `.docx`
- **Bảo toàn định dạng gốc:** Chỉnh sửa bằng `python-docx` ở cấp độ run/paragraph để giữ nguyên 100% font (Arial/Consolas), bảng biểu, bullet styles và toàn bộ hình ảnh nhúng (`word/media/*`). Sao lưu tạm trước khi ghi và kiểm tra lại số lượng hình ảnh/nội dung sau khi lưu.
- **Bảo mật:** Tuyệt đối **không** ghi mật khẩu, access secret, API key dạng plaintext vào file `.docx`; chỉ tham chiếu đường dẫn file `.env` (quyền `600`) trên máy chủ.
- **Cập nhật lịch sử/phiên bản:** Cập nhật ngày chỉnh sửa hoặc ghi chú Revision ở bảng thông tin đầu tài liệu (`T0`) để luôn theo dõi được thay đổi kiến trúc mới nhất.
- **Môi trường hạ tầng Staging hiện hành:** Máy chủ `ubuntusrv` (`10.10.10.7`, SSH alias `ubuntu_srv_local`, Ubuntu 26.04.1 LTS, `/opt/docker/`: Portainer CE `9443`/`9000`, PostgreSQL 16 `5432`, RustFS v1.1.0 Apache 2.0 `9002:9000` & Console `9001/rustfs/console/`, RabbitMQ 4.4.2 `5672`/`15672`, Redis 7.4 `6379` + Redis Insight `5540`).

## Quy tắc gợi ý lệnh Deploy Staging (`scripts/deploy-all-staging.ps1`)
- **Chỉ gợi ý đúng các MOD có thay đổi:** Khi gợi ý lệnh triển khai lên Staging (`10.10.10.7`), nếu đợt thay đổi chỉ tác động một phần các service (`mod02`, `mod03`, `core-api`, `web-portal`), **BẮT BUỘC** chỉ định tham số `-Services <danh_sách_mod_thay_đổi>` (ví dụ: `-Services mod03`, `-Services mod02`, hoặc `-Services core-api,web-portal`).
- **Chỉ gợi ý deploy toàn bộ** (bỏ `-Services`) khi cả 4 service đều có thay đổi thực tế.
- Nếu chỉ sửa ứng dụng desktop `HyperScanningPro` (MOD-01) mà không sửa backend/portal trên Staging thì ghi rõ không cần chạy script deploy Staging, chỉ cần chạy bản build `HyperScanningPro.exe` mới.
