from __future__ import annotations

import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import backtest


def _restore_env(
    name: str,
    previous: str | None,
) -> None:
    if previous is None:
        os.environ.pop(name, None)
    else:
        os.environ[name] = previous


class FlowBacktestTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.suite_path = HERE / "flows.v1.json"
        cls.suite = json.loads(
            cls.suite_path.read_text(encoding="utf-8")
        )

    def test_flow_suite_is_valid_and_covers_every_required_flow(self) -> None:
        self.assertEqual(
            backtest.validate_suite_document(
                self.suite,
                self.suite_path,
            ),
            [],
        )
        scenario_flows = {
            str(flow["flow"]): flow
            for flow in self.suite["flows"]
            if isinstance(flow, dict)
        }
        for required in self.suite["coverage"]["required_flows"]:
            self.assertIn(required, scenario_flows, required)

    def test_ask_to_plan_scenarios_instruct_ask_to_handoff(self) -> None:
        for flow in self.suite["flows"]:
            expected = flow["expected_path"]
            if len(expected) >= 2 and expected[:2] == ["Ask", "Plan"]:
                prompt = str(flow["turns"][0]["prompt"])
                self.assertIn(
                    "request_handoff",
                    prompt,
                    flow["id"],
                )
                self.assertIn(
                    "Plan",
                    prompt,
                    flow["id"],
                )

    def test_runner_command_includes_full_log_path(self) -> None:
        command = backtest._runner_command_for_plan(
            flow={},
            case_dir=Path("case"),
            archive=Path("archive.zip"),
            transcript=Path("transcript.json"),
            compression_log=Path("compression.log"),
            full_log=Path("full.log"),
            api_dump_dir=Path("api-dump/case"),
            runner=Path("BenchmarkRunner.exe"),
            profile=Path("profile.json"),
            model="deepseek-flash",
            base_url="https://api.deepseek.com",
            turn_fold=None,
        )

        index = command.index("--full-log")
        self.assertEqual(command[index + 1], "full.log")
        api_dump_index = command.index("--api-dump-dir")
        self.assertEqual(
            command[api_dump_index + 1],
            str(Path("api-dump/case")),
        )

    def test_runner_command_passes_turn_fold_switch(self) -> None:
        command = backtest._runner_command_for_plan(
            flow={},
            case_dir=Path("case"),
            archive=Path("archive.zip"),
            transcript=Path("transcript.json"),
            compression_log=Path("compression.log"),
            full_log=Path("full.log"),
            api_dump_dir=Path("api-dump/case"),
            runner=Path("BenchmarkRunner.exe"),
            profile=Path("profile.json"),
            model="deepseek-flash",
            base_url="https://api.deepseek.com",
            turn_fold=True,
        )

        index = command.index("--turn-fold")
        self.assertEqual(command[index + 1], "true")

    def test_runner_command_passes_shared_session_checkpoint(self) -> None:
        command = backtest._runner_command_for_plan(
            flow={},
            case_dir=Path("case"),
            archive=Path("archive.zip"),
            transcript=Path("transcript.json"),
            compression_log=Path("compression.log"),
            full_log=Path("full.log"),
            api_dump_dir=Path("api-dump/session"),
            runner=Path("BenchmarkRunner.exe"),
            profile=Path("profile.json"),
            model="deepseek-flash",
            base_url="https://api.deepseek.com",
            turn_fold=None,
            session_id="headless-session-1",
            context_snapshot_in=Path("session/in.json"),
            context_snapshot_out=Path("session/out.json"),
            turn_number_offset=4,
        )

        self.assertEqual(
            command[command.index("--session-id") + 1],
            "headless-session-1",
        )
        self.assertEqual(
            command[command.index("--context-snapshot-in") + 1],
            str(Path("session/in.json")),
        )
        self.assertEqual(
            command[command.index("--context-snapshot-out") + 1],
            str(Path("session/out.json")),
        )
        self.assertEqual(
            command[command.index("--turn-number-offset") + 1],
            "4",
        )

    def test_shared_workspace_reset_is_scoped_to_cases_root(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            cases_root = Path(temp) / "cases"
            workspace = cases_root / "shared"
            workspace.mkdir(parents=True)
            marker = workspace / "marker.txt"
            marker.write_text("old", encoding="utf-8")

            backtest._reset_shared_workspace(workspace, cases_root)

            self.assertFalse(workspace.exists())
            outside = Path(temp) / "outside"
            outside.mkdir()
            with self.assertRaises(backtest.BacktestError):
                backtest._reset_shared_workspace(outside, cases_root)
            self.assertTrue(outside.exists())

    def test_run_uses_one_session_snapshot_and_api_dump_by_default(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "shared-session-run"
            runner = Path(temp) / "BenchmarkRunner.exe"
            runner.write_text("", encoding="utf-8")
            args = backtest.build_parser().parse_args(
                [
                    "run",
                    "--suite",
                    str(self.suite_path),
                    "--runner",
                    str(runner),
                    "--output",
                    str(output),
                    "--case",
                    "ask-only-u",
                    "--case",
                    "ask-edit-u",
                ]
            )
            calls: list[dict] = []

            def fake_run_one_trial(
                suite_path: Path,
                suite: dict,
                flow: dict,
                fixture: dict,
                run_root: Path,
                run_number: int,
                *positional: object,
                **kwargs: object,
            ) -> dict:
                calls.append(kwargs)
                snapshot_out = kwargs.get("context_snapshot_out")
                if isinstance(snapshot_out, Path):
                    snapshot_out.parent.mkdir(
                        parents=True,
                        exist_ok=True,
                    )
                    snapshot_out.write_text("{}", encoding="utf-8")
                full_log = (
                    run_root / "logs" / f"{flow['id']}.log"
                )
                full_log.parent.mkdir(parents=True, exist_ok=True)
                full_log.write_text(
                    f"log for {flow['id']}\n",
                    encoding="utf-8",
                )
                return {
                    "run": run_number,
                    "flow_id": flow["id"],
                    "outcome": "pass",
                    "route_match": True,
                    "observed_path": flow["expected_path"],
                    "observed_edges": backtest._expected_edges(flow),
                    "usage": {
                        "prompt_tokens": 100,
                        "completion_tokens": 10,
                        "cache_hit_tokens": 80,
                        "cache_miss_tokens": 20,
                        "cache_hit_rate": 0.8,
                    },
                    "compression": {
                        "compressed_turns": 0,
                        "events": 0,
                    },
                    "effect": {
                        "satisfied": True,
                        "changed_files": [],
                    },
                    "artifacts": {
                        "full_log": str(full_log),
                        "api_dump_files": [],
                        "turn_number_offset": kwargs.get(
                            "turn_number_offset"
                        ),
                    },
                }

            previous_key = os.environ.get("DEEPSEEK_API_KEY")
            os.environ["DEEPSEEK_API_KEY"] = "test-key"
            try:
                with mock.patch.object(
                    backtest,
                    "_run_one_trial",
                    side_effect=fake_run_one_trial,
                ):
                    exit_code = backtest.run_backtest(args)
            finally:
                _restore_env(
                    "DEEPSEEK_API_KEY",
                    previous_key,
                )

            self.assertEqual(exit_code, 0)
            self.assertEqual(len(calls), 2)
            self.assertEqual(calls[0]["session_id"], calls[1]["session_id"])
            self.assertIsNone(calls[0]["context_snapshot_in"])
            self.assertEqual(
                calls[1]["context_snapshot_in"],
                calls[0]["context_snapshot_out"],
            )
            self.assertEqual(
                calls[0]["shared_workspace"],
                calls[1]["shared_workspace"],
            )
            self.assertEqual(
                calls[0]["shared_api_dump_dir"],
                calls[1]["shared_api_dump_dir"],
            )
            self.assertEqual(calls[0]["turn_number_offset"], 0)
            self.assertEqual(calls[1]["turn_number_offset"], 1)

            report = json.loads(
                (output / "backtest-run.json").read_text(
                    encoding="utf-8"
                )
            )
            self.assertEqual(report["session_mode"], "single")
            self.assertEqual(len(report["sessions"]), 1)
            session = report["sessions"][0]
            self.assertEqual(session["flow_count"], 2)
            self.assertTrue(
                (
                    output
                    / "run-001"
                    / "session"
                    / f"{session['session_id']}.json"
                ).is_file()
            )
            combined_log = Path(session["full_log"]).read_text(
                encoding="utf-8"
            )
            self.assertIn("===== FLOW ask-only-u =====", combined_log)
            self.assertIn("===== FLOW ask-edit-u =====", combined_log)

    def test_parser_defaults_to_single_session_and_allows_isolated(self) -> None:
        parser = backtest.build_parser()
        default_args = parser.parse_args(["run"])
        isolated_args = parser.parse_args(
            ["run", "--isolated-sessions"]
        )

        self.assertEqual(default_args.session_mode, "single")
        self.assertEqual(isolated_args.session_mode, "isolated")

    def test_compression_scenario_uses_late_50k_window_profile(self) -> None:
        flow = next(
            item
            for item in self.suite["flows"]
            if item["id"] == "context-compression-u"
        )

        self.assertEqual(
            flow["harness_profile"],
            "../headless/profiles/compression-late-window.json",
        )
        self.assertGreaterEqual(flow["required_compressions"], 1)
        profile = json.loads(
            (
                HERE
                / ".."
                / "headless"
                / "profiles"
                / "compression-late-window.json"
            ).resolve().read_text(encoding="utf-8")
        )
        self.assertNotIn("context_token_budget", profile)
        self.assertTrue(profile["auto_compression"])
        budgets = [
            turn.get("context_token_budget")
            for turn in flow["turns"]
        ]
        self.assertEqual(budgets[:3], [None, None, None])
        self.assertEqual(budgets[3:], [50000, 50000])

        generated_paths = {
            item["path"]
            for item in flow["setup"]["generate_files"]
        }
        self.assertEqual(
            generated_paths,
            {
                "docs/context-window-01.md",
                "docs/context-window-02.md",
                "docs/context-window-03.md",
                "docs/context-window-04.md",
            },
        )

    def test_extract_transcript_keeps_full_and_canonical_paths(self) -> None:
        transcript = {
            "manifest": {
                "flow_summary": {
                    "canonical_agent_path": ["Ask", "Edit"],
                    "full_agent_path": ["Ask", "Edit", "Ask"],
                    "canonical_edges": ["Ask->Edit"],
                    "full_edges": ["Ask->Edit", "Edit->Ask"],
                    "subagent_call_count": 0,
                    "api_request_count": 3,
                    "hop_count": 3,
                    "usage": {
                        "prompt_tokens": 1000,
                        "completion_tokens": 120,
                        "cache_hit_tokens": 800,
                        "cache_miss_tokens": 200,
                        "cache_hit_rate": 0.8,
                    },
                    "by_agent": {
                        "Ask": {"prompt_tokens": 400},
                        "Edit": {"prompt_tokens": 600},
                    },
                },
                "session_telemetry": {
                    "duration_ms": 4321,
                    "turn_count": 1,
                    "tool_call_count": 2,
                    "context_token_budget": 50000,
                    "context_estimated_tokens": 2400,
                    "context_compressed_turns": 1,
                    "context_compressed_summary_tokens": 350,
                },
                "compression_log": {
                    "lines": [
                        "[INFO] [ContextCompression] compressed turns 1-2"
                    ]
                },
            }
        }

        extracted = backtest._extract_transcript_flow(transcript)

        self.assertEqual(extracted["canonical_path"], ["Ask", "Edit"])
        self.assertEqual(extracted["full_path"], ["Ask", "Edit", "Ask"])
        self.assertEqual(extracted["usage"]["prompt_tokens"], 1000)
        self.assertEqual(extracted["usage"]["cache_hit_rate"], 0.8)
        self.assertEqual(extracted["api_request_count"], 3)
        self.assertEqual(extracted["compression"]["token_budget"], 50000)
        self.assertEqual(extracted["compression"]["compressed_turns"], 1)
        self.assertEqual(
            extracted["compression"]["compressed_summary_tokens"],
            350,
        )
        self.assertEqual(
            extracted["compression"]["log_entries"],
            ["[INFO] [ContextCompression] compressed turns 1-2"],
        )

        transcript["manifest"]["session_telemetry"][
            "context_compressed_turns"
        ] = 5
        transcript["manifest"]["session_telemetry"][
            "context_compressed_turns_delta"
        ] = 2
        self.assertEqual(
            backtest._extract_transcript_flow(transcript)[
                "compression"
            ]["compressed_turns"],
            2,
        )

    def test_explore_coverage_is_derived_from_run_subagent(self) -> None:
        flow = {
            "expected_path": ["Plan"],
            "expected_full_edges": [],
        }
        transcript_flow = {
            "full_edges": [],
            "subagent_call_count": 2,
        }

        self.assertIn(
            "Plan->Explore",
            backtest._semantic_edges(flow, transcript_flow),
        )

    def test_workspace_diff_reports_add_modify_delete_and_line_churn(self) -> None:
        before = {
            "keep.txt": b"same\n",
            "modify.txt": b"old-a\nold-b\n",
            "delete.txt": b"gone\n",
        }
        after = {
            "keep.txt": b"same\n",
            "modify.txt": b"new-a\nnew-b\nnew-c\n",
            "add.txt": b"born\n",
        }

        changes = backtest._workspace_changes(before, after)
        by_path = {item["path"]: item for item in changes}

        self.assertEqual(
            set(by_path),
            {"modify.txt", "delete.txt", "add.txt"},
        )
        self.assertEqual(by_path["modify.txt"]["status"], "modified")
        self.assertEqual(by_path["modify.txt"]["lines_added"], 3)
        self.assertEqual(by_path["modify.txt"]["lines_removed"], 2)
        self.assertEqual(by_path["delete.txt"]["status"], "deleted")
        self.assertEqual(by_path["add.txt"]["lines_added"], 1)

    def test_setup_replacements_are_workspace_scoped_and_exactly_once(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp)
            source = workspace / "src" / "file.cs"
            source.parent.mkdir(parents=True)
            source.write_text("alpha\nbeta\n", encoding="utf-8")

            backtest._apply_setup_replacements(
                workspace,
                {
                    "replace": [
                        {
                            "path": "src/file.cs",
                            "old": "beta",
                            "new": "gamma",
                        }
                    ]
                },
            )
            self.assertEqual(
                source.read_text(encoding="utf-8"),
                "alpha\ngamma\n",
            )

            with self.assertRaises(backtest.BacktestError):
                backtest._apply_setup_replacements(
                    workspace,
                    {
                        "replace": [
                            {
                                "path": "src/file.cs",
                                "old": "missing",
                                "new": "value",
                            }
                        ]
                    },
                )

    def test_setup_generate_files_creates_deterministic_large_fixture(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp)
            backtest._apply_setup_replacements(
                workspace,
                {
                    "generate_files": [
                        {
                            "path": "docs/large-context.md",
                            "lines": 3,
                            "line_text": "fixture line",
                        }
                    ]
                },
            )

            content = (
                workspace / "docs" / "large-context.md"
            ).read_text(encoding="utf-8")
            self.assertEqual(
                content,
                "fixture line [0001]\n"
                "fixture line [0002]\n"
                "fixture line [0003]\n",
            )

    def test_effect_gate_detects_forbidden_and_required_changes(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp)
            before = {"src/file.cs": b"old\n"}
            unchanged = dict(before)
            changed = {"src/file.cs": b"new\n"}

            forbidden_ok = backtest._evaluate_effect(
                {"effect": {"workspace_change": "forbidden"}},
                workspace,
                before,
                unchanged,
                None,
                None,
                10,
            )
            forbidden_fail = backtest._evaluate_effect(
                {"effect": {"workspace_change": "forbidden"}},
                workspace,
                before,
                changed,
                None,
                None,
                10,
            )
            required_fail = backtest._evaluate_effect(
                {"effect": {"workspace_change": "required"}},
                workspace,
                before,
                unchanged,
                None,
                None,
                10,
            )
            required_ok = backtest._evaluate_effect(
                {"effect": {"workspace_change": "required"}},
                workspace,
                before,
                changed,
                None,
                None,
                10,
            )

        self.assertTrue(forbidden_ok["satisfied"])
        self.assertFalse(forbidden_fail["satisfied"])
        self.assertFalse(required_fail["satisfied"])
        self.assertTrue(required_ok["satisfied"])

    def test_aggregate_and_summary_report_route_and_edge_gaps(self) -> None:
        flow_a = self.suite["flows"][0]
        flow_b = self.suite["flows"][1]
        trial_a = {
            "outcome": "pass",
            "route_match": True,
            "observed_path": ["Ask"],
            "observed_edges": [],
            "usage": {
                "prompt_tokens": 100,
                "completion_tokens": 20,
                "cache_hit_tokens": 80,
                "cache_miss_tokens": 20,
                "cache_hit_rate": 0.8,
            },
        }
        trial_b = {
            "outcome": "fail",
            "route_match": False,
            "observed_path": ["Ask"],
            "observed_edges": ["Ask->Plan"],
            "usage": {
                "prompt_tokens": 200,
                "completion_tokens": 40,
                "cache_hit_tokens": 100,
                "cache_miss_tokens": 100,
                "cache_hit_rate": 0.5,
            },
        }
        results = [
            backtest._aggregate_flow(flow_a, [trial_a]),
            backtest._aggregate_flow(flow_b, [trial_b]),
        ]

        summary = backtest._summarize_run(self.suite, results)

        self.assertEqual(summary["pass_count"], 1)
        self.assertEqual(summary["failure_count"], 1)
        self.assertIn("ask", summary["covered_flows"])
        self.assertNotIn("ask-edit", summary["covered_flows"])
        self.assertIn("Ask->Plan", summary["covered_edges"])
        self.assertIn("ask-edit", summary["missing_flows"])
        self.assertEqual(summary["usage"]["prompt_tokens"], 300)

    def test_compare_detects_outcome_cost_and_cache_regressions(self) -> None:
        def make_report(
            pass_rate: float,
            prompt_tokens: int,
            cache_rate: float,
        ) -> dict:
            return {
                "schema": backtest.SCHEMA_RUN,
                "suite_id": "agent-flow-matrix",
                "model": "deepseek-flash",
                "flows": [
                    {
                        "id": "ask-edit-u",
                        "outcome": "pass" if pass_rate else "fail",
                        "pass_rate": pass_rate,
                        "mean_usage": {
                            "prompt_tokens": prompt_tokens,
                            "completion_tokens": 20,
                            "cache_hit_rate": cache_rate,
                        },
                    }
                ],
                "summary": {
                    "missing_flows": [],
                    "usage": {},
                    "pass_count": 1 if pass_rate else 0,
                },
            }

        baseline = make_report(1.0, 1000, 0.9)
        candidate = make_report(0.0, 1400, 0.7)
        comparison = backtest.compare_reports(
            baseline,
            candidate,
            max_token_increase_pct=20,
            max_cache_drop_points=10,
        )

        rules = {item["rule"] for item in comparison["failures"]}
        self.assertTrue(comparison["regression"])
        self.assertIn("flow_pass_rate_regression", rules)
        self.assertIn("token_increase_limit", rules)
        self.assertIn("cache_drop_limit", rules)


if __name__ == "__main__":
    unittest.main()
