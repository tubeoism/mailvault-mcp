# CLAUDE.md — Mail Vault MCP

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
- Chứa các email **đã extract từ `.pst`** (kho `.eml` khử trùng lặp, `mailvault_state.db`) phục vụ **sắp xếp, phân loại**
  và **lọc bỏ các email không cần thiết sau khi đã hoàn thành phân loại**.
- Là workspace mặc định của app; `Output/` và các báo cáo `.xlsx` cũng nằm ở đây.
- Việc dọn email `DELETE` chỉ diễn ra trong workspace này, sau khi phân loại xong và người dùng xác nhận.

### Bảo mật dữ liệu — chỉ commit CODE, không bao giờ commit dữ liệu thật
- Email chứa dữ liệu khách hàng: không commit email, `.eml`, `.pst`, `.db`, Output, log, ảnh chụp màn hình hay báo cáo vào git.
- **Không đưa dữ liệu thật vào code, test, comment, tài liệu hay commit message**: tên/tên miền/địa chỉ email khách hàng,
  tên đồng nghiệp, tiêu đề hay nội dung email lấy từ kho thật. Test và ví dụ chỉ dùng dữ liệu giả
  (vd. `acmefirm.com`, `abc.com.vn`, `delta.vn`, "Tran Van An").
- Trước mỗi commit: rà `git diff --cached` để chắc chắn chỉ có code/cấu hình/tài liệu và không lẫn định danh thật.
- Không gửi nội dung email ra dịch vụ bên ngoài. App không gọi AI; AI chỉ đọc email qua MCP server cục bộ trong công cụ người dùng tự dùng (Claude Desktop/Code, Antigravity).

