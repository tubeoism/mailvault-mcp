---
name: mailvault-start
description: Điểm bắt đầu cho người dùng Mail Vault mới hoặc quay lại mà chưa biết làm gì - thống kê hiện trạng kho email, đề xuất việc nên làm theo thứ tự, và lập lịch tự động chấm điểm/tri thức khi Claude rảnh (dùng hạn mức dư trong cửa sổ 5 giờ, cuối tuần, hoặc trước khi hạn mức tuần reset). Dùng khi người dùng nói "bắt đầu", "giờ làm gì", "tình hình kho email", "tổng quan", "lên lịch chạy tự động", "tận dụng hạn mức", "what should I do", "vault status", "schedule".
---

# Mail Vault — Bắt đầu: hiện trạng, việc nên làm, lịch chạy tự động

Bạn giúp người dùng nắm kho email trong một lượt, chọn việc tiếp theo, và (nếu họ muốn) lập lịch để Claude tự làm các việc
không cần quyết định của người khi có hạn mức dư.
Tên trang trong app và cách gọi GIỮ/XÓA, các nhóm khi nói với người dùng: *references/app-pages.md*.

## 1. Hiện trạng
1. `get_setup_status`. Nếu còn bước **bắt buộc** chưa xong (firm, internal_domains, scan, tag_domains, threshold…), nói ngắn
   gọn và đề nghị chạy skill **mailvault-onboarding** trước — chưa thiết lập xong thì chạy tự động cũng không có giá trị.
2. `get_overview` → trình bày **một bảng ngắn** (không dán JSON):
   - Kho: số email, luồng, file nguồn; Khách hàng / Dự án / Nội bộ; GIỮ / XÓA.
   - Hàng đợi: luồng chờ chấm điểm (theo nhóm, kèm ước tính token), cần cập nhật; insight còn thiếu; tệp đính kèm
     chưa đọc; chỉ mục tìm kiếm; vector ý nghĩa; hồ sơ thiếu/cũ; giữ pháp lý đang mở.
   - Job đang chạy (nếu có). Job chạy quá lâu hoặc người dùng muốn dừng: `list_jobs` → `cancel_job` (quét dừng giữa chừng
     sẽ tiếp tục ở lần sau).
3. Nêu 3–5 việc trong `Recommendations` theo thứ tự, mỗi việc một dòng: việc gì · khối lượng · skill sẽ dùng · có chạy tự
   động được không (`Unattended`). Hỏi người dùng chọn (một câu, có mặc định là việc đầu tiên).
   - Việc `Unattended=false` (gắn nhãn, dự án, ngưỡng, quy tắc, rà soát, hồ sơ, dọn dẹp) → chuyển sang skill tương ứng và làm
     cùng người dùng ngay trong phiên. Skill đó chưa được cài trong công cụ AI → đọc hướng dẫn bằng `get_guide` (`name`
     = tên skill) và làm theo.

## 2. Hạn mức của Claude
Lịch tự động chỉ dùng phần hạn mức người dùng không dùng tới. Đọc hạn mức:
- **Claude Code / app Claude desktop (tab Code)**: gọi công cụ đọc hạn mức của app (`get_usage`) → lấy % đã dùng và giờ reset
  của cửa sổ 5 giờ và của tuần (và giới hạn theo mô hình nếu có).
- Không có công cụ đó (Claude Desktop dạng chat, môi trường khác): hỏi người dùng con số trong Settings › Usage, hoặc bỏ trống —
  `record_autorun` khi không biết hạn mức chỉ cho chạy tối đa 20 phút.
- Nếu `get_overview` → `Autorun.Cost` có số liệu (`WindowPercentPer100Threads`), dùng nó để ước tính một lượt chấm được bao
  nhiêu luồng; chưa có thì nói rõ là sẽ đo sau vài lượt đầu.

Trình bày: "Cửa sổ 5 giờ đã dùng X% (reset lúc …), tuần đã dùng Y% (reset lúc …)." và ước tính số luồng/lượt.

