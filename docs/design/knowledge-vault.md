# Mail Vault → "Email Knowledge Vault": thiết kế tổng thể & lộ trình

> Trạng thái: **GĐ0–GĐ5 đã triển khai** · Ngày: 2026-11-27 · Áp dụng từ v0.3.x. Tài liệu sống — cập nhật khi từng giai đoạn được triển khai.
>
> Ghi chú triển khai GĐ0 (khác bản đề xuất):
> - Không thêm migration M8: trạng thái thiết lập được **suy ra từ dữ liệu** (nguồn đã quét, quy tắc, tiến độ phân tích) để
>   không bao giờ lệch thực tế; chỉ các quyết định (projects, threshold, retention) lưu ở bảng `settings` khoá `setup.ack.<bước>`.
> - Setting của workspace hiện có: `firm.name`, `firm.language`, `ai.threshold`, `retention.purge_enabled`. Toolset và chế độ
>   chỉ đọc là tham số khởi động máy chủ MCP (`--toolsets`, `--read-only`), lưu ở cấu hình app/công cụ AI, không ở DB.
> - Mặc định `retention.purge_enabled=true` để không đổi hành vi cũ; onboarding khuyến nghị chuyển sang tầng lạnh.
> - Ba prompt cũ (`tag_domains`, `review_unclassified`, `setup_engagement`) được gộp vào skill `mailvault-onboarding` /
>   `mailvault-curate`; `analyze_batch` giữ lại.
>
> Ghi chú triển khai GĐ1:
> - Migration v8: `email_fts`, `thread_fts` (FTS5 external content, `unicode61 remove_diacritics 2`) + trigger đồng bộ.
>   Workspace có sẵn dữ liệu cần dựng chỉ mục một lần (`start_reindex` / `reindex` / nút trên trang Tra cứu); trạng thái ở
>   setting `search.index` và bước `search_index` trong `get_setup_status`.
> - "đ" không phải d + dấu nên không được gấp; truy vấn tự thêm biến thể "đ" cho mỗi "d" (tối đa 8 biến thể).
> - Tìm theo luồng xếp hạng mỗi luồng theo kết quả tốt nhất giữa tóm tắt AI và các email của nó.
> - Chưa làm: hiển thị HTML bằng WebView2 và `ThreadReader` dùng chung với màn Kiểm duyệt — trang Tra cứu hiện văn bản thuần;
>   để sang giai đoạn sau cùng với xem trước tệp đính kèm (GĐ4).
>
> Ghi chú triển khai GĐ2:
> - Migration v9 (không phải M11 như bản đề xuất vì đánh số tuần tự): `emails.eml_sha256/eml_size/eml_hashed_utc`, `holds`,
>   `hold_items` (kind `email` | `thread`). Giữ cả luồng thì lưu cả từng email hiện có, nên vẫn được giữ khi luồng bị dựng lại.
> - Chưa băm cả file `.pst` (74 GB): provenance dựa vào đường dẫn, kích thước, thời điểm sửa lúc quét và mã mục (`email_occurrences`).
> - Thêm/gỡ/ngừng giữ ở Desktop là thao tác trực tiếp của người dùng (có hộp xác nhận); qua MCP, gỡ và ngừng giữ là hai pha.
> - Mặc định `retention.purge_enabled` vẫn `true`; legal hold bảo vệ email của vụ việc bất kể chính sách.
>
> Ghi chú triển khai GĐ3:
> - Migration v10: `service_lines`, `thread_service_lines` (source rule|ai|manual), `thread_insights` + `insight_fts`,
>   `thread_topics`, `thread_facts`, `profiles`, `profile_sections`, `profile_versions`; cột lease `insight_*` trên `threads`.
> - Luồng cần insight khi: chưa có, khác `InsightService.Version`, hoặc được phân tích lại sau insight (`analyzed_utc`) — không
>   cần trạng thái NeedsUpdate riêng. Chỉ luồng đã chấm điểm và còn ít nhất một email GIỮ.
> - Quy tắc mảng dịch vụ dùng chỉ mục FTS (email + tóm tắt) và thư mục Outlook; chạy lại sau mỗi lần phân nhóm.
> - Hồ sơ "Stale" tính động: có insight trong phạm vi mới hơn thời điểm lưu hồ sơ.
> - `find_precedents` dùng truy vấn OR trên `insight_fts` (bỏ từ phổ biến) — chưa phải tìm theo ngữ nghĩa (GĐ5).
> - Desktop hiển thị hồ sơ dạng Markdown thô; xuất Word để trợ lý AI làm khi cần.
>
> Ghi chú triển khai GĐ4:
> - Migration v11: `attachment_texts` (khử trùng lặp theo SHA-256 nội dung tệp, `attachment_fts`), `attachments` (tệp của từng
>   email, theo thứ tự), `attachment_scans` (email đã quét với phiên bản trích nào).
> - Trích trong Core (không phải Ingestion): PdfPig (Apache-2.0) cho PDF, DocumentFormat.OpenXml (MIT) cho docx/xlsx/pptx,
>   MimeKit cho email đính kèm; không OCR, không đọc định dạng nhị phân cũ (.doc/.xls/.ppt) và file nén.
> - Tìm theo luồng gộp cả kết quả trong tệp đính kèm; prompt insight có thêm đoạn đầu nội dung tệp của email GIỮ, nên
>   `InsightService.Version` được nâng lên `2026.11-k2`.
> - Chưa làm: xem tệp gốc ngay trong app (vẫn mở qua `.eml`), hiển thị HTML bằng WebView2.
>
> Ghi chú triển khai GĐ5:
> - Migration v12: `embeddings` (kind, ref_id, model, content_hash, vector 8-bit + scale). Hiện chỉ nhúng **luồng** (không
>   nhúng từng email/tệp đính kèm) để giới hạn chi phí; văn bản đại diện ưu tiên insight → tóm tắt AI → vài email đầu.
> - Mô hình: ONNX Runtime (MIT) + tokenizer Unigram tự viết đọc `tokenizer.json` (không thêm thư viện tokenizer); tiền tố
>   `query:`/`passage:` cho mô hình họ e5; mean pooling + chuẩn hoá L2.
> - Tìm vector bằng duyệt toàn bộ trong bộ nhớ (≈400 byte/luồng), nạp lại khi bảng `embeddings` đổi.
> - Gộp từ khoá + ý nghĩa bằng RRF (k=60) cho `search` scope threads (`mode` auto/keyword/semantic/hybrid) và `find_precedents`.
> - Người dùng tự tải mô hình (app không tải file từ internet).

