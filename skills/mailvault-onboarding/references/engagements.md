# Dự án và thương vụ trong Mail Vault

## Ba loại dự án
| kind | Dùng cho | Luồng được xếp vào |
|---|---|---|
| `recurring` | Công việc định kỳ của một khách hàng (kiểm toán năm, quyết toán thuế…) — bắt buộc có `client` | `CLIENT/<khách hàng>/<dự án>` |
| `oneoff` | Thương vụ đơn lẻ (M&A, due diligence, tái cấu trúc…) — thắng cả nhãn khách hàng | `PROJECT/<dự án> (KH: <khách hàng>)` |
| `internal` | Dự án chỉ có người nội bộ tham gia | `PROJECT/<dự án>` |

## Thứ tự phân nhóm (không đổi)
gán tay → dự án đơn lẻ (từ khóa, hoặc các bên liên quan trong thời gian dự án) → khách hàng (+ dự án định kỳ) → dự án nội bộ → nội bộ.
Gán tay (`set_thread_classification`) không bao giờ bị quy tắc ghi đè.

## Nhận diện một thương vụ
1. `suggest_projects` (mặc định `minThreads: 3`, `gapDays: 90`): các domain chưa gắn nhãn có hoạt động dồn thành đợt,
   kèm tên mã tìm thấy trong tiêu đề và các bên bên ngoài khác.
2. Đọc vài luồng mẫu (`get_thread`) để xác định: tên dự án (vd. `DD - Project Phoenix`), khách hàng, bên mục tiêu,
   tư vấn (luật, ngân hàng), đối tác; thời gian bắt đầu/kết thúc (`yyyy-MM-dd`); từ khóa tên mã.
3. Trình bày cho người dùng xác nhận, rồi:
   - `upsert_project` (`kind: oneoff`, `client`, `keywords`, `start`, `end`, `note`)
   - `set_project_parties` (`add`: `[{ pattern, role, name }]`; role: client|target|advisor|counterparty|other)
   - `preview_classification` trên vài luồng mẫu để kiểm tra
   - `start_reclassify` khi đã xong một nhóm thay đổi.

Các bên chỉ được tính cho dự án đó và trong khoảng thời gian dự án (−30/+90 ngày).

## Luồng xếp sai
- Lặp lại theo mẫu → sửa quy tắc (`tag_participants`, `upsert_project`, `set_project_parties`).
- Trường hợp cá biệt → `set_thread_classification` kèm `note` giải thích; gỡ bằng `clear_thread_classification`.
- Luôn đề xuất trước, chạy `start_reclassify` với `dryRun: true` để cho thấy luồng nào sẽ chuyển.
