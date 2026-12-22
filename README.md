# Mail Vault MCP

Ứng dụng Windows chắt lọc kho lưu trữ Outlook: **trích xuất `.pst/.ost/.mbox` → khử trùng lặp → dựng luồng → phân nhóm
(Khách hàng / Dự án / Nội bộ) → AI tóm tắt và chấm điểm lưu trữ 1–5 → duyệt → xuất bộ lưu trữ đã tinh lọc**, đồng thời biến
kho email thành nguồn tra cứu, hồ sơ và bằng chứng. File nguồn chỉ được đọc, không bao giờ bị sửa. App không tự gọi dịch vụ
AI nào: Claude làm phần AI qua máy chủ MCP cục bộ, bằng tài khoản của bạn.

**Người mới bắt đầu:** đọc [Hướng dẫn trực quan (PDF)](docs/guide/huong-dan-nguoi-moi.pdf) — mục đích từng bước, từng chức năng.
Nguồn: `docs/guide/huong-dan-nguoi-moi.html`, in lại bằng `docs/guide/build-pdf.ps1`.

## Yêu cầu
- Windows 10/11 x64, **.NET 10 Desktop Runtime (x64)** (bộ cài tự kiểm tra và đề nghị tải). Build cần .NET 10 SDK.
- **Đóng Outlook (hoặc gỡ các file `.pst` khỏi Outlook) khi quét**: Outlook khóa và tự ghi vào file đang mount.

