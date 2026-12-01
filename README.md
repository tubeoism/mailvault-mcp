# Mail Vault MCP

Hợp nhất, phân loại lưu trữ và tổng hợp nội dung email qua MCP. Ứng dụng Windows chắt lọc kho lưu trữ Outlook `.pst`: **trích xuất → khử trùng lặp → dựng luồng hội thoại → phân nhóm
(KHÁCH HÀNG / DỰ ÁN / NỘI BỘ) → AI tóm tắt & chấm điểm lưu trữ 1–5 → kiểm duyệt → xuất bộ lưu trữ đã tinh lọc**.
File `.pst` gốc chỉ được đọc, không bao giờ bị sửa.

## Yêu cầu
- Windows 10/11 x64. Máy chạy app cần **.NET 10 Desktop Runtime (x64)** — bộ cài tự kiểm tra và đề nghị tải từ Microsoft
  nếu chưa có. Build cần .NET 10 SDK.
- **Đóng Outlook (hoặc gỡ các file PST lưu trữ khỏi Outlook) khi quét.** Outlook khóa một phần file PST đang mount,
  khiến không chương trình nào đọc được; ngoài ra Outlook còn tự ghi vào các file này khi chúng đang mount.

## Giao diện
Material Design 3 (MaterialDesignInXamlToolkit 5.4 — MaterialDesign3.Defaults, bảng màu M3 seed #6750A4): navigation rail M3
bên trái (Ctrl+1…9), top app bar, thẻ outlined/elevated, thông báo
snackbar, trạng thái rỗng có hướng dẫn. Nút ☀/🌙 trên thanh tiêu đề đổi giao diện Theo Windows → Sáng → Tối (áp dụng ngay);
nút VI/EN đổi ngôn ngữ Tiếng Việt / English (ứng dụng tự khởi động lại). Chuỗi giao diện nằm trong
`src/MailVault.Desktop/Resources/Strings.vi.xaml` và `Strings.en.xaml`.

## Quy trình sử dụng
Lần chạy đầu, app hỏi nơi đặt **thư mục làm việc** (mặc định `Documents\mailvault-mcp`). Trang **Tổng quan** cho biết kho
đang ở chặng nào (Thiết lập → Quét email → Phân nhóm → AI phân tích) và **một việc cần làm tiếp theo**; danh sách đầy đủ
các bước (cùng danh sách trợ lý AI đọc qua `get_setup_status`) được gập lại ở cuối trang. Mọi trang có nút **?** mở phần
giải thích; nút **Trợ giúp** trên thanh tiêu đề mở mục lục.

1. **Nhập dữ liệu vào kho** — thêm thư mục (gồm thư mục con) hoặc từng file `.pst/.ost` từ nhiều nơi, bấm **Quét**: trích xuất, khử trùng lặp (SHA-256), dựng cuộc hội thoại, phân nhóm.
   Có Tạm dừng/Tiếp tục/Hủy; tiến độ lưu liên tục. **Phân nhóm lại** áp dụng quy tắc mới không cần quét lại;
   **Kiểm tra dữ liệu** đối chiếu file `.pst` với kho.
2. **Phân nhóm** — tên miền nội bộ, khách hàng (tên miền **hoặc địa chỉ cụ thể**), dự án (từ khóa/regex, các bên liên quan),
   bên **Trung lập**, chủ đề nội bộ (nhập/xuất Excel). **Phát hiện tên miền** liệt kê mọi tên miền/địa chỉ đã gặp để gắn nhãn nhanh.
3. **Duyệt thủ công** — danh sách cuộc hội thoại theo nhóm; tab Tóm tắt và Insight (vấn đề, cách xử lý, kết quả, các mốc có trích dẫn), điểm, nút GIỮ ⇄ XÓA cho từng email, **Đổi nhóm…** bằng tay; nội dung gốc. Mỗi phân tích ghi tên công cụ AI đã làm (claude-code, claude-desktop, antigravity).
4. **Xuất & Dọn** — **đóng gói email GIỮ vào PST mới** (mỗi nhóm một file `…_KhachHang.pst`, `…_DuAn.pst`,
   `…_NoiBo.pst`; mỗi khách hàng/dự án/chủ đề một thư mục con; file > ~3,4 GB tự tách phần), hoặc
   `Output/<NHÓM>/<Tên>/<YYYY-MM-DD>_<Tiêu đề>/` (Thread_Digest.md + .eml + đính kèm), `Email_Catalog.xlsx`,
   `Disposition_Audit_Log.xlsx`; tùy chọn dọn email XÓA khỏi workspace (khi chính sách cho phép).

**Cài đặt** gom mọi thiết lập: *Chung* (thư mục làm việc — đổi có tùy chọn di chuyển/sao chép dữ liệu, tên công ty, ngôn ngữ,
sáng/tối), *Giữ email* (mức giữ 1–5 kèm mô tả từng mức; tiêu chí riêng cho AI; quy tắc luôn giữ / luôn xóa theo nhóm, khách hàng, dự án, người gửi, tiêu đề, tệp đính kèm — thứ tự: chọn tay → quy tắc → điểm AI; email XÓA ẩn ở tầng lạnh hay cho phép dọn), *Kết nối AI* (MCP, skill)
và *Nâng cao* (chỉ mục tìm kiếm, tệp đính kèm, tìm theo ý nghĩa).

Trang **Tra cứu** tìm toàn văn (SQLite FTS5, xếp hạng BM25) trong tiêu đề, nội dung (bỏ phần trích dẫn thư cũ), người
gửi/nhận, tên tệp đính kèm và tóm tắt AI; gõ không dấu vẫn ra kết quả có dấu (kể cả "d" ↔ "đ"). Cú pháp: các từ đều phải
có, `"cụm từ chính xác"`, `a OR b`, `-loại_trừ`, `tiền_tố*`. Lọc theo nhóm, khách hàng/dự án, thời gian; mặc định ẩn email
XÓA (tầng lạnh). Kết quả là email hoặc luồng (luồng khớp qua tóm tắt AI hay qua bất kỳ email nào của nó); khung đọc hiện
email đầy đủ kèm nguồn `.pst`/thư mục, hoặc cả luồng. Nút *Sao chép trích dẫn* cho mã `E<id>/T<id>` để hỏi tiếp trợ lý AI.
**Tệp đính kèm:** nút *Đọc tệp đính kèm* (hoặc `mailvault-mcp.exe extract-attachments`, tool `start_extract_attachments`)
đọc chữ trong PDF (lớp chữ, **không OCR**), Word, Excel, PowerPoint (định dạng Office mới), file văn bản/CSV/HTML và email
đính kèm — ngay trong file `.eml` của kho, không ghi file nào ra ngoài. Mỗi tệp khác nhau (theo SHA-256 nội dung) chỉ đọc một
lần dù được gửi nhiều lần; tệp quá `attachments.max_mb` (mặc định 25 MB), ảnh, `.doc/.xls` cũ được ghi nhận trạng thái chứ
không bỏ qua im lặng. Chạy tiếp được nếu dừng giữa chừng; email mới được đọc ở lần chạy sau. Phạm vi *Tệp đính kèm* trên
trang Tìm kiếm tìm bên trong tệp (trích dẫn `E<id>/T<id>#A<n>`); tìm theo luồng cũng tính cả tệp đính kèm, và lượt tri thức
đưa đoạn đầu nội dung tệp của email GIỮ cho AI. Dọn email sẽ xóa luôn nội dung tệp đã trích (trừ khi email khác còn dùng).
**Tìm theo ý nghĩa (chạy hoàn toàn trên máy):** với mô hình nhúng cục bộ đi kèm bộ cài, phạm vi *Luồng* xếp hạng theo cả
từ khóa lẫn ý nghĩa (gộp bằng Reciprocal Rank Fusion), nên tìm được cách diễn đạt khác và tiếng Anh ↔ tiếng Việt
("transfer pricing" ↔ "giao dịch liên kết"); `find_precedents` cũng dùng ý nghĩa.
1. Bộ cài kèm sẵn `multilingual-e5-small` bản ONNX int8 (giấy phép MIT; kho Hugging Face `Xenova/multilingual-e5-small`,
   ~135 MB) trong `models\multilingual-e5-small` cạnh chương trình — `build.bat` tải đúng một revision, kiểm SHA-256 và lưu
   đệm ở `.cache\`. Ứng dụng không bao giờ tự tải mô hình lúc chạy. Setting `semantic.model_dir` (nâng cao) trỏ sang mô hình khác.
2. *Tạo vector còn thiếu* (hoặc `mailvault-mcp.exe embed`, tool `start_embed`): mỗi luồng một vector (tiêu đề, khách hàng/dự án,
   insight hoặc tóm tắt AI, nếu chưa có thì vài email đầu), lưu 8-bit trong DB; luồng đổi nội dung thì tính lại; luồng toàn
   email XÓA được bỏ qua — *Tạo vector cho cả email XÓA* (Cài đặt → Nâng cao; `embed --include-deleted`, `start_embed
   includeDeleted=true`) tạo cả cho các luồng này. Kết quả chỉ khớp theo ý nghĩa có nhãn *≈ ý nghĩa*.

Workspace tạo trước phiên bản này cần **Dựng chỉ mục** một lần (nút trên trang, `mailvault-mcp.exe reindex` hoặc tool
`start_reindex`); email mới được đưa vào chỉ mục tự động.

Trang **Hồ sơ** gom tri thức theo **khách hàng**, **dự án** và **mảng dịch vụ**:
- **Mảng dịch vụ** (thuế TNDN, GTGT, chuyển giá, kiểm toán, M&A…): khai báo tên + từ khóa (có danh sách gợi ý); luồng thuộc
  mảng theo từ khóa (dùng chỉ mục toàn văn, gõ không dấu được), theo AI hoặc gán tay — một luồng có thể thuộc nhiều mảng.
- **Lượt tri thức (insight):** sau khi chấm điểm, trợ lý AI rút ra từ mỗi luồng còn email GIỮ: vấn đề, cách xử lý, kết quả,
  chủ đề, mảng dịch vụ và các **sự kiện có trích dẫn** (quyết định, cam kết, thời hạn, phí, lập trường, căn cứ pháp lý, sản
  phẩm bàn giao, dấu hiệu tranh chấp). Đây là lượt riêng, có phiên bản prompt riêng — không làm chấm điểm lại cả kho.
- **Hồ sơ:** trợ lý AI viết các mục tổng quan, dòng thời gian, đầu mối, vấn đề thường gặp, cách xử lý/lập trường đã dùng,
  rủi ro, việc còn mở — từ dữ liệu ứng dụng tổng hợp sẵn; mọi trích dẫn `[E…/T…]` được kiểm tra phải thuộc đúng đối tượng.
  Mỗi lần lưu là một phiên bản (giữ bản cũ); hồ sơ chuyển *Cần cập nhật* khi có insight mới. Nút *Sao chép yêu cầu cho AI*
  và *Xuất Markdown* (`Output\Profiles`).
- **Tiền lệ:** hỏi bằng lời thường "trước đây đã xử lý ... thế nào" → tool `find_precedents` trả về các vụ tương tự kèm cách
  xử lý, kết quả và sự kiện có trích dẫn; `get_timeline` cho dòng sự kiện của một khách hàng/dự án/mảng.

Trang **Bằng chứng** phục vụ tranh chấp, khiếu nại, thanh tra:
- **Giữ pháp lý (legal hold):** tạo hồ sơ cho một vụ việc rồi thêm email hoặc cả luồng (từ khung đọc trang Tìm kiếm, hoặc
  qua trợ lý AI). Email trong hồ sơ đang mở **không bao giờ bị dọn**, kể cả khi bị đánh giá XÓA; giữ cả luồng thì email về
  sau của luồng cũng được giữ. Ngừng giữ cần lý do; mọi thao tác đều vào nhật ký, hồ sơ không bị xóa.
- **Gói bằng chứng:** thư mục `Output\Evidence\Evidence_<tên>_<thời gian>\` gồm `emails\*.eml` (bản sao nguyên byte),
  `manifest.json` + `manifest.csv` (SHA-256, Message-ID, ngày, người gửi/nhận, tiêu đề, tệp đính kèm, file `.pst`/thư mục/mã
  mục nguồn của từng email), `chain_of_custody.txt` (kèm bảng ghi giao nhận) và `manifest.json.sha256`.
  Kiểm tra lại bất cứ lúc nào: nút *Kiểm tra gói…*, `mailvault-mcp.exe verify-evidence <thư mục>` hoặc tool `verify_evidence`.
- **Dấu vân tay kho:** mỗi `.eml` được ghi SHA-256 ngay khi lưu; *Kiểm tra kho .eml* (hoặc `mailvault-mcp.exe fingerprint --verify`)
  ghi dấu vân tay cho file cũ chưa có và phát hiện file đã bị thay đổi.
- Lưu ý trung thực (cũng ghi trong manifest): `.eml` được dựng lại từ dữ liệu MAPI của mục trong file `.pst` (chỉ đọc), không
  phải bản MIME gốc trên máy chủ thư; header gốc được giữ nếu Outlook có lưu.

**Cài đặt → Kết nối AI** kết nối Claude Desktop / Claude Code / Antigravity IDE (xem bên dưới) và cài bộ skill dẫn hướng.

**Hết hạn mức Claude giữa chừng?** Mỗi luồng được lưu ngay khi Claude gửi kết quả. Luồng đã nhận nhưng chưa gửi được tự
trả về hàng chờ sau 30 phút (hoặc ngay khi gọi `release_threads`) — lần sau chạy tiếp, không làm lại.

## Phân tích AI bằng Claude qua MCP (không cần API key)
Ứng dụng **không tự gọi dịch vụ AI** nào. Việc tóm tắt, chấm điểm, phân nhóm và gắn nhãn đều do Claude thực hiện qua
máy chủ MCP cục bộ `mailvault-mcp` (`mailvault-mcp.exe mcp`, chạy qua stdio), bằng tài khoản hoặc seat của bạn. Đây không phải
"custom connector", nên vẫn dùng được khi admin chặn thêm connector trên claude.ai (trừ khi tổ chức chặn cả MCP cục bộ).

**Cài một chạm:** ở **Cài đặt → Kết nối AI**, có thể bấm **Cài đặt** cho từng công cụ hoặc
**Cài cho tất cả công cụ**. Cách tương đương trên dòng lệnh:
```bash
mailvault-mcp.exe mcp-install --check
```
```bash
mailvault-mcp.exe mcp-install
```

| Công cụ | File cấu hình được cập nhật |
|---|---|
| Claude Desktop | `%LOCALAPPDATA%\Claude-Data\claude_<mã gói>\claude_desktop_config.json` (bản hiện tại). Bản cũ dùng `%APPDATA%\Claude\…` hoặc thư mục gói MSIX; các vị trí này chỉ được dùng khi dữ liệu chưa chuyển đi (không có file `.user-data-left.*`) |
| Claude Code | phạm vi user (`~/.claude.json`), qua lệnh `claude mcp add-json … --scope user` |
| Antigravity IDE | `~/.gemini/config/mcp_config.json`, kèm `~/.gemini/antigravity*/mcp_config.json` nếu thư mục đó tồn tại |

Cách cài:
- Chỉ mục `mailvault` được thêm hoặc sửa; các máy chủ và thiết lập khác được giữ nguyên.
- Mục đã đúng (cùng đường dẫn exe và workspace) thì **không sửa gì**. Mục khác đi (ví dụ đổi workspace hay cài sang thư mục khác) thì được **thay**.
- Trước khi ghi, file cũ được sao lưu thành `*.mailvault-backup-<thời gian>`.
- File cấu hình lỗi JSON thì không bao giờ bị ghi đè.

Sau khi cài, khởi động lại công cụ để nạp máy chủ mới.

**Chế độ chỉ đọc:** đánh dấu *Chế độ chỉ đọc* ở Cài đặt → Kết nối AI (hoặc `mcp-install --read-only`) rồi bấm Cập nhật —
máy chủ chỉ đưa cho AI các tool tra cứu (tìm kiếm, đọc luồng, tiến độ), không có tool nào ghi dữ liệu. `--toolsets setup,curate`
chọn nhóm tool cần dùng (mặc định: tất cả).

**Cấu hình tay**, ví dụ cho `.mcp.json` của một dự án (nút *Sao chép cấu hình MCP* tạo sẵn đoạn này):
```json
{
  "mcpServers": {
    "mailvault-mcp": {
      "command": "C:\\Tools\\Mail Vault MCP\\mailvault-mcp.exe",
      "args": ["mcp", "--workspace", "D:\\MailVault"]
    }
  }
}
```
Sau đó yêu cầu Claude: *"Hãy giúp tôi thiết lập Mail Vault"* hoặc *"Dùng Mail Vault phân tích 10 luồng email nhóm CLIENT"*.
Qua MCP, Claude thao tác được gần như toàn bộ quy trình. Các thao tác chạy lâu là **job nền**: tool trả về `job_id`, sau đó theo dõi bằng `get_job`.

| Nhóm | Tools |
|---|---|
| Thiết lập | `get_setup_status` (gọi đầu tiên: các bước, bước tiếp theo, skill gợi ý), `get_settings`, `update_settings` (hai pha), `mark_setup_step`, `get_guide` |
| Tri thức | `search` (toàn văn email/luồng/tệp đính kèm, xếp hạng, trích dẫn `E<id>/T<id>`), `get_email` (đầy đủ + nguồn .pst), `get_attachment_text`, `start_extract_attachments`, `semantic_status`, `start_embed`, `start_reindex` |
| Hồ sơ & tiền lệ | `list_service_lines`, `upsert_service_line`, `remove_service_line`, `set_thread_service_lines`, `claim_insights`, `submit_insights`, `release_insights`, `get_insight`, `find_precedents`, `get_timeline`, `list_topics`, `list_profiles`, `claim_profile`, `submit_profile`, `get_profile`, `export_profile` |
| Bằng chứng | `list_holds`, `get_hold`, `create_hold`, `add_to_hold`, `remove_from_hold` (hai pha), `release_hold` (hai pha), `delete_hold` (hai pha), `start_evidence_export`, `verify_evidence`, `start_fingerprint` |
| Tra cứu | `get_progress`, `list_sources`, `list_ingest_issues`, `search_threads` (lọc GIỮ/XÓA, lấy mẫu ngẫu nhiên), `get_thread`, `search_emails` (lọc theo thuộc tính), `get_audit_log` |
| Quy tắc & gắn nhãn | `get_rules`, `list_domains`, `tag_participants` (hai pha), `list_projects`, `upsert_project`, `remove_project`, `set_project_parties`, `suggest_projects`, `set_internal_topic`, `remove_internal_topic` |
| Phân nhóm | `preview_classification`, `set_thread_classification`, `clear_thread_classification`, `start_reclassify` (có `dryRun`) |
| AI | `claim_threads` (lô vừa `maxChars`, mặc định 50 000 ký tự), `submit_analysis`, `release_threads`, `reanalyze_threads`, `set_threshold` (hai pha) |
| Tổng quan & chạy tự động | `get_overview` (hiện trạng, hàng đợi, đề xuất), `record_autorun` (start/check/finish một lượt chạy theo lịch) |
| Duyệt & xuất | `set_disposition`, `start_export`, `start_export_pst`, `start_export_mbox`, `start_verify`, `start_scan` |
| Job | `get_job`, `list_jobs`, `cancel_job` |
| Dọn | `purge_deleted` — hai pha: lần đầu xem trước (kể cả số email được giữ pháp lý) và trả `confirmToken` cho đúng tập email đó; gọi lại với token thì sao lưu DB rồi mới xóa |

**Ghi hai pha:** `update_settings` gọi lần đầu chỉ trả về bản xem trước (giá trị cũ → mới) và một `confirmToken`;
chỉ khi gọi lại đúng các thay đổi đó kèm token (sau khi bạn đồng ý) thì mới ghi. Token dùng một lần, hết hạn sau 15 phút.

**Bộ skill dẫn hướng** (nguồn duy nhất trong thư mục `skills/`, được nhúng vào app):
- `mailvault-start`: điểm bắt đầu khi chưa biết làm gì — bảng hiện trạng kho (`get_overview`), việc nên làm theo thứ tự, và
  (trong Claude Code / tab Code của app Claude desktop) lịch tự chấm điểm khi Claude còn hạn mức dư: mỗi lượt đọc hạn mức
  5 giờ/tuần, hỏi `record_autorun` có được chạy không, dừng ở ngưỡng `autorun.*` và ghi lại chi phí để ước tính lượt sau.
- `mailvault-onboarding`: hỏi đáp từng bước để thiết lập workspace (hoặc làm tiếp phần còn thiếu).
- `mailvault-curate`: chấm điểm theo lô, rà soát KEEP/DELETE, sửa luồng xếp sai nhóm.
- `mailvault-research`: trả lời câu hỏi chuyên môn từ các vụ việc cũ — tìm, đọc kỹ và trả lời có trích dẫn từng email.
- `mailvault-profile`: lập/cập nhật hồ sơ khách hàng, dự án hoặc mảng dịch vụ (bổ sung insight còn thiếu, viết từng mục có trích dẫn).
- `mailvault-evidence`: tiếp nhận vụ việc tranh chấp, tìm email liên quan, giữ pháp lý, xuất và kiểm tra gói bằng chứng.
- `mailvault-cleanup`: dọn email XÓA có kiểm soát (chính sách lưu trữ, legal hold, lấy mẫu, hai lần xác nhận).

| Công cụ | Cách nhận skill |
|---|---|
| Claude Code | Cài đặt → Kết nối AI → **Cài cho Claude Code** (hoặc `mailvault-mcp.exe skills-install`): ghi vào `~/.claude/skills/mailvault-*`; bản khác được sao lưu vào `~/.claude/skills/.mailvault-backups/` trước |
| Claude Code (plugin) | **Xuất plugin** (hoặc `mailvault-mcp.exe skills-plugin [--out <thư mục>]`): một plugin `mailvault` gồm đủ 7 skill và máy chủ `mailvault-mcp` của workspace, kèm marketplace cục bộ `mailvault-local` trong `Output\Plugin`. Cài: `claude plugin marketplace add "<thư mục>"` rồi `claude plugin install mailvault@mailvault-local`. Plugin đã có máy chủ MCP nên có thể gỡ mục `mailvault-mcp` cài riêng để khỏi trùng tool |
| Claude Desktop (chat) | **Xuất plugin** rồi tải `mailvault.zip` lên *Customize → Plugins → Upload plugin* (hoặc `mailvault-mcp.exe skills-install --zip <thư mục>` rồi tải từng `.zip` lên *Settings → Capabilities → Skills*); hoặc chọn prompt cùng tên |
| Antigravity / công cụ khác | Prompt MCP cùng tên, tool `get_guide`, resource `mailvault://guide/<tên>` |

Prompt khác: `analyze_batch` (phân tích một lô luồng). Resource: `mailvault://setup` (trạng thái thiết lập),
`mailvault://thread/{id}` (một luồng), `mailvault://email/{id}` (một email). Toolset: `setup`, `knowledge`, `evidence`, `curate`.

Ví dụ yêu cầu:
- *"Trước đây mình đã tư vấn khách hàng Delta về chuyển giá thế nào? Trích dẫn email."*
- *"Lập hồ sơ khách hàng Delta: các vấn đề thuế đã tư vấn, cách xử lý và việc còn mở."*
- *"Khách hàng Delta khiếu nại phí quý 1/2024 — tìm và giữ các email liên quan, rồi xuất gói bằng chứng."*
- *"Liệt kê các domain chưa gắn nhãn có trên 20 email và đề xuất nhãn."*
- *"Tìm các thương vụ M&A/DD trong kho và đề xuất dự án."*
- *"Gán luồng 1234 vào dự án DD - Project Phoenix."*
- *"Xuất PST các email cần giữ."*

Claude được hướng dẫn gọi `get_setup_status` đầu phiên, hỏi tối đa 1–3 câu mỗi lượt kèm phương án mặc định, và hỏi bạn trước khi gắn nhãn hàng loạt, phân nhóm thủ công hay dọn email. Mọi thay đổi đều được ghi vào `audit_log`.

## Dự án: khách hàng thường xuyên và dự án đơn lẻ
Mỗi dự án có một trong ba loại:
- **Khách hàng thường xuyên** (`recurring`): luồng được xếp vào `CLIENT/<Khách hàng>/<Dự án>`. Thư của khách hàng không thuộc dự án nào được xếp vào `CLIENT/<Khách hàng>/Chung`.
- **Dự án đơn lẻ** (`oneoff`, ví dụ M&A, Due Diligence): luồng được xếp vào `PROJECT/<Dự án> (KH: <Khách hàng>)`. Loại này được ưu tiên hơn nhãn khách hàng, kể cả khi có nhiều bên ngoài cùng tham gia.
- **Nội bộ** (`internal`): chỉ áp dụng cho luồng có toàn người nội bộ.

Dự án được nhận diện bằng từ khóa hoặc mã dự án, hoặc bằng **các bên liên quan** của chính dự án đó: domain hay địa chỉ của khách hàng, công ty mục tiêu, luật sư, ngân hàng… kèm vai trò. Các bên liên quan chỉ có hiệu lực trong thời gian dự án (cho phép lệch −30/+90 ngày) và không làm đổi nhãn toàn cục của domain.

Có thể gán nhóm thủ công cho từng luồng. Nhãn thủ công luôn được ưu tiên khi chạy Phân nhóm lại, và gỡ được trong màn hình Duyệt hoặc bằng `clear_thread_classification`.

**Không dùng được MCP?** Dùng CLI trong terminal của Claude Code — cùng dữ liệu, cùng schema:
```bash
mailvault-mcp.exe claim --count 3 --group CLIENT
mailvault-mcp.exe submit --thread 123 --file analysis.json
mailvault-mcp.exe progress
```
Lưu ý: tốc độ bị giới hạn bởi hạn mức sử dụng của seat Teams — phù hợp cho tập ưu tiên (ví dụ nhóm CLIENT).

## CLI không giao diện
```bash
mailvault-mcp.exe ingest --source "E:\Outlook\Archive" --exclude "Calendar"
mailvault-mcp.exe classify
mailvault-mcp.exe export --out "D:\MailVault\Output"
mailvault-mcp.exe export-pst --out "D:\MailVault\Output\Keep.pst"
mailvault-mcp.exe domains --min 2
mailvault-mcp.exe verify                     # kiểm tra toàn vẹn, xuất Output\Reconciliation_Report_*.xlsx
mailvault-mcp.exe setup-status               # các bước thiết lập và bước tiếp theo (JSON)
mailvault-mcp.exe reindex                    # dựng lại chỉ mục tìm kiếm toàn văn
mailvault-mcp.exe extract-attachments        # đọc nội dung tệp đính kèm chưa đọc (--max N: theo lô)
mailvault-mcp.exe embed                      # vector ý nghĩa cho các luồng (mô hình đi kèm; --max N, --include-deleted)
mailvault-mcp.exe fingerprint --verify       # ghi/đối chiếu SHA-256 các file .eml trong kho (exit 4 nếu có file đã đổi)
mailvault-mcp.exe verify-evidence "D:\MailVault\Output\Evidence\Evidence_..."   # kiểm tra gói bằng chứng
mailvault-mcp.exe perf --repeat 3           # đo thời gian các truy vấn của các trang (mở DB chỉ đọc, không nâng cấp);
                                             # --copy-to <file.db>: chụp bản sao nhất quán để thử nâng cấp trên bản sao
mailvault-mcp.exe skills-install             # cài bộ skill vào Claude Code (--check: chỉ xem; --zip <thư mục>: gói cho Claude Desktop)
mailvault-mcp.exe skills-plugin             # một plugin (skill + máy chủ MCP) + marketplace cục bộ cho Claude Code (--no-mcp, --read-only, --out)
mailvault-mcp.exe mcp-install --read-only    # đăng ký máy chủ MCP chỉ đọc cho các công cụ AI
mailvault-mcp.exe restore "D:\...ackups\mailvault_state_before-v20_....db"   # đưa bản sao lưu DB về (đóng app trước)
```

## Toàn vẹn dữ liệu
- **Không bỏ sót item nào của .pst:** mỗi item trong một folder PST phải được ghi nhận là một trong ba loại: email (`email_occurrences`), item không phải email như lịch hay contact (`source_skips`), hoặc lỗi chưa xử lý (`ingest_issues`).
  - Folder chỉ được đánh dấu `done` khi không còn lỗi nào.
  - Folder hoặc email đọc lỗi sẽ được thử lại ở lần quét sau.
- **Quét bổ sung:** khi file .pst thay đổi, app đọc lại mọi folder nhưng bỏ qua các item đã có, nên chỉ email mới được nạp. File .pst mới được nhận là nguồn mới.
- **`verify` (hoặc nút "Kiểm tra toàn vẹn" ở bước 2)** kiểm tra:
  - mở từng .pst ở chế độ chỉ đọc và đối chiếu số item của từng folder;
  - file .eml trong kho còn đủ;
  - email nào chưa thuộc luồng;
  - luồng nào chưa phân nhóm hoặc chưa được AI phân tích;
  - email nào trong luồng đã phân tích mà chưa có điểm.

  Mã thoát `0` nghĩa là không có vấn đề, `4` nghĩa là có điểm cần xử lý. Nếu .pst đang được Outlook mở và khóa, file đó được ghi là `source_unreadable`.
- **Luồng hội thoại ổn định:** dựng lại luồng không làm đổi thread id. Luồng giữ id của luồng cũ chứa nhiều email nhất; id bị gộp vào luồng khác được ghi trong `thread_merges`. Email đã dọn vẫn tham gia nối luồng.
- **AI chỉ xử lý phần mới:** luồng đã phân tích mà có thêm email sẽ chuyển sang trạng thái *Cần cập nhật*. Khi đó chỉ các email mới, kèm tóm tắt cũ và 2 email ngữ cảnh, được gửi cho AI; điểm cũ và quyết định duyệt tay được giữ nguyên.
  - Mỗi điểm số ghi nguồn gốc: `ai` hoặc `default_missing` (AI bỏ sót, đang giữ mặc định, cần duyệt tay), kèm model, phiên bản prompt và thời điểm.
- **Khử trùng lặp có xét đính kèm:** hai email trùng người gửi, thời điểm, tiêu đề và nội dung nhưng khác file đính kèm được lưu riêng.
- **An toàn khi dọn:**
  - Chỉ dọn email XÓA thuộc luồng đã chấm xong, hoặc email người dùng tự đánh dấu XÓA.
  - Trước khi dọn và trước khi nâng cấp schema, app tự sao lưu DB vào `backups\` trong workspace (giữ 3 bản mới nhất).
  - Duyệt tay, dọn, đổi quy tắc, đổi ngưỡng và chạy lại luồng lỗi đều được ghi vào `audit_log`.

## Build & bộ cài (build.bat)
```bash
build.bat                    # build → test → publish 2 file exe → tạo bộ cài Inno Setup
build.bat --skip-tests       # bỏ qua test
build.bat --no-installer     # chỉ publish
```
- Kết quả: `artifacts\publish\app\mailvault.exe` và `artifacts\publish\app\mailvault-mcp.exe` trong cùng một thư mục, dùng chung thư viện (framework-dependent — không đóng kèm runtime)
  và `artifacts\installer\MailVault-CLI-Setup-<phiên bản>-x64.exe`.
- Bộ cài cần **Inno Setup 6 hoặc 7** (https://jrsoftware.org/isdl.php). `build.bat` tìm `ISCC.exe` theo biến `ISCC`, PATH,
  thư mục cài mặc định rồi registry; nếu không có, vẫn publish xong và in hướng dẫn.
- Exe là **framework-dependent** (không đóng kèm .NET runtime; bộ cài ~14 MB). Bộ cài kiểm tra **.NET 10 Desktop Runtime (x64)**;
  nếu thiếu, tải bản mới nhất từ Microsoft và cài (bước này hỏi quyền admin). `/SKIPRUNTIME=1` bỏ qua kiểm tra (máy offline).
- Bộ cài (`installer\MailVault.iss`): cài cho người dùng hiện tại (không cần admin) hoặc mọi người dùng; shortcut Start Menu,
  tùy chọn icon Desktop và thêm `mailvault` vào PATH. Gỡ cài đặt **không** xóa cài đặt, workspace hay dữ liệu đã trích xuất.
- Icon: nguồn duy nhất `assets\icon\mailvault.svg`; `MailVault.ico` (nhúng vào cả hai exe và Setup.exe) và ảnh wizard
  `installer\wizard\*.bmp` được sinh bằng `powershell -NoProfile -STA -File installer\Build-Icon.ps1` (chỉ cần chạy lại khi sửa SVG).
- Test tích hợp với PST thật: đặt biến môi trường `MAILVAULT_SAMPLE_PST` trỏ tới một file `.pst` (chỉ đọc 50 email).

## Phiên bản (SemVer, tự động)
- **Nguồn duy nhất:** file `VERSION` (hiện tại `0.1.0`).
- **Tự đánh số theo tiến trình dev:** mỗi lần build tự thêm số commit kể từ tag `vX.Y.Z` gần nhất và mã commit
  (`Directory.Build.targets`): bản đúng tag → `0.1.0`; các commit sau → `0.1.0-dev.3+a1b2c3d`, FileVersion `0.1.0.3`.
  Phiên bản hiện trên thanh tiêu đề app, `mailvault-mcp --version`, thuộc tính file exe và tên bộ cài.
- **Phát hành:** viết commit theo Conventional Commits (`feat: …`, `fix: …`, `feat!: …`), rồi chạy
  ```bash
  release.bat              # tự tính: BREAKING → major (minor khi còn 0.x), feat → minor, còn lại → patch
  release.bat patch        # hoặc minor / major để ép
  release.bat auto -DryRun # xem trước
  ```
  Script cập nhật `VERSION`, `CHANGELOG.md`, tạo commit `chore(release): vX.Y.Z` và tag `vX.Y.Z` (không push).

## Ghi chú kỹ thuật
- Bộ đọc PST thuần C# dựa trên XstReader (Ms-PL) — xem `THIRD-PARTY-NOTICES.md`.
- Khử trùng lặp: SHA-256 của `Người gửi | Ngày gửi (UTC, giây) | Tiêu đề chuẩn hóa | Nội dung chuẩn hóa`.
- Dựng luồng: Message-ID/In-Reply-To/References → `PR_CONVERSATION_INDEX` của Outlook → tiêu đề chuẩn hóa + người
  tham gia chung (chỉ cho thư trả lời/chuyển tiếp, trong 45 ngày).
- AI: Claude qua MCP (`claim_threads` → `submit_analysis`, JSON được kiểm tra theo schema `ThreadAnalysis`). Email AI bỏ sót
  luôn được GIỮ mặc định và được đánh dấu để duyệt tay — không bao giờ tự động xóa.
