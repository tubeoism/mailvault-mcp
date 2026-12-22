---
name: mailvault-cleanup
description: Dọn kho email Mail Vault có kiểm soát - xem chính sách lưu trữ, thống kê email bị đánh giá XÓA, kiểm tra giữ pháp lý và mẫu ngẫu nhiên, rồi mới xóa bản .eml trong workspace sau hai lần xác nhận. Dùng khi người dùng muốn "dọn dẹp", "xóa email rác", "giải phóng dung lượng", "purge", "clean up the archive".
---

# Mail Vault — Dọn kho có kiểm soát

Xóa bản `.eml` trong workspace là **không hoàn tác được** (file `.pst` gốc không bao giờ bị động đến; cơ sở dữ liệu được sao
lưu trước khi dọn). Mục tiêu là chỉ xóa những gì người dùng thật sự không cần — kể cả cho tra cứu và bằng chứng sau này.

## 1. Kiểm tra điều kiện
- `get_setup_status`: bước `analysis` nên xong; nếu còn nhiều luồng chưa phân tích, đề nghị chạy **mailvault-curate** trước.
- `get_settings`: nếu `retention.purge_enabled` = `false` (giữ ở tầng lạnh), giải thích rằng chính sách hiện tại **không cho
  dọn** và lợi ích của tầng lạnh (vẫn đối chứng được khi tranh chấp). Chỉ khi người dùng muốn đổi chính sách mới dùng
  `update_settings` (hai pha) — và chỉ sau khi họ xác nhận rõ.
- `list_holds`: nhắc rằng email trong các hold đang mở sẽ được giữ lại.

## 2. Xem trước
- `purge_deleted` không kèm token → xem trước: số email và dung lượng sẽ xóa, số được giữ vì legal hold (`KeptByLegalHold`),
  số chưa xóa được vì luồng chưa phân tích xong, và `ConfirmToken` cho đúng tập email này.
- Lấy mẫu ngẫu nhiên 5–10 luồng toàn email XÓA (`search_threads` với `disposition: ALL_DELETE`, `sample: true`, rồi `get_thread`),
  cho người dùng xem tiêu đề/tóm tắt/lý do. Email nào cần giữ → `set_disposition` (`KEEP`, kèm `reason`; trên 20 email thì hai pha,
  gọi lại với `confirmToken` sau khi họ đồng ý), rồi xem trước lại (token cũ không còn đúng). Nếu cả một nhóm bị chấm thấp sai, đề nghị chỉnh ngưỡng hoặc phân tích lại.
- Khuyên xuất báo cáo trước (`start_export` tạo `Disposition_Audit_Log.xlsx`) để có hồ sơ những gì đã xóa; nếu người dùng
  muốn mở lại email GIỮ trong Outlook, `start_export_pst` đóng gói chúng thành file `.pst` mới; dùng Thunderbird/Apple
  Mail thì `start_export_mbox` ghi chúng thành các file `.mbox` (mỗi khách hàng/dự án một file). Chờ job bằng `get_job`
  (`waitSeconds: 45`).
- Kiểm tra toàn vẹn trước khi xóa: `start_verify` (đối chiếu từng thư mục PST với kho, file `.eml`, luồng, độ phủ AI; tạo
  `Reconciliation_Report_*.xlsx`) — có lỗi mở thì xử lý trước, đừng dọn.
- Email do quy tắc "luôn xóa" quyết định (thông báo tự động…) cũng thuộc diện dọn; xem lại danh sách quy tắc
  (`list_retention_rules`) cùng người dùng trước khi dọn.

## 3. Dọn (chỉ khi người dùng đồng ý hai lần)
1. Trình bày con số cuối cùng và hỏi: "Xóa vĩnh viễn N bản .eml khỏi workspace? Không hoàn tác được." — chờ "đồng ý".
2. Hỏi lại một lần nữa, nêu rõ thư mục workspace. Chỉ khi người dùng xác nhận lần hai mới gọi lại `purge_deleted` với `confirmToken` của lần xem trước (token chỉ áp dụng đúng tập email đã xem, hết hạn sau 15 phút).
3. Báo kết quả: số đã xóa, file sao lưu cơ sở dữ liệu, và `Failed` (tệp đang mở/bị khóa nên được giữ nguyên, lần dọn sau thử lại).

## Không được làm
- Không gọi `purge_deleted` với `confirmToken` khi chưa có hai lần đồng ý rõ ràng trong cuộc trò chuyện này.
- Không release legal hold để dọn được nhiều hơn.
