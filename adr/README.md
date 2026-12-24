# Architecture decisions

Why things are the way they are. The Mac app's ADRs
([ipsupport-llc/llmtray/adr](https://github.com/ipsupport-llc/llmtray/tree/main/adr))
are the specification for behaviour. These ADRs record where Windows differs
and why.

| ADR | Topic |
|---|---|
| [0001](0001-windows-app.md) | LLMTray for Windows: .NET 10 + WinUI 3, llama.cpp as a child process behind our own proxy, one MSIX shipped directly and through the Store, the feature map and phases (proposed) |
| [0002](0002-build-and-release.md) | Build, version and release in GitHub Actions; tag → package version; self-signed betas until a public certificate (accepted) |
| [0003](0003-updates.md) | Updates: the app checks GitHub Releases itself (stable/beta channels, like the Mac app); replaces `.appinstaller` feeds (accepted) |
| [0004](0004-portable-zip.md) | A portable ZIP beside the MSIX: no install, no admin, self-updating; for PCs that can't trust a self-signed package (accepted) |
| [0005](0005-scoop.md) | Scoop bucket for the portable ZIP, in its own repository (ipsupport-llc/scoop-bucket), updated by each release (accepted) |
| [0006](0006-localization.md) | Localization: shared with the Mac app (its translations at a pinned commit), Windows-only text machine-translated in CI (accepted) |
| [0015](0015-mcp-sign-in.md) | Signing in to web MCP servers with OAuth (Mac adr/0028): discovery, PKCE, loopback redirect, tokens under DPAPI (accepted) |
| [0017](0017-azure-signing.md) | Every release file signed with Azure Artifact Signing (OIDC, no stored key); the MSIX publisher change and carrying data over (accepted) |
| [0018](0018-memory.md) | Memory between chats (Mac adr/0024): learned notes, background reading preempted by any request, bge-m3 on a CPU llama-server (accepted) |
| [0019](0019-telemetry.md) | Anonymous daily usage statistics (Mac adr/0015): on for new installs only, what's sent shown, Reset ID (accepted) |
| [0020](0020-projects.md) | Projects, pins and project instructions in the Mac's `library.json` (Mac adr/0006, adr/0012) (accepted) |
| [0021](0021-project-files.md) | Project files (Mac adr/0012): copies, a confined reader process, SQLite FTS5 + bge-m3 hybrid search, one `project_files` tool, citations (accepted) |
| [0022](0022-show-a-window.md) | Showing the model a window, the screen or a browser tab (Mac adr/0030): the system capture picker, one frame, OCR for models that don't see; the current tab through UI Automation; the chat's network tools off after (accepted) |
| [0023](0023-spoken-messages.md) | Spoken messages for models that hear (Mac adr/0023): a microphone by Send, 16 kHz WAV in memory, `input_audio`, the latest eight clips (accepted) |
| [0024](0024-documents.md) | Documents (Mac adr/0020): `make_document` to a PDF with charts and math; Core converter and SVG charts, WebView2 prints with nothing loaded or run; tool groups (documents, each MCP server) loaded when needed with `load_tools` (accepted) |
| [0025](0025-microsoft-store.md) | Microsoft Store releases from CI: the release's unsigned packages restamped with the Partner Center identity into one `.msixupload`; submitted on stable tags through an approved `store` environment; Store copies never self-update (accepted) |
| [0026](0026-usage-statistics.md) | Usage statistics of the API (Mac Usage tab): requests and tokens per model, client and day, off until turned on, kept on this PC only; read from llama-server's `timings` / the answer's `usage` as the proxy passes it on (accepted) |
| [0027](0027-api-key-and-network.md) | An API key and the API on the local network (Mac #388): both off by default; on Windows the network only with the key required |
| [0028](0028-gpu-choice.md) | Which graphics card runs the model: Automatic, one card, all cards, or CPU only, saved by name, with a fallback chain card → other cards → CPU, also after a card is lost while running (accepted) |
| [0029](0029-mtp-drafter.md) | Speculative decoding with a model's MTP drafter (`mtp-*.gguf` beside it): a profile setting, off by default; the drafter is downloaded only when it's on; a drafter that doesn't load is left out (accepted) |
| [0030](0030-model-file-checks.md) | Checking a model's files before it loads: data hidden beside the weights, commands and hidden instructions in its chat template (accepted) |
| [0031](0031-get-models-window.md) | Get models: a window of its own instead of a dialog; our models asked live from our account, newest first; every model its own Download and progress; models the shipped llama.cpp doesn't know are said so before the download (accepted) |
| [0032](0032-model-memory.md) | Memory: each model marked by how it fits this PC (RAM and the cards' own memory), the wizard's pick recommended in Get models, and what the running model takes (accepted) |
| [0033](0033-experts-on-disk.md) | Mixture-of-experts models bigger than the graphics memory: experts read from the model file, the most used ones cached on the card (llama.cpp's `--moe-cache-fit`), off by default (accepted) |
| [0016](0016-folder-tools.md) | Folder tools (Mac adr/0014): granted folders only, every change approved item by item, Recycle Bin, journal and Undo (accepted) |

New ADR: next number, one topic, the decision first, then why.
