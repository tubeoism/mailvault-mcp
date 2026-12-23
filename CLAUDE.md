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
                          4 bước (Nhập dữ liệu → Phân nhóm → Duyệt thủ công → Xuất & Dọn), Tra cứu, Cài đặt; Help (?) ở mọi trang;
                          sáng/tối xanh lam (Resources/Palette.*.xaml), song ngữ VI/EN (Resources/Strings.*.xaml)
src/MailVault.Cli         `mailvault-mcp.exe`: CLI (ingest/classify/domains/tag/set-group/export/export-pst/export-mbox/verify/claim/submit/
                          release/reindex/embed/fingerprint/repair-store/restore/perf/mcp-install/skills-install…) + MCP server stdio
                          cho Claude for Teams (McpTools.cs — lớp mỏng gọi Core/Agent: WorkspaceOperations, JobManager)
tests/MailVault.Tests     xUnit: Core, Ingestion, CLI/MCP, và các kiểm tra tĩnh trên file nguồn (chuỗi, màu, XAML, skill)
tests/MailVault.Desktop.Tests  xUnit cho WPF: nạp thử view/hộp thoại (`Sta`, dispatcher không chạy) và ViewModel (`UiSession`, dispatcher chạy;
                          `FakeDialogs`); không bao giờ đụng settings.json hay registry của người dùng (`TestSettings`, `IStartupRegistration`)
skills/                   Bộ skill dẫn hướng (SKILL.md + references), nguồn duy nhất — nhúng vào Core (SkillCatalog), phát
                          ra MCP prompts/resources, cài vào Claude Code (SkillInstaller) và đóng gói .zip cho Claude Desktop
docs/design/              Thiết kế "Email Knowledge Vault" (lộ trình GĐ0–5)
docs/guide/               Hướng dẫn người mới: nguồn `huong-dan-nguoi-moi.html` → `.pdf` (in lại bằng `build-pdf.ps1`, Edge headless);
                          tên trang/nút phải khớp `Strings.vi.xaml`; chỉ dùng dữ liệu giả
