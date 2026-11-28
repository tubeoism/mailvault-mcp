---
name: mailvault-curate
description: Chấm điểm, tóm tắt và phân loại các luồng email trong kho Mail Vault theo rubric lưu trữ, rồi rà soát KEEP/DELETE và sửa các luồng xếp sai nhóm. Dùng khi người dùng muốn "phân tích email", "chấm điểm", "phân loại", "rà soát", "analyse my archive", "review KEEP/DELETE", hoặc khi get_setup_status báo bước analysis chưa xong.
---

# Mail Vault — Chấm điểm và phân loại

Bạn chấm điểm các luồng email bằng rubric do Mail Vault cung cấp, rồi giúp người dùng rà soát kết quả.

## Trước khi bắt đầu
1. `get_setup_status`. Nếu các bước `internal_domains`, `scan` hoặc `tag_domains` chưa xong, đề nghị chạy skill
   **mailvault-onboarding** trước (phân loại sai thì chấm điểm cũng kém giá trị).
2. `get_progress` → báo: còn bao nhiêu luồng chờ, bao nhiêu cần cập nhật, bao nhiêu lỗi.
3. Hỏi phạm vi (một câu, có mặc định): "Phân tích tất cả, hay ưu tiên nhóm CLIENT / PROJECT / INTERNAL? Mỗi lô bao nhiêu
   luồng (mặc định 5)?"

## Vòng phân tích
Lặp cho đến khi hết luồng hoặc người dùng dừng:
1. `claim_threads` (`count` 3–10, `group` nếu có). Kết quả là văn bản: khối **INSTRUCTIONS** (rubric — chuẩn chấm điểm bắt
   buộc, đọc kỹ) rồi mỗi luồng một khối `##### THREAD <id>` có dòng `EmailIds to assess` và nội dung. Lô luôn vừa
   `maxChars` (mặc định 50 000 ký tự): luồng dài thì lô ít luồng hơn; một luồng quá dài bị cắt bớt đều mỗi email (ghi
   `TRUNCATED`) nhưng vẫn đủ mọi EmailId. Từ lần claim thứ hai trong phiên, truyền `instructions: false` để tiết kiệm token.
2. Với từng luồng: đọc nội dung, viết phân tích theo rubric và gọi `submit_analysis`:
   - `ProblemContext`: 2–5 câu, ngôn ngữ chính của luồng;
   - `ProfessionalExchange`: các gạch đầu dòng nội dung chuyên môn;
   - `EmailAssessments`: **mỗi** `EmailId` được yêu cầu một mục (`RetentionScore` 1–5, `Rationale` một câu).
     Với luồng *INCREMENTAL UPDATE*, chỉ chấm các email mới được liệt kê.
3. Luồng không phân tích được (quá dài, lỗi) → `release_threads` để trả lại hàng đợi.
4. Sau mỗi lô: báo một dòng cho mỗi luồng (chủ đề · số email · KEEP/DELETE) và tiến độ tổng (`get_progress`).
   Hỏi có tiếp tục lô kế tiếp không (người dùng có thể nói "chạy tiếp đến hết" để bạn không hỏi lại mỗi lô).

Lỗi trước đó: `retry_failed` đưa các luồng lỗi về hàng đợi.

### Chạy song song bằng subagent (khi hàng đợi lớn)
- Tối đa **3** subagent cùng lúc: kho là SQLite, mỗi lần lưu giữ khoá ghi, nhiều agent hơn chỉ làm `submit_analysis` chậm đi.
- Prompt cho subagent phải nêu rõ phạm vi được phép, để chế độ tự động không chặn giữa chừng: "lặp `claim_threads`
  (count 1–3, group …, instructions=false sau lần đầu) → `submit_analysis` cho mỗi luồng, đến khi hết hàng đợi của nhóm
  hoặc sau khoảng N phút; luồng không làm được thì `release_threads`; không dùng tool nào khác". Không đặt giới hạn
  cứng kiểu "tối đa 5 luồng" rồi để subagent claim thêm.
- Chờ job (reclassify, scan…) bằng `get_job`, không dùng lệnh `sleep` trong terminal.

## Lượt tri thức (insight) — sau khi đã chấm điểm
Lượt này rút ra từ mỗi luồng còn email GIỮ: vấn đề, cách xử lý, kết quả, chủ đề, mảng dịch vụ và các sự kiện có trích dẫn
(quyết định, cam kết, thời hạn, phí, lập trường, căn cứ pháp lý, sản phẩm bàn giao, dấu hiệu tranh chấp). Đây là nền cho
`find_precedents`, `get_timeline` và hồ sơ (**mailvault-profile**).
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

## Không được làm
- Không gọi `purge_deleted` với `confirm: true` trong skill này. Việc dọn dẹp cần người dùng yêu cầu riêng và xác nhận rõ ràng.
- Không bịa nội dung không có trong email; điểm thấp khi không chắc chắn là sai — dùng `Rationale` để nêu lý do.

## Kết thúc
Tóm tắt: số luồng đã phân tích trong phiên, KEEP/DELETE, các thay đổi quy tắc/gán tay, và việc còn lại.