## Bối cảnh
Mail Vault hiện là công cụ **dọn dẹp**: PST → kho `.eml` khử trùng lặp → luồng → phân nhóm (CLIENT/PROJECT/INTERNAL) → AI chấm điểm 1–5 qua MCP → KEEP/DELETE → export/purge. Khi triển khai MCP, người dùng thấy giá trị lớn hơn: biến kho email thành **nguồn tri thức chuyên môn** truy vấn được (tra cứu vụ việc cũ, lập hồ sơ khách hàng/dự án/mảng dịch vụ, nhận diện "cách xử lý" phù hợp) và **kho bằng chứng** (trích xuất email gốc khi tranh chấp).

Khoảng trống hiện tại (từ khảo sát code):
- Tìm kiếm chỉ `LIKE` trên tiêu đề/tóm tắt (`WorkspaceOperations.SearchThreads` L105, `Repository.QueryThreads` L952); không FTS, không tìm thân email, không xếp hạng.
- AI chỉ lưu `problem_context`, `professional_exchange_json`, điểm/rationale — không có chủ đề, quyết định, mốc thời gian, trích dẫn.
- Không có thực thể hồ sơ; khách hàng chỉ là chuỗi trên rule.
- Không có bằng chứng toàn vẹn: hash hiện tại là hash *nội dung chuẩn hoá* để khử trùng lặp (`ContentHasher`), không phải hash byte của file; không manifest, không legal hold; purge có thể xoá email cần cho tranh chấp.
- Settings chỉ có `ai.threshold`; không có trạng thái onboarding để AI dẫn hướng.
- MCP: 36 tool + 4 prompt, không có resource; không có skill.
- Desktop: 4 bước, chỉ có màn Review để duyệt; thân email hiển thị text thuần.

