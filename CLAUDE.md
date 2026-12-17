# CLAUDE.md

SolidPilot (`mcp-server-solidworks`) is an MCP server that lets an AI client build and edit SolidWorks models.
The AI describes CAD features in a CAD-neutral Feature Graph IR, and a deterministic compiler turns that into SolidWorks operations.

## Read first

- `master-architecture.md`: data flow, layers, invariants
- `CONTRIBUTING.md`: conventions, adding a tool or feature, testing, CLA
- The `architecture.md` in the layer you are changing
- `installer/README.md`: only for MSI or `.mcpb` work

## Layers

| Path | What it is | Boundary |
|---|---|---|
| `adapters/claude/` | Python MCP server (`server.py`) | Model-facing tool guidance lives here. Talks to the execution layer over REST. |
| `cad-planner/` | IR schema, recipes, drawing reader | CAD-neutral. No COM and no raw tool calls. |
| `compiler/solidworks/pycompiler/` | IR to tool calls, reference resolver | Deterministic. No LLM, MCP or COM. |
| `execution/solidworks/` | C# .NET Framework 4.8 REST server | The only layer that touches SolidWorks COM. |
| `installer/` | Builds the MSI and the `.mcpb` extension | |

`rebuild_from_ir` and `submit_feature_graph` share one compiler. Never fork it.

## Setup

Use a virtual environment at the repo root (`.venv/` is git-ignored):

```powershell
python -m venv .venv
cd adapters/claude
..\..\.venv\Scripts\python.exe -m pip install -r requirements-dev.txt
```

Run pip from `adapters/claude`, because `requirements-dev.txt` contains a relative path.

Don't run this checkout with the Python bundled in an installed SolidPilot. That Python is locked to its own
`adapters\claude` folder, so it loads the installed `config.py` and `execution_client.py` instead of the ones here.

## Offline tests

No SolidWorks needed. Run all five before proposing a pull request. Paths are from the repo root.

| Run from | Command (`python` = the `.venv` Python) | Covers |
|---|---|---|
| `adapters/claude` | `python tests/test_schema_contract.py` | `server.py` matches `tool-schemas.json`; `recipe://` and `schema://` URIs resolve |
| `adapters/claude` | `python tests/test_execution_client_http.py` | HTTP timeouts, health checks, path handling |
| `compiler/solidworks` | `python -m pycompiler.tests.test_compiler` | IR validation, lowering, reference resolution |
| `compiler/solidworks` | `python -m pycompiler.tests.test_ir_schema_contract` | `feature-graph.schema.json` matches `ir_schema.py` |
| `cad-planner` | `python -m drawing.tests.test_draw_contract` | Drawing dialect and fixtures |

The contract tests import `server.py`, so they need the packages above, not just the standard library.
The CI workflow file is not in this repo, so don't assume a pull request is tested automatically.

## Live tests

C# and COM behavior is checked by hand against a running SolidWorks.

- When a tool fails, read `execution.log`, which is written next to the running `SolidworksExecution.exe`.
- For drawing tools, the exported PDF is the ground truth, not the returned counts.
- Report only results you observed. Mark anything else `[ASSUMPTION - VERIFY]`.

## Building the C# server

Needs Visual Studio 2022 or Build Tools 2022 with the .NET desktop development workload. Stop any running
`SolidworksExecution.exe` first. Restore packages once per checkout, then build:

```powershell
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
& $msbuild execution\solidworks\SolidworksExecution.sln /t:Restore /p:RestorePackagesConfig=true
& $msbuild execution\solidworks\SolidworksExecution.sln /t:Build /p:Configuration=Debug
```

- Interop DLLs come from `<SolidWorks folder>\api\redist`. The folder is read from the registry for SolidWorks 2024
  by default. Override it with `/p:SolidWorksVersion=` or `/p:SolidWorksApiRedist=`.
- Build against 2024, the oldest supported version.
- `bin/Debug` is committed on purpose, so a build shows up as changed files. Don't include those files in a change
  unless updating the shipped server is the point.
- The committed `bin/Debug` server can be older than the C# source. Build before testing C# changes or new tools.

## Conventions

Full list in `CONTRIBUTING.md`. The ones most easily broken:

- Lengths are in meters. Angles are in degrees at the adapter boundary.
- CAD results always return HTTP 200, including `FAILED` and `DUPLICATE`. HTTP 400 is only for malformed requests or unknown tools.
- `state_version` must match exactly. The adapter raises its own value only after `COMPLETED`.
- Pass variable-length arrays as JSON strings at the MCP boundary (`points: str = "[]"`), never as `list`.
- Inline swconst enum values as constants. Never use them as runtime types.
- Check SolidWorks API signatures against the interop assembly. Never guess a method name or argument list.
- A tool change updates `tool-schemas.json`, the C# implementation and `server.py` together.
- A new C# file needs a `<Compile Include>` entry in `SolidworksExecution.csproj`.
- The adapter does not hot-reload. Restart the MCP client after changing Python code.

## Branches and pull requests

- One branch per change. Never commit to `main`.
- Commit, push or open a pull request only when asked.
- Keep commits focused. Update contracts and tests along with the behavior they describe.
- In the pull request, say what changed, why, and how it was verified, including what was not tested.
- Pull requests need the CLA line from `CONTRIBUTING.md`. A person must agree to it, so never add it on their behalf without asking.
- `.gitignore` ignores `*.md` apart from a short list, so a new Markdown file won't appear in git unless it is added to that list.
- Never commit `*.local.md` files, logs, or anything in `installer/interop/`.
