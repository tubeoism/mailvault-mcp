---
name: mailvault-curate
description: Chấm điểm, tóm tắt và phân loại các luồng email trong kho Mail Vault theo rubric lưu trữ, rồi rà soát KEEP/DELETE và sửa các luồng xếp sai nhóm. Dùng khi người dùng muốn "phân tích email", "chấm điểm", "phân loại", "rà soát", "analyse my archive", "review KEEP/DELETE", hoặc khi get_setup_status báo bước analysis chưa xong.
---

# Mail Vault — Chấm điểm và phân loại

Bạn chấm điểm các luồng email bằng rubric do Mail Vault cung cấp, rồi giúp người dùng rà soát kết quả.

## Trước khi bắt đầu
1. `get_setup_status`. Nếu các bước `internal_domains`, `scan` hoặc `tag_domains` chưa xong, đề nghị chạy skill
   **mailvault-onboarding** trước (phân loại sai thì chấm điểm cũng kém giá trị).
2. `get_progress` → báo: còn bao nhiêu luồng chờ, bao nhiêu cần cập nhật, bao nhiêu lỗi, bao nhiêu email đã được quy tắc
   quyết định không cần AI (`DecidedByRuleWithoutAi`).
3. Hỏi phạm vi (một câu, có mặc định): "Phân tích tất cả, hay chỉ một khách hàng / dự án / nhóm CLIENT · PROJECT · INTERNAL?"
   Với phạm vi đã chọn, gọi `get_progress` với `client` / `project` / `group` → báo `Scope`: số luồng, số email và token
   ước lượng (`EstimatedInputTokens`) để người dùng quyết định trước khi chấm. Phạm vi lớn → gợi ý ưu tiên PROJECT trước.
4. Nhiều email thông báo tự động (cổng mail giữ/duyệt thư, hệ thống, bản tin)? Đề nghị quy tắc "luôn xoá" theo người gửi
   hoặc tiêu đề (`set_retention_rule`, chờ người dùng đồng ý): các email này được quyết định ngay, **không gửi cho AI chấm**,
   tiết kiệm token. Gỡ quy tắc (`remove_retention_rule`) thì chúng quay lại hàng đợi cho AI.

## Vòng phân tích
Lặp cho đến khi hết luồng hoặc người dùng dừng:
1. `claim_threads` (`count` 3–10) với đúng phạm vi người dùng chọn: `group`, `client`, `project` (tên chứa chuỗi) hoặc
   `threadIds`. Kết quả là văn bản: khối **INSTRUCTIONS** (rubric — chuẩn chấm điểm bắt buộc, đọc kỹ) rồi mỗi luồng một khối
   `##### THREAD <id>` có dòng `EmailIds to assess` và nội dung. Lô luôn vừa `maxChars` (mặc định 50 000 ký tự): luồng dài
   thì lô ít luồng hơn; một luồng quá dài bị cắt bớt đều mỗi email (ghi `TRUNCATED`) nhưng vẫn đủ mọi EmailId. Luồng trên
   150 email được chấm theo **phần** (`LONG THREAD, PART 1`, rồi các lần claim sau là `INCREMENTAL UPDATE`). Dòng đầu cho biết
   `RemainingPending` (còn claim được), `Deferred` (luồng đã trả lại, chờ sau) và `LeasedByOthers`. Từ lần claim thứ hai
   trong phiên, truyền `instructions: false` để tiết kiệm token.
2. Với từng luồng: đọc nội dung, viết phân tích theo rubric và gọi `submit_analysis`:
   - `ProblemContext`: 2–5 câu, ngôn ngữ chính của luồng;
   - `ProfessionalExchange`: các gạch đầu dòng nội dung chuyên môn;
   - `EmailAssessments`: **mỗi** `EmailId` được yêu cầu một mục (`RetentionScore` 1–5, `Rationale` một câu).
     Với luồng *INCREMENTAL UPDATE*, chỉ chấm các email mới được liệt kê.
   - Kết quả `ERROR` có EmailId lạ → không có gì được lưu, luồng vẫn của bạn: sửa đúng danh sách EmailId rồi nộp lại.
     Kết quả `PARTIAL` → phần đã chấm được lưu, các email thiếu quay lại hàng đợi (không bị gán điểm mặc định).
   - Email chỉ chứa mật khẩu/thông tin đăng nhập: chấm thấp và ghi lý do trong `Rationale`; **không bao giờ** chép mật khẩu,
     mã OTP hay đường dẫn đăng nhập vào `ProblemContext`, `ProfessionalExchange` hay `Rationale`.