Quyết định đã chốt: **FTS5 trước, ngữ nghĩa (embeddings cục bộ) sau**; **trích text đính kèm ở giai đoạn sau, không OCR**; **DELETE = tầng lạnh, purge có kiểm soát + legal hold**; skill phục vụ **Claude Desktop, Claude Code và Antigravity**.

---

## 1. Mô hình khái niệm: 3 trụ cột trên 1 kho

```
                 ┌──────────── Trợ lý AI (MCP + Skills) ────────────┐
                 │ onboarding · curate · research · profile ·        │
                 │ evidence · cleanup                                 │
                 └───────────────────────┬────────────────────────────┘
   CURATE (có sẵn)        KNOW (mới)               PROVE (mới)
   phân nhóm, chấm điểm   tìm kiếm, insight,       hash byte, provenance,
   KEEP/DELETE, purge     hồ sơ, tiền lệ           legal hold, gói bằng chứng
                 └───────────────────────┬────────────────────────────┘
         Kho bất biến: store/<hash>.eml + mailvault_state.db (+ index)
```

Nguyên tắc xuyên suốt:
1. **Kho `.eml` là nguồn sự thật bất biến**; mọi index/insight/hồ sơ là dữ liệu dẫn xuất, dựng lại được.
2. **Mọi câu trả lời tri thức phải có trích dẫn** `T<threadId>/E<emailId>` truy ngược tới email gốc.
3. **Ghi hai pha**: thao tác ghi hàng loạt/huỷ diệt trả về *bản xem trước + `confirmToken`* trước, chỉ thực thi khi gửi lại token (tổng quát hoá pattern `purge_deleted(confirm)` + `preview_classification` sẵn có).
4. **Giữ các bất biến trong CLAUDE.md** (migration chỉ thêm cuối, gán tay không bị ghi đè, thao tác dài qua `JobManager` + `WorkspaceLock`, mọi ghi đều audit).

---

## 2. Thiết kế dữ liệu (các migration mới nối cuối `StateDatabase.Migrations`)

### 2.1 Setup & settings (M8)
- Mở rộng bảng `settings` bằng lớp typed `WorkspaceSettings` (Core/Setup) — khoá có namespace: `firm.name`, `firm.internal_domains` (đã có bảng), `ai.threshold`, `retention.purge_enabled`, `retention.cold_excluded_from_search`, `index.include_attachments`, `mcp.toolsets`, `mcp.read_only`, `ui.language`.
- `setup_steps(step, status, completed_utc, detail)` — trạng thái onboarding (sources, internal_domains, scan, tag_domains, service_lines, projects, threshold, retention, ai_connected). Dùng cho `get_setup_status` và checklist trên Desktop.

### 2.2 Tìm kiếm (M9)
- `email_fts` (FTS5, `tokenize='unicode61 remove_diacritics 2'` để gõ không dấu vẫn tìm được tiếng Việt): subject, body_delta, sender, recipients, attachment_names; content-less/external-content trỏ `emails`.
- `thread_fts`: subject, problem_context, professional_exchange, client/project/topic, insight text.
- Đồng bộ: `SearchIndexer` cập nhật tăng dần sau ingest/analysis/insight (job), có lệnh `reindex`. Email `purged` bị loại; email DELETE (tầng lạnh) bị loại khỏi kết quả mặc định, bật lại bằng `includeCold`.
- (Giai đoạn 5) `chunks(id, kind email|thread|attachment, ref_id, text)` + `embeddings(chunk_id, model, vector BLOB)`; `IEmbeddingProvider` (ONNX `multilingual-e5-small`, offline); xếp hạng lai BM25 + cosine (RRF). Chỉ nhúng luồng KEEP + tóm tắt để giới hạn chi phí.

