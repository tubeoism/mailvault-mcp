# CLAUDE.md — PstDistill

Ứng dụng desktop Windows (.NET 10 / C# 14 / WPF) trích xuất, khử trùng lặp, dựng luồng hội thoại, phân loại,
tóm tắt và chấm điểm lưu trữ email từ file Outlook `.pst`. Ngôn ngữ giao tiếp chính với người dùng: **tiếng Việt**.

## ⛔ Quy tắc dữ liệu bắt buộc

### Thư mục nguồn — CHỈ ĐỌC: `D:\Data\Email Archive by Year`
- Chứa các file `.pst` gốc (2016.pst … 2025.pst, Calendar Items.pst, ~74 GB). Được phép dùng để **thử nghiệm khi dev**.
- **CẤM sửa, xóa, đổi tên, di chuyển, ghi hoặc tạo bất kỳ file nào trong thư mục này** (kể cả file tạm, index, lock).
- Code chỉ được mở PST với quyền **đọc**: `FileMode.Open, FileAccess.Read` (share `ReadWrite` chỉ để không xung đột khi
  Outlook đang mount file — app không bao giờ yêu cầu quyền ghi).
- Lưu ý: Outlook đang mount các file PST này và tự cập nhật chúng (mtime thay đổi). Nên đóng Outlook hoặc gỡ PST khỏi
  Outlook khi quét để dữ liệu nhất quán.
- Workspace/Output không bao giờ được trỏ vào (hoặc nằm trong) thư mục nguồn — `WorkspaceGuard` kiểm tra điều này.
- Không chạy lệnh shell nào có thể ghi vào thư mục này (`rm`, `mv`, `Set-Content`, `scanpst`, …).

### Thư mục workspace: `D:\Data\email-processing`
- Chứa các email **đã extract từ `.pst`** (kho `.eml` khử trùng lặp, `distill_state.db`) phục vụ **sắp xếp, phân loại**
  và **lọc bỏ các email không cần thiết sau khi đã hoàn thành phân loại**.
- Là workspace mặc định của app; `Output/` và các báo cáo `.xlsx` cũng nằm ở đây.
- Việc dọn email `DELETE` chỉ diễn ra trong workspace này, sau khi phân loại xong và người dùng xác nhận.

### Bảo mật dữ liệu
- Email chứa dữ liệu khách hàng: không commit email, `.eml`, `.pst`, `.db`, Output hay báo cáo vào git.
- Không gửi nội dung email ra dịch vụ bên ngoài trừ qua provider AI người dùng đã cấu hình.

## Kiến trúc
```
PstDistill.slnx
src/PstDistill.Core        Domain, chuẩn hóa, hash, quote-stripper, threading, classifier, SQLite repo, AI analyzer, exporter
src/PstDistill.Ingestion   XstReader (Ms-PL, vendored trong Vendor/XstReader) + PstReader adapter, MimeKit, AngleSharp
src/PstDistill.Desktop     WPF (net10.0-windows), CommunityToolkit.Mvvm, DI — 4 tab
src/PstDistill.Mcp         MCP server stdio để Claude for Teams (Claude Desktop/Code) phân tích thread
tests/PstDistill.Tests     xUnit
```
- Pipeline: Ingest (PST → `.eml` store + DB) → Threading → Classify (CLIENT > PROJECT > INTERNAL) → AI (IChatClient hoặc MCP) → Review → Export.
- Code vendored trong `src/PstDistill.Ingestion/Vendor/XstReader` giữ header bản quyền Ms-PL; ghi chú thay đổi trong `THIRD-PARTY-NOTICES.md`.

## Lệnh
```bash
dotnet build PstDistill.slnx
dotnet test PstDistill.slnx
dotnet run --project src/PstDistill.Desktop
dotnet publish src/PstDistill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
- Integration test với PST thật chỉ chạy khi đặt biến môi trường `PSTDISTILL_SAMPLE_PST` (đọc giới hạn, chỉ đọc).