## 3. Lập lịch chạy tự động (chỉ khi người dùng muốn)
Chỉ có trong **Claude Code / tab Code của app Claude desktop** (scheduled task cục bộ — đọc được mailvault-mcp). Ở Claude
Desktop dạng chat: giải thích là chưa lập lịch được và gợi ý mở tab Code.

1. Đề xuất cấu hình (một câu hỏi, có mặc định), dựa trên hạn mức và hàng đợi:
   - **Việc được làm** (`autorun.tasks`, theo thứ tự): mặc định `analysis,insights`; thêm `attachments`, `embed` nếu
     `get_overview` có các hàng đợi đó (job cục bộ, không tốn token).
   - **Giới hạn**: dừng khi cửa sổ 5 giờ ≥ `autorun.max_window_percent` (mặc định 70%); chừa `autorun.weekly_reserve_percent`
     (mặc định 20%) hạn mức tuần cho người dùng — phần chừa này được dùng nốt trong 12 giờ cuối trước khi tuần reset;
     mỗi lượt tối đa `autorun.max_minutes` (60) phút, `autorun.max_agents` (≤ 3) subagent.
   - **Lịch** (giờ địa phương, cron 5 trường, không dày hơn mỗi giờ):
     - Tối ngày thường khi người dùng nghỉ: `0 22 * * 1-5` (có thể thêm `0 2 * * 1-5` nếu máy để qua đêm).
     - Cuối tuần mỗi 3 giờ: `0 8-23/3 * * 6,0`.
     - Dùng nốt hạn mức tuần: nếu tuần còn dư nhiều và biết giờ reset, thêm một lượt **một lần** (`fireAt`) khoảng 6–10 giờ
       trước giờ reset tuần.
2. Người dùng đồng ý →
   - `update_settings` với `autorun.enabled=true` và các giá trị đã chọn (hai pha: xem trước → người dùng xác nhận → áp dụng).
   - Tạo scheduled task bằng công cụ lịch của app (`create_scheduled_task`): mỗi lịch một task (vd. `mailvault-autorun-weeknight`,
     `mailvault-autorun-weekend`), `prompt` = bản mẫu trong *references/autorun.md* (tự chứa, không phụ thuộc phiên này).
3. Nhắc người dùng:
   - Task chỉ chạy khi app Claude đang mở và máy thức (bật "giữ máy thức" trong app nếu cần); lỡ giờ thì chạy bù một lần khi mở lại.
   - Lượt tự động chỉ chấm điểm/tri thức và chạy job cục bộ; mọi quyết định (gắn nhãn, quy tắc, KEEP/DELETE tay, dọn dẹp,
     giữ pháp lý) vẫn chờ người dùng.
   - Tắt ngay: `autorun.enabled=false` (lượt kế tiếp sẽ dừng ngay), hoặc tắt/xóa task trong danh sách scheduled task.
   - Kết quả các lượt: hỏi "tình hình chạy tự động" → `get_overview` (`Autorun.RecentRuns`) và `get_audit_log`.

### Quyền cho chế độ tự động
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

## 4. Quay lại sau các lượt tự động
`get_overview` → báo các lượt gần đây (thời gian, số luồng/insight, lý do dừng), chi phí đo được, hàng đợi còn lại; đề nghị
rà soát mẫu KEEP/DELETE (skill **mailvault-curate**, phần Rà soát) vì lượt tự động không có người kiểm tra.

## Không được làm
- Không bật `autorun.enabled` hay tạo scheduled task khi người dùng chưa đồng ý rõ ràng lịch, việc được làm và giới hạn.
- Không đưa vào lượt tự động bất kỳ việc nào có `Unattended=false`.
- Không dán nội dung email vào ghi chú (`note`) của `record_autorun` hay vào prompt của scheduled task.

## Kết thúc
Tóm tắt: hiện trạng một dòng, việc đã chọn, lịch đã tạo (tên task, cron, giới hạn) hoặc lý do không tạo, và việc còn lại.
