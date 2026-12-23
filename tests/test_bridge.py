import importlib.util
import io
import json
import tempfile
import threading
import time
import unittest
from collections import deque
from datetime import datetime, timezone
from http.server import ThreadingHTTPServer
from pathlib import Path
from urllib.request import Request, urlopen
from urllib.error import HTTPError
from unittest.mock import patch

BRIDGE = Path(__file__).resolve().parents[1] / "PythonBridge" / "bridge_server.py"
spec = importlib.util.spec_from_file_location("worldbox_bridge_v1", BRIDGE)
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)


class BridgeTests(unittest.TestCase):
    def test_missing_comment_is_normalized_not_fatal(self):
        answer = bridge.normalize_answer(
            {"name": "Аурон", "model": "qwen3:4b"},
            '{"goal":"Развивать мир","reason":"Наблюдаем","proposed_actions":[]}'
        )
        self.assertTrue(answer["comment"])
        self.assertTrue(answer["model_missing_comment"])
        self.assertEqual(answer["proposed_actions"], [])

    def test_fenced_json_and_think_block_are_handled(self):
        answer = bridge.normalize_answer(
            {"name": "Нокс", "model": "gemma4:e2b"},
            '<think>internal</think>```json\n{"comment":"Ход Нокса","reason":"Проверка","goal":"Баланс","proposed_actions":[]}\n```'
        )
        self.assertEqual(answer["comment"], "Ход Нокса")
        self.assertTrue(answer["model_output_valid_json"])

    def test_action_allowlist_validates_catalog_and_bounds(self):
        snapshot = {"actorIds": ["human"], "tileIds": ["grass"], "powerIds": ["lightning"], "mapWidth": 64, "mapHeight": 64}
        accepted, _ = bridge.normalize_action({"type": "spawn_actor", "actor_id": "human", "x": 4, "y": 5}, "auron", 1, snapshot)
        self.assertIsNotNone(accepted)
        rejected, message = bridge.normalize_action({"type": "spawn_actor", "actor_id": "dragon", "x": 4, "y": 5}, "auron", 1, snapshot)
        self.assertIsNone(rejected)
        self.assertIn("каталоге", message)
        rejected, message = bridge.normalize_action({"type": "paint_tile", "tile_id": "grass", "x": 100, "y": 5}, "nox", 1, snapshot)
        self.assertIsNone(rejected)
        self.assertIn("вне карты", message)
        accepted, _ = bridge.normalize_action({"type": "invoke_power", "power_id": "lightning", "x": 2, "y": 3}, "nox", 1, snapshot)
        self.assertIsNotNone(accepted)

    def test_round_persists_separate_memories_and_queues_two_actions(self):
        old = {
            "LOG_FILE": bridge.LOG_FILE,
            "MEMORY_FILE": bridge.MEMORY_FILE,
            "memories": bridge.memories,
            "shared_history": bridge.shared_history,
            "pending_actions": bridge.pending_actions,
            "latest_snapshot": bridge.latest_snapshot,
            "latest_heartbeat": bridge.latest_heartbeat,
            "latest_round": bridge.latest_round,
            "round_number": bridge.round_number,
            "round_running": bridge.round_running,
            "last_error": bridge.last_error,
            "ollama_chat": bridge.ollama_chat,
            "actions_enabled": bridge.CONFIG.get("actions_enabled"),
        }
        with tempfile.TemporaryDirectory() as temp:
            temp = Path(temp)
            bridge.LOG_FILE = temp / "history.jsonl"
            bridge.MEMORY_FILE = temp / "memories.json"
            bridge.memories = {"auron": [], "nox": []}
            bridge.shared_history = []
            bridge.pending_actions = deque()
            bridge.latest_snapshot = {
                "worldSnapshotAvailable": True,
                "snapshotVersion": 2,
                "aliveUnits": 4,
                "unitsTotalEntries": 4,
                "kingdomsCount": 1,
                "citiesCount": 1,
                "mapWidth": 64,
                "mapHeight": 64,
                "actorIds": ["human"],
                "tileIds": ["grass"],
                "powerIds": ["lightning"],
                "sampledAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
            }
            bridge.latest_heartbeat = time.time()
            bridge.latest_round = {"round": 0, "status": "waiting"}
            bridge.round_number = 0
            bridge.round_running = False
            bridge.last_error = ""
            bridge.CONFIG["actions_enabled"] = True
            replies = {
                "qwen3:4b": {
                    "comment": "Аурон предлагает заселить остров.", "goal": "Рост населения", "reason": "Нужно расширить поселение.",
                    "proposed_actions": [{"type": "spawn_actor", "actor_id": "human", "x": 20, "y": 20}]
                },
                "gemma4:e2b": {
                    "comment": "Нокс меняет темп мира.", "goal": "Наблюдение", "reason": "Проверяем темп.",
                    "proposed_actions": [{"type": "set_speed", "speed_id": "x2"}]
                },
            }
            def fake_chat(agent, opponent_text, world_snapshot, own_memory, recent_history):
                return dict(replies[agent["model"]])
            bridge.ollama_chat = fake_chat
            bridge.run_round()
            self.assertEqual(bridge.latest_round["status"], "ok")
            self.assertEqual(len(bridge.pending_actions), 2)
            self.assertEqual(len(bridge.memories["auron"]), 1)
            self.assertEqual(len(bridge.memories["nox"]), 1)
            self.assertEqual(len(bridge.shared_history), 1)
            self.assertTrue(bridge.LOG_FILE.exists())
            self.assertTrue(bridge.MEMORY_FILE.exists())
        bridge.LOG_FILE = old["LOG_FILE"]
        bridge.MEMORY_FILE = old["MEMORY_FILE"]
        bridge.memories = old["memories"]
        bridge.shared_history = old["shared_history"]
        bridge.pending_actions = old["pending_actions"]
        bridge.latest_snapshot = old["latest_snapshot"]
        bridge.latest_heartbeat = old["latest_heartbeat"]
        bridge.latest_round = old["latest_round"]
        bridge.round_number = old["round_number"]
        bridge.round_running = old["round_running"]
        bridge.last_error = old["last_error"]
        bridge.ollama_chat = old["ollama_chat"]
        bridge.CONFIG["actions_enabled"] = old["actions_enabled"]


    def test_gemma_request_retries_without_json_format_after_http_400(self):
        calls = []

        class FakeResponse:
            def __enter__(self): return self
            def __exit__(self, *args): return False
            def read(self):
                content = json.dumps({"comment": "Ход", "goal": "Цель", "reason": "Причина", "proposed_actions": []}, ensure_ascii=False)
                return json.dumps({"message": {"content": content}}, ensure_ascii=False).encode("utf-8")

        def fake_urlopen(request, timeout=0):
            payload = json.loads(request.data.decode("utf-8"))
            calls.append(payload)
            if "format" in payload:
                raise HTTPError(request.full_url, 400, "Bad Request", {}, io.BytesIO(b'{"error":"format not supported"}'))
            return FakeResponse()

        snapshot = {
            "aliveUnits": 2, "unitsTotalEntries": 2, "kingdomsCount": 0, "citiesCount": 0,
            "mapWidth": 64, "mapHeight": 64, "actorIds": ["human"], "tileIds": ["sand"], "powerIds": [],
        }
        with patch.object(bridge.urllib.request, "urlopen", side_effect=fake_urlopen):
            answer = bridge.ollama_chat(
                {"name": "Нокс", "model": "gemma4:e2b", "personality": "Тест"},
                "", snapshot, [], []
            )
        self.assertEqual(len(calls), 2)
        self.assertIn("format", calls[0])
        self.assertNotIn("format", calls[1])
        self.assertNotIn("think", calls[0])
        self.assertEqual(answer["comment"], "Ход")
        self.assertEqual(answer["request_fallback"], "without_format")

    def test_ollama_http_error_preserves_server_message(self):
        def fake_urlopen(request, timeout=0):
            raise HTTPError(request.full_url, 400, "Bad Request", {}, io.BytesIO(b'{"error":"model requires newer Ollama"}'))

        snapshot = {"mapWidth": 16, "mapHeight": 16, "actorIds": [], "tileIds": [], "powerIds": []}
        with patch.object(bridge.urllib.request, "urlopen", side_effect=fake_urlopen):
            with self.assertRaises(RuntimeError) as caught:
                bridge.ollama_chat(
                    {"name": "Нокс", "model": "gemma4:e2b", "personality": "Тест"},
                    "", snapshot, [], []
                )
        self.assertIn("model requires newer Ollama", str(caught.exception))

    def test_action_lease_waits_for_ack_and_retries_same_id(self):
        old_pending = bridge.pending_actions
        old_inflight = bridge.inflight_actions
        try:
            bridge.pending_actions = deque([{"id": "action-1", "type": "spawn_actor", "god": "auron"}])
            bridge.inflight_actions = {}
            first = bridge.lease_next_action()
            self.assertEqual(first["id"], "action-1")
            self.assertEqual(len(bridge.pending_actions), 0)
            self.assertEqual(len(bridge.inflight_actions), 1)
            self.assertIsNone(bridge.lease_next_action())
            bridge.inflight_actions["action-1"]["last_sent"] = time.time() - 20
            retry = bridge.lease_next_action()
            self.assertEqual(retry["id"], "action-1")
            self.assertEqual(bridge.inflight_actions["action-1"]["attempts"], 2)
        finally:
            bridge.pending_actions = old_pending
            bridge.inflight_actions = old_inflight

    def test_action_result_acknowledges_inflight_action(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), bridge.Handler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        base = "http://127.0.0.1:" + str(server.server_address[1])
        old_pending, old_inflight, old_results = bridge.pending_actions, bridge.inflight_actions, bridge.recent_action_results
        try:
            bridge.pending_actions = deque([{"id": "ack-1", "god": "auron", "type": "spawn_actor"}])
            bridge.inflight_actions = {}
            bridge.recent_action_results = deque(maxlen=50)
            with bridge.LOCK:
                bridge.latest_snapshot = {
                    "worldSnapshotAvailable": True,
                    "sampledAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
                }
                bridge.latest_heartbeat = time.time()
            with urlopen(base + "/api/mod/next-actions", timeout=3) as response:
                envelope = json.loads(response.read().decode("utf-8"))
            self.assertEqual(envelope["actions"][0]["id"], "ack-1")
            self.assertEqual(len(bridge.inflight_actions), 1)
            result_payload = json.dumps({"id": "ack-1", "god": "auron", "type": "spawn_actor", "ok": True, "message": "test"}).encode("utf-8")
            request = Request(base + "/api/mod/action-result", data=result_payload,
                              headers={"Content-Type": "application/json"}, method="POST")
            with urlopen(request, timeout=3) as response:
                self.assertEqual(response.status, 200)
            self.assertEqual(len(bridge.inflight_actions), 0)
            self.assertEqual(bridge.recent_action_results[-1]["id"], "ack-1")
        finally:
            bridge.pending_actions = old_pending
            bridge.inflight_actions = old_inflight
            bridge.recent_action_results = old_results
            server.shutdown()
            server.server_close()
            thread.join(timeout=2)

    def test_http_health_status_and_heartbeat(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), bridge.Handler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        base = "http://127.0.0.1:" + str(server.server_address[1])
        try:
            with urlopen(base + "/api/health", timeout=3) as response:
                health = json.loads(response.read().decode("utf-8"))
            self.assertTrue(health["ok"])
            self.assertEqual(health["version"], "1.0.2")
            snapshot = {"worldSnapshotAvailable": True, "sampledAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"), "aliveUnits": 4}
            payload = json.dumps({"worldSnapshot": snapshot}).encode("utf-8")
            request = Request(base + "/api/mod/heartbeat", data=payload, headers={"Content-Type": "application/json"}, method="POST")
            with urlopen(request, timeout=3) as response:
                ack = json.loads(response.read().decode("utf-8"))
            self.assertTrue(ack["snapshotAvailable"])
            with urlopen(base + "/api/status", timeout=3) as response:
                status = json.loads(response.read().decode("utf-8"))
            self.assertTrue(status["connected"])
            self.assertTrue(status["snapshot_fresh"])
        finally:
            server.shutdown()
            server.server_close()
            thread.join(timeout=2)


if __name__ == "__main__":
    unittest.main(verbosity=2)