### 2.3 Tri thức (M10)
- `service_lines(name, keywords, folder_keywords, parent)` — taxonomy mảng dịch vụ (vd. Thuế/CIT, Kiểm toán, M&A/DD, Pháp lý doanh nghiệp…) do người dùng định nghĩa qua onboarding; `thread_service_lines(thread_id, service_line, source rule|ai|manual)`.
- **Insight là một pass AI riêng, không nằm trong chấm điểm** — để không phải nâng `AnalysisPrompt.Version` (sẽ làm toàn bộ kho phải chấm lại). `InsightPrompt` có version riêng; cột `threads.insight_status/insight_version`, hàng đợi claim/submit riêng (tái dùng cơ chế lease của `AgentBridge`). Chỉ chạy cho luồng có email KEEP.
  - `thread_insights(thread_id, issue_summary, approach, outcome, json, version, model, utc)`
  - `thread_topics(thread_id, topic, source)` — chủ đề vấn đề (từ vựng kiểm soát + tự do).
  - `thread_facts(id, thread_id, kind decision|commitment|deadline|fee|position|dispute_signal|legal_ref|deliverable, text, fact_date, actor, email_id)` — mỗi fact bắt buộc có `email_id` làm trích dẫn.
- **Hồ sơ** `profiles(id, kind client|project|service_line, name, status current|stale, version, generated_utc, model)` + `profile_sections(profile_id, section, markdown, citations_json)` + `profile_versions` (lưu lịch sử). Các section chuẩn: Tổng quan · Dòng thời gian · Đầu mối liên hệ · Vấn đề thường gặp · Cách xử lý/lập trường đã dùng (playbook) · Rủi ro & điểm tranh chấp · Việc còn mở. Hồ sơ chuyển `stale` khi có luồng/insight mới thuộc phạm vi (giống `NeedsUpdate`).
- Hồ sơ do AI soạn qua MCP: `claim_profile(kind,name)` trả về dữ liệu đã tổng hợp sẵn (insights, facts, timeline, contacts từ SQL — app làm phần tổng hợp xác định, AI chỉ viết) → `submit_profile`. Validator kiểm tra mọi citation tồn tại.

### 2.4 Bằng chứng (M11)
- `emails.eml_sha256`, `emails.eml_size` — hash byte của file `.eml` trong store (tính khi ghi; job backfill cho kho cũ). Khác `content_hash` (khử trùng lặp).
- `sources` lưu thêm `pst_sha256` tuỳ chọn (job riêng vì file lớn, chỉ đọc) và ảnh chụp size/mtime lúc quét — provenance đã có qua `email_occurrences` (PST, folder, source_key).
- `holds(id, name, matter, reason, created_by, created_utc, released_utc)` + `hold_items(hold_id, email_id, thread_id, added_utc)`. **Email thuộc hold đang mở: không purge được, không đổi được hiệu lực DELETE thành xoá vật lý**; `Repository.PurgeDeleted` và `ExportService.PurgeDeleted` kiểm tra hold.
- Gói bằng chứng (`EvidenceExportService`, job): thư mục/zip gồm `.eml` sao nguyên byte, bản đọc HTML/PDF (giai đoạn sau), `manifest.json` + `manifest.csv` (email id, Message-ID, ngày, From/To, subject, eml_sha256, PST nguồn, folder, source_key, thời điểm quét), `chain_of_custody.txt` (ai/khi nào xuất, từ hold nào), hash của chính manifest. Tuỳ chọn PST con chỉ gồm các email này (tái dùng `PstExportService`).
- **Minh bạch**: manifest ghi rõ `.eml` được *dựng lại từ MAPI trong PST* (không phải MIME gốc của máy chủ), header transport gốc được giữ trong `X-`/header nguyên bản — để không tuyên bố quá mức về tính nguyên bản.
- `verify-evidence <folder>` (CLI + MCP + Desktop): băm lại và đối chiếu manifest.

