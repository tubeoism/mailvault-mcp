# Mail Vault — Tìm kiếm: chỉ mục, tệp đính kèm, theo ý nghĩa

## 3b. `search_index` — Chỉ mục tìm kiếm
Workspace tạo trước khi có tính năng tìm kiếm cần dựng chỉ mục một lần: `start_reindex` (job nền, có thể mất vài phút với
kho lớn) → `get_job`. Email mới được đưa vào chỉ mục tự động khi quét.

## 3c. `attachments` — Nội dung tệp đính kèm (tùy chọn, nên làm)
`start_extract_attachments` (job nền, chạy tiếp được nếu dừng giữa chừng) đọc chữ trong PDF, Word, Excel, PowerPoint, file
văn bản và email đính kèm để tìm kiếm và để AI dùng khi phân tích. Không có OCR: PDF scan/ảnh chụp sẽ ở trạng thái `empty`.
Kho lớn có thể chạy theo lô (`maxEmails`). File lớn hơn `attachments.max_mb` (mặc định 25 MB) được ghi nhận nhưng không đọc.

## 3d. `semantic` — Tìm theo ý nghĩa (tùy chọn, làm sau khi chấm điểm)
Vector được tính lại khi tóm tắt AI đổi, nên chạy `start_embed` sau bước `analysis` để khỏi tính hai lần.
Cho phép tìm được cả cách diễn đạt khác và tiếng Anh/Việt lẫn nhau ("transfer pricing" ↔ "giao dịch liên kết"), chạy hoàn toàn
trên máy bằng mô hình `multilingual-e5-small` **đi kèm bộ cài** (không cần tải, không gửi văn bản ra ngoài):
1. `semantic_status` → nếu `ModelReady` là false: mô hình đi kèm bị thiếu — đề nghị người dùng cài lại app (tìm theo từ khóa vẫn
   dùng được). Chỉ dùng `update_settings` (`semantic.model_dir`, hai pha) khi người dùng muốn trỏ sang mô hình khác.
2. Giải thích lợi ích, rồi `start_embed` (job nền) và `get_job waitSeconds=45`. Mặc định bỏ qua luồng mà mọi email đều XÓA;
   chỉ khi người dùng muốn tìm cả trong các luồng đó mới chạy `start_embed includeDeleted=true` (lâu hơn).
