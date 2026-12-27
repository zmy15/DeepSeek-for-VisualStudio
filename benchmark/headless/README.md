# Headless Harness Runner

`BenchmarkRunner.exe` runs the existing Agent services without Visual Studio.
The runner is split by responsibility:

| File | Responsibility |
|---|---|
| `Program.cs` | Session orchestration and existing Agent service wiring |
| `BenchmarkObservation.cs` | Per-request token/cache capture, Agent hop trace, and request attribution |
| `HarnessProfile.cs` | Initial Agent, handoff depth, compression, turn-fold, and thinking profile |
| `WorkspaceSnapshot.cs` | Final workspace snapshot embedded in the session ZIP |
| `UserSimulation.cs` | Dynamic multi-turn user messages for underspecified cases |
| `ExecutionEnvironment.cs` | Runtime parity inventory recorded in each archive |
| `HeadlessBuildService.cs` | CLI-only dotnet/CMake build backend |
| `HeadlessTestService.cs` | CLI-only dotnet/CTest test backend |
| `ToolchainProcess.cs` | Shared process execution and timeout layer |
| `QuestionPolicy.cs` | Select recommended/first clarification options; user simulation when enabled |
| `HeadlessToolAudit.cs` | End-to-end smoke checks for registered built-in tools |
| `ToolAuditWorkspace.cs` | Isolated workspace and fixtures for destructive checks |
| `ToolAuditReport.cs` | Markdown/JSON tool compatibility report |
| `HeadlessToolProxyClient.cs` | In-process MCP client used only by the benchmark |
| `HeadlessToolRouter.cs` | Benchmark tool override plus production fallback |
| `HeadlessToolBridge.cs` | Benchmark-owned tool dispatch |
| `HeadlessFileToolBridge.cs` | Benchmark-owned file, patch, symbol, and error tools |
| `HeadlessTerminalToolBridge.cs` | Benchmark-owned terminal execution and output |

Visual Studio and Headless share production Agent, API, prompt, handoff, tool
registry, context manager, prefix-cache manager, and Git-context code. There
are still deliberate service substitutions; see [PARITY.md](PARITY.md).

## Basic run

```powershell
.\benchmark\headless\bin\Debug\net472\BenchmarkRunner.exe `
  --case-dir .\benchmark\regression\artifacts\baseline\rgr-if-regular `
  --archive .\benchmark\regression\artifacts\baseline\archives\rgr-if-regular.zip `
  --transcript .\benchmark\regression\artifacts\baseline\transcripts\rgr-if-regular.json `
  --model deepseek-flash `
  --harness-profile .\benchmark\headless\profiles\ask-auto.json
```

Every new archive contains `workspace/` files. They are used by the hidden
oracle verifier; the transcript remains under `manifest.json` and `turns/`.

The transcript also contains structured observability data:

- `manifest.flow_summary`: full/canonical Agent path, edges, per-Agent usage,
  paused handoffs, request count, sub-agent count, and verification effects;
- `turns[].agent_flow`: hops for that user/UI-action turn, including trigger,
  duration, incoming/outgoing handoff, plan snapshot, changed files, and each API
  request's prompt/completion/cache token deltas;
- `turns[].workspace_effects`: added, modified, and deleted files for the turn.

The headless loop mirrors production handoff behavior used by the UI workflow:
it captures `ForwardedMessages` before switching Agents, follows `AutoSend`,
supports `ContinueOn` execution through a `continue_handoff` turn action,
restores pending-plan adjustment context across turns, and implements
`chainBack`. Pass `continue_handoffs: true` on a normal turn to auto-confirm a
pending handoff, or use a later turn with `"action": "continue_handoff"` to
simulate the "execute current plan" button.

`BenchmarkObservingProvider` serializes model calls inside one benchmark
session so each request's token/cache delta can be assigned to the active
Agent hop without races from parallel `runSubagent` calls. Prompts, schemas,
and Agent logic are unchanged.

Pass `--compression-log <path>` to write compression-specific production log
lines to an isolated sidecar file. The same lines are stored in the archive at
`logs/compression.log` and in `manifest.compression_log`.

Pass `--full-log <path>` to write the complete scenario execution log. It
includes runner console events and production Agent/tool/permission logs at
Debug level. The same snapshot is stored in the archive at `logs/full.log`.

Pass `--session-id <id>` to assign the same session identity to multiple
runner invocations. Pass `--context-snapshot-out <path>` to persist the
complete `ConversationContextManager` snapshot after a run, then pass that file
as `--context-snapshot-in <path>` to the next invocation. The restored session
keeps its message history, compression summaries, turn counters, frozen system
prefix, and usage counters. Use `--turn-number-offset <n>` when the caller
wants transcript turn numbers to remain unique across those invocations.

The snapshot round trip can be checked without an API key:

```powershell
.\benchmark\headless\bin\Debug\net472\BenchmarkRunner.exe `
  --self-test-session-snapshot
```

