# Changelog

All notable changes to Mail Vault CLI. Versions follow SemVer; this file is updated by release.bat.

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
