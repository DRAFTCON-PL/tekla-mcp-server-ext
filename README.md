<div align="center">

<img src="integrations/codex/tekla-mcp.svg" width="88" alt="">

# Tekla MCP Server

**Talk to your Tekla Structures model.**<br>
An [MCP](https://modelcontextprotocol.io/) server that lets Claude, Codex, Cursor and other AI
assistants read, analyze and — after a preview — edit the open model and its drawings.

[![Release](https://img.shields.io/github/v/release/tempalg1n/tekla-mcp-server?color=1F5FA8)](https://github.com/tempalg1n/tekla-mcp-server/releases)
[![CI](https://github.com/tempalg1n/tekla-mcp-server/actions/workflows/ci.yml/badge.svg)](https://github.com/tempalg1n/tekla-mcp-server/actions/workflows/ci.yml)
[![Tekla Structures 2021–2026](https://img.shields.io/badge/Tekla%20Structures-2021%E2%80%932026-1F5FA8)](#supported-tekla-versions)
[![Tools](https://img.shields.io/badge/MCP%20tools-153-555)](docs/tools.md)
[![License: MIT](https://img.shields.io/badge/license-MIT-555)](LICENSE)

[Install this fork](#install-this-fork-tekla-2022-from-source) · [Quick start](#quick-start-windows) · [What it can do](#what-it-can-do) · [Safety](#safety) ·
[Tools](#tools) · [Docs](#documentation)

English · [Русский](README.ru.md)

</div>

> [!IMPORTANT]
> **This is an extended fork** of [tempalg1n/tekla-mcp-server](https://github.com/tempalg1n/tekla-mcp-server)
> v0.9.1, maintained by DRAFTCON. It adds 33 tools, 8 MCP prompts, a call log and a local semantic
> (RAG) search, and is built and tested on **Tekla Structures 2022** (.NET Framework 4.8).
> There are no release zips for this fork: see [Install this fork](#install-this-fork-tekla-2022-from-source)
> and [Credits](#credits-and-license). Instrukcja po polsku: [docs/INSTALL.pl.md](docs/INSTALL.pl.md).

> [!NOTE]
> **v0.9.0 — early development.** Run on live Tekla 2021 and 2023 models; tools and behavior may
> still change between releases. Using Tekla 2024–2026? [Tell us how it goes](#supported-tekla-versions).

## How it works

```mermaid
flowchart LR
    A["AI assistant<br/>Claude · Codex · Cursor"] -- "MCP over stdio" --> S["Tekla MCP Server<br/>153 tools"]
    S -- "Tekla Open API" --> T["Tekla Structures<br/>open model and drawings"]
```

The server runs on your computer next to Tekla: the assistant calls its tools, and the server
answers from the open model. It makes no network calls of its own — model data leaves the machine
only in what the assistant sends to its provider.

## What it can do

- 🔎 **Ask and analyze** — find and count objects, sum and group weights by profile, material,
  assembly or any UDA, discover attributes, check numbering, run QA checks. Streamed and paged for
  models with 400k+ objects.
- 📐 **Read geometry** — part solids with cuts, exact arcs of curved members, grids, IFC reference
  objects.
- 👁️ **See the model** — pictures of a live Tekla view or the open drawing, and server-drawn
  numbered schematics (beta), returned to the assistant as images.
- 📦 **Move bulk data through files** — export parts or IFC objects with geometry; write UDAs from
  a GUID-keyed file.
- 🏗️ **Edit the model** — create, modify and delete parts, connections and components; set UDAs;
  save or switch models.
- 📄 **Work on drawings** *(experimental)* — list and check drawings; create, update, issue and
  print them; edit views, dimensions, marks and annotations.
- 🧩 **Script the rest** — policy-checked C# against the Open API, with signatures looked up in a
  reference generated from your own Tekla.

**Things to ask:**

> “Group all parts by `USER_FIELD_1` and show the weight per group.”<br>
> “I’ve selected some parts — sum their weight by profile.”<br>
> “Give me the radius, chord and arc length of this curved tube.”<br>
> “Which assembly drawings are issued but modified? Don’t open them.”

## Install this fork (Tekla 2022, from source)

**Requirements:** Windows 10/11, Tekla Structures 2022 installed (default `C:\TeklaStructures\2022.0`),
.NET Framework 4.8 (part of Windows), [.NET SDK 8 or 9](https://dotnet.microsoft.com/download)
(build only), Git, and an MCP client such as Claude Desktop.

1. **Get the source**

   ```powershell
   git clone https://github.com/DRAFTCON-PL/tekla-mcp-server-ext.git
   cd tekla-mcp-server-ext
   ```

2. **Build against your Tekla 2022 DLLs** (`TeklaVersion` must match the installed build; see
   [docs/releasing.md](docs/releasing.md) for the per-year strings):

   ```powershell
   dotnet build TeklaMcp.sln -c Release `
     -p:TeklaBinDir="C:\TeklaStructures\2022.0\bin" -p:TeklaVersion=2022.0.10715
   ```

3. **Copy the server** — the whole folder `src\TeklaMcp.Server\bin\Release\net48\` — to a
   folder of your choice, e.g. `C:\Tools\TeklaMcp-tekla2022\`. Keep all files together.

4. **(Optional) semantic search model.** Download `onnx/model_quantized.onnx` and `tokenizer.json`
   from [Xenova/multilingual-e5-small](https://huggingface.co/Xenova/multilingual-e5-small) into
   `%LOCALAPPDATA%\TeklaMcp\models\multilingual-e5-small\`. Without it the server falls back to
   keyword (BM25) search. Details: [docs/semantic-search.md](docs/semantic-search.md).

5. **Register the server** in `%APPDATA%\Claude\claude_desktop_config.json` (back the file up first):

   ```json
   {
     "mcpServers": {
       "tekla2022": {
         "command": "C:\\Tools\\TeklaMcp-tekla2022\\TeklaMcp.Server.exe",
         "env": {
           "TEKLA_BIN_DIR": "C:\\TeklaStructures\\2022.0\\bin",
           "TEKLA_MCP_SEMANTIC": "1",
           "TEKLA_MCP_CALL_LOG": "1",
           "TEKLA_MCP_READ_ONLY": "0"
         }
       }
     }
   }
   ```

   `TEKLA_MCP_READ_ONLY=1` serves only the 64 read tools (recommended for a first try on a real
   project). `TEKLA_MCP_CALL_LOG=1` writes every call to `%LOCALAPPDATA%\TeklaMcp\logs\calls.jsonl`.

6. **Restart the client** fully (tray icon → Quit, then start again); closing the window is not enough.

7. **Verify:** open a model in Tekla 2022 and ask the assistant to call `tekla_get_connection_info`.
   It must report `connected: true`, the open model and no `assemblyLoadProblems`. The client should
   list 153 tools (64 in read-only mode), including `tekla_find_orphans` and `tekla_convert_selection`.

To update later: `git pull`, rebuild, quit the client, copy the new `net48` folder over the old one,
start the client again (the running server locks its DLLs).

## Quick start (Windows)

> Upstream release zips below do **not** contain this fork's extra tools; for those, build as
> described in [Install this fork](#install-this-fork-tekla-2022-from-source).

1. Download the zip for **your** Tekla version from
   [Releases](https://github.com/tempalg1n/tekla-mcp-server/releases):
   `TeklaMcp.Server-v0.9.0-tekla2021.zip` … `-tekla2026.zip`. Each zip is built for one Tekla
   version and loads the Tekla DLLs from your installation.
2. Extract it to a folder, keeping all files together.
3. Open a model in Tekla Structures and add the server to your MCP client:

   ```json
   {
     "mcpServers": {
       "tekla": { "command": "C:\\Tools\\TeklaMcp-tekla2023\\TeklaMcp.Server.exe" }
     }
   }
   ```

4. Ask the assistant to call `tekla_get_connection_info`: it shows the open model and which Tekla
   the server talks to.

> [!TIP]
> **Codex:** run `codex\Install-CodexPlugin.ps1` from the zip instead of step 3 — it builds a
> Tekla MCP plugin card ([details](docs/setup.md#codex-plugin-card)).<br>
> **No Tekla at hand?** The `…-net8.0-mock.zip` (or `dotnet run --project src/TeklaMcp.Server` in
> a source checkout) serves a small synthetic model on any OS.

Requirements, troubleshooting and building from source: [docs/setup.md](docs/setup.md).

## Safety

| Guard | How it works |
|---|---|
| **Preview first** | Model and drawing writes take `apply=false` by default: they return a plan and change nothing, and the assistant is told to show it and ask before `apply=true`. Only UI actions (selection, view capture) happen at once. |
| **Honest results** | Every write says what happened — `outcome` (`planned`, `committed`, `partial`, `unknown`, …) — and where — `target` (model path, Tekla process). With `expectedModelPath`, a write aimed at another open model is refused before anything is written. |
| **Traceable** | Created and changed objects carry the `MCP_ORIGIN` UDA; Tekla's Ctrl+Z undoes committed changes. |
| **Approved scripts only** | Scripts are read-only by default; a mutating one runs only with the SHA-256 of the exact source the user approved. Scripts get no file, network or process access. |
| **Read-only mode** | `TEKLA_MCP_READ_ONLY=1` serves only the 64 read tools and blocks writes at runtime too. Every tool carries MCP annotations, so clients can approve reads and ask before writes. |
| **Your folders** | The file-exchange tools use only folders under `TEKLA_MCP_FILE_ROOT` (default: `%LOCALAPPDATA%\TeklaMcp\exchange` and the model folder). PDF export prints to the path shown in its preview. |

## Tools

153 tools in seven toolsets. `TEKLA_MCP_TOOLSETS` can serve fewer of them, for clients that load
every tool description into the context. Every tool, filter and convention:
**[docs/tools.md](docs/tools.md)**.

| Toolset | Tools | What |
|---|---:|---|
| `core` | 5 | connection info, model summary, numbering status, `tekla_report_gap`, attribute-name search — always on |
| `model` | 57 | queries, properties, geometry, grids, IFC references, assemblies, catalogs (with validation), UDAs, part/connection/component writes, bolts, welds, cuts, move/copy, combine, bent plates, phases, filters, clash check, generators, save/open |
| `analytics` | 15 | count, sum and group weights, distinct values, attribute search, UDA discovery, QA checks, selection, object comparison, drawing content check, drawings → model selection, assemblies/main parts selection, orphan check |
| `files` | 12 | bulk export of parts and IFC objects, UDA import from a file, IFC4 export with property sets, NC/DSTV, reports, snapshot summary/query/diff, nearby objects, numbering conflicts, IFC reference → UDA matching |
| `drawings` | 54 | drawing list and checks, a picture of the open drawing, lifecycle and PDF, views, dimensions, marks, annotations *(experimental)* |
| `scripting` | 7 | API reference search (keyword or semantic), check and run C# scripts, Tekla macros |
| `visual` | 3 | `tekla_capture_view`, `tekla_render_schematic` *(beta)*, `tekla_visualize_objects` (temporary colors, hide, zoom, labels) |

The server also offers eight **MCP prompts** — ready-made workflows the client can list (inspect the model, check clashes, model a steel frame, add connections, export and validate, organize phases, review drawings, compare revisions).

When no tool fits, the assistant follows a ladder built into the server: a dedicated tool, then a
checked script, then `tekla_report_gap`, which drafts a ready-to-file issue.

## Configuration

All settings are optional environment variables, e.g. in the client's `env` block:

| Variable | Use it to |
|---|---|
| `TEKLA_BIN_DIR` | point at the Tekla Open API folder when auto-detection fails |
| `TEKLA_MCP_FILE_ROOT` | choose the folders the file tools may use (`;`-separated) |
| `TEKLA_MCP_READ_ONLY` | `1` = serve read tools only |
| `TEKLA_MCP_TOOLSETS` | serve only some toolsets, e.g. `model,analytics` |
| `TEKLA_MCP_SEMANTIC` | `1` = semantic (meaning-based) API and attribute search with a local model — [docs/semantic-search.md](docs/semantic-search.md) |
| `TEKLA_MCP_CALL_LOG` | `1` = log every tool call to `%LOCALAPPDATA%\TeklaMcp\logs\calls.jsonl` (or give a file path) |

All variables: [docs/setup.md](docs/setup.md#configuration).

## Supported Tekla versions

| Tekla Structures | Status |
|---|---|
| 2021, 2023, 2026 | ✅ run on live models by the maintainers |
| 2025 | 🟡 used in the field ([#15](https://github.com/tempalg1n/tekla-mcp-server/issues/15)) |
| 2022, 2024 | ⚪ built and compiled, not run yet |

Tekla 2024 and later talk over another transport (Trimble.Remoting), so the reconnect after a
Tekla restart is not active there yet. If you run any version not marked ✅, please
[open an issue](https://github.com/tempalg1n/tekla-mcp-server/issues) with the
`tekla_get_connection_info` output — `tekla_report_gap` drafts one for you.

## New in 0.9.1

- **Tekla 2026 field fixes** ([#44](https://github.com/tempalg1n/tekla-mcp-server/issues/44)–[#46](https://github.com/tempalg1n/tekla-mcp-server/issues/46), [#49](https://github.com/tempalg1n/tekla-mcp-server/issues/49)):
  rotated IFC overlay placement via `ReferenceModel.Rotation3D` and `BOUNDING_BOX_*`; per-object
  `maxSeconds` enforcement in file exports; `ReferenceModel.RefreshFile` detected and safe BCL calls
  (`List<T>.Insert`, …) excluded in Roslyn script checks (`includeReferences` off by default).
- **Details, drawings & previews:** `tekla_create_component` `kind='detail'` for single-part details
  (e.g. Base plate `1004`), pre-insert catalog rejection of `DETAIL` under `kind='system'`, 3-point
  on-arc `tekla_create_drawing_arc` (`pointsMode='through'`), numbering guards and verified PDF
  output in `tekla_export_drawings_pdf`, fresh drawing/mark read-backs, planned values in part
  modify previews, and centred columns.

> [!IMPORTANT]
> A drawing write that says `committed` is **not saved** yet — results show `drawingSaved`. Call
> `tekla_save_drawing` after each milestone: Tekla drops unsaved drawing edits when the model is
> reopened.

Release notes: [docs/releases/v0.9.1.md](docs/releases/v0.9.1.md) · previous:
[v0.9.0](docs/releases/v0.9.0.md) · history: [CHANGELOG.md](CHANGELOG.md).

## Known limitations

- The drawing layer is **experimental**, and `tekla_render_schematic` is **beta**.
  `tekla_capture_drawing` is live-verified on Tekla 2021 and 2026 (dark-background assembly sheet
  detection can still fall back to `scope=visible`, see [#49](https://github.com/tempalg1n/tekla-mcp-server/issues/49) F12).
- **Not yet run on live Tekla:** the mid-batch `unknown` write outcome, `tekla_open_model` apply,
  3-point `through` arc sweeps on Tekla 2021–2025, and Tekla 2022/2024/2025 locally. Details in
  [docs/tekla-api-notes.md](docs/tekla-api-notes.md) and [CHANGELOG.md](CHANGELOG.md).
- **One Tekla instance per version:** the server cannot choose between several running Teklas of
  one version yet — pass `expectedModelPath` to writes.
- **Whole-model scans** are limited by the client's ~60 s request timeout — page them with
  `maxObjects` + `cursor`.

Next up: Tekla instance selection, reconnect for 2024+, scan speed on 400k+ models, bolt, weld and
rebar details — see [docs/backlog.md](docs/backlog.md).

## Documentation

| Document | What is inside |
|---|---|
| [Setup](docs/setup.md) | install, MCP clients, Codex card, configuration, build from source |
| [Tools](docs/tools.md) | every tool, shared filters, write and drawing conventions, example prompts |
| [Architecture](docs/architecture.md) | how the server is built, and why |
| [Tekla API notes](docs/tekla-api-notes.md) | Open API findings and version quirks |
| [Contributing](CONTRIBUTING.md) · [AGENTS.md](AGENTS.md) | development and conventions |

## Credits and license

**Base:** [tempalg1n/tekla-mcp-server](https://github.com/tempalg1n/tekla-mcp-server) v0.9.1
(MIT) — the architecture, the 120 original tools, safety model and documentation all come from it.
This fork keeps its MIT license and copyright notice.

**Ideas only — no code copied.** The extensions in this fork were written from scratch against the
base architecture. Feature ideas were taken from these projects, whose code was *not* reused (some
are under licenses that do not allow it):

| Project | License | What inspired us |
|---|---|---|
| martin9020/Tekla-MCP-Server (original repo gone; mirror [iflow-mcp/martin9020-tekla-mcp-server](https://github.com/iflow-mcp/martin9020-tekla-mcp-server)) | All rights reserved | clash check, IFC/NC/report export, bolts/welds/cuts, move/copy, phases, filters, macros, visualization, snapshots/diff, prompts |
| [teknovizier/tekla_mcp_server](https://github.com/teknovizier/tekla_mcp_server) | GPL-3.0 | convert selection to assemblies/main parts, orphan parts/rebars, rebar re-hosting, clash by filter, report content, redraw |
| [osc-bouw/TeklaMCP](https://github.com/osc-bouw/TeklaMCP), [Sam-AEC/aec-model-bridge](https://github.com/Sam-AEC/aec-model-bridge), [pawellisowski/tekla-api-mcp](https://github.com/pawellisowski/tekla-api-mcp) | see each repo | reviewed for tool design and API-documentation search ideas |

**Semantic search model:** [intfloat/multilingual-e5-small](https://huggingface.co/intfloat/multilingual-e5-small)
(MIT), ONNX export by [Xenova](https://huggingface.co/Xenova/multilingual-e5-small); not shipped,
downloaded by the user. Runtime: [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT).

Developed with the help of [Claude](https://www.anthropic.com/claude) (Anthropic).
Tekla Structures is a product of [Trimble](https://www.tekla.com/); this project is not affiliated
with or endorsed by Trimble. Licensed under [MIT](LICENSE).
