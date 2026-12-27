# Agent Flow Backtest

`benchmark/backtest/backtest.py` executes the real Agent stack through the
headless runner, by default putting every selected task into one conversation
session, and records:

- full Agent path and canonical path (terminal summary-only Ask hops removed);
- every API request: prompt/completion tokens, cache hit/miss, request size, and duration;
- token/cache usage grouped by Agent hop and by Agent type;
- handoff trigger (`turn_start`, `auto_handoff`, `continue_handoff`, `chain_back`);
- paused handoffs such as Plan -> Edit waiting for "start execution";
- `runSubagent` / Explore delegation count;
- workspace added/modified/deleted files and line churn;
- build/test tool effects, post-run verification commands, and optional hidden oracle results.

The default suite is [flows.v1.json](flows.v1.json). It contains 17 task
scenarios and 12 required semantic edges. The matrix covers:

```text
Ask
Ask -> Edit
Ask -> Build
Ask -> Plan
Ask -> Plan -> Edit
Ask -> Plan -> Ask
Ask -> Plan -> Ask -> Plan
Plan -> Plan                      direct incremental plan adjustment
Ask -> Plan -> Ask -> Edit
Plan -> Edit
Build -> Ask                      automatic terminal summary
Ask -> Edit -> Build              verification failure recovery
Ask -> Plan -> Edit -> Build
Build -> Edit                     model-requested large refactor handoff
Ask x4                            small-window context compression
Ask -> Explore
Plan -> Explore
```

`Ask->Plan->Edit` and `Plan->Edit` use a `continue_handoff` turn to simulate
clicking the UI "execute current plan" button. `Ask->Plan->Ask` and
`Ask->Plan->Ask->Plan` exercise the persisted pending-plan follow-up path.

## Single-Session Execution

Batch runs use one session by default:

- every selected flow shares one `session_id`;
- the conversation snapshot is saved after each flow and restored before the
  next flow, so the model receives the complete accumulated session history;
- each HTTP model call still produces its own request/response file pair, as
  expected within one multi-turn session;
- the shared workspace path is reset to the clean fixture before each task so
  code edits and task-specific setup do not leak into the next task;
- each task still gets its own transcript, archive, effect check, token delta,
  and pass/fail result.

`--isolated-sessions` restores the old behavior where every scenario gets a
separate `ConversationContextManager`, `session_id`, workspace, and API dump
directory.

Scenarios whose expected path starts with `Ask->Plan` explicitly instruct Ask
in the user prompt to call `request_handoff` with `targetAgent=Plan`. The Ask
model makes the real tool call, and the production handoff path enters Plan;
the benchmark does not override or synthesize the route.

## Context Compression

`context-compression-u` overrides the harness profile with
[`compression-late-window.json`](../headless/profiles/compression-late-window.json):

```text
turns 1-3: default token window
turns 4-5: 50,000 token window
compression_threshold = 0.65
compression_target_ratio = 0.35
aggressive_compression_target_ratio = 0.20
```

The scenario generates four large read-only fixture documents, reads the
first three under the default window, then switches turns 4-5 to a 50K window.
At least one compressed turn batch is required for the trial to pass. The
runner records `manifest.session_telemetry.context_compressed_turns`, summary
tokens, final estimated context usage, and per-turn
`conversation.context_debug.compression_triggered`.

Run only the compression scenario:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --case context-compression-u `
  --output .\benchmark\backtest\artifacts\compression
```

The matrix covers the production system's prompt-directed and programmatic
routes. `request_handoff` accepts a target enum at the raw tool-schema level,
so a model can technically misuse it to request an arbitrary Agent; those
unintended tool calls are still recorded in `full_path`, but are not treated
as expected product flows.

## Commands

Validate the suite without calling a model:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py validate
```

Inspect the prepare/run commands:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --case ask-only-u `
  --dry-run
```

Run one flow:

```powershell
$env:DEEPSEEK_API_KEY = "<agent-key>"
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --case ask-plan-edit-u `
  --output .\benchmark\backtest\artifacts\ask-plan-edit
```

Run the full matrix:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --build-runner `
  --runs 1 `
  --output .\benchmark\backtest\artifacts\full
```

The command above runs the complete matrix in one session. To compare against
the old isolated execution:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --isolated-sessions `
  --build-runner `
  --runs 1 `
  --output .\benchmark\backtest\artifacts\full-isolated
