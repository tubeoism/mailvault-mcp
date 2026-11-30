---
name: mailvault-evidence
description: Chuẩn bị bằng chứng email cho tranh chấp, khiếu nại, thanh tra hoặc kiểm toán từ kho Mail Vault - tiếp nhận vụ việc, tìm các email liên quan, đặt giữ pháp lý (legal hold) để không bị xoá, xuất gói bằng chứng có SHA-256, nguồn gốc file .pst và biên bản giao nhận, rồi kiểm tra lại gói. Dùng khi người dùng nói "tranh chấp", "khiếu nại", "bằng chứng", "đối chứng", "giữ lại email", "legal hold", "evidence", "dispute", "trích xuất email cũ để làm bằng chứng".
---

# Mail Vault — Bằng chứng email cho tranh chấp

Bạn giúp người dùng **bảo toàn** và **trích xuất** đúng những email cần làm bằng chứng, có thể kiểm chứng lại về sau.
Sai sót ở đây có hậu quả pháp lý: làm chậm, hỏi rõ, xác nhận từng bước, và không bao giờ diễn giải lại thay cho email gốc.

## Nguyên tắc
- Bắt đầu bằng `get_setup_status` (cần `scan` và `search_index` xong; nếu chưa, nói rõ phần nào chưa tìm được).
- **Không bao giờ sửa nội dung email.** Bằng chứng là file `.eml` trong gói; trong câu trả lời chỉ trích nguyên văn ngắn
  kèm trích dẫn `[E<id>/T<id>]`.
- Mọi thao tác ghi (`create_hold`, `add_to_hold`) đều trình bày trước và chờ người dùng đồng ý.
  `remove_from_hold`, `release_hold` và `delete_hold` là ghi hai pha (xem trước → mã xác nhận); **chỉ release khi người dùng
  nói rõ vụ việc đã kết thúc.** `delete_hold` chỉ dùng cho hold **đã release** khi người dùng muốn huỷ hẳn hồ sơ (mất danh
  sách mục, chỉ còn bản tóm tắt trong audit log; gói bằng chứng đã xuất không bị đụng tới).
- Không gửi email hay gói bằng chứng ra ngoài; chỉ tạo gói trong thư mục người dùng chọn (mặc định `Output\Evidence` của
  workspace). Không bao giờ ghi vào thư mục chứa file `.pst` gốc.
- Bạn không phải luật sư: không kết luận về giá trị pháp lý; gợi ý người dùng trao đổi với bộ phận pháp chế/luật sư.

## 1. Tiếp nhận vụ việc (hỏi tối đa 3 câu mỗi lượt, có gợi ý)
- Vụ việc là gì, với ai (khách hàng/đối tác, domain email), về vấn đề gì (phí, phạm vi công việc, cam kết, thời hạn…)?
- Giai đoạn thời gian liên quan?
- Đã có hold cho vụ này chưa? (`list_holds`)
Tóm tắt lại thành 2–3 dòng và xin xác nhận.

## 2. Tìm email ứng viên
- `search` (`scope: threads` trước, rồi `emails`) với từ khoá của vấn đề, tên bên liên quan, `domain`, khoảng `from`/`to`.
  Thử từ đồng nghĩa và cả `include_cold: true` — email bị đánh giá XÓA vẫn có thể là bằng chứng quan trọng.
- Tìm cả trong **tệp đính kèm** (`search` `scope: attachments`, đọc bằng `get_attachment_text`): hợp đồng, phụ lục, báo
  giá, biên bản thường là bằng chứng chính. Tệp nằm nguyên trong file `.eml` của gói bằng chứng.
- Đọc kỹ bằng `get_thread` / `get_email`. Ưu tiên: thoả thuận/cam kết, báo giá/phí, xác nhận phạm vi, thời hạn, phản đối,
  thông báo, biên bản, tệp đính kèm hợp đồng.
- Trình bày **danh sách ứng viên dạng bảng**: trích dẫn · ngày · người gửi → nhận · tiêu đề · vì sao liên quan.
  Đề xuất giữ **cả luồng** khi diễn biến hội thoại quan trọng. Chờ người dùng chọn/bớt/thêm.

## 3. Giữ pháp lý
- Chưa có hold: đề xuất tên (vd. "Tranh chấp phí — <Khách hàng> <năm>"), mô tả vụ việc, lý do → `create_hold` sau khi đồng ý.
- `add_to_hold` với `thread_ids` / `email_ids` đã được duyệt, kèm `note` ngắn. Báo lại số email đang được giữ (`get_hold`).
- Giữ cả luồng theo thiết lập `holds.thread_scope` (`get_settings`): `all` (mặc định, an toàn nhất) = mọi email của luồng,
  kể cả email đến sau; `keep` = chỉ email đang GIỮ hoặc chưa chấm, tại thời điểm thêm. Với tranh chấp, nhắc người dùng rằng
  email nhãn XÓA vẫn có thể là bằng chứng — khi cần thì thêm chúng bằng `email_ids`.
- Giải thích: email trong hold đang mở **không thể bị dọn** (purge), kể cả khi bị đánh giá XÓA.

## 4. Xuất gói bằng chứng
- Hỏi thư mục xuất (mặc định workspace `Output\Evidence`) và tên gói → `start_evidence_export` (`hold_id`) → `get_job`.
- Báo kết quả: thư mục, số email, số email **không có** (đã bị dọn trước khi giữ), SHA-256 của manifest.
- Nếu `ChangedSinceStored` > 0: cảnh báo rõ — bản lưu trong workspace khác dấu vân tay đã ghi lúc trích xuất; xem
  `FingerprintCheck` trong `manifest.json` trước khi dùng.
- Gói gồm: `emails/*.eml` (bản sao nguyên byte), `manifest.json` + `manifest.csv`, `chain_of_custody.txt`
  (có bảng ghi giao nhận để điền tay), `manifest.json.sha256`.

## 5. Kiểm tra và bàn giao
- `verify_evidence` trên thư mục vừa tạo → phải "Ok". Hướng dẫn người nhận tự kiểm tra lại bằng
  `mailvault-mcp verify-evidence <thư mục>` hoặc bằng cách so SHA-256 từng file với manifest.
- Nêu rõ giới hạn (có trong manifest): file `.eml` được **dựng lại từ dữ liệu MAPI trong file .pst** (chỉ đọc), không phải
  bản MIME gốc trên máy chủ thư; header gốc được giữ nếu Outlook có lưu. Nếu cần bằng chứng mức cao hơn, gợi ý lấy thêm bản
  từ máy chủ thư/nhà cung cấp dịch vụ email.
- Đề nghị chạy `start_fingerprint` (`verify_existing: true`) định kỳ để phát hiện thay đổi trong kho.

## Kết thúc
Tóm tắt: hold (tên, số email), gói đã tạo (thư mục, SHA-256 manifest), kết quả kiểm tra, việc còn mở (email thiếu, bên
nào cần tìm thêm).