```
- Pipeline: Ingest (PST → `.eml` store + DB) → Threading → Classify (CLIENT > PROJECT > INTERNAL) → AI (Claude qua MCP: claim/submit) → Review → Export.
- Các bất biến toàn vẹn — giữ nguyên khi sửa code (có test trong `IntegrityTests`, `VerifyTests`, `IncrementalAnalysisTests`, `SafeguardTests`):
  - Mỗi item của folder PST phải là một trong ba: email (`email_occurrences`), item không phải email (`source_skips`), hoặc lỗi mở (`ingest_issues`). Folder chỉ được `done` khi không còn lỗi mở.
  - Dựng lại luồng không đổi thread id và không xóa assessment. Luồng có thêm email chuyển sang `NeedsUpdate`, và chỉ email mới được gửi cho AI.
  - Đổi rubric hoặc prompt thì nâng `AnalysisPrompt.Version`. Tiêu chí riêng của người dùng (`ai.rubric.level1…5`,
    `ai.rubric.extra`) không nâng Version: phiên bản lưu là `AnalysisPrompt.EffectiveVersion` (= Version + "+r" + hash).
  - Quyết định GIỮ/XÓA cuối cùng = `COALESCE(override_disposition, rule_disposition, ai_disposition)` — chọn tay → quy tắc
    cứng (`RetentionRules`, "luôn giữ" thắng "luôn xóa") → điểm AI. Trong SQL chỉ dùng hằng `SqlText.Final/FinalA/FinalX/FinalAOrKeep`
    (khớp chỉ mục biểu thức; `DispositionSqlTests` chặn viết tay). Quy tắc được áp lại khi thêm/xóa quy tắc, sau mỗi lần lưu phân
    tích và sau khi phân nhóm (kể cả gán tay). Ngưỡng KEEP chỉ đổi qua `Repository.SetThreshold` (lưu + tính lại trong một giao dịch).
  - Chấm lại (`reanalyze_threads`) đánh dấu điểm AI cũ `source='stale'`: vẫn quyết định cho tới khi bị thay, nhưng tính là chưa
    chấm — luồng dài được chấm lại đủ mọi phần. `submit_analysis` từ chối luồng đang bị phiên khác giữ lease.
  - Ngày do người dùng/AI nhập (yyyy, yyyy-MM, yyyy-MM-dd) chỉ đọc qua `Search.Period` (`to=2024` = cả năm 2024; sai định dạng → lỗi).
    Mọi `LIKE` với chữ người dùng/AI nhập dùng `SqlText.Contains` + `ESCAPE '!'` (`LikeSqlTests`). Mọi bộ lọc danh sách luồng dựng bằng `Data.ThreadWhere`.
  - Kênh agent (`AgentChannel`: claude-code / claude-desktop / antigravity) lấy từ `--client` rồi tới MCP clientInfo; ghi vào
    cột `model`, lease owner và audit actor. Không dùng nhãn cố định.
  - Nguồn: danh sách `sources.paths` trong DB workspace (`SourceList`); mọi thư mục nguồn và thư mục chứa file nguồn là
    chỉ-đọc (`SourceList.ProtectedRoots`); chỉ bỏ qua đúng thư mục workspace (file .pst đặt thẳng trong đó), thư mục nguồn nằm dưới workspace vẫn được bảo vệ.
  - Thứ tự phân nhóm: gán tay → dự án đơn lẻ (từ khóa, hoặc bên liên quan trong thời gian dự án) → khách hàng (+ dự án thường xuyên) → dự án nội bộ → nội bộ. Gán tay không bao giờ bị quy tắc ghi đè (test trong `ProjectClassificationTests`).
  - `McpClientInstaller` chỉ thêm/thay mục `mailvault-mcp` trong file cấu hình của công cụ AI: giữ các mục khác, không ghi nếu đã đúng, sao lưu trước khi ghi, không đụng file JSON lỗi.
    Mục cũ `mailvault` (trước khi đổi tên) chỉ bị gỡ khi `McpServerSpec.IsLegacyEntry` nhận ra (`…\mailvault.exe mcp …`).
  - Thiết lập người dùng ở `%LOCALAPPDATA%\mailvault-mcp\settings.json` (`UserSettingsFile`, Desktop ghi, CLI/MCP đọc thư mục
    workspace); gỡ cài đặt không xóa. File này hỏng thì không bao giờ tự mở workspace mặc định: Desktop giữ các mục còn đọc được, hỏi lại thư mục
    nếu mất (`AppSettings.Salvage`, file hỏng giữ thành `settings.damaged-*.json`), CLI/MCP báo lỗi (`Workspace.ResolveDefault`). Ngưỡng KEEP chỉ lưu trong DB (`ai.threshold`). `WorkspaceMover` chép có kiểm SHA-256 từng
    file trước khi xóa thư mục cũ; đích phải trống, nằm ngoài nguồn và ngoài workspace cũ (xét cả đường dẫn thật sau junction); từ chối khi workspace có junction/symlink (không bao giờ đi theo liên kết); không "di chuyển" khi có nguồn nằm trong workspace cũ hoặc DB đang bị chương trình khác mở.
  - Cài đặt và tự cập nhật bằng Velopack (`Program.Main` chạy `VelopackApp` trước WPF, `SetAutoApplyOnStartup(false)`): cài cho
    người dùng hiện tại vào `%LOCALAPPDATA%\MailVaultMCP\current` (đường dẫn giữ nguyên qua các bản). Hook cài thêm thư mục đó vào
    PATH người dùng; hook cài và cập nhật xóa thư mục thiết lập cũ `%LOCALAPPDATA%\MailVault` nếu rỗng; hook gỡ xóa PATH và mục Run "Mail Vault MCP" (`StartupRegistration`), không xóa dữ liệu.
    `UpdateService` lấy bản từ GitHub Releases (`GithubSource`; Beta = có pre-release), không hạ cấp, chỉ cài gói tải từ đúng kênh đang chọn (`UpdateRules.IsFromChannel`, lưu trong `AppSettings`), chỉ cài khi thoát app hoặc
    khi người dùng bấm khởi động lại, và **không bao giờ cài khi `mailvault-mcp.exe` chạy từ thư mục cài đặt** (Claude đang dùng
    máy chủ MCP). Quy tắc thuần ở `UpdateRules` (test trong `MailVault.Desktop.Tests`). Bản cài bằng bộ cài Inno cũ (AppId
    `{00F21084-…}`) được đề nghị gỡ một lần (`LegacyInstall`); sau khi gỡ, ghi lại mục Run, PATH và trỏ lại cấu hình MCP.
  - Desktop chạy một bản mỗi người dùng (`SingleInstance`; mở lần hai thì gọi cửa sổ cũ lên). `--minimized` mở ẩn ở khay (chưa tải trang, chưa hỏi gì
    cho tới khi cửa sổ hiện);
    `AppSettings.MinimizeToTray` khiến đóng/thu nhỏ chỉ ẩn xuống khay (`TrayIcon`, Windows Forms NotifyIcon có sẵn trong .NET). `App.Restart` nhả mutex trước.
  - Nguồn đọc được: `.pst`, `.ost` (XstReader) và `.mbox` (`MboxMailSource`, MimeKit; khóa item = byte offset dòng "From ",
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
    `SqliteCancel.Scope`, client hủy thì truy vấn dừng). Kết quả claim phải vừa giới hạn tool-result của agent:
    `claim_threads`/`claim_insights` có ngân sách `maxChars` (mặc định 50 000; luồng đầu luôn trả, cắt đều mỗi email, ghi
    `truncated`; luồng sau không vừa thì trả lại hàng đợi ngay). `claim_threads` và `claim_insights` trả văn bản nhiều dòng (`AgentBridge.FormatText`,
    `InsightService.FormatText`), CLI `claim` vẫn JSON đủ luồng. `submit_analysis` không dựng lại prompt (`AnalysisService.Expected`).
  - Hàng đợi chấm điểm: claim lọc theo `ClaimFilter` (group/client/project/threadIds); `RemainingPending` chỉ đếm luồng claim
    được (kèm `Deferred`, `LeasedByOthers`). `release_threads` hoãn cấp lại (v19 `claim_deferred_until_utc`, 2 h nhân đôi
    mỗi lần, tối đa 24 h; vẫn cấp khi chỉ còn nó) — trả lại nội bộ khi lô không vừa thì không hoãn;
    `release_insights` hoãn cùng cách (v21, `InsightService.Defer`), claim insight lỗi giữa chừng thì trả lease ngay. Luồng dài chấm theo phần
    `AnalysisService.MaxEmailsPerPart` (150), không bỏ luồng nào. Nộp: EmailId ngoài luồng → lỗi, không lưu, lease giữ nguyên;
    thiếu email → lưu phần đã chấm, luồng `NeedsUpdate` và chỉ hỏi lại email thiếu — không bao giờ bịa điểm mặc định.
  - Gỡ quy tắc không làm mất lựa chọn tay: dòng `source='rule'` có `override_disposition` chuyển thành `stale` thay vì bị xóa.
  - Quy tắc "luôn xóa" quyết định trước (`RetentionRules.PreDecide`): email chưa chấm mà quy tắc DELETE khớp (và không quy tắc
    KEEP nào khớp) lưu assessment `source='rule'`, điểm 0, không gửi AI; áp lại ngưỡng bỏ qua các dòng này; gỡ/sửa quy tắc
    thì `Apply` xóa chúng và mở lại luồng cho AI. Ước lượng token (`GetPendingVolume`) không tính chúng.
  - Tool MCP luôn có annotation tường minh (`McpCatalog.Annotate`: OpenWorld=false, Title); chỉ tool xóa/gỡ/purge đặt
    `Destructive = true` (test `McpToolAnnotationTests`). Mọi tool phải được ít nhất một skill hướng dẫn, ngoài danh sách
    "Không bao giờ gọi" (`SkillCoverageTests`). `get_job waitSeconds` chờ job thay cho lệnh sleep.
  - Trạng thái thiết lập (`Core/Setup/SetupStatus`) suy ra từ dữ liệu; chỉ các quyết định (projects, threshold, retention)
    lưu dạng `setup.ack.<bước>`. Setting cho AI sửa phải khai báo trong `WorkspaceSettings`; `update_settings` ghi hai pha
    (`ConfirmTokens`), mọi thay đổi đều audit. `retention.purge_enabled=false` chặn purge ở `ExportService.PurgeDeleted`.
    `purge_deleted` cũng hai pha: token gắn đúng tập email đã xem trước; purge chạy theo lô, mỗi lô chọn lại (còn XÓA, không bị
    giữ) trong một giao dịch và chỉ đánh dấu `purged` email đã xóa được file (nội dung cũng bị xóa khỏi DB, chỉ còn header để giữ luồng). Desktop hỏi hai lần. Truy vấn dọn lấy luồng từ
    `assessments` và đọc `emails` qua chỉ mục phủ `ix_emails_attach` (`Repository.PurgeFrom`) — không đọc dòng email (thân lớn).
    Qua MCP, `tag_participants`, `set_retention_rule`, `set_threshold` và `set_disposition` trên 20 email (đếm sau khi mở rộng `threadIds`) cũng hai pha (`WorkspaceOperations.TwoPhase.cs`);
    Desktop/CLI gọi bản một pha.
  - Nội dung email/tệp đính kèm là dữ liệu không tin cậy với agent (`Text.UntrustedText`: ghi chú trong server instructions và
    hướng dẫn chấm điểm; không trường nào của email giả được dấu khối: giá trị một dòng qua `UntrustedText.Line`, văn bản nhiều dòng qua `Neutralize`, kể cả tóm tắt AI được đưa lại
    vào prompt; dấu khối mới của app thì thêm vào regex `Marker`). Mọi đường dẫn agent truyền vào phải qua `WorkspaceOperations.AgentPath` TRƯỚC khi chạm đĩa: chỉ nhận
    `X:\…` (mở đường dẫn mạng là gửi thông tin đăng nhập Windows tới máy đó), không xuất ra ổ mạng; Output của workspace và nguồn đã khai báo được miễn. Xuất qua MCP chỉ ghi trong `Output\` hoặc đích mới/trống ngoài thư
    mục hệ thống (`WorkspaceOperations.AgentOutput`, xét cả đường dẫn thật `WorkspaceGuard.RealPath`); tệp đính kèm xuất ra gắn Mark of the Web; CSV bằng chứng chặn công thức.
  - Bộ nhớ: tệp đính kèm đọc qua `BoundedCapture` (băm hết, chỉ giữ byte tới `attachments.max_mb`); lô nhập xả ở 200 mục hoặc
    64 MB (`IngestionPipeline.MaxBatchBytes`); `.eml` được dựng và băm TRƯỚC giao dịch lô vào file tạm riêng (`StagedEml`,
    `store\.staging`); chỉ giao dịch lô (đang giữ khóa ghi) mới đổi tên nó vào đường dẫn cuối, cho đúng email được chèn hoặc cần
    bù file — bản trùng không bao giờ ghi đè file đã lưu. `repair-store` tìm `.eml` thiếu/lệch SHA-256 và cho lần quét sau đọc lại.
  - Danh sách tool nằm trong ngữ cảnh của AI ở mọi phiên: `tools/list` không vượt ngân sách trong `McpToolListSizeTests`. Mô tả tool
    nói việc riêng của tool đó; quy tắc chung (hai pha, chờ job, hỏi người dùng) nằm ở server instructions và skill. `McpCatalog.Slim` bỏ
    `default: null`/kiểu null của tham số tùy chọn. Preset `--toolsets research` = các tool chỉ đọc mà skill `mailvault-research` dùng.
  - Tool MCP được gom theo toolset (`McpCatalog`); chế độ `--read-only` chỉ giữ tool có `ReadOnly = true` — tool ghi dữ liệu
    không bao giờ được đánh dấu ReadOnly. Sửa skill trong `skills/` (không sửa bản đã cài).
  - Tìm kiếm toàn văn: FTS5 external content (`email_fts`, `thread_fts`) đồng bộ bằng trigger trên `emails`/`threads`
    (chỉ khi cột được đánh chỉ mục thực sự đổi). Không ghi `emails`/`threads` bằng cách bỏ qua trigger (vd. `INSERT OR REPLACE`
    không bật recursive_triggers) — sẽ làm lệch chỉ mục. Đổi cột/tokenizer thì nâng `SearchService.IndexVersion` để buộc dựng lại.
  - Bằng chứng: SHA-256 của `.eml` được ghi ngay khi file được viết (`emails.eml_sha256`); không sửa file trong `store/` sau đó.
    Email thuộc legal hold đang mở (`Repository.HeldSql`) không bao giờ bị purge; hold đang mở không bao giờ bị xóa — chỉ hold đã
    release mới xóa được (`HoldService.Delete`, audit giữ bản tóm tắt); release, gỡ khỏi hold và xóa hold là ghi hai pha qua MCP.
    Giữ cả luồng theo `holds.thread_scope` (all = cả luồng kể cả email đến sau; keep = chỉ email GIỮ/chưa chấm lúc thêm). Gói bằng chứng không bao giờ ghi vào thư mục nguồn (`WorkspaceGuard`).
    Dựng lại luồng mà gộp luồng: hold và mảng dịch vụ gán tay đi theo id mới; insight/fact/topic/vector của luồng đã mất bị xóa
    (`Repository.MoveThreadKeyedData`); `verify` báo `thread_data_orphan`.
  - Tri thức: lượt insight (`Knowledge/InsightService`) tách khỏi chấm điểm, có `InsightService.Version` riêng — đổi prompt
    insight thì nâng nó (không nâng `AnalysisPrompt.Version`). `ai.combine_insights` (mặc định bật) chỉ nối phần INSIGHT vào
    hướng dẫn claim (không vào system prompt chấm điểm, nên `EffectiveVersion` không đổi); `submit_analysis` lưu `Insight` qua
    `InsightService.Submit` chỉ khi luồng chấm đủ, có email GIỮ và prompt không bị cắt — insight lỗi không làm mất điểm. Mọi fact phải dẫn `EmailId` thuộc luồng; mọi trích dẫn trong hồ sơ
    phải thuộc phạm vi đối tượng (`ProfileService.Submit` kiểm tra). Lưu hồ sơ luôn giữ bản trước trong `profile_versions`.
    Truy vấn Dapper có cột tính toán thì map vào lớp có setter (`Knowledge/Rows`), không map thẳng vào record vị trí.
  - Tệp đính kèm: chỉ đọc từ `.eml` trong kho, trong bộ nhớ (không ghi file tạm). Nội dung khử trùng lặp theo SHA-256
    (`attachment_texts`), mỗi email quét một lần cho mỗi `AttachmentTextExtractor.Version` — đổi cách trích thì nâng nó. Không
    bỏ qua im lặng: mọi tệp có trạng thái (ok/empty/unsupported/too_large/failed). Purge xóa cả nội dung đã trích không còn dùng.
    Trích ngoài giao dịch, ghi theo lô (`AttachmentService.BatchEmails`); lô chỉ giữ văn bản, không giữ byte của tệp; email bị purge
    trong lúc đọc thì không được ghi lại nội dung.
  - Tìm theo ý nghĩa: mô hình nhúng chạy cục bộ (ONNX Runtime) từ thư mục người dùng tự cấu hình (`semantic.model_dir`) —
    app không tự tải mô hình, không gửi văn bản ra ngoài. Vector theo `model` (không so vector khác mô hình), tính lại khi
    `content_hash` đổi. Không có mô hình thì mọi tìm kiếm vẫn chạy bằng từ khóa. Test dùng bộ nhúng giả; test với mô hình thật
    chỉ chạy khi đặt `MAILVAULT_EMBED_MODEL`.
  - Hiệu năng Desktop: không truy vấn DB trên UI thread. Đọc qua `BackgroundLoader` (chỉ kết quả mới nhất được áp), ghi
    qua `UiTask.TryWriteAsync` (`SqliteBusy.Limit` 5 s → báo "kho đang bận" thay vì treo). Constructor VM không truy vấn;
    trang tải khi được hiển thị. Thao tác chậm ghi vào `logs\perf_*.log` (`Perf.Measure`, ngưỡng `MAILVAULT_PERF_SLOW_MS`);
    `UiResponsivenessMonitor` ghi `ui_stall` kèm scope đang chạy. Truy vấn thống kê phải dùng chỉ mục bao phủ (v14,
    `StatisticsIndexTests`) — không đọc cả dòng của `emails`/`attachment_texts`/`assessments` (nội dung lớn).
    Tra cứu theo người gửi/nhận (`list_domains`, lọc domain, `search_emails` không có từ khóa, id email của luồng) đọc
    chỉ mục bao phủ `ix_emails_people` (v17) bằng `INDEXED BY`; `search_emails` có từ khóa dùng FTS.
    Tiến độ insight đếm qua `ix_threads_insight` + `ix_insights_version` (v21). Đọc luồng chỉ lấy thân của trang cần
    (`GetThreadPage`), prompt lấy `GetThreadEmailsForPrompt` (`body_text` chỉ cho email đầu khi thân ngắn). PRAGMA của kết nối đặt
    một lần mỗi kết nối vật lý (`StateDatabase.Open`), riêng `busy_timeout` đặt mỗi lần mở. Đọc nhiều thiết lập thì dùng
    `WorkspaceSettings.Read` (một truy vấn). Gộp nhiều số đếm thành một lượt phải đo lại: `SUM(CASE …)` trên cả bảng có thể chậm hơn
    các `COUNT` đi theo chỉ mục (`Repository.StatsSql`). Văn bản đại diện luồng (`SemanticService.Documents`) đổi là tính lại vector.
    Trang Tổng quan hiện số liệu lần trước (`overview.json` cạnh settings.json, chỉ số đếm) rồi làm mới ở nền.
    Tìm kiếm cũng vậy: đếm/xếp hạng JOIN qua chỉ mục bao phủ v15/v16 bằng `INDEXED BY` (`SearchService.EmailsFast`…),
    trang kết quả lọc theo `*_fts.rowid` (không theo `e.id`). Tìm kiếm trên Desktop hủy lượt cũ qua `SqliteCancel`
    (`BackgroundLoader(cancelPrevious: true)`, chỉ cho việc đọc). `mailvault-mcp perf` đo các truy vấn này trên DB mở chỉ
    đọc (`--query`, `--sql … --show`). Không chạy `mailvault-mcp` không kèm lệnh trên workspace thật: mặc định là `mcp`, sẽ nâng cấp DB.
  - Giao diện: mọi chữ hiển thị nằm trong `Strings.vi.xaml` và `Strings.en.xaml` (cùng khóa, cùng placeholder, không viết cứng
    trong XAML; `LocalizationTests`). Màu lấy từ `Palette.Light/Dark.xaml`, không viết mã màu trong view; mọi cặp chữ/nền đạt
    WCAG AA (`ContrastTests`). Mỗi chủ đề Help (`HelpViewModel.Topics`) có `Help.<id>.Title/Body` ở cả hai ngôn ngữ.
    Tiếng Việt viết dấu kiểu cũ (xóa, hủy, tùy, khóa) trong Strings và skill; "luồng" (EN "thread"), menu = tiêu đề trang; mọi khóa
    chuỗi đều được dùng (`XamlConsistencyTests`). Ô nhập/lọc dùng kiểu outlined chung; lọc nhiều lựa chọn (`MultiSelectDropDown`) là ComboBox
    thật: mục tóm tắt ẩn luôn được chọn, các mục là ô tích lọc ngay khi tích, danh sách giữ mở. Trạng thái rỗng dùng `Controls.EmptyState`.
    Thanh tiêu đề Windows theo sáng/tối (`ThemeService.ApplyTitleBar`, mọi cửa sổ kể cả hộp thoại). Nút có nội dung biểu tượng + chữ lấy
    chữ làm tên đọc được (`AccessibleNames.FromContent`, bật sẵn trong `PrimaryButton`/`SecondaryButton`/`TextButton`); nút lịch của
    DatePicker có tên theo ngôn ngữ app. Mọi view/cửa sổ tạo được không cần tham số đều được nạp thử ở cả hai chủ đề
    (`tests/MailVault.Desktop.Tests/XamlSmokeTests`). Brush đổi
    màu trong code (`ScoreBrushes`) không bao giờ là tài nguyên XAML (WPF đóng băng nó trong template → lỗi khi đổi chủ đề).
  - Thay đổi schema phải là một migration mới thêm vào cuối `StateDatabase.Migrations`; không sửa migration cũ. DB được tự sao lưu trước khi nâng cấp.
    Server MCP trả lời `initialize` ngay và nâng cấp ở nền (`WorkspaceUpgrade`); mọi tool/resource/prompt đọc DB phải đi qua
    `McpContext.Run`/`RunText` để chờ nâng cấp xong (quá hạn thì báo "đang nâng cấp, thử lại"). Mỗi bước migration kiểm tra lại
    phiên bản trong giao dịch IMMEDIATE, nên hai tiến trình nâng cấp cùng lúc không chạy trùng. Không thêm khóa ngoại vào bảng
    có sẵn (phải dựng lại bảng lớn): toàn vẹn giữa bảng do code giữ và `verify` kiểm. Khôi phục bản sao lưu:
    `mailvault-mcp restore <backups\…db>` (sao lưu bản hiện tại trước). Log trong `logs\` tự xóa sau 90 ngày.
  - Tham số tool MCP là camelCase trên đường truyền; skill và mô tả tool phải viết đúng như vậy (test trong `SkillCoverageTests`).
- Code vendored trong `src/MailVault.Ingestion/Vendor/XstReader` giữ header bản quyền Ms-PL; ghi chú thay đổi trong `THIRD-PARTY-NOTICES.md`.

## Lệnh
```bash
dotnet build MailVault.slnx
dotnet test MailVault.slnx   # gồm MailVault.Desktop.Tests (net10.0-windows, WPF): chỉ chạy trên Windows
dotnet run --project src/MailVault.Desktop
build.bat                 # build + test + publish (framework-dependent, cần .NET 10 Desktop Runtime) + gói Velopack
scripts\publish-release.ps1 [-Beta] [-Publish]   # đưa gói lên GitHub Releases (mặc định bản nháp; cần GITHUB_TOKEN)
release.bat [auto|patch|minor|major] [-DryRun]
```

- Ký số: `installer/Sign-Files.ps1` (chỉ khi đặt `MAILVAULT_SIGN_THUMBPRINT` hoặc `MAILVAULT_SIGN_PFX`); `vpk pack --signTemplate` gọi nó với
  `-OwnOnly` để Setup, Update.exe và launcher được ký trong lúc đóng gói, thư viện bên thứ ba giữ nguyên. `publish-release.ps1` chỉ tải lên khi HEAD là tag `vX.Y.Z` và gói đúng `VERSION`. Lock file NuGet
  (`packages.lock.json`) luôn gồm đồ thị `win-x64` (`RuntimeIdentifiers`) nên build và publish không làm đổi chúng.
- Publish: hai exe chung một thư mục `app` (`installer/Merge-Publish.ps1`). ReadyToRun chỉ cho assembly MailVault
  (`Directory.Build.targets`); thư viện giữ nguyên bản gốc có chữ ký Microsoft — R2R toàn bộ làm Symantec SONAR cách ly app.

## Phiên bản & commit
- Phiên bản nằm duy nhất trong `VERSION` (SemVer). Không sửa số phiên bản trong csproj hay .iss.
- Số build dev tự sinh từ git (`Directory.Build.targets`): `X.Y.Z-dev.<số commit từ tag>+<sha>`.
- Commit message theo **Conventional Commits** (`feat:`, `fix:`, `refactor:`, `docs:`, `chore:`, `feat!:` khi phá vỡ
  tương thích) để `release.bat` tự tính mức nâng phiên bản. Chỉ phát hành (`release.bat`) khi người dùng yêu cầu.
- Integration test với PST thật chỉ chạy khi đặt biến môi trường `MAILVAULT_SAMPLE_PST` (đọc giới hạn, chỉ đọc).