### 2.5 Dọn dẹp (tầng lạnh)
- DELETE ⇒ "lạnh": ẩn khỏi tra cứu/hồ sơ/export mặc định; vẫn trong store.
- Purge vật lý giữ nguyên quy trình 2 lần xác nhận, thêm chặn: hold đang mở, và cảnh báo nếu email được trích dẫn trong hồ sơ/insight. Chính sách `retention.purge_enabled` (mặc định tắt sau khi bật tri thức).

---

## 3. Kiến trúc mã (mở rộng được)

Thêm module trong `src/MailVault.Core` theo tính năng, mỗi module có repository riêng dùng chung connection/transaction của `StateDatabase` (tách dần `Repository.cs` >1000 dòng):
```
Core/Setup      WorkspaceSettings, SetupStatusService, ConfirmTokenService (ghi hai pha)
Core/Search     SearchIndexer, SearchService (FTS5; sau: HybridRanker), IEmbeddingProvider
Core/Knowledge  InsightPrompt/Validator, InsightBridge, ProfileBuilder (tổng hợp xác định), ProfileValidator, ServiceLineClassifier
Core/Evidence   EmlHasher, HoldService, EvidenceExportService, EvidenceVerifier
Core/Agent      WorkspaceOperations → tách partial/facade theo nhóm: Curate, Knowledge, Evidence, Setup
Ingestion       IAttachmentTextExtractor (PdfPig, OpenXml cho DOCX/XLSX, TXT/CSV) — giai đoạn 4
Cli/Mcp         McpTools tách file theo toolset; McpResources; McpPrompts sinh từ skills
skills/         Nguồn duy nhất của bộ skill (Markdown), nhúng vào Cli làm EmbeddedResource
```
Điểm mở rộng: extractor đính kèm, embedding provider, loại hồ sơ, section hồ sơ, loại fact — đều là đăng ký/enum có version, không sửa luồng chính.

---

## 4. Thiết kế MCP

### 4.1 Toolsets & chế độ
- Tool được gắn nhóm: `setup`, `curate` (36 tool hiện có), `knowledge`, `evidence`. `mailvault-mcp mcp --toolsets knowledge,evidence --read-only` — giảm số tool đưa vào ngữ cảnh AI và cho phép một cấu hình "chỉ tra cứu" an toàn. Cấu hình chọn trong Desktop, `McpClientInstaller` ghi `args` tương ứng (giữ nguyên các bảo đảm hiện tại của installer).
- Giữ tên tool cũ (tương thích); tool mới đặt tên rõ động từ.

### 4.2 Tool mới
| Nhóm | Tool | Ghi chú |
|---|---|---|
| setup | `get_setup_status` | Bước nào xong/thiếu + **bước nên làm tiếp** + skill gợi ý |
| setup | `update_settings(changes, confirmToken?)` | Validate, ghi hai pha, audit |
| setup | `upsert_service_line`, `remove_service_line` | Taxonomy mảng dịch vụ |
| knowledge | `search(query, scope email\|thread\|attachment, filters, includeCold, limit, offset)` | FTS5 BM25, snippet có highlight, trả citation |
| knowledge | `get_email(emailId, maxChars)` | Kèm header đầy đủ, đính kèm, provenance |
| knowledge | `find_precedents(question, client?, serviceLine?)` | Tìm theo insight/topic/facts, trả "vấn đề → cách xử lý → kết quả" |
| knowledge | `get_timeline(entity, from, to, kinds)` | Facts + luồng theo thời gian |
| knowledge | `list_topics`, `list_profiles`, `get_profile` | |
| knowledge | `claim_insights` / `submit_insights`, `claim_profile` / `submit_profile` | Cùng mô hình lease như analysis |
| evidence | `create_hold`, `add_to_hold`, `list_holds`, `release_hold` | Ghi hai pha, audit |
| evidence | `start_evidence_export(holdId, format)`, `verify_evidence(path)` | Job |

