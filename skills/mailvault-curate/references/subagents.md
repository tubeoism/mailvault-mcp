# Mail Vault — Chấm điểm song song bằng subagent

## Chạy song song bằng subagent (khi hàng đợi lớn)
- Tối đa **3** subagent cùng lúc: kho là SQLite, mỗi lần lưu giữ khóa ghi, nhiều agent hơn chỉ làm `submit_analysis` chậm đi.
- Mỗi subagent nhận một brief tự đủ (nó không thấy hội thoại này). Mẫu:
  > Chấm điểm luồng email Mail Vault qua MCP `mailvault-mcp`. Phạm vi: `claim_threads` với `client: "<tên>"` (hoặc
  > `project`/`group`/`threadIds`), `count` 1–3, `instructions: false` sau lần claim đầu. Với mỗi khối THREAD: chấm theo
  > INSTRUCTIONS, gọi `submit_analysis` với đủ mọi EmailId được liệt kê; `ERROR` thì sửa và nộp lại; `PARTIAL` là bình
  > thường. Luồng không làm được → `release_threads` với `reason`. Lặp đến khi `RemainingPending` = 0 hoặc sau khoảng
  > N phút. Chỉ dùng claim_threads, submit_analysis, release_threads, get_progress. Không chép mật khẩu/thông tin đăng
  > nhập vào phân tích. File tạm (nếu cần) chỉ ghi trong thư mục riêng `scratchpad/<tên-subagent>/`. Cuối cùng báo: số
  > luồng đã nộp, luồng đã release (lý do), lỗi.
- Chia phạm vi không chồng nhau giữa các subagent (mỗi subagent một khách hàng/dự án, hoặc một danh sách `threadIds`).
- Không đặt giới hạn cứng kiểu "tối đa 5 luồng" rồi để subagent claim thêm.
- Chế độ tự động của công cụ AI chặn `claim_threads`? Đề nghị người dùng cho phép các tool chấm điểm (xem mục "Quyền cho
  chế độ tự động" trong skill **mailvault-start**), không tìm cách lách.
- Chờ job (reclassify, scan…) bằng `get_job` với `waitSeconds: 45` (gọi lại khi còn Running), không dùng lệnh `sleep`.