## Kiến trúc
```
MailVault.slnx
src/MailVault.Core        Domain, chuẩn hóa, hash, quote-stripper, threading, classifier, SQLite repo, AI analyzer, exporter
src/MailVault.Ingestion   XstReader (Ms-PL, vendored trong Vendor/XstReader) + PstReader adapter, MimeKit, AngleSharp
src/MailVault.Desktop     `mailvault.exe`: WPF (net10.0-windows), Material Design 3 (MaterialDesignInXamlToolkit), CommunityToolkit.Mvvm, DI — Tổng quan,
                          4 bước (Nguồn & Quét → Phân nhóm → Duyệt thủ công → Xuất & Dọn), Tra cứu, Cài đặt; Help (?) ở mọi trang;
                          sáng/tối xanh lam (Resources/Palette.*.xaml), song ngữ VI/EN (Resources/Strings.*.xaml)
src/MailVault.Cli         `mailvault-mcp.exe`: CLI (ingest/classify/domains/tag/set-group/export/export-pst/verify) + MCP server stdio
                          cho Claude for Teams (McpTools.cs — lớp mỏng gọi Core/Agent: WorkspaceOperations, JobManager)
tests/MailVault.Tests     xUnit
skills/                   Bộ skill dẫn hướng (SKILL.md + references), nguồn duy nhất — nhúng vào Core (SkillCatalog), phát
                          ra MCP prompts/resources, cài vào Claude Code (SkillInstaller) và đóng gói .zip cho Claude Desktop
docs/design/              Thiết kế "Email Knowledge Vault" (lộ trình GĐ0–5)
```
- Pipeline: Ingest (PST → `.eml` store + DB) → Threading → Classify (CLIENT > PROJECT > INTERNAL) → AI (Claude qua MCP: claim/submit) → Review → Export.
- Các bất biến toàn vẹn — giữ nguyên khi sửa code (có test trong `IntegrityTests`, `VerifyTests`, `IncrementalAnalysisTests`, `SafeguardTests`):
  - Mỗi item của folder PST phải là một trong ba: email (`email_occurrences`), item không phải email (`source_skips`), hoặc lỗi mở (`ingest_issues`). Folder chỉ được `done` khi không còn lỗi mở.
  - Dựng lại luồng không đổi thread id và không xoá assessment. Luồng có thêm email chuyển sang `NeedsUpdate`, và chỉ email mới được gửi cho AI.
  - Đổi rubric hoặc prompt thì nâng `AnalysisPrompt.Version`. Tiêu chí riêng của người dùng (`ai.rubric.level1…5`,
    `ai.rubric.extra`) không nâng Version: phiên bản lưu là `AnalysisPrompt.EffectiveVersion` (= Version + "+r" + hash).
  - Quyết định GIỮ/XÓA cuối cùng = `COALESCE(override_disposition, rule_disposition, ai_disposition)` — chọn tay → quy tắc
    cứng (`RetentionRules`, "luôn giữ" thắng "luôn xóa") → điểm AI. Mọi truy vấn mới phải dùng đúng thứ tự này. Quy tắc được áp
    lại khi thêm/xoá quy tắc, sau mỗi lần lưu phân tích và sau khi phân nhóm (kể cả gán tay).
  - Kênh agent (`AgentChannel`: claude-code / claude-desktop / antigravity) lấy từ `--client` rồi tới MCP clientInfo; ghi vào
    cột `model`, lease owner và audit actor. Không dùng nhãn cố định.
  - Nguồn: danh sách `sources.paths` trong DB workspace (`SourceList`); mọi thư mục nguồn và thư mục chứa file nguồn là
    chỉ-đọc (`SourceList.ProtectedRoots`); chỉ bỏ qua đúng thư mục workspace (file .pst đặt thẳng trong đó), thư mục nguồn nằm dưới workspace vẫn được bảo vệ.
  - Thứ tự phân nhóm: gán tay → dự án đơn lẻ (từ khoá, hoặc bên liên quan trong thời gian dự án) → khách hàng (+ dự án thường xuyên) → dự án nội bộ → nội bộ. Gán tay không bao giờ bị quy tắc ghi đè (test trong `ProjectClassificationTests`).
  - `McpClientInstaller` chỉ thêm/thay mục `mailvault-mcp` trong file cấu hình của công cụ AI: giữ các mục khác, không ghi nếu đã đúng, sao lưu trước khi ghi, không đụng file JSON lỗi.
    Mục cũ `mailvault` (trước khi đổi tên) chỉ bị gỡ khi `McpServerSpec.IsLegacyEntry` nhận ra (`…\mailvault.exe mcp …`).
  - Thiết lập người dùng ở `%LOCALAPPDATA%\mailvault-mcp\settings.json` (`UserSettingsFile`, Desktop ghi, CLI/MCP đọc thư mục
    workspace); gỡ cài đặt không xoá. Ngưỡng KEEP chỉ lưu trong DB (`ai.threshold`). `WorkspaceMover` chép có kiểm SHA-256 từng
    file trước khi xoá thư mục cũ; đích phải trống và nằm ngoài nguồn; không "di chuyển" khi có nguồn nằm trong workspace cũ hoặc DB đang bị chương trình khác mở.
  - Bộ cài (`installer/MailVault.iss`) gỡ sản phẩm cũ "Mail Vault CLI" (AppId `{7C4E2B8A-…}`) trước khi cài; không xoá dữ liệu người dùng.
    Gỡ cài đặt xoá mục Run "Mail Vault MCP" (chạy cùng Windows do app ghi ở HKCU, `StartupRegistration`).
  - Desktop chạy một bản mỗi người dùng (`SingleInstance`; mở lần hai thì gọi cửa sổ cũ lên). `--minimized` mở ẩn ở khay;
    `AppSettings.MinimizeToTray` khiến đóng/thu nhỏ chỉ ẩn xuống khay (`TrayIcon`, H.NotifyIcon.Wpf). `App.Restart` nhả mutex trước.
  - Nguồn đọc được: `.pst`, `.ost` (XstReader) và `.mbox` (`MboxMailSource`, MimeKit; khoá item = byte offset dòng "From ",
    cả file là một thư mục). Dùng `MailSourceFactory` (không dùng thẳng `PstMailSourceFactory`). Xuất: thư mục `.eml`, `.pst`,
    `.mbox` (mboxrd, `MboxExportService`) — cùng bộ lọc GIỮ.
  - PDF hồ sơ: Markdig → MigraDoc (`Knowledge/MarkdownPdf`). **PDFsharp-MigraDoc giữ ở 6.2.x (MIT)** — từ 6.5 là AGPL-3.0
    và đòi license lúc chạy; không nâng cấp.
  - Logic tool MCP nằm trong `Core/Agent` (có test trong `WorkspaceOperationsTests`). Thao tác chạy lâu đi qua `JobManager`, giữ `WorkspaceLock`. Thao tác ghi đều được audit.
  - Chạy tự động (skill `mailvault-start`, scheduled task của công cụ AI): chỉ các việc `Recommendation.Unattended`
    (chấm điểm, insight, job attachments/embed/reindex). Giới hạn nằm trong `WorkspaceSettings` (`autorun.*`, mặc định tắt);
    quyết định chạy/dừng ở `AutorunPolicy.Decide` (app không thấy hạn mức của AI — agent truyền vào `record_autorun`);
    mỗi lượt ghi một dòng `autorun_runs` (v18) và audit.
  - Mọi tool MCP đi qua `McpContext.Run`/`RunText` (đo `mcp.<tool>` vào perf log; tool tra cứu nhận `CancellationToken` →
    `SqliteCancel.Scope`, client huỷ thì truy vấn dừng). Kết quả claim phải vừa giới hạn tool-result của agent:
    `claim_threads`/`claim_insights` có ngân sách `maxChars` (mặc định 50 000; luồng đầu luôn trả, cắt đều mỗi email, ghi
    `truncated`; luồng sau không vừa thì trả lại hàng đợi ngay). `claim_threads` trả văn bản nhiều dòng (`AgentBridge.FormatText`),
    CLI `claim` vẫn JSON đủ luồng. `submit_analysis` không dựng lại prompt (`AnalysisService.Expected`).
  - Hàng đợi chấm điểm: claim lọc theo `ClaimFilter` (group/client/project/threadIds); `RemainingPending` chỉ đếm luồng claim
    được (kèm `Deferred`, `LeasedByOthers`). `release_threads` hoãn cấp lại (v19 `claim_deferred_until_utc`, 2 h nhân đôi
    mỗi lần, tối đa 24 h; vẫn cấp khi chỉ còn nó) — trả lại nội bộ khi lô không vừa thì không hoãn. Luồng dài chấm theo phần
    `AnalysisService.MaxEmailsPerPart` (150), không bỏ luồng nào. Nộp: EmailId ngoài luồng → lỗi, không lưu, lease giữ nguyên;
    thiếu email → lưu phần đã chấm, luồng `NeedsUpdate` và chỉ hỏi lại email thiếu — không bao giờ bịa điểm mặc định.
  - Quy tắc "luôn xoá" quyết định trước (`RetentionRules.PreDecide`): email chưa chấm mà quy tắc DELETE khớp (và không quy tắc
    KEEP nào khớp) lưu assessment `source='rule'`, điểm 0, không gửi AI; áp lại ngưỡng bỏ qua các dòng này; gỡ/sửa quy tắc
    thì `Apply` xoá chúng và mở lại luồng cho AI. Ước lượng token (`GetPendingVolume`) không tính chúng.
  - Tool MCP luôn có annotation tường minh (`McpCatalog.Annotate`: OpenWorld=false, Title); chỉ tool xoá/gỡ/purge đặt
    `Destructive = true` (test `McpToolAnnotationTests`). Mọi tool phải được ít nhất một skill hướng dẫn, ngoài danh sách
    "Không bao giờ gọi" (`SkillCoverageTests`). `get_job waitSeconds` chờ job thay cho lệnh sleep.
  - Trạng thái thiết lập (`Core/Setup/SetupStatus`) suy ra từ dữ liệu; chỉ các quyết định (projects, threshold, retention)
    lưu dạng `setup.ack.<bước>`. Setting cho AI sửa phải khai báo trong `WorkspaceSettings`; `update_settings` ghi hai pha
    (`ConfirmTokens`), mọi thay đổi đều audit. `retention.purge_enabled=false` chặn purge ở `ExportService.PurgeDeleted`.
  - Tool MCP được gom theo toolset (`McpCatalog`); chế độ `--read-only` chỉ giữ tool có `ReadOnly = true` — tool ghi dữ liệu
    không bao giờ được đánh dấu ReadOnly. Sửa skill trong `skills/` (không sửa bản đã cài).
  - Tìm kiếm toàn văn: FTS5 external content (`email_fts`, `thread_fts`) đồng bộ bằng trigger trên `emails`/`threads`
    (chỉ khi cột được đánh chỉ mục thực sự đổi). Không ghi `emails`/`threads` bằng cách bỏ qua trigger (vd. `INSERT OR REPLACE`
    không bật recursive_triggers) — sẽ làm lệch chỉ mục. Đổi cột/tokenizer thì nâng `SearchService.IndexVersion` để buộc dựng lại.
  - Bằng chứng: SHA-256 của `.eml` được ghi ngay khi file được viết (`emails.eml_sha256`); không sửa file trong `store/` sau đó.
    Email thuộc legal hold đang mở (`Repository.HeldSql`) không bao giờ bị purge; hold đang mở không bao giờ bị xoá — chỉ hold đã
    release mới xoá được (`HoldService.Delete`, audit giữ bản tóm tắt); release, gỡ khỏi hold và xoá hold là ghi hai pha qua MCP.
    Giữ cả luồng theo `holds.thread_scope` (all = cả luồng kể cả email đến sau; keep = chỉ email GIỮ/chưa chấm lúc thêm). Gói bằng chứng không bao giờ ghi vào thư mục nguồn (`WorkspaceGuard`).
  - Tri thức: lượt insight (`Knowledge/InsightService`) tách khỏi chấm điểm, có `InsightService.Version` riêng — đổi prompt
    insight thì nâng nó (không nâng `AnalysisPrompt.Version`). `ai.combine_insights` (mặc định bật) chỉ nối phần INSIGHT vào
    hướng dẫn claim (không vào system prompt chấm điểm, nên `EffectiveVersion` không đổi); `submit_analysis` lưu `Insight` qua
    `InsightService.Submit` chỉ khi luồng chấm đủ, có email GIỮ và prompt không bị cắt — insight lỗi không làm mất điểm. Mọi fact phải dẫn `EmailId` thuộc luồng; mọi trích dẫn trong hồ sơ
    phải thuộc phạm vi đối tượng (`ProfileService.Submit` kiểm tra). Lưu hồ sơ luôn giữ bản trước trong `profile_versions`.
    Truy vấn Dapper có cột tính toán thì map vào lớp có setter (`Knowledge/Rows`), không map thẳng vào record vị trí.
  - Tệp đính kèm: chỉ đọc từ `.eml` trong kho, trong bộ nhớ (không ghi file tạm). Nội dung khử trùng lặp theo SHA-256
    (`attachment_texts`), mỗi email quét một lần cho mỗi `AttachmentTextExtractor.Version` — đổi cách trích thì nâng nó. Không
    bỏ qua im lặng: mọi tệp có trạng thái (ok/empty/unsupported/too_large/failed). Purge xoá cả nội dung đã trích không còn dùng.
  - Tìm theo ý nghĩa: mô hình nhúng chạy cục bộ (ONNX Runtime) từ thư mục người dùng tự cấu hình (`semantic.model_dir`) —
    app không tự tải mô hình, không gửi văn bản ra ngoài. Vector theo `model` (không so vector khác mô hình), tính lại khi
    `content_hash` đổi. Không có mô hình thì mọi tìm kiếm vẫn chạy bằng từ khoá. Test dùng bộ nhúng giả; test với mô hình thật
    chỉ chạy khi đặt `MAILVAULT_EMBED_MODEL`.
  - Hiệu năng Desktop: không truy vấn DB trên UI thread. Đọc qua `BackgroundLoader` (chỉ kết quả mới nhất được áp), ghi
    qua `UiTask.TryWriteAsync` (`SqliteBusy.Limit` 5 s → báo "kho đang bận" thay vì treo). Constructor VM không truy vấn;
    trang tải khi được hiển thị. Thao tác chậm ghi vào `logs\perf_*.log` (`Perf.Measure`, ngưỡng `MAILVAULT_PERF_SLOW_MS`);
    `UiResponsivenessMonitor` ghi `ui_stall` kèm scope đang chạy. Truy vấn thống kê phải dùng chỉ mục bao phủ (v14,
    `StatisticsIndexTests`) — không đọc cả dòng của `emails`/`attachment_texts`/`assessments` (nội dung lớn).
    Tra cứu theo người gửi/nhận (`list_domains`, lọc domain, `search_emails` không có từ khoá, id email của luồng) đọc
    chỉ mục bao phủ `ix_emails_people` (v17) bằng `INDEXED BY`; `search_emails` có từ khoá dùng FTS.
    Tìm kiếm cũng vậy: đếm/xếp hạng JOIN qua chỉ mục bao phủ v15/v16 bằng `INDEXED BY` (`SearchService.EmailsFast`…),
    trang kết quả lọc theo `*_fts.rowid` (không theo `e.id`). Tìm kiếm trên Desktop huỷ lượt cũ qua `SqliteCancel`
    (`BackgroundLoader(cancelPrevious: true)`, chỉ cho việc đọc). `mailvault-mcp perf` đo các truy vấn này trên DB mở chỉ
    đọc (`--query`, `--sql … --show`). Không chạy `mailvault-mcp` không kèm lệnh trên workspace thật: mặc định là `mcp`, sẽ nâng cấp DB.
  - Giao diện: mọi chữ hiển thị nằm trong `Strings.vi.xaml` và `Strings.en.xaml` (cùng khoá, cùng placeholder, không viết cứng
    trong XAML; `LocalizationTests`). Màu lấy từ `Palette.Light/Dark.xaml`, không viết mã màu trong view; mọi cặp chữ/nền đạt
    WCAG AA (`ContrastTests`). Mỗi chủ đề Help (`HelpViewModel.Topics`) có `Help.<id>.Title/Body` ở cả hai ngôn ngữ.
  - Thay đổi schema phải là một migration mới thêm vào cuối `StateDatabase.Migrations`; không sửa migration cũ. DB được tự sao lưu trước khi nâng cấp.
    Server MCP trả lời `initialize` ngay và nâng cấp ở nền (`WorkspaceUpgrade`); mọi tool/resource/prompt đọc DB phải đi qua
    `McpContext.Run`/`RunText` để chờ nâng cấp xong (quá hạn thì báo "đang nâng cấp, thử lại"). Mỗi bước migration kiểm tra lại
    phiên bản trong giao dịch IMMEDIATE, nên hai tiến trình nâng cấp cùng lúc không chạy trùng.