Phong bì kết quả thống nhất cho mọi tool mới: `{ data, citations[], warnings[], nextSteps[] }` — `nextSteps` giúp AI dẫn hướng người dùng mà không cần đoán.

### 4.3 Resources & prompts
- Resource template: `mailvault://email/{id}` (eml/text), `mailvault://thread/{id}`, `mailvault://profile/{kind}/{name}`, `mailvault://guide/{skill}` (nội dung skill), `mailvault://setup` (trạng thái). Giúp người dùng "đính kèm" email/hồ sơ vào hội thoại trên client hỗ trợ.
- Prompts: mỗi skill có một prompt cùng tên (điểm vào cho slash-menu của Claude Desktop và cho Antigravity). 4 prompt cũ được thay bằng/gộp vào các skill tương ứng.
- `ServerInstructions` rút gọn: bản đồ 6 skill + quy tắc an toàn + "luôn gọi `get_setup_status` trước khi bắt đầu tác vụ lớn".

---

## 5. Bộ skill dẫn hướng

Nguồn duy nhất `skills/<name>/SKILL.md` (+ `references/*.md`), viết song ngữ (Việt là chính). Phân phối:
- **Claude Code**: `SkillInstaller` (Core/Agent, cùng các bảo đảm như `McpClientInstaller`: chỉ đụng thư mục `mailvault-*`, không ghi nếu giống, sao lưu trước khi ghi) chép vào `~/.claude/skills/`.
- **Claude Desktop**: build sinh `mailvault-skills-<version>.zip` mỗi skill; Desktop có nút "Xuất gói skill" + hướng dẫn tải lên (Settings → Capabilities). Đồng thời có sẵn qua MCP prompts.
- **Antigravity**: dùng MCP prompts + resources `mailvault://guide/*` (không phụ thuộc cơ chế skill riêng).
- Test đảm bảo prompt MCP và file SKILL.md đồng bộ (cùng nguồn nhúng).

Quy ước chung cho mọi skill:
1. Bắt đầu bằng `get_setup_status`; nếu thiếu điều kiện tiên quyết thì chuyển sang skill onboarding phần còn thiếu.
2. Hỏi **tối đa 1–3 câu mỗi lượt**, luôn đề xuất mặc định hợp lý, cho phép "dùng mặc định".
3. **Điểm xác nhận bắt buộc** trước mọi ghi hàng loạt/huỷ diệt: trình bày bản xem trước từ tool (preview + `confirmToken`), chờ "đồng ý" rõ ràng.
4. Câu trả lời tri thức luôn kèm trích dẫn; không bao giờ diễn giải lại thay cho trích nguyên văn khi làm bằng chứng.
5. Kết thúc bằng tóm tắt đã làm + bước tiếp theo đề xuất.

| Skill | Mục đích | Luồng hỏi đáp chính |
|---|---|---|
| `mailvault-onboarding` | Thiết lập workspace lần đầu / tiếp tục dang dở | Tên công ty & domain nội bộ → thư mục nguồn (nhắc đóng Outlook) → quét (job) → gắn nhãn domain theo lô (KH/trung lập/nội bộ) → taxonomy mảng dịch vụ (đưa mẫu sẵn để chọn) → gợi ý dự án đơn lẻ → ngưỡng giữ & chính sách lưu trữ → xác nhận và ghi settings |
| `mailvault-curate` | Chấm điểm & phân loại | Chọn phạm vi (nhóm/khách hàng) → vòng claim/submit có báo tiến độ → luồng thiếu phân nhóm → rà soát KEEP/DELETE ngẫu nhiên |
| `mailvault-research` | Tra cứu chuyên môn, tìm tiền lệ | Làm rõ câu hỏi (KH? giai đoạn? mảng?) → `search`/`find_precedents` → đọc luồng → trả lời có trích dẫn + mức độ chắc chắn |
| `mailvault-profile` | Lập/cập nhật hồ sơ KH/dự án/mảng | Chọn thực thể & phạm vi thời gian → kiểm tra insight còn thiếu (chạy bù) → `claim_profile` → viết từng section → `submit_profile` → đề xuất xuất Markdown/Word |
| `mailvault-evidence` | Chuẩn bị bằng chứng tranh chấp | Tiếp nhận vụ việc (bên liên quan, giai đoạn, vấn đề tranh chấp) → tìm ứng viên → người dùng duyệt danh sách → `create_hold` → `start_evidence_export` → `verify_evidence` → bàn giao kèm lưu ý giới hạn tính nguyên bản |
| `mailvault-cleanup` | Dọn tầng lạnh có kiểm soát | Thống kê DELETE → kiểm tra hold/trích dẫn → purge dry-run → xác nhận 2 lần |