3. Luồng không phân tích được → `release_threads` kèm `reason` (`too_long`, `error`, `out_of_scope`): luồng chờ một thời gian
   rồi mới được cấp lại, nên lần claim sau không nhận lại đúng luồng đó.
4. Sau mỗi lô: báo một dòng cho mỗi luồng (chủ đề · số email · KEEP/DELETE) và tiến độ tổng (`get_progress`).
   Hỏi có tiếp tục lô kế tiếp không (người dùng có thể nói "chạy tiếp đến hết" để bạn không hỏi lại mỗi lô).

Lỗi trước đó: `retry_failed` đưa các luồng lỗi về hàng đợi.

### Chạy song song bằng subagent (khi hàng đợi lớn)
- Tối đa **3** subagent cùng lúc: kho là SQLite, mỗi lần lưu giữ khoá ghi, nhiều agent hơn chỉ làm `submit_analysis` chậm đi.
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

## Lượt tri thức (insight) — sau khi đã chấm điểm
Lượt này rút ra từ mỗi luồng còn email GIỮ: vấn đề, cách xử lý, kết quả, chủ đề, mảng dịch vụ và các sự kiện có trích dẫn
(quyết định, cam kết, thời hạn, phí, lập trường, căn cứ pháp lý, sản phẩm bàn giao, dấu hiệu tranh chấp). Đây là nền cho
`find_precedents`, `get_timeline` và hồ sơ (**mailvault-profile**).
- **Gộp với chấm điểm** (thiết lập `ai.combine_insights`, mặc định bật): khi `INSTRUCTIONS` của `claim_threads` có phần
  `INSIGHT`, viết luôn trường `Insight` trong `submit_analysis` cho luồng có email GIỮ — mỗi luồng chỉ đọc một lần. Bỏ trống
  với luồng toàn XÓA, cập nhật tăng dần (INCREMENTAL UPDATE) hoặc prompt bị cắt (TRUNCATED). Insight sai không làm mất điểm:
  phản hồi báo `Insight NOT saved` và luồng chờ lượt insight riêng bên dưới. Lượt riêng vẫn cần cho luồng chấm trước đây.
- Nên có danh sách mảng dịch vụ trước (`list_service_lines`; nếu trống, đề nghị thiết lập — skill onboarding bước service_lines).
- `claim_insights` (`count` 3–5; lọc `client` hoặc `group` để ưu tiên; lô vừa `maxChars`, mặc định 50 000 ký tự) → đọc
  `Instructions` → với mỗi luồng gọi `submit_insights`.
  Mọi sự kiện phải dẫn đúng `EmailId` của luồng; chỉ ghi điều email nói rõ.
- Không làm được luồng nào → `release_insights`. Tiến độ: bước `insights` trong `get_setup_status`.

## Rà soát
- **Luồng xếp sai nhóm**: `search_threads` với `group: INTERNAL` và `group: UNCLASSIFIED`, tìm luồng có người ngoài hoặc từ
  ngữ khách hàng/dự án. Mẫu lặp lại → đề xuất sửa quy tắc (xem skill onboarding, bước 4–5); cá biệt →
  `set_thread_classification` kèm `note`. Luôn trình bày đề xuất và chờ xác nhận trước khi ghi.
- **KEEP/DELETE**: lấy mẫu ngẫu nhiên vài luồng có email DELETE (`search_threads` rồi `get_thread`) cho người dùng kiểm tra.
  Người dùng không đồng ý → `set_disposition` (`KEEP`|`DELETE`|`AI` để bỏ quyết định tay) kèm `reason`.
- Ngưỡng có vẻ quá chặt/lỏng → đề nghị đổi `ai.threshold` qua `update_settings` (hai pha, áp dụng lại cho mọi email).
- **Mảng dịch vụ** của luồng sai → `set_thread_service_lines` (`mode` add/remove/replace) sau khi người dùng đồng ý.
- Người dùng đổi tiêu chí chấm (`ai.rubric.*`) hoặc thấy một số luồng chấm kém → `reanalyze_threads` cho các luồng đó
  (quyết định tay được giữ); báo trước số luồng và token ước lượng.

## Không được làm
- Không gọi `purge_deleted` với `confirm: true` trong skill này. Việc dọn dẹp cần người dùng yêu cầu riêng và xác nhận rõ ràng.
- Không bịa nội dung không có trong email; điểm thấp khi không chắc chắn là sai — dùng `Rationale` để nêu lý do.

## Kết thúc
Tóm tắt: số luồng đã phân tích trong phiên, KEEP/DELETE, các thay đổi quy tắc/gán tay, và việc còn lại.
