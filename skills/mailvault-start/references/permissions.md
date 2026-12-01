# Mail Vault — Quyền cho chế độ tự động

## Quyền cho chế độ tự động
Ở chế độ tự động (auto mode) hoặc trong scheduled task, công cụ AI có thể chặn hoặc hỏi lại từng lần gọi tool. Đề nghị người
dùng cho phép sẵn các tool chấm điểm và tra cứu của Mail Vault — chỉ là các tool không xóa gì (tool xóa/gỡ đều được đánh dấu
destructive và vẫn phải hỏi). Trong Claude Code: thêm vào `permissions.allow` của `~/.claude/settings.json` (người dùng tự
sửa, hoặc nhờ bạn sửa khi họ đồng ý):
```json
"mcp__mailvault-mcp__claim_threads", "mcp__mailvault-mcp__submit_analysis", "mcp__mailvault-mcp__release_threads",
"mcp__mailvault-mcp__claim_insights", "mcp__mailvault-mcp__submit_insights", "mcp__mailvault-mcp__release_insights",
"mcp__mailvault-mcp__record_autorun", "mcp__mailvault-mcp__get_overview", "mcp__mailvault-mcp__get_progress",
"mcp__mailvault-mcp__get_job", "mcp__mailvault-mcp__get_setup_status"
```
Không tự ý thêm quyền cho tool ghi khác (gắn nhãn, quy tắc, purge, giữ pháp lý).