---

## 6. Giao diện Desktop

Thanh điều hướng chuyển từ 4 bước tuyến tính sang **3 khu**, vẫn giữ cảm giác "wizard" cho người mới qua checklist:

- **Bắt đầu**
  - *Tổng quan* (mới, màn mặc định): checklist thiết lập từ `setup_steps` với nút "Làm tiếp", KPI kho, trạng thái kết nối AI, job đang chạy, việc chờ (luồng chưa chấm, hồ sơ `stale`).
- **Xử lý** (các bước hiện có)
  - *Nguồn & quy tắc* (bước 1; thêm tab Mảng dịch vụ, Chính sách lưu trữ) · *Quét & phân tích* (bước 2) · *Rà soát* (bước 3) · *Xuất & dọn dẹp* (bước 4, thêm khối hold).
- **Khai thác** (mới)
  - *Tra cứu*: ô tìm kiếm + bộ lọc dạng facet (nhóm, KH, dự án, mảng, thời gian, người gửi, có đính kèm, gồm tầng lạnh); kết quả có highlight; trình đọc luồng dùng chung với Rà soát, hiển thị HTML bằng **WebView2** (tắt script, chặn tải tài nguyên ngoài), danh sách đính kèm mở được.
  - *Hồ sơ*: danh sách thực thể (trạng thái current/stale) → trang hồ sơ theo section, dòng thời gian, đầu mối, trích dẫn bấm được mở email; xuất Markdown/Word; nút "Cập nhật bằng AI" hướng dẫn chạy skill `mailvault-profile`.
  - *Bằng chứng*: danh sách vụ việc/hold → email trong hold → xuất gói → kiểm tra gói.
- *Trợ lý AI* (tách từ thẻ MCP ở bước 1): trạng thái cài MCP & skill theo từng công cụ, chọn toolset, chế độ chỉ đọc, xuất gói skill cho Claude Desktop.

Tái dùng: style M3 trong `App.xaml`, `Loc`/`Strings.{vi,en}.xaml`, converter hiện có; tách control dùng chung `ThreadReader` (UserControl) cho Rà soát và Tra cứu. Settings giao diện (`AppSettings`) giữ nguyên; settings nghiệp vụ chuyển dần sang DB để MCP và Desktop dùng chung một nguồn.

---

## 7. Lộ trình triển khai (mỗi giai đoạn là một PR, Conventional Commits)

| GĐ | Nội dung | Kết quả cho người dùng |
|---|---|---|
| 0 | Viết tài liệu thiết kế này vào `docs/design/knowledge-vault.md`; Setup (M8, `get_setup_status`, `update_settings`, ghi hai pha, phong bì kết quả), toolsets/read-only, MCP resources, nguồn `skills/` + `SkillInstaller` + 2 skill `onboarding`, `curate`; Desktop *Tổng quan* + *Trợ lý AI* | Thiết lập có dẫn hướng qua AI |
| 1 | FTS5 (M9) + `SearchIndexer` + `search`, `get_email`; Desktop *Tra cứu* + `ThreadReader` WebView2; skill `research` | Tra cứu toàn văn nhanh, không dấu |
| 2 | Bằng chứng (M11): `eml_sha256` + backfill, holds, chặn purge, gói bằng chứng, verify; Desktop *Bằng chứng*; skill `evidence`, `cleanup` | Bảo toàn & trích xuất bằng chứng |
| 3 | Tri thức (M10): service lines, pass insight riêng, facts/topics, hồ sơ + `find_precedents`, `get_timeline`; Desktop *Hồ sơ*; skill `profile` | Hồ sơ KH/dự án/mảng, tiền lệ |
| 4 | Trích text đính kèm (PDF/DOCX/XLSX/TXT, không OCR) vào FTS | Tìm trong tài liệu đính kèm |
| 5 | Embeddings cục bộ + xếp hạng lai | Tìm theo ý nghĩa |