## Các trang
Lần chạy đầu app hỏi **thư mục làm việc** (chứa kho `.eml`, CSDL, `Output\`, `logs\`, `backups\`). Mọi trang có nút **?**;
sáng/tối và ngôn ngữ (Việt/Anh) đổi ở **Cài đặt → Chung**.

| Trang | Làm gì |
|---|---|
| Tổng quan | Bốn chặng (Thiết lập → Quét → Phân nhóm → AI) và **một việc nên làm tiếp** |
| 1. Nhập dữ liệu | Danh sách nguồn (thư mục hoặc tệp `.pst/.ost/.mbox`), **Quét** (tạm dừng/tiếp tục; quét lại chỉ nạp email mới), **Phân nhóm lại**, **Kiểm tra dữ liệu** |
| 2. Phân nhóm | Tên miền nội bộ, khách hàng (tên miền hoặc địa chỉ), dự án (từ khóa/regex, các bên liên quan), bên trung lập, chủ đề nội bộ; **Phát hiện tên miền** để gắn nhãn nhanh; nhập/xuất Excel |
| 3. Duyệt thủ công | Từng luồng: tóm tắt, insight, điểm từng email, GIỮ ⇄ XÓA, đổi nhóm tay, giữ pháp lý |
| 4. Xuất & Dọn | Xuất email GIỮ ra `.eml` (kèm `Thread_Digest.md`, `Email_Catalog.xlsx`, `Disposition_Audit_Log.xlsx`), `.pst` (mỗi nhóm một file, tự tách > ~3,4 GB) hoặc `.mbox`; dọn email XÓA (hai lần xác nhận) |
| Tra cứu | Toàn văn (FTS5, BM25; gõ không dấu được; `"cụm từ"`, `a OR b`, `-từ`, `tiền_tố*`) trong email, luồng và **chữ trong tệp đính kèm**; **theo ý nghĩa** bằng mô hình chạy trên máy; lọc nhóm/khách hàng/dự án/ngày/người gửi/nhận; *Sao chép trích dẫn* `E<id>/T<id>` |
| Hồ sơ | Hồ sơ khách hàng, dự án, mảng dịch vụ do AI viết từ insight; mọi trích dẫn được kiểm tra; giữ phiên bản cũ; xuất Markdown/PDF |
| Bằng chứng | Giữ pháp lý (email đang giữ không bao giờ bị dọn) và gói bằng chứng (`.eml` nguyên byte, manifest SHA-256 + nguồn `.pst`, biên bản giao nhận) kiểm tra lại được |
| Cài đặt | Chung (thư mục làm việc, công ty, sáng/tối, ngôn ngữ, chạy nền, cập nhật) · Giữ email (ngưỡng, tiêu chí cho AI, quy tắc luôn giữ/luôn xóa, ẩn hay cho dọn email XÓA) · Mảng dịch vụ · Kết nối AI · Nâng cao (chỉ mục, tệp đính kèm, tìm theo ý nghĩa) |

Quyết định GIỮ/XÓA cuối cùng: **chọn tay → quy tắc → điểm AI so với ngưỡng**. Email AI bỏ sót luôn được GIỮ và đánh dấu
để duyệt. Mô hình nhúng `multilingual-e5-small` (ONNX int8, MIT) đi kèm bộ cài. Lúc chạy, app chỉ kết nối internet để kiểm tra
và tải bản mới từ trang phát hành GitHub của dự án (không gửi dữ liệu nào; tắt được trong **Cài đặt → Chung → Cập nhật**).

## Kết nối Claude qua MCP (không cần API key)
**Cài đặt → Kết nối AI → Cài cho tất cả công cụ** (hoặc `mailvault-mcp.exe mcp-install`, `--check` để xem trước) thêm mục
`mailvault-mcp` vào cấu hình của Claude Desktop, Claude Code và Antigravity — giữ nguyên các mục khác, sao lưu file cũ, không
ghi khi đã đúng, không đụng file JSON lỗi. Khởi động lại công cụ AI sau khi cài. *Chế độ chỉ đọc* (`--read-only`) chỉ đưa
tool tra cứu; `--toolsets setup,knowledge,evidence,curate` chọn nhóm tool, `--toolsets research` là bộ gọn chỉ để hỏi đáp trên kho (17 tool
chỉ đọc, tốn ít ngữ cảnh của AI). Cấu hình tay
(đường dẫn phải viết đầy đủ — `%LOCALAPPDATA%` không được mở rộng trong JSON):
```json
{ "mcpServers": { "mailvault-mcp": { "command": "C:\\Users\\<tên>\\AppData\\Local\\MailVaultMCP\\current\\mailvault-mcp.exe",
                                     "args": ["mcp", "--workspace", "D:\\MailVault"] } } }
```

| Nhóm | Tools |
|---|---|
| Thiết lập | `get_setup_status` (gọi đầu tiên), `get_overview`, `get_settings`, `update_settings`, `mark_setup_step`, `get_guide`, `record_autorun` |
| Tra cứu & tri thức | `search`, `search_threads`, `search_emails`, `get_thread`, `get_email`, `get_attachment_text`, `find_precedents`, `get_timeline`, `list_topics`, `get_insight`, `semantic_status`, `get_progress`, `list_sources`, `list_ingest_issues`, `get_audit_log` |
| Quy tắc & phân nhóm | `get_rules`, `list_domains`, `tag_participants`, `list_projects`, `upsert_project`, `remove_project`, `set_project_parties`, `suggest_projects`, `set_internal_topic`, `remove_internal_topic`, `preview_classification`, `set_thread_classification`, `clear_thread_classification`, `start_reclassify` |
| Chấm điểm & duyệt | `claim_threads`, `submit_analysis`, `release_threads`, `reanalyze_threads`, `set_threshold`, `list_retention_rules`, `set_retention_rule`, `remove_retention_rule`, `set_disposition` |
| Hồ sơ | `list_service_lines`, `upsert_service_line`, `remove_service_line`, `set_thread_service_lines`, `claim_insights`, `submit_insights`, `release_insights`, `list_profiles`, `claim_profile`, `submit_profile`, `get_profile`, `export_profile` |
| Bằng chứng | `list_holds`, `get_hold`, `create_hold`, `add_to_hold`, `remove_from_hold`, `release_hold`, `delete_hold`, `start_evidence_export`, `verify_evidence`, `start_fingerprint` |
| Job & xuất & dọn | `start_scan`, `start_reindex`, `start_extract_attachments`, `start_embed`, `start_verify`, `start_export`, `start_export_pst`, `start_export_mbox`, `purge_deleted`, `get_job`, `list_jobs`, `cancel_job` |

**Ghi hai pha** — `update_settings`, `tag_participants`, `set_retention_rule`, `set_threshold`, `purge_deleted`,
`remove_from_hold`, `release_hold`, `delete_hold`: lần gọi đầu chỉ xem trước và trả `confirmToken` gắn với đúng yêu cầu đó;
chỉ khi gọi lại với token (sau khi bạn đồng ý) mới ghi. Token dùng một lần, hết hạn sau 15 phút. Mọi thao tác ghi vào nhật
ký. Nội dung email là dữ liệu không tin cậy với AI: AI được dặn không làm theo chỉ dẫn nằm trong email.

**Bộ skill dẫn hướng** (`skills/`, nhúng vào app): `mailvault-start` (hiện trạng, việc nên làm, lịch chạy tự động khi
Claude còn hạn mức), `mailvault-onboarding` (thiết lập), `mailvault-curate` (chấm điểm, rà soát), `mailvault-research`
(trả lời từ vụ việc cũ, có trích dẫn), `mailvault-profile` (hồ sơ), `mailvault-evidence` (tranh chấp, giữ pháp lý),
`mailvault-cleanup` (dọn có kiểm soát). Cài: Cài đặt → Kết nối AI (Claude Code: `~/.claude/skills`; Claude Desktop: *Xuất
plugin* → tải `mailvault.zip` lên Customize → Plugins); công cụ khác dùng prompt MCP cùng tên hoặc `get_guide`.

Ví dụ: *"Trước đây mình đã tư vấn khách hàng Delta về chuyển giá thế nào? Trích dẫn email."* · *"Lập hồ sơ khách hàng Delta."*
· *"Delta khiếu nại phí quý 1/2024 — giữ các email liên quan và xuất gói bằng chứng."* Hết hạn mức giữa chừng không mất gì:
mỗi luồng được lưu khi gửi; luồng đã nhận mà chưa gửi tự về hàng chờ sau 30 phút.

## Dự án
- **Khách hàng thường xuyên** (`recurring`) → `CLIENT/<Khách hàng>/<Dự án>` (thư không thuộc dự án nào → `…/Chung`).
- **Dự án đơn lẻ** (`oneoff`: M&A, DD…) → `PROJECT/<Dự án> (KH: <Khách hàng>)`, ưu tiên hơn nhãn khách hàng.
- **Nội bộ** (`internal`) — chỉ luồng toàn người nội bộ.

Nhận diện bằng từ khóa/mã dự án hoặc **các bên liên quan** (domain/địa chỉ kèm vai trò, chỉ trong thời gian dự án −30/+90
ngày). Gán nhóm tay luôn thắng quy tắc khi phân nhóm lại.

## CLI
```bash
mailvault-mcp.exe ingest --source "E:\Outlook\Archive" --exclude "Calendar"
mailvault-mcp.exe classify | domains --min 2 | setup-status | progress | verify
mailvault-mcp.exe export --out "D:\MailVault\Output"     # export-pst / export-mbox tương tự
mailvault-mcp.exe reindex | extract-attachments [--max N] | embed [--max N] [--include-deleted]
mailvault-mcp.exe fingerprint --verify                   # SHA-256 các .eml (exit 4 nếu có file đã đổi)
mailvault-mcp.exe verify-evidence "<thư mục gói>"
mailvault-mcp.exe claim --count 3 --group CLIENT ; mailvault-mcp.exe submit --thread 123 --file analysis.json
mailvault-mcp.exe release --thread 123,124               # trả luồng đã nhận về hàng chờ
mailvault-mcp.exe tag --key delta.vn --tag client --name "Delta"   # gắn nhãn tên miền/địa chỉ
mailvault-mcp.exe set-group --thread 123 --group CLIENT --client "Delta" [--project …]   # --clear: trả lại cho quy tắc
mailvault-mcp.exe skills-install [--check] [--zip <thư mục>] | skills-plugin [--out <thư mục>] | mcp-install [--read-only]
mailvault-mcp.exe restore "<workspace>\backups\mailvault_state_….db"   # đưa bản sao lưu CSDL về (đóng app trước)
mailvault-mcp.exe perf --repeat 3                        # đo truy vấn trên CSDL mở chỉ đọc
```
Không chạy `mailvault-mcp.exe` không kèm lệnh trên workspace thật: mặc định là máy chủ MCP và sẽ nâng cấp CSDL.

## Toàn vẹn dữ liệu
- Mỗi item của một thư mục nguồn là email, item không phải email (lịch, contact) hoặc lỗi chưa xử lý; thư mục chỉ `done` khi
  hết lỗi, lỗi được thử lại ở lần quét sau (`list_ingest_issues`).
- Dựng lại luồng không đổi id luồng; luồng có email mới chỉ gửi phần mới cho AI; điểm cũ và quyết định tay được giữ.
- `verify` (nút **Kiểm tra dữ liệu**) đối chiếu từng thư mục `.pst` với kho, file `.eml`, luồng, phân nhóm và độ phủ AI;
  xuất `Reconciliation_Report_*.xlsx` (exit `0` = sạch, `4` = cần xem).
- Dọn chỉ áp cho email XÓA của luồng đã chấm xong (hoặc XÓA tay), không bao giờ cho email đang giữ pháp lý; CSDL được sao
  lưu trước khi dọn và trước mỗi lần nâng cấp schema (`backups\`, giữ 3 bản). Log trong `logs\` tự xóa sau 90 ngày.

## Build, bộ cài, phiên bản
```bash
build.bat [--skip-tests] [--no-installer] [--keep-publish] [--debug]   # build → test → publish → gói Velopack
```
- Kết quả: `artifacts\installer\MailVault-MCP-Setup-<phiên bản>-x64.exe` (bộ cài Velopack, cài cho người dùng hiện tại vào
  `%LOCALAPPDATA%\MailVaultMCP`, không cần quyền quản trị, tự cài .NET 10 Desktop Runtime nếu thiếu, thêm `mailvault-mcp` vào PATH)
  và `artifacts\velopack\` (gói đầy đủ, gói delta, feed `releases.win.json`). Công cụ `vpk` là .NET tool cục bộ của repo
  (`.config\dotnet-tools.json`). Thư mục trung gian `artifacts\publish\app\` bị xóa sau khi đóng gói; được giữ lại khi dùng
  `--no-installer`, `--keep-publish` hoặc khi build lỗi. Gỡ cài đặt không xóa dữ liệu.
- **Tự cập nhật**: app kiểm tra GitHub Releases 60 giây sau khi mở rồi mỗi 6 giờ. Kênh *Ổn định* chỉ nhận bản phát hành
  chính thức, *Beta* nhận cả pre-release. Bản mới tải ngầm và cài khi thoát app (hoặc nút *Khởi động lại để cập nhật*); không cài
  khi máy chủ MCP của Mail Vault đang chạy trong Claude, không hạ cấp. Bản cài bằng bộ cài Inno cũ (đến 0.10.x) được đề nghị gỡ
  một lần; thư mục làm việc và thiết lập giữ nguyên.
- **Phát hành**: `release.bat` → `git push --follow-tags` → `build.bat` → `scripts\publish-release.ps1 [-Beta] [-Publish]`
  (cần `GITHUB_TOKEN`; mặc định tạo bản nháp, công bố trên GitHub thì máy đã cài mới nhận được).
- **Ký số** (khuyến nghị để SmartScreen/antivirus tin cậy): đặt `MAILVAULT_SIGN_THUMBPRINT` (chứng thư trong kho Windows) hoặc
  `MAILVAULT_SIGN_PFX` + `MAILVAULT_SIGN_PFX_PASSWORD`; `build.bat` ký exe, DLL của app và bộ cài bằng `signtool` (SHA-256,
  có timestamp). Không đặt thì build vẫn chạy, chỉ không ký.
- Phiên bản: nguồn duy nhất `VERSION` (SemVer); build dev tự thêm `-dev.<số commit>+<sha>`. Commit theo Conventional Commits;
  `release.bat [auto|patch|minor|major] [-DryRun]` cập nhật `VERSION`, `CHANGELOG.md`, tạo commit và tag (không push).
- Icon sinh từ `assets\icon\mailvault.svg` bằng `installer\Build-Icon.ps1`. Test với PST thật: đặt `MAILVAULT_SAMPLE_PST`.

## Ghi chú kỹ thuật
- Đọc PST/OST: XstReader (Ms-PL, chỉ đọc) — xem `THIRD-PARTY-NOTICES.md`; MBOX: MimeKit.
- Khử trùng lặp: SHA-256 của người gửi | ngày gửi (UTC, giây) | tiêu đề chuẩn hóa | nội dung chuẩn hóa (khác tệp đính kèm thì
  lưu riêng). Dựng luồng: Message-ID/In-Reply-To/References → `PR_CONVERSATION_INDEX` → tiêu đề + người tham gia (45 ngày).
- Tài liệu cho người phát triển: `CLAUDE.md` (bất biến, quy tắc dữ liệu), `docs/design/knowledge-vault.md` (quyết định thiết kế).
