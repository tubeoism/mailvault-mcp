---
name: mailvault-profile
description: Lập hoặc cập nhật hồ sơ một khách hàng, dự án hoặc mảng dịch vụ từ kho email Mail Vault - tổng quan, dòng thời gian, đầu mối liên hệ, vấn đề thường gặp, cách xử lý và lập trường đã dùng, rủi ro/tranh chấp, việc còn mở - mọi nội dung đều có trích dẫn email gốc. Dùng khi người dùng nói "lập hồ sơ khách hàng", "tóm tắt quan hệ với khách hàng X", "hồ sơ dự án", "chúng ta đã làm gì cho ...", "client profile", "brief me on client X".
---

# Mail Vault — Hồ sơ khách hàng / dự án / mảng dịch vụ

Hồ sơ được viết **từ dữ liệu trong kho** (insight của từng luồng, các sự kiện có trích dẫn, danh sách luồng, đầu mối) để
đồng nghiệp nắm nhanh một khách hàng, một dự án hay một mảng dịch vụ và biết **cách xử lý đã dùng**. Mỗi lần lưu là một phiên
bản mới; phiên bản cũ được giữ.

## 1. Chọn đối tượng
- `get_setup_status`; nếu `analysis` còn nhiều luồng chưa phân tích, nói rõ hồ sơ sẽ thiếu và gợi ý **mailvault-curate**.
- `list_profiles` (lọc `kind` nếu người dùng đã nói rõ) → xác nhận đúng tên (khách hàng/dự án/mảng dịch vụ) và trạng thái:
  `Missing` (chưa có), `Current`, `Stale` (có dữ liệu mới chưa đưa vào). Hỏi tối đa 1–2 câu: đối tượng nào? có giới hạn giai
  đoạn hay trọng tâm nào không (vd. chỉ thuế, chỉ 2023–2024)?

## 2. Bảo đảm đủ dữ liệu
- `claim_profile` (`kind`, `name`) và đọc `Warnings`. (Khi `ai.combine_insights` bật, luồng chấm sau này đã có insight ngay
  lúc chấm điểm.) Nếu còn luồng đã phân tích mà **chưa có insight**, đề nghị chạy lượt
  insight cho riêng đối tượng này trước (nhanh hơn cả kho):
  `claim_insights` (`client: <tên>` hoặc `group`) → với mỗi luồng viết theo `Instructions` → `submit_insights`; lặp đến khi hết.
  Báo tiến độ ngắn gọn sau mỗi lô.
- Gọi lại `claim_profile` sau khi bổ sung.

## 3. Viết hồ sơ
Từ dữ liệu của `claim_profile` (không thêm hiểu biết bên ngoài), viết các mục Markdown:
- `overview` (bắt buộc), `timeline`, `contacts`, `recurring_issues`, `approaches`, `risks`, `open_items`.
- **Mỗi câu nêu sự kiện kết thúc bằng trích dẫn** `[E<id>/T<id>]` (sự kiện) hoặc `[T<id>]` (cả luồng) — chỉ dùng id có trong dữ liệu.
- `approaches` là phần giá trị nhất: vấn đề → cách xử lý/lập trường → căn cứ (văn bản pháp luật) → kết quả, viết để người khác
  áp dụng lại được.
- `contacts`: người theo tổ chức và vai trò thấy được trong email; không đoán chức danh; không nhận xét cá nhân.
- Có `Previous`: giữ phần còn đúng, cập nhật phần mới, đánh dấu điều đã thay đổi.
- Nói rõ chỗ dữ liệu không cho thấy (vd. "không thấy email xác nhận nghiệm thu").

Trình bày **mục overview** cho người dùng xem trước nếu họ muốn duyệt; sau đó `submit_profile`. Nếu bị từ chối vì trích dẫn
ngoài phạm vi, sửa đúng các trích dẫn được nêu rồi gửi lại.

## 4. Bàn giao
- `get_profile` để xác nhận đã lưu (phiên bản, trạng thái).
- Đề nghị `export_profile` (Markdown, hoặc `format: pdf` cho bản PDF có định dạng, trong `Output\Profiles`) hoặc chuyển thành tài liệu Word nếu người dùng cần gửi nội bộ.
- Nhắc: hồ sơ chứa dữ liệu khách hàng — chỉ chia sẻ trong phạm vi được phép.

## Không được làm
- Không sửa phân loại, KEEP/DELETE hay quy tắc trong skill này (chỉ ghi chú, gợi ý **mailvault-curate**).
- Không bịa sự kiện, con số, văn bản pháp luật; không đưa trích dẫn không có trong dữ liệu.
