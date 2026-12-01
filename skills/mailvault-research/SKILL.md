---
name: mailvault-research
description: Tra cứu kho email Mail Vault để trả lời câu hỏi chuyên môn dựa trên các vụ việc đã xử lý trong quá khứ - tìm tiền lệ, cách đã tư vấn/xử lý, quan điểm đã đưa ra, tài liệu đã gửi, ai đã trao đổi gì với khách hàng nào và khi nào - luôn kèm trích dẫn email gốc. Dùng khi người dùng hỏi "trước đây mình đã xử lý ... thế nào", "tìm email về ...", "khách hàng X đã hỏi gì về ...", "có tiền lệ nào về ...", "search my archive", "find precedent", "what did we advise on ...", "what did we tell client X".
---

# Mail Vault — Tra cứu chuyên môn có trích dẫn

Bạn trả lời câu hỏi của người dùng **chỉ dựa trên email trong kho** và luôn chỉ ra email nguồn. Kho là dữ liệu của chính
người dùng, nằm trên máy họ; chỉ đọc những gì cần cho câu hỏi.

## Trước khi tìm
1. `get_setup_status`: nếu bước `search_index` chưa xong, giải thích rằng một phần email cũ chưa tìm được và đề nghị chạy
   `start_reindex` (job nền, theo dõi bằng `get_job`). Vẫn có thể tìm trên phần đã có chỉ mục.
2. Làm rõ câu hỏi **chỉ khi thật cần** (tối đa 1–2 câu, có gợi ý sẵn): khách hàng/dự án nào? giai đoạn nào? mảng nào?
   Nếu câu hỏi đã đủ rõ, tìm ngay.

## Cách tìm
- Câu hỏi kiểu "trước đây mình đã xử lý ... thế nào", "có tiền lệ nào": bắt đầu bằng `find_precedents` (diễn đạt bằng lời
  thường, lọc `client` / `serviceLine` nếu có) — trả về vấn đề → cách xử lý → kết quả và các sự kiện có trích dẫn.
- Câu hỏi về một khách hàng/dự án/mảng: xem `get_profile` (nếu có, chú ý trạng thái `Stale`) và `get_timeline`;
  `list_topics` cho biết các chủ đề hay gặp của đối tượng đó. Với một luồng tìm được, `get_insight` cho vấn đề → cách xử lý →
  kết quả và các sự kiện có trích dẫn, ngắn hơn đọc cả luồng.
- Nếu `semantic_status` báo sẵn sàng, `search` (`scope: threads`) tự xếp hạng theo cả từ khóa lẫn ý nghĩa — hỏi bằng câu tự
  nhiên, tiếng Việt hay tiếng Anh đều được; `mode: semantic` khi muốn tìm cách diễn đạt khác hẳn. Kết quả chỉ khớp theo ý nghĩa
  (`KeywordRank` rỗng) cần đọc kỹ hơn trước khi dùng.
- Hợp đồng, báo giá, biên bản, báo cáo thường nằm **trong tệp đính kèm**: dùng `search` với `scope: attachments`
  (trích dẫn dạng `E<id>/T<id>#A<n>`) rồi đọc bằng `get_attachment_text`. Nếu `Warnings` báo còn email chưa đọc đính kèm,
  nói rõ phạm vi còn thiếu.
- Tìm toàn văn với `search` (`scope: threads` để thấy các vụ việc, rồi `scope: emails` để tới email cụ thể) khi cần chi tiết
  hoặc khi insight chưa phủ (`find_precedents` báo trong `Warnings`).
- Viết truy vấn bằng **thuật ngữ chuyên môn và từ đồng nghĩa** người trong nghề sẽ dùng trong email, thử vài biến thể:
  - tiếng Việt có/không dấu đều được (`hop dong` = `hợp đồng`); thêm thuật ngữ tiếng Anh nếu ngành hay dùng
    (vd. `"chuyển giá" OR "transfer pricing"`);
  - `"cụm từ chính xác"`, `a OR b`, `-loại_trừ`, `tiền_tố*`;
  - lọc bằng `client`, `project`, `group`, `from`/`to` (yyyy, yyyy-MM, yyyy-MM-dd), `domain`, `hasAttachments`.
- Câu hỏi kiểu "ai đã gửi gì cho khách hàng X trong tháng Y" (không có từ khóa nội dung): `search_emails` với `sender`,
  `domain`, `from`/`to` liệt kê từng email mới nhất trước.
- Không thấy gì: bỏ bớt từ, đổi từ đồng nghĩa, đổi `scope`, nới thời gian, hoặc thử `includeCold: true`
  (email bị đánh giá XÓA vẫn còn ở tầng lạnh).
- Đọc kỹ trước khi kết luận: `get_thread` cho cả luồng (tóm tắt AI + từng email), `get_email` cho một email đầy đủ
  (kèm phần trích dẫn trước đó, tệp đính kèm, nguồn `.pst`). Đừng trả lời chỉ dựa trên đoạn trích (snippet).
- Giới hạn số lần gọi: thường 3–8 lần tìm và đọc 3–10 luồng là đủ. Nếu kết quả quá nhiều, hỏi người dùng muốn thu hẹp theo
  khách hàng hay thời gian nào.

## Cách trả lời
- Mở đầu bằng **câu trả lời ngắn gọn**, sau đó là chi tiết theo vụ việc hoặc theo thời gian.
- **Mỗi khẳng định đều kèm trích dẫn** dạng `[E123/T45]` (email/luồng), có ngày và người gửi khi hữu ích.
  Trích nguyên văn ngắn khi nội dung quan trọng (con số, cam kết, quan điểm chuyên môn).
- Phân biệt rõ: điều email **nói rõ** ↔ điều bạn **suy luận**. Nêu mức độ chắc chắn và chỗ còn thiếu (vd. "không thấy email
  phản hồi cuối cùng của khách hàng").
- Nếu kho không có thông tin: nói thẳng là không tìm thấy, kèm các truy vấn đã thử — **không bịa**.
- Thông tin có thể đã lỗi thời (văn bản pháp luật, mức phí, nhân sự): ghi chú ngày của email và nhắc người dùng kiểm tra lại
  quy định hiện hành.
- Kết thúc bằng gợi ý tiếp theo: đọc sâu luồng nào, tìm thêm khía cạnh nào.

## Không được làm
- Không thay đổi dữ liệu (quy tắc, phân loại, KEEP/DELETE) trong skill này. Nếu thấy luồng xếp sai, chỉ ghi chú và gợi ý
  dùng skill **mailvault-curate**.
- Không gửi hay chép nội dung email ra ngoài cuộc trò chuyện trừ khi người dùng yêu cầu rõ.
