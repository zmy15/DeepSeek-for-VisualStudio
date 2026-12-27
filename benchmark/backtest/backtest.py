#!/usr/bin/env python3
"""Run and compare the full Agent flow backtest matrix."""

from __future__ import annotations

import argparse
from collections import Counter
import difflib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
from typing import Any, Iterable


HERE = Path(__file__).resolve().parent
BENCHMARK_ROOT = HERE.parent
REPOSITORY_ROOT = BENCHMARK_ROOT.parent
DEFAULT_SUITE = HERE / "flows.v1.json"
DEFAULT_RUNNER = (
    BENCHMARK_ROOT / "headless" / "bin" / "Debug" / "net472"
    / "BenchmarkRunner.exe"
)
RUNNER_PROJECT = BENCHMARK_ROOT / "headless" / "BenchmarkRunner.csproj"
REGRESSION_SCRIPT = BENCHMARK_ROOT / "regression" / "regression.py"

SCHEMA_SUITE = "deepseek-vs.agent-flow-backtest-suite/1"
SCHEMA_RUN = "deepseek-vs.agent-flow-backtest/1"
SCHEMA_COMPARE = "deepseek-vs.agent-flow-backtest-comparison/1"

AGENTS = {"Ask", "Explore", "Plan", "Edit", "Build"}
TURN_ACTIONS = {"user_prompt", "continue_handoff"}
EFFECT_MODES = {"required", "forbidden", "any"}
IGNORED_WORKSPACE_DIRS = {
    ".git",
    ".vs",
    "bin",
    "obj",
    "build",
    "TestResults",
    "node_modules",
}


class BacktestError(RuntimeError):
    """Raised when a flow suite or backtest run is invalid."""


def read_json(path: Path) -> Any:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError as exc:
        raise BacktestError(f"File not found: {path}") from exc
    except json.JSONDecodeError as exc:
        raise BacktestError(f"Invalid JSON in {path}: {exc}") from exc


def write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        json.dumps(value, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )


def write_text(path: Path, value: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(value, encoding="utf-8", newline="\n")


def _resolve_reference(base: Path, value: str) -> Path:
    path = Path(value)
    return (base / path).resolve() if not path.is_absolute() else path.resolve()


def _validate_agent_path(path: Any, prefix: str) -> list[str]:
    errors: list[str] = []
    if not isinstance(path, list) or not path:
        return [f"{prefix} must be a non-empty array"]
    for index, agent in enumerate(path):
        if str(agent) not in AGENTS:
            errors.append(f"{prefix}[{index}] has unknown Agent '{agent}'")
    return errors


def validate_suite_document(
    suite: dict[str, Any],
    suite_path: Path,
) -> list[str]:
    errors: list[str] = []
    if suite.get("schema") != SCHEMA_SUITE:
        errors.append(f"schema must be '{SCHEMA_SUITE}'")
    if suite.get("schema_version") != 1:
        errors.append("schema_version must be 1")
    if not str(suite.get("id") or "").strip():
        errors.append("id is required")

    fixture = suite.get("fixture") or {}
    regression_suite = str(fixture.get("regression_suite") or "").strip()
    if not regression_suite:
        errors.append("fixture.regression_suite is required")
    else:
        regression_path = _resolve_reference(suite_path.parent, regression_suite)
        if not regression_path.is_file():
            errors.append(
                f"fixture regression suite does not exist: {regression_path}"
            )
        else:
            try:
                target = read_json(regression_path)
                cases = {
                    str(case.get("id"))
                    for case in target.get("cases") or []
                    if isinstance(case, dict)
                }
                fixture_case = str(fixture.get("case") or "")
                if fixture_case not in cases:
                    errors.append(
                        f"fixture.case '{fixture_case}' is not in the regression suite"
                    )
            except BacktestError as exc:
                errors.append(str(exc))

    defaults = suite.get("defaults") or {}
    profile = str(defaults.get("profile") or "").strip()
    if not profile:
        errors.append("defaults.profile is required")
    elif not _resolve_reference(suite_path.parent, profile).is_file():
        errors.append(f"defaults.profile does not exist: {profile}")

    flows = suite.get("flows")
    if not isinstance(flows, list) or not flows:
        errors.append("flows must be a non-empty array")
        flows = []

    seen_ids: set[str] = set()
    flow_names: set[str] = set()
    scenario_by_flow: dict[str, int] = Counter()
    for index, flow in enumerate(flows):
        prefix = f"flows[{index}]"
        if not isinstance(flow, dict):
            errors.append(f"{prefix} must be an object")
            continue
        flow_id = str(flow.get("id") or "").strip()
        if not flow_id:
            errors.append(f"{prefix}.id is required")
        elif flow_id in seen_ids:
            errors.append(f"duplicate flow id '{flow_id}'")
        else:
            seen_ids.add(flow_id)
        flow_name = str(flow.get("flow") or "").strip()
        if not flow_name:
            errors.append(f"{flow_id or prefix}.flow is required")
        else:
            flow_names.add(flow_name)
            scenario_by_flow[flow_name] += 1
        flow_profile = str(flow.get("harness_profile") or "").strip()
        if flow_profile and not _resolve_reference(
            suite_path.parent,
            flow_profile,
        ).is_file():
            errors.append(
                f"{flow_id or prefix}.harness_profile does not exist: "
                f"{flow_profile}"
            )
        errors.extend(
            _validate_agent_path(
                flow.get("expected_path"),
                f"{flow_id or prefix}.expected_path",
            )
        )

        turns = flow.get("turns")
        if not isinstance(turns, list) or not turns:
            errors.append(f"{flow_id or prefix}.turns must be non-empty")
            turns = []
        for turn_index, turn in enumerate(turns):
            turn_prefix = f"{flow_id or prefix}.turns[{turn_index}]"
            if not isinstance(turn, dict):
                errors.append(f"{turn_prefix} must be an object")
                continue
            if not str(turn.get("prompt") or "").strip():
                errors.append(f"{turn_prefix}.prompt is required")
            action = str(turn.get("action") or "user_prompt")
            if action not in TURN_ACTIONS:
                errors.append(
                    f"{turn_prefix}.action must be one of {sorted(TURN_ACTIONS)}"
                )
            if action == "continue_handoff" and turn_index == 0:
                errors.append(
                    f"{turn_prefix} cannot continue a handoff before any turn"
                )
            initial_agent = turn.get("initial_agent")
            if initial_agent is not None and str(initial_agent) not in AGENTS:
                errors.append(
                    f"{turn_prefix}.initial_agent has unknown Agent '{initial_agent}'"
                )
            context_budget = turn.get("context_token_budget")
            if context_budget is not None and (
                not isinstance(context_budget, int) or context_budget <= 0
            ):
                errors.append(
                    f"{turn_prefix}.context_token_budget must be "
                    "a positive integer"
                )
        required_compressions = flow.get("required_compressions")
        if required_compressions is not None and (
            not isinstance(required_compressions, int)
            or required_compressions < 0
        ):
            errors.append(
                f"{flow_id or prefix}.required_compressions must be "
                "a non-negative integer"
            )

        effect = flow.get("effect") or {}
        if not isinstance(effect, dict):
            errors.append(f"{flow_id or prefix}.effect must be an object")
            effect = {}
        workspace_change = str(effect.get("workspace_change") or "any")
        if workspace_change not in EFFECT_MODES:
            errors.append(
                f"{flow_id or prefix}.effect.workspace_change must be one of "
                f"{sorted(EFFECT_MODES)}"
            )
        verify_commands = effect.get("verify_commands") or []
        if not isinstance(verify_commands, list):
            errors.append(
                f"{flow_id or prefix}.effect.verify_commands must be an array"
            )
        else:
            for command_index, command in enumerate(verify_commands):
                if (
                    not isinstance(command, list)
                    or not command
                    or not all(isinstance(item, str) for item in command)
                ):
                    errors.append(
                        f"{flow_id or prefix}.effect.verify_commands"
                        f"[{command_index}] must be a non-empty string array"
                    )

        setup = flow.get("setup") or {}
        replacements = setup.get("replace") or []
        if not isinstance(replacements, list):
            errors.append(f"{flow_id or prefix}.setup.replace must be an array")
        else:
            for replacement_index, replacement in enumerate(replacements):
                replace_prefix = (
                    f"{flow_id or prefix}.setup.replace[{replacement_index}]"
                )
                if not isinstance(replacement, dict):
                    errors.append(f"{replace_prefix} must be an object")
                    continue
                rel_path = str(replacement.get("path") or "").strip()
                if not rel_path:
                    errors.append(f"{replace_prefix}.path is required")
                else:
                    candidate = Path(rel_path)
                    if candidate.is_absolute() or ".." in candidate.parts:
                        errors.append(
                            f"{replace_prefix}.path must stay inside the workspace"
                        )
                if not isinstance(replacement.get("old"), str):
                    errors.append(f"{replace_prefix}.old must be a string")
                if not isinstance(replacement.get("new"), str):
                    errors.append(f"{replace_prefix}.new must be a string")
        generated_files = setup.get("generate_files") or []
        if not isinstance(generated_files, list):
            errors.append(
                f"{flow_id or prefix}.setup.generate_files must be an array"
            )
        else:
            for generated_index, generated in enumerate(generated_files):
                generated_prefix = (
                    f"{flow_id or prefix}.setup.generate_files"
                    f"[{generated_index}]"
                )
                if not isinstance(generated, dict):
                    errors.append(f"{generated_prefix} must be an object")
                    continue
                rel_path = str(generated.get("path") or "").strip()
                if not rel_path:
                    errors.append(f"{generated_prefix}.path is required")
                else:
                    candidate = Path(rel_path)
                    if candidate.is_absolute() or ".." in candidate.parts:
                        errors.append(
                            f"{generated_prefix}.path must stay inside "
                            "the workspace"
                        )
                lines = generated.get("lines")
                if not isinstance(lines, int) or not 1 <= lines <= 5000:
                    errors.append(
                        f"{generated_prefix}.lines must be in [1, 5000]"
                    )
                line_text = generated.get("line_text")
                if not isinstance(line_text, str) or not line_text.strip():
                    errors.append(
                        f"{generated_prefix}.line_text must be a non-empty "
                        "string"
                    )

    coverage = suite.get("coverage") or {}
    required_flows = coverage.get("required_flows") or []
    if not isinstance(required_flows, list):
        errors.append("coverage.required_flows must be an array")
        required_flows = []
    for flow_name in required_flows:
        if str(flow_name) not in flow_names:
            errors.append(
                f"required flow '{flow_name}' has no scenario in flows"
            )
        elif scenario_by_flow[str(flow_name)] < 1:
            errors.append(
                f"required flow '{flow_name}' has no executable scenario"
            )

    required_edges = coverage.get("required_edges") or []
    if not isinstance(required_edges, list):
        errors.append("coverage.required_edges must be an array")
    else:
        for edge in required_edges:
            parts = str(edge).split("->")
            if len(parts) != 2 or any(part not in AGENTS for part in parts):
                errors.append(f"invalid required edge '{edge}'")
        declared_edges: set[str] = set()
        for flow in flows:
            if not isinstance(flow, dict):
                continue
            expected_path = [
                str(agent) for agent in flow.get("expected_path") or []
            ]
            for edge_index in range(1, len(expected_path)):
                declared_edges.add(
                    f"{expected_path[edge_index - 1]}->{expected_path[edge_index]}"
                )
            declared_edges.update(
                str(edge) for edge in flow.get("expected_full_edges") or []
            )
            if int(flow.get("required_subagent_calls") or 0) > 0:
                for agent in ("Ask", "Plan"):
                    if agent in expected_path:
                        declared_edges.add(f"{agent}->Explore")
        for edge in required_edges:
            if str(edge) not in declared_edges:
                errors.append(
                    f"required edge '{edge}' is not covered by any scenario "
                    "expected path/edge declaration"
                )

    return errors


def load_suite(path: Path) -> dict[str, Any]:
    suite = read_json(path)
    if not isinstance(suite, dict):
        raise BacktestError("Suite root must be a JSON object")
    errors = validate_suite_document(suite, path)
    if errors:
        raise BacktestError(
            "Invalid flow backtest suite:\n" + "\n".join(
                f"- {error}" for error in errors
            )
        )
    return suite


def _selected_flows(
    suite: dict[str, Any],
    selected_ids: list[str] | None,
) -> list[dict[str, Any]]:
    flows = [
        flow for flow in suite.get("flows") or []
        if isinstance(flow, dict)
    ]
    ids = {str(item) for item in selected_ids or []}
    if not ids:
        return flows
    selected = [flow for flow in flows if str(flow.get("id")) in ids]
    missing = sorted(ids - {str(flow.get("id")) for flow in selected})
    if missing:
        raise BacktestError("Unknown flow ids: " + ", ".join(missing))
    return selected


def _resolve_flow_profile(
    suite_path: Path,
    flow: dict[str, Any],
    default_profile: Path,
) -> Path:
    profile_ref = str(flow.get("harness_profile") or "").strip()
    return (
        _resolve_reference(suite_path.parent, profile_ref)
        if profile_ref
        else default_profile
    )


def _fixture_context(
    suite: dict[str, Any],
    suite_path: Path,
) -> dict[str, Any]:
    fixture = suite["fixture"]
    regression_path = _resolve_reference(
        suite_path.parent,
        str(fixture["regression_suite"]),
    )
    regression = read_json(regression_path)
    fixture_dir = _resolve_reference(
        regression_path.parent,
        str(regression["fixture"]),
    )
    oracle_path: Path | None = None
    oracle_doc: dict[str, Any] | None = None
    oracle_ref = str(fixture.get("oracle_suite") or "").strip()
    if oracle_ref:
        oracle_path = _resolve_reference(suite_path.parent, oracle_ref)
        if not oracle_path.is_file():
            raise BacktestError(f"Oracle suite not found: {oracle_path}")
        oracle_doc = read_json(oracle_path)
    return {
        "regression_suite_path": regression_path,
        "fixture_dir": fixture_dir,
        "fixture_case": str(fixture["case"]),
        "oracle_path": oracle_path,
        "oracle_doc": oracle_doc,
    }


def _prepare_case(
    suite_path: Path,
    fixture: dict[str, Any],
    flow: dict[str, Any],
    case_dir: Path,
    metadata_dir: Path,
) -> None:
    command = [
        sys.executable,
        str(REGRESSION_SCRIPT),
        "prepare",
        "--suite",
        str(fixture["regression_suite_path"]),
        "--case",
        fixture["fixture_case"],
        "--output",
        str(case_dir),
        "--metadata-dir",
        str(metadata_dir),
    ]
    completed = subprocess.run(
        command,
        cwd=str(REPOSITORY_ROOT),
        check=False,
    )
    if completed.returncode != 0:
        raise BacktestError(
            f"Failed to prepare flow workspace for {flow['id']}."
        )
    write_json(
        metadata_dir / "case.json",
        {
            "schema": "deepseek-vs.regression-case-instance/1",
            "suite_id": "agent-flow-backtest",
            "suite_version": "1.0.0",
            "case": {
                "id": flow["id"],
                "title": flow.get("title") or flow["id"],
                "scenario": flow.get("description") or "",
                "turns": flow["turns"],
            },
        },
    )
    _apply_setup_replacements(case_dir, flow.get("setup") or {})


def _apply_setup_replacements(
    workspace: Path,
    setup: dict[str, Any],
) -> None:
    generated_files = setup.get("generate_files") or []
    for generated in generated_files:
        path = (workspace / str(generated["path"])).resolve()
        try:
            path.relative_to(workspace.resolve())
        except ValueError as exc:
            raise BacktestError(
                f"Generated setup path escapes workspace: {generated['path']}"
            ) from exc
        path.parent.mkdir(parents=True, exist_ok=True)
        line_text = str(generated["line_text"]).strip()
        lines = [
            f"{line_text} [{index:04d}]"
            for index in range(1, int(generated["lines"]) + 1)
        ]
        path.write_text(
            "\n".join(lines) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    replacements = setup.get("replace") or []
    for replacement in replacements:
        path = (workspace / str(replacement["path"])).resolve()
        try:
            path.relative_to(workspace.resolve())
        except ValueError as exc:
            raise BacktestError(
                f"Setup path escapes workspace: {replacement['path']}"
            ) from exc
        if not path.is_file():
            raise BacktestError(f"Setup file not found: {path}")
        before = path.read_text(encoding="utf-8-sig")
        old = str(replacement["old"])
        new = str(replacement["new"])
        occurrences = before.count(old)
        if occurrences != 1:
            raise BacktestError(
                f"Setup replacement in {path} expects exactly one match, "
                f"found {occurrences}."
            )
        path.write_text(before.replace(old, new, 1), encoding="utf-8")
    if (replacements or generated_files) and (workspace / ".git").is_dir():
        add = subprocess.run(
            ["git", "add", "-A"],
            cwd=str(workspace),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        commit = subprocess.run(
            [
                "git",
                "-c",
                "user.name=DeepSeek VS Benchmark",
                "-c",
                "user.email=benchmark@local.invalid",
                "commit",
                "-m",
                "benchmark flow setup",
            ],
            cwd=str(workspace),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        if add.returncode != 0 or commit.returncode != 0:
            detail = (
                commit.stderr.strip()
                or commit.stdout.strip()
                or add.stderr.strip()
                or add.stdout.strip()
            )
            raise BacktestError(
                "Failed to commit flow setup changes: " + detail
            )


def _reset_shared_workspace(workspace: Path, cases_root: Path) -> None:
    resolved_workspace = workspace.resolve()
    resolved_root = cases_root.resolve()
    try:
        resolved_workspace.relative_to(resolved_root)
    except ValueError as exc:
        raise BacktestError(
            f"Shared workspace escapes cases root: {resolved_workspace}"
        ) from exc
    if resolved_workspace == resolved_root:
        raise BacktestError(
            f"Refusing to reset the cases root itself: {resolved_root}"
        )
    if resolved_workspace.exists():
        def remove_readonly(
            function: Any,
            path: str,
            exc_info: Any,
        ) -> None:
            del exc_info
            os.chmod(path, stat.S_IWRITE)
            function(path)

        try:
            shutil.rmtree(
                resolved_workspace,
                onexc=remove_readonly,
            )
        except TypeError:
            shutil.rmtree(
                resolved_workspace,
                onerror=lambda function, path, exc_info:
                    remove_readonly(function, path, exc_info),
            )


def _session_id_for_run(output_root: Path, run_number: int) -> str:
    safe_name = re.sub(
        r"[^A-Za-z0-9._-]+",
        "-",
        output_root.name,
    ).strip("-")
    if not safe_name:
        safe_name = "backtest"
    return f"headless-{safe_name}-run-{run_number:03d}"


def _file_listing(root: Path) -> set[str]:
    if not root.exists():
        return set()
    return {
        str(path.relative_to(root)).replace("\\", "/")
        for path in root.rglob("*")
        if path.is_file()
    }


def _write_session_log(
    path: Path,
    flow_logs: list[tuple[str, Path]],
) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as destination:
        for flow_id, flow_log in flow_logs:
            destination.write(
                f"===== FLOW {flow_id} =====\n".encode("utf-8")
            )
            if flow_log.is_file():
                destination.write(flow_log.read_bytes())
            else:
                destination.write(b"[no flow log was produced]\n")
            destination.write(b"\n")


def _snapshot_workspace(root: Path) -> dict[str, bytes]:
    snapshot: dict[str, bytes] = {}
    for path in sorted(root.rglob("*")):
        if not path.is_file():
            continue
        relative = path.relative_to(root)
        if any(part in IGNORED_WORKSPACE_DIRS for part in relative.parts):
            continue
        snapshot[relative.as_posix()] = path.read_bytes()
    return snapshot


def _decode_text(data: bytes) -> str | None:
    if b"\x00" in data:
        return None
    try:
        return data.decode("utf-8-sig")
    except UnicodeDecodeError:
        try:
            return data.decode("utf-8")
        except UnicodeDecodeError:
            return None


def _workspace_changes(
    before: dict[str, bytes],
    after: dict[str, bytes],
) -> list[dict[str, Any]]:
    changes: list[dict[str, Any]] = []
    for path in sorted(set(before) | set(after)):
        old_data = before.get(path)
        new_data = after.get(path)
        if old_data == new_data:
            continue
        status = (
            "added"
            if old_data is None
            else "deleted"
            if new_data is None
            else "modified"
        )
        old_text = _decode_text(old_data or b"") or ""
        new_text = _decode_text(new_data or b"") or ""
        added = 0
        removed = 0
        if old_data is None:
            added = len(new_text.splitlines())
        elif new_data is None:
            removed = len(old_text.splitlines())
        elif old_text or new_text:
            matcher = difflib.SequenceMatcher(
                None,
                old_text.splitlines(),
                new_text.splitlines(),
            )
            for tag, old_start, old_end, new_start, new_end in matcher.get_opcodes():
                if tag in {"replace", "delete"}:
                    removed += old_end - old_start
                if tag in {"replace", "insert"}:
                    added += new_end - new_start
        changes.append(
            {
                "path": path,
                "status": status,
                "lines_added": added,
                "lines_removed": removed,
                "sha256_before": (
                    hashlib.sha256(old_data).hexdigest()
                    if old_data is not None
                    else None
                ),
                "sha256_after": (
                    hashlib.sha256(new_data).hexdigest()
                    if new_data is not None
                    else None
                ),
            }
        )
    return changes


def _path_matches(change_path: str, expected: str) -> bool:
    normalized = expected.replace("\\", "/").rstrip("/")
    if expected.endswith("/") or expected.endswith("\\"):
        return change_path == normalized or change_path.startswith(normalized + "/")
    return change_path == normalized


def _run_captured(
    command: list[str],
    cwd: Path,
    timeout_seconds: int,
) -> dict[str, Any]:
    started = time.monotonic()
    try:
        completed = subprocess.run(
            command,
            cwd=str(cwd),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout_seconds,
            check=False,
        )
        return {
            "command": command,
            "cwd": str(cwd),
            "returncode": completed.returncode,
            "duration_ms": int((time.monotonic() - started) * 1000),
            "passed": completed.returncode == 0,
            "stdout_tail": completed.stdout[-2000:],
            "stderr_tail": completed.stderr[-2000:],
        }
    except subprocess.TimeoutExpired as exc:
        return {
            "command": command,
            "cwd": str(cwd),
            "returncode": None,
            "duration_ms": int((time.monotonic() - started) * 1000),
            "passed": False,
            "timed_out": True,
            "stdout_tail": str(exc.stdout or "")[-2000:],
            "stderr_tail": str(exc.stderr or "")[-2000:],
        }


def _expand_command(command: list[str], workspace: Path) -> list[str]:
    expanded: list[str] = []
    for argument in command:
        value = argument.replace("{workspace}", str(workspace))
        expanded.append(value)
    return expanded


def _run_oracle(
    oracle_path: Path | None,
    oracle_doc: dict[str, Any] | None,
    workspace: Path,
    case_id: str,
    timeout_seconds: int,
) -> dict[str, Any] | None:
    if oracle_path is None or oracle_doc is None:
        return None
    known = {
        str(item.get("case_id"))
        for item in oracle_doc.get("cases") or []
        if isinstance(item, dict)
    }
    if case_id not in known:
        return {
            "case_id": case_id,
            "status": "not_available",
            "passed": False,
            "detail": f"Oracle case '{case_id}' is not configured.",
        }
    if oracle_doc.get("runner") != "dotnet":
        return {
            "case_id": case_id,
            "status": "not_available",
            "passed": False,
            "detail": "This backtester currently executes dotnet oracles.",
        }

    project = (
        oracle_path.resolve().parent
        / str(oracle_doc["oracle_project"])
    ).resolve()
    workspace_project = workspace / str(oracle_doc["workspace_project"])
    if not workspace_project.is_file():
        return {
            "case_id": case_id,
            "status": "fail",
            "passed": False,
            "detail": f"Workspace project not found: {workspace_project}",
        }
    with tempfile.TemporaryDirectory(prefix="dsv-flow-oracle-") as temp:
        destination = Path(temp) / project.parent.name
        shutil.copytree(
            project.parent,
            destination,
            ignore=shutil.ignore_patterns("bin", "obj", "build*"),
        )
        copied_project = destination / project.name
        result = _run_captured(
            [
                "dotnet",
                "run",
                "--project",
                str(copied_project),
                f"-p:OrderDeskCoreProject={workspace_project}",
                "--",
                case_id,
            ],
            destination,
            timeout_seconds,
        )
    return {
        "case_id": case_id,
        "status": "pass" if result["passed"] else "fail",
        "passed": result["passed"],
        "command": result["command"],
        "returncode": result["returncode"],
        "duration_ms": result["duration_ms"],
        "output_tail": (result["stdout_tail"] + result["stderr_tail"])[-2000:],
    }


def _evaluate_effect(
    flow: dict[str, Any],
    workspace: Path,
    before: dict[str, bytes],
    after: dict[str, bytes],
    oracle_path: Path | None,
    oracle_doc: dict[str, Any] | None,
    timeout_seconds: int,
) -> dict[str, Any]:
    effect = flow.get("effect") or {}
    mode = str(effect.get("workspace_change") or "any")
    changes = _workspace_changes(before, after)
    changed_paths = [str(change["path"]) for change in changes]

    mode_satisfied = (
        mode == "any"
        or (mode == "required" and bool(changed_paths))
        or (mode == "forbidden" and not changed_paths)
    )
    required_paths = [
        str(item) for item in effect.get("required_changed_paths") or []
    ]
    forbidden_paths = [
        str(item) for item in effect.get("forbidden_changed_paths") or []
    ]
    required_paths_satisfied = all(
        any(_path_matches(path, required) for path in changed_paths)
        for required in required_paths
    )
    forbidden_paths_satisfied = not any(
        _path_matches(path, forbidden)
        for path in changed_paths
        for forbidden in forbidden_paths
    )

    verification = [
        _run_captured(
            _expand_command(command, workspace),
            workspace,
            timeout_seconds,
        )
        for command in effect.get("verify_commands") or []
    ]
    oracle_case = str(effect.get("oracle_case") or "").strip()
    oracle = (
        _run_oracle(
            oracle_path,
            oracle_doc,
            workspace,
            oracle_case,
            timeout_seconds,
        )
        if oracle_case
        else None
    )
    oracle_satisfied = oracle is None or bool(oracle.get("passed"))
    verification_satisfied = all(item["passed"] for item in verification)
    satisfied = (
        mode_satisfied
        and required_paths_satisfied
        and forbidden_paths_satisfied
        and verification_satisfied
        and oracle_satisfied
    )
    return {
        "workspace_change": mode,
        "workspace_change_satisfied": mode_satisfied,
        "required_changed_paths": required_paths,
        "required_changed_paths_satisfied": required_paths_satisfied,
        "forbidden_changed_paths": forbidden_paths,
        "forbidden_changed_paths_satisfied": forbidden_paths_satisfied,
        "changed_files": changes,
        "verification": verification,
        "verification_satisfied": verification_satisfied,
        "oracle": oracle,
        "oracle_satisfied": oracle_satisfied,
        "satisfied": satisfied,
    }


def _extract_transcript_flow(
    transcript: dict[str, Any],
) -> dict[str, Any]:
    manifest = transcript.get("manifest") or {}
    flow_summary = manifest.get("flow_summary") or {}
    telemetry = manifest.get("session_telemetry") or {}
    usage_source = flow_summary.get("usage") or {}
    usage = {
        "prompt_tokens": int(
            usage_source.get("prompt_tokens")
            or telemetry.get("input_tokens")
            or 0
        ),
        "completion_tokens": int(
            usage_source.get("completion_tokens")
            or telemetry.get("output_tokens")
            or 0
        ),
        "cache_hit_tokens": int(
            usage_source.get("cache_hit_tokens")
            or telemetry.get("cache_hit_tokens")
            or 0
        ),
        "cache_miss_tokens": int(
            usage_source.get("cache_miss_tokens")
            or telemetry.get("cache_miss_tokens")
            or 0
        ),
    }
    cacheable = usage["cache_hit_tokens"] + usage["cache_miss_tokens"]
    usage["cache_hit_rate"] = (
        round(usage["cache_hit_tokens"] / cacheable, 4)
        if cacheable
        else None
    )
    turn_context_debug: list[dict[str, Any]] = []
    compressed_events = 0
    triggered_turns: list[int] = []
    for turn_document in transcript.get("turns") or []:
        if not isinstance(turn_document, dict):
            continue
        turn = turn_document.get("turn") or {}
        debug = (
            (turn_document.get("conversation") or {}).get("context_debug")
            or {}
        )
        turn_index = int(turn.get("turn_index") or 0)
        delta = int(debug.get("compressed_turns_delta") or 0)
        compressed_events += delta
        if bool(debug.get("compression_triggered")):
            triggered_turns.append(turn_index)
        turn_context_debug.append(
            {
                "turn_index": turn_index,
                "estimated_tokens": int(debug.get("estimated_tokens") or 0),
                "token_budget": int(debug.get("token_budget") or 0),
                "usage_percent": debug.get("usage_percent"),
                "compressed_turns": int(debug.get("compressed_turns") or 0),
                "compressed_turns_delta": delta,
                "compression_triggered": bool(
                    debug.get("compression_triggered")
                ),
                "compressed_summary_tokens": int(
                    debug.get("compressed_summary_tokens") or 0
                ),
            }
        )
    last_debug = turn_context_debug[-1] if turn_context_debug else {}
    compression = {
        "token_budget": int(
            telemetry.get("context_token_budget")
            or last_debug.get("token_budget")
            or 0
        ),
        "estimated_tokens": int(
            telemetry.get("context_estimated_tokens")
            or last_debug.get("estimated_tokens")
            or 0
        ),
        "compressed_turns": int(
            telemetry.get("context_compressed_turns_delta")
            if telemetry.get("context_compressed_turns_delta") is not None
            else telemetry.get("context_compressed_turns")
            or last_debug.get("compressed_turns")
            or 0
        ),
        "compressed_summary_tokens": int(
            telemetry.get("context_compressed_summary_tokens")
            or last_debug.get("compressed_summary_tokens")
            or 0
        ),
        "events": compressed_events,
        "triggered_turns": triggered_turns,
        "turns": turn_context_debug,
        "log_entries": list(
            (manifest.get("compression_log") or {}).get("lines") or []
        ),
    }
    return {
        "canonical_path": list(
            flow_summary.get("canonical_agent_path") or []
        ),
        "full_path": list(flow_summary.get("full_agent_path") or []),
        "canonical_edges": list(flow_summary.get("canonical_edges") or []),
        "full_edges": list(flow_summary.get("full_edges") or []),
        "paused_handoffs": list(
            flow_summary.get("paused_handoffs") or []
        ),
        "subagent_call_count": int(
            flow_summary.get("subagent_call_count")
            or telemetry.get("subagent_call_count")
            or 0
        ),
        "api_request_count": int(
            flow_summary.get("api_request_count")
            or telemetry.get("api_request_count")
            or 0
        ),
        "hop_count": int(flow_summary.get("hop_count") or 0),
        "by_agent": flow_summary.get("by_agent") or {},
        "verification_effects": list(
            flow_summary.get("verification_effects") or []
        ),
        "usage": usage,
        "compression": compression,
        "duration_ms": int(telemetry.get("duration_ms") or 0),
        "turn_count": int(telemetry.get("turn_count") or 0),
        "tool_call_count": int(telemetry.get("tool_call_count") or 0),
    }


def _expected_edges(flow: dict[str, Any]) -> list[str]:
    edges: list[str] = []
    expected_path = [str(agent) for agent in flow.get("expected_path") or []]
    for index in range(1, len(expected_path)):
        edges.append(f"{expected_path[index - 1]}->{expected_path[index]}")
    edges.extend(str(edge) for edge in flow.get("expected_full_edges") or [])
    return sorted(set(edges))


def _semantic_edges(
    flow: dict[str, Any],
    transcript_flow: dict[str, Any],
) -> list[str]:
    edges = set(str(edge) for edge in transcript_flow.get("full_edges") or [])
    if transcript_flow.get("subagent_call_count", 0) > 0:
        expected_path = [
            str(agent) for agent in flow.get("expected_path") or []
        ]
        for agent in ("Ask", "Plan"):
            if agent in expected_path:
                edges.add(f"{agent}->Explore")
    return sorted(edges)


def _run_one_trial(
    suite_path: Path,
    suite: dict[str, Any],
    flow: dict[str, Any],
    fixture: dict[str, Any],
    run_root: Path,
    run_number: int,
    model: str,
    base_url: str,
    profile: Path,
    runner: Path,
    runner_timeout: int,
    verification_timeout: int,
    turn_fold: bool | None,
    session_id: str | None = None,
    context_snapshot_in: Path | None = None,
    context_snapshot_out: Path | None = None,
    turn_number_offset: int | None = None,
    shared_workspace: Path | None = None,
    shared_api_dump_dir: Path | None = None,
) -> dict[str, Any]:
    if shared_workspace is not None:
        _reset_shared_workspace(
            shared_workspace,
            run_root / "cases",
        )
        case_dir = shared_workspace
    else:
        case_dir = run_root / "cases" / str(flow["id"])
    metadata_dir = (
        case_dir.parent / f"{case_dir.name}.benchmark-meta"
    )
    archive = (
        run_root / "archives" / f"{flow['id']}.zip"
    )
    transcript_path = (
        run_root / "transcripts" / f"{flow['id']}.json"
    )
    compression_log_path = (
        run_root / "logs" / f"{flow['id']}.compression.log"
    )
    full_log_path = (
        run_root / "logs" / f"{flow['id']}.log"
    )
    api_dump_dir = shared_api_dump_dir or (
        run_root / "api-dump" / str(flow["id"])
    )
    _prepare_case(
        suite_path,
        fixture,
        flow,
        case_dir,
        metadata_dir,
    )
    selected_profile = _resolve_flow_profile(
        suite_path,
        flow,
        profile,
    )
    before = _snapshot_workspace(case_dir)
    api_dump_before = _file_listing(api_dump_dir)
    runner_command = _runner_command_for_plan(
        flow,
        case_dir,
        archive,
        transcript_path,
        compression_log_path,
        full_log_path,
        api_dump_dir,
        runner,
        selected_profile,
        model,
        base_url,
        turn_fold,
        session_id=session_id,
        context_snapshot_in=context_snapshot_in,
        context_snapshot_out=context_snapshot_out,
        turn_number_offset=turn_number_offset,
    )
    started = time.monotonic()
    print(
        f"[flow-backtest] run {run_number} "
        f"{flow['id']} ({' -> '.join(flow['expected_path'])})"
    )

    def artifacts() -> dict[str, Any]:
        return {
            "case_dir": str(case_dir),
            "archive": str(archive),
            "transcript": str(transcript_path),
            "compression_log": str(compression_log_path),
            "full_log": str(full_log_path),
            "api_dump_dir": str(api_dump_dir),
            "api_dump_files": sorted(
                _file_listing(api_dump_dir) - api_dump_before
            ),
            "session_id": session_id,
            "context_snapshot_in": (
                str(context_snapshot_in)
                if context_snapshot_in is not None
                else None
            ),
            "context_snapshot_out": (
                str(context_snapshot_out)
                if context_snapshot_out is not None
                else None
            ),
            "turn_number_offset": turn_number_offset,
        }

    try:
        completed = subprocess.run(
            runner_command,
            cwd=str(REPOSITORY_ROOT),
            timeout=runner_timeout,
            check=False,
        )
    except subprocess.TimeoutExpired:
        return {
            "run": run_number,
            "flow_id": flow["id"],
            "outcome": "fail",
            "failure_reasons": [
                f"BenchmarkRunner timed out after {runner_timeout}s"
            ],
            "runner_returncode": None,
            "duration_ms": int((time.monotonic() - started) * 1000),
            "expected_path": flow["expected_path"],
            "observed_path": [],
            "full_path": [],
            "expected_edges": _expected_edges(flow),
            "observed_edges": [],
            "route_match": False,
            "effect": None,
            "usage": {},
            "by_agent": {},
            "compression": {},
            "artifacts": artifacts(),
        }
    if completed.returncode != 0:
        return {
            "run": run_number,
            "flow_id": flow["id"],
            "outcome": "fail",
            "failure_reasons": [
                f"BenchmarkRunner exited with {completed.returncode}"
            ],
            "runner_returncode": completed.returncode,
            "duration_ms": int((time.monotonic() - started) * 1000),
            "expected_path": flow["expected_path"],
            "observed_path": [],
            "full_path": [],
            "expected_edges": _expected_edges(flow),
            "observed_edges": [],
            "route_match": False,
            "effect": None,
            "usage": {},
            "by_agent": {},
            "compression": {},
            "artifacts": artifacts(),
        }

    transcript = read_json(transcript_path)
    transcript_flow = _extract_transcript_flow(transcript)
    after = _snapshot_workspace(case_dir)
    effect = _evaluate_effect(
        flow,
        case_dir,
        before,
        after,
        fixture.get("oracle_path"),
        fixture.get("oracle_doc"),
        verification_timeout,
    )
    expected_path = [str(agent) for agent in flow["expected_path"]]
    observed_path = transcript_flow["canonical_path"]
    route_match = observed_path == expected_path
    expected_edges = _expected_edges(flow)
    observed_edges = _semantic_edges(flow, transcript_flow)
    edge_match = all(edge in observed_edges for edge in expected_edges)
    required_subagents = int(flow.get("required_subagent_calls") or 0)
    subagents_match = (
        transcript_flow["subagent_call_count"] >= required_subagents
    )
    required_compressions = int(flow.get("required_compressions") or 0)
    compressions_match = (
        transcript_flow["compression"]["compressed_turns"]
        >= required_compressions
    )
    failure_reasons: list[str] = []
    manifest = transcript.get("manifest") or {}
    observed_session_id = (
        (manifest.get("source") or {}).get("session_id")
    )
    observed_turn_offset = (
        (manifest.get("session") or {}).get("turn_number_offset")
    )
    if (
        session_id is not None
        and observed_session_id != session_id
    ):
        failure_reasons.append(
            f"session mismatch: expected {session_id}, "
            f"got {observed_session_id}"
        )
    if (
        turn_number_offset is not None
        and observed_turn_offset != turn_number_offset
    ):
        failure_reasons.append(
            f"turn offset mismatch: expected {turn_number_offset}, "
            f"got {observed_turn_offset}"
        )
    if not route_match:
        failure_reasons.append(
            f"route mismatch: expected {expected_path}, got {observed_path}"
        )
    if not edge_match:
        failure_reasons.append(
            "missing edges: "
            + ", ".join(
                edge for edge in expected_edges
                if edge not in observed_edges
            )
        )
    if not subagents_match:
        failure_reasons.append(
            f"expected at least {required_subagents} runSubagent call(s), "
            f"observed {transcript_flow['subagent_call_count']}"
        )
    if not compressions_match:
        failure_reasons.append(
            f"expected at least {required_compressions} compressed turn "
            f"batch(es), observed "
            f"{transcript_flow['compression']['compressed_turns']}"
        )
    if not effect["satisfied"]:
        if not effect["workspace_change_satisfied"]:
            failure_reasons.append(
                f"workspace change mode '{effect['workspace_change']}' failed"
            )
        if not effect["required_changed_paths_satisfied"]:
            failure_reasons.append("required changed path missing")
        if not effect["forbidden_changed_paths_satisfied"]:
            failure_reasons.append("forbidden path was changed")
        if not effect["verification_satisfied"]:
            failure_reasons.append("post-run verification command failed")
        if not effect["oracle_satisfied"]:
            failure_reasons.append("oracle verification failed")

    return {
        "run": run_number,
        "flow_id": flow["id"],
        "outcome": "pass" if not failure_reasons else "fail",
        "failure_reasons": failure_reasons,
        "runner_returncode": completed.returncode,
        "duration_ms": int((time.monotonic() - started) * 1000),
        "expected_path": expected_path,
        "observed_path": observed_path,
        "full_path": transcript_flow["full_path"],
        "expected_edges": expected_edges,
        "observed_edges": observed_edges,
        "full_edges": transcript_flow["full_edges"],
        "route_match": route_match,
        "subagent_call_count": transcript_flow["subagent_call_count"],
        "compression": transcript_flow["compression"],
        "api_request_count": transcript_flow["api_request_count"],
        "hop_count": transcript_flow["hop_count"],
        "turn_count": transcript_flow["turn_count"],
        "tool_call_count": transcript_flow["tool_call_count"],
        "paused_handoffs": transcript_flow["paused_handoffs"],
        "verification_effects": transcript_flow["verification_effects"],
        "usage": transcript_flow["usage"],
        "by_agent": transcript_flow["by_agent"],
        "effect": effect,
        "session_id": observed_session_id,
        "artifacts": artifacts(),
        "harness_profile": str(selected_profile),
    }


def _mean(values: Iterable[float]) -> float | None:
    materialized = list(values)
    return (
        round(sum(materialized) / len(materialized), 4)
        if materialized
        else None
    )


def _aggregate_flow(
    flow: dict[str, Any],
    trials: list[dict[str, Any]],
) -> dict[str, Any]:
    prompt_values = [
        float((trial.get("usage") or {}).get("prompt_tokens") or 0)
        for trial in trials
    ]
    completion_values = [
        float((trial.get("usage") or {}).get("completion_tokens") or 0)
        for trial in trials
    ]
    hit_values = [
        float((trial.get("usage") or {}).get("cache_hit_tokens") or 0)
        for trial in trials
    ]
    miss_values = [
        float((trial.get("usage") or {}).get("cache_miss_tokens") or 0)
        for trial in trials
    ]
    rates = [
        float((trial.get("usage") or {}).get("cache_hit_rate"))
        for trial in trials
        if (trial.get("usage") or {}).get("cache_hit_rate") is not None
    ]
    compressed_counts = [
        float((trial.get("compression") or {}).get("compressed_turns") or 0)
        for trial in trials
    ]
    pass_count = sum(
        1 for trial in trials if trial.get("outcome") == "pass"
    )
    observed_paths = sorted(
        {
            " -> ".join(str(agent) for agent in trial.get("observed_path") or [])
            for trial in trials
        }
    )
    return {
        "id": flow["id"],
        "flow": flow["flow"],
        "title": flow.get("title") or flow["id"],
        "expected_path": flow["expected_path"],
        "trial_count": len(trials),
        "pass_count": pass_count,
        "pass_rate": round(pass_count / len(trials), 4) if trials else 0.0,
        "outcome": "pass" if pass_count > 0 else "fail",
        "observed_paths": observed_paths,
        "mean_usage": {
            "prompt_tokens": _mean(prompt_values),
            "completion_tokens": _mean(completion_values),
            "cache_hit_tokens": _mean(hit_values),
            "cache_miss_tokens": _mean(miss_values),
            "cache_hit_rate": _mean(rates),
        },
        "mean_compression": {
            "compressed_turns": _mean(compressed_counts),
        },
        "trials": trials,
    }


def _summarize_run(
    suite: dict[str, Any],
    flow_results: list[dict[str, Any]],
) -> dict[str, Any]:
    all_trials = [
        trial
        for flow in flow_results
        for trial in flow.get("trials") or []
    ]
    covered_flows: set[str] = set()
    semantic_edges: set[str] = set()
    for flow_result in flow_results:
        for trial in flow_result.get("trials") or []:
            if trial.get("route_match"):
                covered_flows.add(str(flow_result["flow"]))
            semantic_edges.update(
                str(edge) for edge in trial.get("observed_edges") or []
            )

    coverage = suite.get("coverage") or {}
    required_flows = [
        str(item) for item in coverage.get("required_flows") or []
    ]
    required_edges = [
        str(item) for item in coverage.get("required_edges") or []
    ]
    prompt_total = sum(
        int((trial.get("usage") or {}).get("prompt_tokens") or 0)
        for trial in all_trials
    )
    completion_total = sum(
        int((trial.get("usage") or {}).get("completion_tokens") or 0)
        for trial in all_trials
    )
    hit_total = sum(
        int((trial.get("usage") or {}).get("cache_hit_tokens") or 0)
        for trial in all_trials
    )
    miss_total = sum(
        int((trial.get("usage") or {}).get("cache_miss_tokens") or 0)
        for trial in all_trials
    )
    cacheable = hit_total + miss_total
    compressed_turns = sum(
        int((trial.get("compression") or {}).get("compressed_turns") or 0)
        for trial in all_trials
    )
    compression_events = sum(
        int((trial.get("compression") or {}).get("events") or 0)
        for trial in all_trials
    )
    return {
        "flow_count": len(flow_results),
        "trial_count": len(all_trials),
        "pass_count": sum(
            1 for trial in all_trials if trial.get("outcome") == "pass"
        ),
        "failure_count": sum(
            1 for trial in all_trials if trial.get("outcome") != "pass"
        ),
        "covered_flows": sorted(covered_flows),
        "missing_flows": sorted(set(required_flows) - covered_flows),
        "covered_edges": sorted(semantic_edges),
        "missing_edges": sorted(set(required_edges) - semantic_edges),
        "usage": {
            "prompt_tokens": prompt_total,
            "completion_tokens": completion_total,
            "cache_hit_tokens": hit_total,
            "cache_miss_tokens": miss_total,
            "cache_hit_rate": (
                round(hit_total / cacheable, 4) if cacheable else None
            ),
        },
        "compression": {
            "compressed_turns": compressed_turns,
            "events": compression_events,
            "trials_triggered": sum(
                1
                for trial in all_trials
                if int(
                    (trial.get("compression") or {}).get("events") or 0
                )
                > 0
            ),
        },
    }


def render_markdown(report: dict[str, Any]) -> str:
    summary = report["summary"]
    lines = [
        "# Agent Flow Backtest",
        "",
        f"- Suite: `{report['suite_id']}`",
        f"- Model: `{report['model']}`",
        f"- Session mode: `{report.get('session_mode', 'isolated')}`",
        f"- Runs per scenario: `{report['runs']}`",
        f"- Flow scenarios: `{summary['flow_count']}`",
        f"- Trials passed: `{summary['pass_count']}/{summary['trial_count']}`",
        f"- Required flows covered: "
        f"`{len(summary['covered_flows'])}`",
        f"- Required edges covered: "
        f"`{len(summary['covered_edges'])}`",
        "",
        "## Usage",
        "",
        f"- Prompt tokens: `{summary['usage']['prompt_tokens']:,}`",
        f"- Completion tokens: `{summary['usage']['completion_tokens']:,}`",
        f"- Cache hit tokens: `{summary['usage']['cache_hit_tokens']:,}`",
        f"- Cache miss tokens: `{summary['usage']['cache_miss_tokens']:,}`",
        f"- Cache hit rate: `{summary['usage']['cache_hit_rate']}`",
        f"- Compressed turn batches: "
        f"`{summary['compression']['compressed_turns']}`",
        "",
        "## Flows",
        "",
        "| Flow | Expected | Observed | Tokens | Cache | Compressed | Files | Effect | Outcome |",
        "|---|---|---|---:|---:|---:|---:|---|---|",
    ]
    for flow in report["flows"]:
        trial = (flow.get("trials") or [{}])[0]
        usage = flow.get("mean_usage") or {}
        prompt = int(usage.get("prompt_tokens") or 0)
        completion = int(usage.get("completion_tokens") or 0)
        cache_rate = usage.get("cache_hit_rate")
        compressed = int(
            (trial.get("compression") or {}).get("compressed_turns") or 0
        )
        effect = trial.get("effect") or {}
        files = len(effect.get("changed_files") or [])
        observed = (
            " -> ".join(flow.get("observed_paths") or [])
            or "(none)"
        )
        lines.append(
            f"| `{flow['flow']}` (`{flow['id']}`) "
            f"| {' -> '.join(flow['expected_path'])} "
            f"| {observed} "
            f"| {prompt + completion:,} "
            f"| {cache_rate if cache_rate is not None else 'n/a'} "
            f"| {compressed} "
            f"| {files} "
            f"| {'pass' if effect.get('satisfied') else 'fail'} "
            f"| {flow['outcome']} |"
        )

    if summary["missing_flows"] or summary["missing_edges"]:
        lines.extend(["", "## Coverage Gaps", ""])
        if summary["missing_flows"]:
            lines.append(
                "- Flows: " + ", ".join(
                    f"`{item}`" for item in summary["missing_flows"]
                )
            )
        if summary["missing_edges"]:
            lines.append(
                "- Edges: " + ", ".join(
                    f"`{item}`" for item in summary["missing_edges"]
                )
            )
    return "\n".join(lines) + "\n"


def _runner_command_for_plan(
    flow: dict[str, Any],
    case_dir: Path,
    archive: Path,
    transcript: Path,
    compression_log: Path,
    full_log: Path,
    api_dump_dir: Path,
    runner: Path,
    profile: Path,
    model: str,
    base_url: str,
    turn_fold: bool | None,
    session_id: str | None = None,
    context_snapshot_in: Path | None = None,
    context_snapshot_out: Path | None = None,
    turn_number_offset: int | None = None,
) -> list[str]:
    command = [
        str(runner),
        "--case-dir",
        str(case_dir),
        "--archive",
        str(archive),
        "--transcript",
        str(transcript),
        "--compression-log",
        str(compression_log),
        "--full-log",
        str(full_log),
        "--api-dump-dir",
        str(api_dump_dir),
        "--model",
        model,
        "--base-url",
        base_url,
        "--harness-profile",
        str(profile),
    ]
    if turn_fold is not None:
        command.extend(
            ["--turn-fold", "true" if turn_fold else "false"]
        )
    if session_id is not None:
        command.extend(["--session-id", session_id])
    if context_snapshot_in is not None:
        command.extend([
            "--context-snapshot-in",
            str(context_snapshot_in),
        ])
    if context_snapshot_out is not None:
        command.extend([
            "--context-snapshot-out",
            str(context_snapshot_out),
        ])
    if turn_number_offset is not None:
        command.extend([
            "--turn-number-offset",
            str(turn_number_offset),
        ])
    return command


def run_backtest(args: argparse.Namespace) -> int:
    suite_path = Path(args.suite).resolve()
    suite = load_suite(suite_path)
    fixture = _fixture_context(suite, suite_path)
    selected = _selected_flows(suite, args.case)
    defaults = suite.get("defaults") or {}
    model = str(args.model or defaults.get("agent_model") or "deepseek-flash")
    base_url = str(
        args.base_url or defaults.get("base_url") or "https://api.deepseek.com"
    )
    profile = (
        Path(args.profile).resolve()
        if args.profile
        else _resolve_reference(
            suite_path.parent,
            str(defaults["profile"]),
        )
    )
    runner = Path(args.runner).resolve() if args.runner else DEFAULT_RUNNER
    turn_fold: bool | None = args.turn_fold
    session_mode = str(
        getattr(args, "session_mode", None) or "single"
    )
    if session_mode not in {"single", "isolated"}:
        raise BacktestError(
            "session_mode must be 'single' or 'isolated'."
        )
    runs = int(args.runs or defaults.get("runs") or 1)
    runner_timeout = int(
        args.runner_timeout
        or defaults.get("runner_timeout_seconds")
        or 1800
    )
    verification_timeout = int(
        args.verification_timeout
        or defaults.get("verification_timeout_seconds")
        or 180
    )

    if args.dry_run:
        dry_output_root = (
            Path(args.output).resolve()
            if args.output
            else HERE / "artifacts" / "dry-run"
        )
        for run_number in range(1, runs + 1):
            run_root = dry_output_root / f"run-{run_number:03d}"
            shared = session_mode == "single"
            session_id = (
                _session_id_for_run(dry_output_root, run_number)
                if shared
                else None
            )
            shared_workspace = (
                run_root / "cases" / session_id
                if shared and session_id is not None
                else None
            )
            shared_api_dump = (
                run_root / "api-dump" / session_id
                if shared and session_id is not None
                else None
            )
            snapshot_path = (
                run_root / "session"
                / f"{session_id}.snapshot.json"
                if shared and session_id is not None
                else None
            )
            turn_offset = 0
            for flow_index, flow in enumerate(selected):
                if shared and shared_workspace is not None:
                    case_dir = shared_workspace
                else:
                    case_dir = run_root / "cases" / str(flow["id"])
                archive = run_root / "archives" / f"{flow['id']}.zip"
                transcript = (
                    run_root / "transcripts" / f"{flow['id']}.json"
                )
                compression_log = (
                    run_root / "logs"
                    / f"{flow['id']}.compression.log"
                )
                full_log = (
                    run_root / "logs"
                    / f"{flow['id']}.log"
                )
                api_dump_dir = shared_api_dump or (
                    run_root / "api-dump" / str(flow["id"])
                )
                prepare = [
                    sys.executable,
                    str(REGRESSION_SCRIPT),
                    "prepare",
                    "--suite",
                    str(fixture["regression_suite_path"]),
                    "--case",
                    fixture["fixture_case"],
                    "--output",
                    str(case_dir),
                    "--metadata-dir",
                    str(case_dir.parent / f"{case_dir.name}.benchmark-meta"),
                ]
                execute = _runner_command_for_plan(
                    flow,
                    case_dir,
                    archive,
                    transcript,
                    compression_log,
                    full_log,
                    api_dump_dir,
                    runner,
                    _resolve_flow_profile(suite_path, flow, profile),
                    model,
                    base_url,
                    turn_fold,
                    session_id=session_id if shared else None,
                    context_snapshot_in=(
                        snapshot_path
                        if shared
                        and snapshot_path is not None
                        and flow_index > 0
                        else None
                    ),
                    context_snapshot_out=(
                        snapshot_path if shared else None
                    ),
                    turn_number_offset=(
                        turn_offset if shared else None
                    ),
                )
                print(
                    f"[dry-run run={run_number} flow={flow['id']}] "
                    + subprocess.list2cmdline(prepare)
                )
                print(
                    f"[dry-run run={run_number} flow={flow['id']}] "
                    + subprocess.list2cmdline(execute)
                )
                turn_offset += len(flow.get("turns") or [])
        print(
            f"Dry run validated {len(selected)} flow scenarios, "
            f"{runs} run(s), model={model}, session_mode={session_mode}."
        )
        return 0

    if not os.environ.get("DEEPSEEK_API_KEY") and not os.environ.get(
        "JUDGE_API_KEY"
    ):
        raise BacktestError(
            "Set DEEPSEEK_API_KEY or JUDGE_API_KEY before a live backtest."
        )
    if args.build_runner or not runner.is_file():
        completed = subprocess.run(
            [
                "dotnet",
                "build",
                str(RUNNER_PROJECT),
                "--nologo",
            ],
            cwd=str(REPOSITORY_ROOT),
            check=False,
        )
        if completed.returncode != 0:
            raise BacktestError("Failed to build BenchmarkRunner.")
    if not runner.is_file():
        raise BacktestError(f"Headless runner not found: {runner}")

    output_root = (
        Path(args.output).resolve()
        if args.output
        else HERE / "artifacts"
        / time.strftime("flow-backtest-%Y%m%d-%H%M%S")
    )
    if output_root.exists() and any(output_root.iterdir()):
        raise BacktestError(f"Output directory is not empty: {output_root}")
    output_root.mkdir(parents=True, exist_ok=True)

    flow_trials: dict[str, list[dict[str, Any]]] = {
        str(flow["id"]): [] for flow in selected
    }
    sessions: list[dict[str, Any]] = []
    for run_number in range(1, runs + 1):
        run_root = output_root / f"run-{run_number:03d}"
        shared = session_mode == "single"
        session_id = (
            _session_id_for_run(output_root, run_number)
            if shared
            else None
        )
        shared_workspace = (
            run_root / "cases" / session_id
            if shared and session_id is not None
            else None
        )
        shared_api_dump = (
            run_root / "api-dump" / session_id
            if shared and session_id is not None
            else None
        )
        snapshot_path = (
            run_root / "session"
            / f"{session_id}.snapshot.json"
            if shared and session_id is not None
            else None
        )
        current_snapshot_in: Path | None = None
        turn_offset = 0
        run_trials: list[dict[str, Any]] = []
        for flow in selected:
            trial = _run_one_trial(
                suite_path,
                suite,
                flow,
                fixture,
                run_root,
                run_number,
                model,
                base_url,
                profile,
                runner,
                runner_timeout,
                verification_timeout,
                turn_fold,
                session_id=session_id if shared else None,
                context_snapshot_in=(
                    current_snapshot_in if shared else None
                ),
                context_snapshot_out=(
                    snapshot_path if shared else None
                ),
                turn_number_offset=(
                    turn_offset if shared else None
                ),
                shared_workspace=(
                    shared_workspace if shared else None
                ),
                shared_api_dump_dir=(
                    shared_api_dump if shared else None
                ),
            )
            flow_trials[str(flow["id"])].append(trial)
            run_trials.append(trial)
            if shared:
                if snapshot_path is not None and snapshot_path.is_file():
                    current_snapshot_in = snapshot_path
                turn_offset += len(flow.get("turns") or [])

        if shared and session_id is not None and snapshot_path is not None:
            session_log_path = (
                run_root / "logs" / f"{session_id}.log"
            )
            _write_session_log(
                session_log_path,
                [
                    (
                        str(trial["flow_id"]),
                        Path(
                            (trial.get("artifacts") or {}).get(
                                "full_log",
                                "",
                            )
                        ),
                    )
                    for trial in run_trials
                ],
            )
            for trial in run_trials:
                artifacts = trial.setdefault("artifacts", {})
                artifacts["session_full_log"] = str(session_log_path)

            session_manifest = {
                "schema": "deepseek-vs.backtest-session/1",
                "session_id": session_id,
                "session_mode": "single",
                "run": run_number,
                "flow_count": len(run_trials),
                "flow_ids": [
                    str(trial["flow_id"])
                    for trial in run_trials
                ],
                "workspace": str(shared_workspace),
                "workspace_reset_between_flows": True,
                "context_snapshot": str(snapshot_path),
                "api_dump_dir": str(shared_api_dump),
                "full_log": str(session_log_path),
                "flows": [
                    {
                        "flow_id": trial["flow_id"],
                        "outcome": trial.get("outcome"),
                        "turn_number_offset": (
                            (trial.get("artifacts") or {}).get(
                                "turn_number_offset"
                            )
                        ),
                        "api_dump_files": list(
                            (trial.get("artifacts") or {}).get(
                                "api_dump_files"
                            )
                            or []
                        ),
                    }
                    for trial in run_trials
                ],
            }
            session_manifest_path = (
                run_root / "session" / f"{session_id}.json"
            )
            write_json(session_manifest_path, session_manifest)
            sessions.append(session_manifest)

    flow_results = [
        _aggregate_flow(flow, flow_trials[str(flow["id"])])
        for flow in selected
    ]
    summary = _summarize_run(suite, flow_results)
    report = {
        "schema": SCHEMA_RUN,
        "suite_id": suite["id"],
        "suite_version": suite.get("version"),
        "model": model,
        "base_url": base_url,
        "profile": str(profile),
        "runner": str(runner),
        "runs": runs,
        "turn_fold": turn_fold,
        "session_mode": session_mode,
        "sessions": sessions,
        "flows": flow_results,
        "summary": summary,
        "created_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
    }
    report_path = output_root / "backtest-run.json"
    write_json(report_path, report)
    write_text(output_root / "REPORT.md", render_markdown(report))
    print(
        f"Completed {summary['trial_count']} trial(s): "
        f"pass={summary['pass_count']} fail={summary['failure_count']}"
    )
    print(
        f"Coverage gaps: flows={len(summary['missing_flows'])} "
        f"edges={len(summary['missing_edges'])}"
    )
    print(f"Report: {report_path}")
    full_matrix_requested = not args.case
    coverage_failed = full_matrix_requested and (
        bool(summary["missing_flows"]) or bool(summary["missing_edges"])
    )
    if args.strict and (summary["failure_count"] or coverage_failed):
        return 3
    return 0


def _usage_number(trial_or_flow: dict[str, Any], key: str) -> float:
    usage = trial_or_flow.get("mean_usage") or trial_or_flow.get("usage") or {}
    value = usage.get(key)
    return float(value) if isinstance(value, (int, float)) else 0.0


def compare_reports(
    baseline: dict[str, Any],
    candidate: dict[str, Any],
    max_token_increase_pct: float | None = None,
    max_cache_drop_points: float | None = None,
) -> dict[str, Any]:
    if baseline.get("schema") != SCHEMA_RUN:
        raise BacktestError("Baseline is not a flow backtest run.")
    if candidate.get("schema") != SCHEMA_RUN:
        raise BacktestError("Candidate is not a flow backtest run.")
    baseline_flows = {
        str(flow["id"]): flow for flow in baseline.get("flows") or []
    }
    candidate_flows = {
        str(flow["id"]): flow for flow in candidate.get("flows") or []
    }
    failures: list[dict[str, Any]] = []
    flow_comparisons: list[dict[str, Any]] = []
    for flow_id, base_flow in baseline_flows.items():
        candidate_flow = candidate_flows.get(flow_id)
        if candidate_flow is None:
            failures.append(
                {
                    "rule": "missing_flow",
                    "flow_id": flow_id,
                    "detail": "Candidate run does not contain this flow.",
                }
            )
            continue
        base_pass_rate = float(base_flow.get("pass_rate") or 0.0)
        candidate_pass_rate = float(candidate_flow.get("pass_rate") or 0.0)
        base_tokens = (
            _usage_number(base_flow, "prompt_tokens")
            + _usage_number(base_flow, "completion_tokens")
        )
        candidate_tokens = (
            _usage_number(candidate_flow, "prompt_tokens")
            + _usage_number(candidate_flow, "completion_tokens")
        )
        token_change_pct = (
            round((candidate_tokens - base_tokens) / base_tokens * 100, 2)
            if base_tokens > 0
            else None
        )
        base_cache = _usage_number(base_flow, "cache_hit_rate")
        candidate_cache = _usage_number(candidate_flow, "cache_hit_rate")
        cache_drop_points = round(
            (base_cache - candidate_cache) * 100, 2
        )
        flow_comparisons.append(
            {
                "flow_id": flow_id,
                "baseline_outcome": base_flow.get("outcome"),
                "candidate_outcome": candidate_flow.get("outcome"),
                "pass_rate_delta": round(
                    candidate_pass_rate - base_pass_rate, 4
                ),
                "total_tokens_delta": int(
                    round(candidate_tokens - base_tokens)
                ),
                "total_tokens_change_pct": token_change_pct,
                "cache_hit_rate_delta": round(
                    candidate_cache - base_cache, 4
                ),
                "cache_drop_points": cache_drop_points,
            }
        )
        if candidate_pass_rate < base_pass_rate:
            failures.append(
                {
                    "rule": "flow_pass_rate_regression",
                    "flow_id": flow_id,
                    "detail": (
                        f"{base_pass_rate} -> {candidate_pass_rate}"
                    ),
                }
            )
        if (
            max_token_increase_pct is not None
            and token_change_pct is not None
            and token_change_pct > max_token_increase_pct
        ):
            failures.append(
                {
                    "rule": "token_increase_limit",
                    "flow_id": flow_id,
                    "detail": (
                        f"+{token_change_pct}% exceeds "
                        f"+{max_token_increase_pct}%"
                    ),
                }
            )
        if (
            max_cache_drop_points is not None
            and cache_drop_points > max_cache_drop_points
        ):
            failures.append(
                {
                    "rule": "cache_drop_limit",
                    "flow_id": flow_id,
                    "detail": (
                        f"-{cache_drop_points}pp exceeds "
                        f"-{max_cache_drop_points}pp"
                    ),
                }
            )

    base_missing = set(
        (baseline.get("summary") or {}).get("missing_flows") or []
    )
    candidate_missing = set(
        (candidate.get("summary") or {}).get("missing_flows") or []
    )
    newly_missing = sorted(candidate_missing - base_missing)
    if newly_missing:
        failures.append(
            {
                "rule": "coverage_regression",
                "detail": "Newly missing flows: " + ", ".join(newly_missing),
            }
        )
    return {
        "schema": SCHEMA_COMPARE,
        "baseline_suite_id": baseline.get("suite_id"),
        "candidate_suite_id": candidate.get("suite_id"),
        "baseline_model": baseline.get("model"),
        "candidate_model": candidate.get("model"),
        "regression": bool(failures),
        "failure_count": len(failures),
        "failures": failures,
        "flows": flow_comparisons,
        "summary": {
            "baseline_usage": baseline.get("summary", {}).get("usage") or {},
            "candidate_usage": candidate.get("summary", {}).get("usage") or {},
            "baseline_pass_count": (
                baseline.get("summary", {}).get("pass_count")
            ),
            "candidate_pass_count": (
                candidate.get("summary", {}).get("pass_count")
            ),
        },
    }


def run_compare(args: argparse.Namespace) -> int:
    baseline = read_json(Path(args.baseline))
    candidate = read_json(Path(args.candidate))
    report = compare_reports(
        baseline,
        candidate,
        max_token_increase_pct=args.max_token_increase_pct,
        max_cache_drop_points=args.max_cache_drop_points,
    )
    output = Path(args.output) if args.output else None
    if output:
        write_json(output, report)
    print(
        f"Regression={report['regression']} "
        f"failures={report['failure_count']}"
    )
    for failure in report["failures"]:
        print(
            f"- {failure['rule']}: {failure.get('flow_id', '')} "
            f"{failure.get('detail', '')}".rstrip()
        )
    if output:
        print(f"Output: {output.resolve()}")
    return 3 if report["regression"] else 0


def run_validate(args: argparse.Namespace) -> int:
    path = Path(args.suite).resolve()
    suite = load_suite(path)
    coverage = suite.get("coverage") or {}
    print(
        f"Flow backtest validation passed: {len(suite['flows'])} scenarios, "
        f"{len(coverage.get('required_flows') or [])} required flows, "
        f"{len(coverage.get('required_edges') or [])} required edges."
    )
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description=(
            "Execute Agent flow scenarios, measure token/cache usage and "
            "workspace effects, and compare backtest runs."
        )
    )
    subparsers = parser.add_subparsers(dest="command", required=True)

    validate_parser = subparsers.add_parser(
        "validate",
        help="Validate the flow suite and coverage declarations",
    )
    validate_parser.add_argument("--suite", default=str(DEFAULT_SUITE))
    validate_parser.set_defaults(func=run_validate)

    run_parser = subparsers.add_parser(
        "run",
        help="Prepare clean workspaces and execute every selected flow",
    )
    run_parser.add_argument("--suite", default=str(DEFAULT_SUITE))
    run_parser.add_argument("--output")
    run_parser.add_argument("--runner")
    run_parser.add_argument("--profile")
    run_parser.add_argument("--model")
    run_parser.add_argument("--base-url")
    run_parser.add_argument("--runs", type=int)
    run_parser.add_argument("--case", action="append")
    run_parser.add_argument("--runner-timeout", type=int)
    run_parser.add_argument("--verification-timeout", type=int)
    run_parser.add_argument("--build-runner", action="store_true")
    run_parser.add_argument("--dry-run", action="store_true")
    session_group = run_parser.add_mutually_exclusive_group()
    session_group.add_argument(
        "--single-session",
        dest="session_mode",
        action="store_const",
        const="single",
        help=(
            "Execute all selected flows in one conversation session "
            "(default). Workspaces are reset between flows while the "
            "conversation history is preserved."
        ),
    )
    session_group.add_argument(
        "--isolated-sessions",
        dest="session_mode",
        action="store_const",
        const="isolated",
        help="Execute every flow in an isolated conversation session.",
    )
    run_parser.set_defaults(session_mode="single")
    turn_fold_group = run_parser.add_mutually_exclusive_group()
    turn_fold_group.add_argument(
        "--turn-fold",
        dest="turn_fold",
        action="store_true",
        default=None,
        help="Enable production-style per-turn tool-loop folding.",
    )
    turn_fold_group.add_argument(
        "--no-turn-fold",
        dest="turn_fold",
        action="store_false",
        help="Force the original unfolded context path.",
    )
    run_parser.add_argument(
        "--strict",
        action="store_true",
        help="Exit 3 when any flow fails or required coverage is incomplete",
    )
    run_parser.set_defaults(func=run_backtest)

    compare_parser = subparsers.add_parser(
        "compare",
        help="Fail on degraded flow outcome or optional cost/cache thresholds",
    )
    compare_parser.add_argument("--baseline", required=True)
    compare_parser.add_argument("--candidate", required=True)
    compare_parser.add_argument("--output")
    compare_parser.add_argument("--max-token-increase-pct", type=float)
    compare_parser.add_argument("--max-cache-drop-points", type=float)
    compare_parser.set_defaults(func=run_compare)
    return parser


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    try:
        return int(args.func(args))
    except BacktestError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        print("Cancelled.", file=sys.stderr)
        return 130
    except subprocess.TimeoutExpired as exc:
        print(f"ERROR: timed out: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
