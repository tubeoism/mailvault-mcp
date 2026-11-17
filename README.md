# PstDistill

Ứng dụng Windows chắt lọc kho lưu trữ Outlook `.pst`: **trích xuất → khử trùng lặp → dựng luồng hội thoại → phân nhóm
(KHÁCH HÀNG / DỰ ÁN / NỘI BỘ) → AI tóm tắt & chấm điểm lưu trữ 1–5 → kiểm duyệt → xuất bộ lưu trữ đã tinh lọc**.
File `.pst` gốc chỉ được đọc, không bao giờ bị sửa.

## Yêu cầu
- Windows 10/11, .NET 10 SDK (để build) — bản publish self-contained không cần cài .NET.
- **Đóng Outlook (hoặc gỡ các file PST lưu trữ khỏi Outlook) khi quét.** Outlook khóa một phần file PST đang mount,
  khiến không chương trình nào đọc được; ngoài ra Outlook còn tự ghi vào các file này khi chúng đang mount.

## Giao diện
Material Design (MaterialDesignInXamlToolkit): thanh điều hướng 4 bước bên trái (Ctrl+1…4), thẻ (card), thông báo
snackbar, trạng thái rỗng có hướng dẫn. Nút ☀/🌙 trên thanh tiêu đề đổi giao diện Theo Windows → Sáng → Tối (áp dụng ngay);
nút VI/EN đổi ngôn ngữ Tiếng Việt / English (ứng dụng tự khởi động lại). Chuỗi giao diện nằm trong
`src/PstDistill.Desktop/Resources/Strings.vi.xaml` và `Strings.en.xaml`.

## Quy trình sử dụng (4 bước)
1. **Nguồn dữ liệu & Quy tắc** — chọn thư mục `.pst`, workspace (mặc định `D:\Data\email-processing`), khai báo
   tên miền nội bộ, khách hàng (tên miền **hoặc địa chỉ cụ thể**, vd. Gmail của khách), dự án (từ khóa/regex),
   bên **Trung lập** (kiểm toán, nhà cung cấp, máy scan…), chủ đề nội bộ (có nhập/xuất Excel). Mục **Phát hiện tên miền**
   liệt kê mọi tên miền/địa chỉ đã gặp kèm gợi ý mã khách hàng từ tiêu đề để gắn nhãn nhanh.
   Chọn nhà cung cấp AI và nhập API key (mã hóa bằng Windows DPAPI). Bấm **Lưu**.
2. **Quét & Phân nhóm** — một nút chạy toàn bộ trích xuất, khử trùng lặp (SHA-256), dựng luồng, phân nhóm.
   Có Tạm dừng/Tiếp tục/Hủy; tiến độ lưu liên tục nên tắt máy giữa chừng vẫn chạy tiếp được. Xem ước tính token/chi phí
   rồi bấm **Chạy phân tích AI**.
3. **Kiểm duyệt & Ghi đè** — danh sách luồng theo nhóm/đối tượng; tóm tắt AI, điểm, nút GIỮ ⇄ XÓA cho từng email;
   nội dung gốc và tệp đính kèm.
4. **Xuất dữ liệu** — **đóng gói email GIỮ vào PST mới** (mỗi nhóm một file `…_KhachHang.pst`, `…_DuAn.pst`,
   `…_NoiBo.pst`; mỗi khách hàng/dự án/chủ đề một thư mục con; file > ~3,4 GB tự tách phần), hoặc
   `Output/<NHÓM>/<Tên>/<YYYY-MM-DD>_<Tiêu đề>/` (Thread_Digest.md + .eml + đính kèm), `Email_Catalog.xlsx`,
   `Disposition_Audit_Log.xlsx`; tùy chọn dọn email XÓA khỏi workspace.

**Hết hạn mức AI giữa chừng?** Mỗi luồng được lưu ngay khi phân tích xong. Khi gặp giới hạn tốc độ, ứng dụng chờ và thử
lại; nếu hết hạn mức, các luồng đang xử lý được trả về hàng chờ và lượt chạy dừng an toàn — lần sau chạy tiếp, không làm lại.

## Phân tích bằng Claude for Teams (không cần API key)
`PstDistill.Mcp.exe` là một MCP server cục bộ (stdio) — không phải "custom connector", nên dùng được kể cả khi admin
chặn thêm connector trên claude.ai (trừ khi tổ chức chặn cả MCP cục bộ qua managed settings).

**Claude Code** — thêm vào `.mcp.json` của thư mục làm việc (hoặc `claude mcp add`):
```json
{
  "mcpServers": {
    "pstdistill": {
      "command": "C:\\Tools\\PstDistill\\PstDistill.Mcp.exe",
      "args": ["mcp", "--workspace", "D:\\Data\\email-processing"]
    }
  }
}
```
Sau đó yêu cầu Claude: *"Dùng PstDistill phân tích 10 luồng email nhóm CLIENT"* (hoặc prompt `analyze_batch`).
Tools: `get_progress`, `claim_threads`, `submit_analysis`, `release_threads`.

**Không dùng được MCP?** Dùng CLI trong terminal của Claude Code — cùng dữ liệu, cùng schema:
```bash
PstDistill.Mcp.exe claim --count 3 --group CLIENT
PstDistill.Mcp.exe submit --thread 123 --file analysis.json
PstDistill.Mcp.exe progress
```
Lưu ý: tốc độ bị giới hạn bởi hạn mức sử dụng của seat Teams — phù hợp cho tập ưu tiên (ví dụ nhóm CLIENT).

## CLI không giao diện
```bash
PstDistill.Mcp.exe ingest --source "D:\Data\Email Archive by Year" --exclude "Calendar"
PstDistill.Mcp.exe classify
PstDistill.Mcp.exe export --out "D:\Data\email-processing\Output"
PstDistill.Mcp.exe export-pst --out "D:\Data\email-processing\Output\Keep.pst"
PstDistill.Mcp.exe domains --min 2
```

## Build, test, publish
```bash
dotnet build PstDistill.slnx
dotnet test PstDistill.slnx
dotnet publish src/PstDistill.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
dotnet publish src/PstDistill.Mcp -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```
Publish cả hai vào cùng thư mục `publish/` để tab 1 sinh đúng đường dẫn cấu hình MCP.
Test tích hợp với PST thật: đặt biến môi trường `PSTDISTILL_SAMPLE_PST` trỏ tới một file `.pst` (chỉ đọc 50 email).

## Ghi chú kỹ thuật
- Bộ đọc PST thuần C# dựa trên XstReader (Ms-PL) — xem `THIRD-PARTY-NOTICES.md`.
- Khử trùng lặp: SHA-256 của `Người gửi | Ngày gửi (UTC, giây) | Tiêu đề chuẩn hóa | Nội dung chuẩn hóa`.
- Dựng luồng: Message-ID/In-Reply-To/References → `PR_CONVERSATION_INDEX` của Outlook → tiêu đề chuẩn hóa + người
  tham gia chung (chỉ cho thư trả lời/chuyển tiếp, trong 45 ngày).
- AI mặc định: `claude-opus-5-5` qua `Microsoft.Extensions.AI` `IChatClient`, structured JSON output, có bật
  server-side refusal fallback. Email AI bỏ sót luôn được GIỮ mặc định — không bao giờ tự động xóa.