- Code vendored trong `src/MailVault.Ingestion/Vendor/XstReader` giữ header bản quyền Ms-PL; ghi chú thay đổi trong `THIRD-PARTY-NOTICES.md`.

## Lệnh
```bash
dotnet build MailVault.slnx
dotnet test MailVault.slnx
dotnet run --project src/MailVault.Desktop
build.bat                 # build + test + publish (framework-dependent, cần .NET 10 Desktop Runtime) + bộ cài Inno Setup
release.bat [auto|patch|minor|major] [-DryRun]
```

- Publish: hai exe chung một thư mục `app` (`installer/Merge-Publish.ps1`). ReadyToRun chỉ cho assembly MailVault
  (`Directory.Build.targets`); thư viện giữ nguyên bản gốc có chữ ký Microsoft — R2R toàn bộ làm Symantec SONAR cách ly app.

## Phiên bản & commit
- Phiên bản nằm duy nhất trong `VERSION` (SemVer). Không sửa số phiên bản trong csproj hay .iss.
- Số build dev tự sinh từ git (`Directory.Build.targets`): `X.Y.Z-dev.<số commit từ tag>+<sha>`.
- Commit message theo **Conventional Commits** (`feat:`, `fix:`, `refactor:`, `docs:`, `chore:`, `feat!:` khi phá vỡ
  tương thích) để `release.bat` tự tính mức nâng phiên bản. Chỉ phát hành (`release.bat`) khi người dùng yêu cầu.
- Integration test với PST thật chỉ chạy khi đặt biến môi trường `MAILVAULT_SAMPLE_PST` (đọc giới hạn, chỉ đọc).
