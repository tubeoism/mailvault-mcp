# Prerequisites

What a machine needs to build, test and package Mail Vault MCP. Everything is project-scoped: NuGet packages are restored
per project (pinned by `packages.lock.json`) and .NET tools by `.config/dotnet-tools.json` when present. Nothing is
installed globally by the build.

## Build and test
| Tool | Version | Check | Notes |
|---|---|---|---|
| Windows | 10/11 x64 | `winver` | The desktop app is WPF; CI runs on `windows-latest` |
| .NET SDK | 10.0.x | `dotnet --list-sdks` | `dotnet build MailVault.slnx`, `dotnet test MailVault.slnx` |
| Git | any recent | `git --version` | Build numbering reads tags (`git describe`); clone with full history |
| PowerShell | Windows PowerShell 5.1 (built in) | `powershell -Command $PSVersionTable.PSVersion` | Used by `build.bat` and `release.bat` |

## Packaging (`build.bat`)
| Tool | Version | Check | Notes |
|---|---|---|---|
| vpk (Velopack CLI) | pinned in `.config/dotnet-tools.json` | `dotnet tool list` | Project-local tool, restored by `build.bat` (`dotnet tool restore`) |
| signtool (Windows SDK) | optional | `where signtool` | Only when `MAILVAULT_SIGN_THUMBPRINT` or `MAILVAULT_SIGN_PFX` is set |

The embedding model is downloaded once by `installer\Get-Model.ps1` into `.cache\` (pinned, SHA-256 checked).

## Publishing a release (`scripts\publish-release.ps1`)
| Variable | Effect |
|---|---|
| `GITHUB_TOKEN` | Token with write access to this repository's releases; uploads `artifacts\velopack` as a draft (or published with `-Publish`) |

## Optional test inputs
| Variable | Effect |
|---|---|
| `MAILVAULT_SAMPLE_PST` | Runs the read-only integration tests against a real `.pst` |
| `MAILVAULT_EMBED_MODEL` | Runs the embedding tests against the real model |

## Continuous integration
`.github/workflows/ci.yml` restores in locked mode, builds in Release and runs every test on Windows for each pull request
and push to `main`. If a package change leaves `packages.lock.json` out of date, the job uploads the regenerated lock files
as the `packages-lock` artifact and fails.
