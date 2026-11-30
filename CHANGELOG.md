# Changelog

All notable changes to Mail Vault MCP. Versions follow SemVer; this file is updated by release.bat.

## v0.8.0 — 2026-11-30

### Features
- bundled embedding model, export by branch, dependent label filters and clearer page names (fc5728f)
- clearer meaning-vector counts, scan totals row, faster page opening, start with Windows and tray mode (0ded152)
- formatted profile view with clickable citations, PDF export, service lines moved to Settings (b2ee954)
- optional insight in the same call as scoring (ai.combine_insights, on by default) (f673a8d)
- read .mbox archives as sources and export KEEP emails as mbox files (31599d1)
- review filters by client/project/topic, legal hold from the review page, thread hold scope and deleting released holds (5bb9996)
- search by sender, recipient and several clients/projects without keywords (6fd782c)
- export the plugin as a zip for Upload plugin in the Claude desktop app (6ab3a88)
- scoring queue and tool hints that keep AI agents moving (5395170)
- export the guided skills as one Claude Code plugin (9b5caac)
- add app icon for executables and installer (c9fe787)

### Fixes
- harden release and installer scripts (b2e5c6e)
- installer build works when started from PowerShell 7 and the desktop/CLI share one Logging.Abstractions (0947563)

## v0.7.2 — 2026-11-29

### Fixes
- rebuild domain discovery view instead of deferring refresh (cc3c35c)

## v0.7.1 — 2026-11-28

### Fixes
- answer MCP initialize at once and upgrade the database in the background (a069a86)

## v0.7.0 — 2026-11-28

### Features
- mailvault-start skill with vault overview and usage-aware unattended runs (f2b605f)

### Fixes
- keep MCP tools within agent limits on large workspaces (8c761a6)

### Other changes
- faster search, cancellable queries and a smaller, AV-friendly build (004063b)
- keep the desktop responsive on large, busy workspaces (7f8f311)

## v0.6.0 — 2026-11-28

### Features
- custom keep criteria and always keep/delete rules, manual grouping, insight tab (22c3961)
- record which AI tool did the work (claude-code, claude-desktop, antigravity) (f2a26bd)
- source list of folders and single files, read-only guard for every source (5b013b3)
- blue theme, workflow navigation, one settings page, help and plain bilingual texts (e630635)
- rename to Mail Vault MCP, remove the old CLI on install, choose the workspace folder (6deed70)

### Fixes
- review findings for sources, keep rules and workspace move (ec9c2af)

## v0.5.0 — 2026-11-27

### Features
- search by meaning with a local embedding model (ab9ba16)
- search inside attachments (PDF, Office, text; no OCR) (d97672a)

### Other changes
- shorter thread documents and length-sorted batches for embeddings (c7618ba)

## v0.4.0 — 2026-11-27

### Features
- knowledge pass, service lines and cited client/project profiles (23ba0aa)
- legal holds and verifiable evidence packs (43af8c1)
- full-text search of the archive with cited results (c1e5927)
- guided setup with skills, setup status and read-only MCP (937a2f8)

### Fixes
- write Claude Desktop config to its Claude-Data folder (f0e58f1)

### Other changes
- design for knowledge vault, evidence and guided MCP skills (2a5ad08)

## v0.3.0 — 2026-11-18

### Features
- AI only through MCP, with one-click setup for Claude and Antigravity (865402c)
- let Claude run the whole workflow through MCP (9b396cd)
- edit engagements, their parties and manual classifications (7378710)
- recurring and one-off engagements with parties and periods (aa10840)

## v0.2.0 — 2026-11-17

### Features
- back up before risky changes, audit decisions, safer dedup (2e27fac)
- analyse only new emails and keep thread ids stable (c46191d)
- reconcile workspace with the PST sources (8b4ba07)

### Fixes
- never drop folders or messages that fail to read (33afd62)
- checkpoint and cap the SQLite WAL so large workspaces open fast (da86d6f)
- open large workspaces without freezing the window (3106013)
- stop memory growth while reading PSTs and serialise workspace writers (4a379df)

### Other changes
- publish ReadyToRun executables (458c07a)
- ship framework-dependent executables and install the .NET 10 runtime on demand (4556cee)

## v0.1.1 — 2026-11-17

### Fixes
- find Inno Setup 7 and stop the CLI overwriting the desktop app (25c363d)

## v0.1.0 — 2026-11-17

### Features
- rename to Mail Vault CLI, Material Design 3 UI, installer and versioning (cce053c)

### Other changes
- Add PstDistill: Outlook PST distillation desktop app (.NET 10) (a8769da)
- Initial commit (ec57b16)