Ước lượng phạm vi: GĐ0–1 có thể làm ngay; GĐ3 lớn nhất (prompt + validator + UI hồ sơ).

---

## 8. File then chốt sẽ sửa/thêm
- `src/MailVault.Core/Data/StateDatabase.cs` — migration M8–M11 (chỉ thêm cuối).
- `src/MailVault.Core/Data/Repository.cs` — `PurgeDeleted` kiểm tra hold; tách repository theo module.
- `src/MailVault.Core/Agent/WorkspaceOperations.cs`, `AgentBridge.cs` — tool mới, tái dùng lease cho insight/profile.
- `src/MailVault.Core/Agent/McpClientInstaller.cs` — args toolsets/read-only; thêm `SkillInstaller.cs` cạnh nó.
- `src/MailVault.Core/Ingestion/IngestionPipeline.cs` (ghi `.eml` → tính `eml_sha256`), `Export/ExportService.cs`, `Export/PstExportService.cs` (tái dùng cho gói bằng chứng).
- `src/MailVault.Cli/McpTools.cs` → tách theo toolset; `Program.cs` (cờ `--toolsets`, `--read-only`, lệnh `reindex`, `verify-evidence`, `skills-install`).
- `src/MailVault.Desktop/MainWindow.xaml`, `ViewModels/MainViewModel.cs` (điều hướng 3 khu), view/VM mới, `Resources/Strings.{vi,en}.xaml`.
- Mới: `skills/**`, `docs/design/knowledge-vault.md`, module `Core/{Setup,Search,Knowledge,Evidence}`.

## 9. Kiểm thử & xác minh
- Unit (xUnit, dữ liệu giả `acmefirm.com`, "Tran Van An"; theo pattern `WorkspaceOperationsTests.SeedAsync` với `FakeMailSource`):
  - `MigrationTests`: DB cũ nâng cấp lên M8–M11 có sao lưu, dữ liệu giữ nguyên.
  - `SearchTests`: tìm không dấu ra kết quả có dấu; email purged/lạnh bị loại; reindex tăng dần.
  - `EvidenceTests`: `eml_sha256` ổn định; manifest verify đạt, sửa 1 byte thì fail; email trong hold không purge được.
  - `InsightTests`/`ProfileTests`: citation không tồn tại bị validator từ chối; luồng mới làm hồ sơ `stale`; dựng lại luồng không xoá insight (mở rộng bất biến hiện có).
  - `ConfirmTokenTests`: ghi hai pha — token sai/hết hạn bị từ chối, đều được audit.
  - `SkillInstallerTests` (như `McpClientInstallerTests`) + test đồng bộ prompt ↔ SKILL.md.
  - Giữ xanh `IntegrityTests`, `VerifyTests`, `IncrementalAnalysisTests`, `SafeguardTests`, `ProjectClassificationTests`.
- Chạy `dotnet build MailVault.slnx` và `dotnet test MailVault.slnx` mỗi giai đoạn.
- End-to-end: workspace thử nghiệm riêng (không trỏ vào thư mục nguồn), quét PST mẫu qua `MAILVAULT_SAMPLE_PST`; dùng Claude Code với MCP `mailvault` chạy lần lượt skill onboarding → research → evidence, kiểm tra gói bằng chứng bằng `verify-evidence`; mở Desktop kiểm tra Tổng quan, Tra cứu, Bằng chứng ở cả sáng/tối, VI/EN.
- Trước mỗi commit: rà `git diff --cached` không có dữ liệu thật.

