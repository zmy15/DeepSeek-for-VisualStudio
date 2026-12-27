from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import backtest


class _MockModelHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    requests: list[dict] = []

    def log_message(self, format: str, *args: object) -> None:
        return

    def do_POST(self) -> None:
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length).decode("utf-8")
        payload = json.loads(body)
        type(self).requests.append(payload)
        sequence = len(type(self).requests)

        chunks = [
            {
                "choices": [
                    {
                        "index": 0,
                        "delta": {
                            "role": "assistant",
                            "content": f"LOCAL_REPLY_{sequence}",
                        },
                        "finish_reason": None,
                    }
                ]
            },
            {
                "choices": [
                    {
                        "index": 0,
                        "delta": {},
                        "finish_reason": "stop",
                    }
                ],
                "usage": {
                    "prompt_tokens": 100,
                    "completion_tokens": 5,
                    "total_tokens": 105,
                    "prompt_cache_hit_tokens": 50,
                    "prompt_cache_miss_tokens": 50,
                },
            },
        ]
        response = b"".join(
            b"data: "
            + json.dumps(chunk, separators=(",", ":")).encode("utf-8")
            + b"\n\n"
            for chunk in chunks
        ) + b"data: [DONE]\n\n"

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)


@unittest.skipUnless(
    backtest.DEFAULT_RUNNER.is_file(),
    "BenchmarkRunner.exe is not built",
)
class SharedSessionIntegrationTests(unittest.TestCase):
    def test_two_runner_processes_share_one_conversation_and_dump_root(
        self,
    ) -> None:
        _MockModelHandler.requests = []
        server = ThreadingHTTPServer(
            ("127.0.0.1", 0),
            _MockModelHandler,
        )
        server_thread = threading.Thread(
            target=server.serve_forever,
            daemon=True,
        )
        server_thread.start()
        try:
            with tempfile.TemporaryDirectory() as temp:
                temp_root = Path(temp)
                suite_path = temp_root / "suite.json"
                fixture = (
                    HERE.parent / "regression" / "orderdesk.v1.json"
                ).resolve()
                profile = (
                    HERE.parent
                    / "headless"
                    / "profiles"
                    / "ask-auto.json"
                ).resolve()
                suite = {
                    "schema": backtest.SCHEMA_SUITE,
                    "schema_version": 1,
                    "id": "shared-session-smoke",
                    "fixture": {
                        "regression_suite": str(fixture),
                        "case": "rgr-if-regular",
                    },
                    "defaults": {
                        "agent_model": "local-mock-model",
                        "base_url": (
                            f"http://127.0.0.1:{server.server_port}/v1"
                        ),
                        "profile": str(profile),
                        "runs": 1,
                        "runner_timeout_seconds": 120,
                        "verification_timeout_seconds": 30,
                    },
                    "coverage": {
                        "required_flows": ["ask"],
                        "required_edges": [],
                    },
                    "flows": [
                        {
                            "id": "local-session-a",
                            "flow": "ask",
                            "title": "First local session task",
                            "expected_path": ["Ask"],
                            "turns": [
                                {
                                    "turn": 1,
                                    "prompt": (
                                        "LOCAL_PROMPT_A. Reply with text only. "
                                        "Do not call tools or modify files."
                                    ),
                                }
                            ],
                            "effect": {
                                "workspace_change": "forbidden",
                            },
                        },
                        {
                            "id": "local-session-b",
                            "flow": "ask",
                            "title": "Second local session task",
                            "expected_path": ["Ask"],
                            "turns": [
                                {
                                    "turn": 1,
                                    "prompt": (
                                        "LOCAL_PROMPT_B. Reply with text only. "
                                        "Do not call tools or modify files."
                                    ),
                                }
                            ],
                            "effect": {
                                "workspace_change": "forbidden",
                            },
                        },
                    ],
                }
                suite_path.write_text(
                    json.dumps(suite, ensure_ascii=False, indent=2),
                    encoding="utf-8",
                )
                output = temp_root / "output"
                args = backtest.build_parser().parse_args(
                    [
                        "run",
                        "--suite",
                        str(suite_path),
                        "--runner",
                        str(backtest.DEFAULT_RUNNER),
                        "--output",
                        str(output),
                    ]
                )

                previous_key = os.environ.get("DEEPSEEK_API_KEY")
                os.environ["DEEPSEEK_API_KEY"] = "local-test-key"
                try:
                    exit_code = backtest.run_backtest(args)
                finally:
                    if previous_key is None:
                        os.environ.pop("DEEPSEEK_API_KEY", None)
                    else:
                        os.environ["DEEPSEEK_API_KEY"] = previous_key

                self.assertEqual(exit_code, 0)
                self.assertEqual(len(_MockModelHandler.requests), 2)
                second_messages = _MockModelHandler.requests[1][
                    "messages"
                ]
                second_request_text = json.dumps(
                    second_messages,
                    ensure_ascii=False,
                )
                self.assertIn("LOCAL_PROMPT_A", second_request_text)
                self.assertIn("LOCAL_REPLY_1", second_request_text)
                self.assertIn("LOCAL_PROMPT_B", second_request_text)

                report = json.loads(
                    (output / "backtest-run.json").read_text(
                        encoding="utf-8"
                    )
                )
                self.assertEqual(report["session_mode"], "single")
                session = report["sessions"][0]
                self.assertEqual(session["flow_count"], 2)
                first_system = _MockModelHandler.requests[0][
                    "messages"
                ][0]["content"]
                self.assertGreater(len(first_system), 2000)
                self.assertIn("run_in_terminal", first_system)
                self.assertIn(session["workspace"], first_system)
                api_root = Path(session["api_dump_dir"])
                request_dumps = list(
                    api_root.rglob("*-request.json")
                )
                response_dumps = list(
                    api_root.rglob("*-response.log")
                )
                self.assertEqual(len(request_dumps), 2)
                self.assertEqual(len(response_dumps), 2)

                transcripts = [
                    json.loads(
                        (
                            output
                            / "run-001"
                            / "transcripts"
                            / f"{flow_id}.json"
                        ).read_text(encoding="utf-8")
                    )
                    for flow_id in (
                        "local-session-a",
                        "local-session-b",
                    )
                ]
                session_ids = {
                    transcript["manifest"]["source"]["session_id"]
                    for transcript in transcripts
                }
                self.assertEqual(session_ids, {session["session_id"]})
                self.assertEqual(
                    transcripts[1]["manifest"]["session"][
                        "turn_number_offset"
                    ],
                    1,
                )
                self.assertEqual(
                    transcripts[1]["turns"][0]["turn"]["turn_index"],
                    2,
                )
                snapshot_path = Path(session["context_snapshot"])
                self.assertTrue(snapshot_path.is_file())
                snapshot_text = snapshot_path.read_text(
                    encoding="utf-8"
                )
                self.assertIn("LOCAL_PROMPT_A", snapshot_text)
                self.assertIn("LOCAL_PROMPT_B", snapshot_text)
        finally:
            server.shutdown()
            server.server_close()
            server_thread.join(timeout=5)


if __name__ == "__main__":
    unittest.main()