The headless runner enables `ApiDebugDumpService`. Every Agent API call writes
the full request JSON and raw SSE response log using the standard API dump
format. By default they are written under:

```text
%LocalAppData%\DeepSeekVS\api-dump\<yyyyMMdd>\
```

Pass `--api-dump-dir <path>` to redirect the dump root into a benchmark output
directory. Backtest runs use `run-001\api-dump\<session_id>` in the default
single-session mode, so every request from the same session stays together
inside the final result folder. Each request still gets a separate
request/response file pair.

The backtest suite under [../backtest/README.md](../backtest/README.md) drives
the complete flow matrix and aggregates these fields.

The Headless build and test implementations do not access DTE, VS Shell,
VS Error List, `BuildService`, or `TestService`. They invoke `dotnet`,
`cmake`, and `ctest` directly. The tool names exposed to the Agent remain
`build_solution` and `run_tests`, but their backend is CLI-only in Headless.

The extension source is not modified for benchmarking. Headless registers an
in-process MCP tool proxy before execution. It overrides VS-coupled operations
such as `get_errors`, symbol/comment tools, file editing, patches, terminal
execution, and `fetch_webpage`; other tools continue through the production
`BuiltInToolService`. Product schemas and Agent/loop behavior remain shared.

Self-check without an API key:

```powershell
.\benchmark\headless\bin\Debug\net472\BenchmarkRunner.exe `
  --self-test-toolchain `
  --case-dir .\benchmark\regression\artifacts\baseline\rgr-if-regular
```

Audit every built-in tool in an isolated copy:

```powershell
.\benchmark\headless\bin\Debug\net472\BenchmarkRunner.exe `
  --audit-tools `
  --case-dir .\benchmark\regression\artifacts\baseline\rgr-if-regular `
  --output .\benchmark\regression\artifacts\tool-audit.json
```

The audit runs search, read, symbol/comment fallbacks, skills, Git, terminal,
file edits, patches, build, tests, and an intentional compile failure followed
by `get_errors`. It classifies each tool as `works`, `headless_adapted`,
`requires_vs`, `requires_model`, `requires_desktop`, `disabled`, or `failed`.
The source case is never modified; destructive checks run in a temporary copy.

## Clarification requests

Fixed-script cases answer `VisualStudio_askQuestions` by selecting the first
option marked as recommended (`推荐` / `recommended` / `preferred`), or the
first option when none is marked. Multi-select picks all recommended options
when present. Questions without options fall back to a short recommended-plan
free-text answer.

Dynamic cases with `user_simulation` use the separate simulator model to answer
from the public objective and persona only. The transcript records the
clarification policy summary under `turn.clarification`.

## Dynamic multi-turn cases

Prepared case metadata can include `user_simulation`:

```json
{
  "objective": "Converge on the user's actual requirement.",
  "persona": "A concise developer who answers focused questions.",
  "max_turns": 5
}
```

When present, the first prompt comes from the case. Later prompts are generated
by a separate model call that sees only the public objective and prior visible
messages, not the checks or reference answer:

```powershell
--user-sim-model deepseek-flash --max-turns 5
```

## Harness profiles

Profiles make the runner configuration an explicit experimental variable:

- `profiles/ask-auto.json`: Ask plus automatic handoffs.
- `profiles/ask-no-handoff.json`: Ask without automatic handoffs.
- `profiles/edit-direct.json`: Edit as the initial Agent.
- `profiles/ask-shallow-handoff.json`: Ask with a handoff depth limit of two.
- `profiles/compression-late-window.json`: automatic compression with per-turn 50k budget overrides in later turns.

Profiles may also set `auto_turn_fold` (default `false`) to fold each completed
turn's tool loop into an AI summary. `--turn-fold true|false` overrides the
profile value for a single run.