```

The full matrix intentionally exercises multi-stage Plan and multi-Agent chains,
so it can issue substantially more model calls than a normal regression run.
Use `--case` to sample one scenario before running the whole suite.

Use `--strict` to exit `3` when any scenario does not observe its expected
route/effect or when required flow/edge coverage is missing.

Compare the original unfolded history against production-style per-turn tool
loop folding:

```powershell
# Original unfolded path
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --case ask-plan-edit-u `
  --no-turn-fold `
  --output .\benchmark\backtest\artifacts\turn-fold-off

# Folded path
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py run `
  --case ask-plan-edit-u `
  --turn-fold `
  --output .\benchmark\backtest\artifacts\turn-fold-on
```

Folding is disabled by default, preserving the original path. When enabled,
the runner performs the same end-of-turn tool-loop summary and
`FoldTurnToolLoop` operation as production. Fold summary calls are included in
Token, cache and request totals. Transcripts expose `manifest.turn_fold` and
per-turn `turn_fold` details.

The script automatically builds `BenchmarkRunner.csproj` if the executable is
missing. `--build-runner` forces a rebuild.

## Output

Each run writes:

```text
<output>\run-001\cases\<session_id>\          # default single-session mode
<output>\run-001\archives\<scenario>.zip
<output>\run-001\transcripts\<scenario>.json
<output>\run-001\api-dump\<session_id>\<yyyyMMdd>\*-request.json
<output>\run-001\api-dump\<session_id>\<yyyyMMdd>\*-response.log
<output>\run-001\session\<session_id>.snapshot.json
<output>\run-001\session\<session_id>.json
<output>\run-001\logs\<session_id>.log
<output>\run-001\logs\<scenario>.log
<output>\run-001\logs\<scenario>.compression.log
<output>\backtest-run.json
<output>\REPORT.md
```

`<scenario>.log` is the complete execution log: runner events plus production
Agent, tool, permission and compression log lines. Each scenario archive also
contains this data as `logs/full.log`.

`<session_id>.log` concatenates the complete logs of all tasks in the shared
session in execution order. `<session_id>.json` records the session mode,
snapshot path, shared API dump root, per-flow turn offsets, and the API dump
files produced by each flow.

`<scenario>.compression.log` remains the compression-only sidecar. Each
scenario archive contains `logs/compression.log`, and the transcript manifest
includes the same lines under `compression_log.lines`. The sidecar file is
passed explicitly through `BenchmarkRunner --compression-log`.

In the default single-session mode, all API dump files are written under
`run-001\api-dump\<session_id>\<yyyyMMdd>\` using the same request JSON and raw
response log format as the normal API debug dump. Multiple request/response
pairs under that directory belong to the same session; each pair is one model
HTTP call.

`backtest-run.json` contains per-trial:

- `expected_path`, `observed_path` (canonical), and `full_path` (including
  summary-only Ask);
- `usage` and `by_agent`;
- `compression` with token budget, compressed turn count, summary tokens, and triggered turns;
- `compression.log_entries` with the isolated production compression log lines;
- `artifacts.full_log` pointing to the complete per-scenario execution log;
- `artifacts.api_dump_dir` pointing to the scenario's API dump root;
- `artifacts.api_dump_files` listing the request/response files created during
  that task;
- `artifacts.session_full_log` pointing to the combined session log;
- `api_request_count`, `hop_count`, `subagent_call_count`;
- `effect.changed_files`, `effect.verification`, and `effect.oracle`;
- pass/fail reasons and artifact paths.

The top-level report also records `session_mode` and `sessions`; in
single-session mode `sessions` contains one entry per run with the shared
`session_id`, snapshot, API dump directory, and ordered flow list.

The unchanged fixture cases use [OrderDesk](../regression/fixtures/OrderDesk)
and the hidden OrderDesk oracle when `oracle_case` is present.

## Compare

Compare two completed backtests:

```powershell
.\benchmark\.venv\Scripts\python.exe .\benchmark\backtest\backtest.py compare `
  --baseline .\benchmark\backtest\artifacts\baseline\backtest-run.json `
  --candidate .\benchmark\backtest\artifacts\candidate\backtest-run.json `
  --output .\benchmark\backtest\artifacts\comparison.json
```

The comparison always checks pass-rate and coverage regressions. Optional cost
gates:

```powershell
--max-token-increase-pct 15
--max-cache-drop-points 5
```

Exit codes:

```text
0  no regression
2  invalid input or execution error
3  regression gate failed
```

## Tests

```powershell
.\benchmark\.venv\Scripts\python.exe -m unittest discover `
  -s .\benchmark\backtest `
  -p "test_*.py" -v
```
