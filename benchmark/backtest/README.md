# Agent Flow Backtest

`benchmark/backtest/backtest.py` executes the real Agent stack through the
headless runner, one clean fixture workspace per scenario, and records:

- full Agent path and canonical path (terminal summary-only Ask hops removed);
- every API request: prompt/completion tokens, cache hit/miss, request size, and duration;
- token/cache usage grouped by Agent hop and by Agent type;
- handoff trigger (`turn_start`, `forced_route`, `forced_handoff`, `auto_handoff`, `continue_handoff`, `chain_back`);
- paused handoffs such as Plan -> Edit waiting for "start execution";
- `runSubagent` / Explore delegation count;
- workspace added/modified/deleted files and line churn;
- build/test tool effects, post-run verification commands, and optional hidden oracle results.

The default suite is [flows.v1.json](flows.v1.json). It contains 16 isolated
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
Ask -> Explore
Plan -> Explore
```

`Ask->Plan->Edit` and `Plan->Edit` use a `continue_handoff` turn to simulate
clicking the UI "execute current plan" button. `Ask->Plan->Ask` and
`Ask->Plan->Ask->Plan` exercise the persisted pending-plan follow-up path.

Scenarios whose expected path starts with `Ask->Plan` use the benchmark-only
`forced_handoff_to: "Plan"` switch. The runner records the Ask hop, then calls
the production `ExecuteHandoffAsync` path to enter Plan. This deterministically
covers the state transition without depending on whether the real Ask model
chooses to call `request_handoff`; Plan itself still runs with production
prompts, tools, context, and usage accounting.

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

The full matrix intentionally exercises multi-stage Plan and multi-Agent chains,
so it can issue substantially more model calls than a normal regression run.
Use `--case` to sample one scenario before running the whole suite.

Use `--strict` to exit `3` when any scenario does not observe its expected
route/effect or when required flow/edge coverage is missing.

The script automatically builds `BenchmarkRunner.csproj` if the executable is
missing. `--build-runner` forces a rebuild.

## Output

Each run writes:

```text
<output>\run-001\cases\<scenario>\
<output>\run-001\archives\<scenario>.zip
<output>\run-001\transcripts\<scenario>.json
<output>\backtest-run.json
<output>\REPORT.md
```

`backtest-run.json` contains per-trial:

- `expected_path`, `observed_path` (canonical), and `full_path` (including
  summary-only Ask);
- `usage` and `by_agent`;
- `api_request_count`, `hop_count`, `subagent_call_count`;
- `effect.changed_files`, `effect.verification`, and `effect.oracle`;
- pass/fail reasons and artifact paths.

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
