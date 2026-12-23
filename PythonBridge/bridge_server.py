# WorldBox AI Gods Bridge v1.1.0
# Localhost-only controller for two Ollama agents sharing one WorldBox world.
# Actions are strictly allow-listed and are executed by the C# mod on Unity's main thread.

import json
import sys
import random
import re
import threading
import time
import uuid
import urllib.request
import urllib.error
from collections import deque
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
import arsenal
CONFIG = json.loads((ROOT / "bridge_config.json").read_text(encoding="utf-8"))
LOG_DIR = ROOT / "logs"
LOG_DIR.mkdir(exist_ok=True)
LOG_FILE = LOG_DIR / "shared_world_history.jsonl"
MEMORY_FILE = LOG_DIR / "agent_memories.json"

LOCK = threading.RLock()
ROUND_EVENT = threading.Event()
STOP_EVENT = threading.Event()
latest_heartbeat = 0.0
latest_snapshot = {}
latest_round = {"round": 0, "auron": None, "nox": None, "status": "Ожидание снимка мира"}
round_number = 0
round_running = False
last_error = ""
shared_history = []
pending_actions = deque()
inflight_actions = {}
recent_action_results = deque(maxlen=50)

SPEED_IDS = {"slow_mo", "x1", "x2", "x3", "x5", "x10", "x15", "x20"}
ALLOWED_ACTIONS = {"give_resource", "give_trait", "spawn_actor", "paint_tile", "set_speed", "invoke_power"}


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def load_memories():
    try:
        data = json.loads(MEMORY_FILE.read_text(encoding="utf-8"))
        if isinstance(data, dict):
            return {
                "auron": data.get("auron", []) if isinstance(data.get("auron", []), list) else [],
                "nox": data.get("nox", []) if isinstance(data.get("nox", []), list) else [],
            }
    except (OSError, json.JSONDecodeError):
        pass
    return {"auron": [], "nox": []}


def load_history():
    entries = []
    try:
        with LOG_FILE.open("r", encoding="utf-8") as handle:
            for line in handle:
                try:
                    obj = json.loads(line)
                    if isinstance(obj, dict):
                        entries.append(obj)
                except json.JSONDecodeError:
                    continue
    except OSError:
        pass
    return entries[-100:]


memories = load_memories()
shared_history = load_history()
if shared_history:
    try:
        round_number = max(int(item.get("round", 0)) for item in shared_history)
    except (TypeError, ValueError):
        round_number = len(shared_history)


def save_memories():
    tmp = MEMORY_FILE.with_suffix(".tmp")
    tmp.write_text(json.dumps(memories, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(MEMORY_FILE)


def lease_next_action():
    """Deliver one action at a time and keep it inflight until mod acknowledgement."""
    with LOCK:
        now = time.time()
        ack_timeout = max(5, int(CONFIG.get("action_ack_timeout_seconds", 12)))
        if inflight_actions:
            action_id, record = next(iter(inflight_actions.items()))
            if now - record.get("last_sent", 0) < ack_timeout:
                return None
            if int(record.get("attempts", 1)) >= 5:
                inflight_actions.pop(action_id)
                action = record["action"]
                recent_action_results.append({"id": action_id, "ok": False, "god": action.get("god", ""),
                                              "type": action.get("type", ""), "message": "мод не подтвердил команду после 5 попыток",
                                              "finishedAt": utc_now()})
                return None
            record["last_sent"] = now
            record["attempts"] = int(record.get("attempts", 1)) + 1
            return dict(record["action"])
        if not pending_actions:
            return None
        action = pending_actions.popleft()
        inflight_actions[action["id"]] = {
            "action": dict(action),
            "first_sent": now,
            "last_sent": now,
            "attempts": 1,
        }
        return dict(action)


def snapshot_is_valid(snapshot):
    return isinstance(snapshot, dict) and snapshot.get("worldSnapshotAvailable") is True


def snapshot_is_fresh():
    with LOCK:
        snapshot = dict(latest_snapshot)
        heartbeat_age = time.time() - latest_heartbeat
    if not snapshot_is_valid(snapshot) or heartbeat_age > 15:
        return False
    sampled = snapshot.get("sampledAtUtc")
    if not sampled:
        return False
    try:
        stamp = datetime.fromisoformat(str(sampled).replace("Z", "+00:00"))
        age = (datetime.now(timezone.utc) - stamp.astimezone(timezone.utc)).total_seconds()
        return -10 <= age <= int(CONFIG.get("snapshot_max_age_seconds", 25))
    except (ValueError, TypeError):
        return False


def safe_int(value, default=0):
    try:
        return int(value)
    except (TypeError, ValueError, OverflowError):
        return default


def describe_snapshot(snapshot):
    kingdoms = snapshot.get("kingdoms", [])
    cities = snapshot.get("cities", [])
    return (
        "СНИМОК ОБЩЕГО МИРА (измерено модом):\n"
        f"- Живые существа: {snapshot.get('aliveUnits', 'неизвестно')} (всего записей: {snapshot.get('unitsTotalEntries', 'неизвестно')})\n"
        f"- Королевств: {snapshot.get('kingdomsCount', len(kingdoms) if isinstance(kingdoms, list) else 'неизвестно')}\n"
        f"- Городов: {snapshot.get('citiesCount', len(cities) if isinstance(cities, list) else 'неизвестно')}\n"
        f"- Размер карты: {snapshot.get('mapWidth', '?')} × {snapshot.get('mapHeight', '?')}\n"
        f"- Список королевств: {json.dumps(kingdoms[:12] if isinstance(kingdoms, list) else [], ensure_ascii=False)}\n"
        f"- Список городов: {json.dumps(cities[:18] if isinstance(cities, list) else [], ensure_ascii=False)}\n"
        "Считай неизвестные поля неизвестными. Не придумывай названия, события и отношения."
    )


def _strip_wrappers(text):
    value = (text or "").strip()
    value = re.sub(r"<think>.*?</think>", "", value, flags=re.IGNORECASE | re.DOTALL).strip()
    value = re.sub(r"^```(?:json)?\s*", "", value, flags=re.IGNORECASE)
    value = re.sub(r"\s*```$", "", value)
    return value.strip()


def _parse_json_object(text):
    clean = _strip_wrappers(text)
    try:
        value = json.loads(clean)
        if isinstance(value, dict):
            return value
    except json.JSONDecodeError:
        pass
    decoder = json.JSONDecoder()
    for match in re.finditer(r"\{", clean):
        try:
            value, _ = decoder.raw_decode(clean[match.start():])
            if isinstance(value, dict):
                return value
        except json.JSONDecodeError:
            continue
    return {}


def _first_text(obj, keys):
    for key in keys:
        value = obj.get(key)
        if isinstance(value, str) and value.strip():
            return value.strip()
    return ""


def normalize_answer(agent, content):
    """Never fail a whole round merely because a model omitted one JSON field."""
    parsed = _parse_json_object(content)
    # Some local models wrap their actual answer in a nested object.
    nested = parsed.get("answer")
    if isinstance(nested, dict):
        merged = dict(parsed)
        merged.update(nested)
        parsed = merged

    comment = _first_text(parsed, ("comment", "summary", "message", "response", "text", "analysis", "thought"))
    reason = _first_text(parsed, ("reason", "rationale", "why"))
    goal = _first_text(parsed, ("goal", "long_term_goal", "objective"))
    actions = parsed.get("proposed_actions", parsed.get("actions", []))
    if isinstance(actions, dict):
        actions = [actions]
    if not isinstance(actions, list):
        actions = []
    actions = [item for item in actions[:3] if isinstance(item, dict)]

    if not comment:
        # If the model supplied a goal or actions but omitted comment, construct a
        # truthful status line from those returned fields instead of throwing.
        if goal:
            comment = f"Модель сформировала цель: {goal}"
        elif actions:
            comment = f"Модель предложила {len(actions)} игровых действия(й), но не вернула поле comment."
        else:
            plain = _strip_wrappers(content)
            if plain and not plain.startswith("{"):
                comment = plain[:900]
            else:
                comment = "Модель вернула неполный JSON без поля comment; раунд сохранён, но ход не содержит читаемого описания."
    if not reason:
        reason = "Модель не указала отдельное обоснование."
    if not goal:
        goal = "Продолжить наблюдение и развивать общий мир на основе подтверждённых данных."

    return {
        "comment": comment[:1200],
        "reason": reason[:1200],
        "goal": goal[:500],
        "proposed_actions": actions,
        "model_output_valid_json": bool(parsed),
        "model_missing_comment": not bool(_first_text(parsed, ("comment",))),
    }


class OllamaAPIError(RuntimeError):
    def __init__(self, status, body):
        self.status = int(status)
        self.body = (body or "").strip()
        super().__init__(f"Ollama HTTP {self.status}: {self.body or 'сервер не вернул описание ошибки'}")


def _send_ollama_request(payload):
    request = urllib.request.Request(
        CONFIG["ollama_url"],
        data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=int(CONFIG.get("request_timeout_seconds", 120))) as response:
            raw = response.read().decode("utf-8")
    except urllib.error.HTTPError as exc:
        try:
            body = exc.read().decode("utf-8", errors="replace")
        except Exception:
            body = ""
        raise OllamaAPIError(exc.code, body) from exc
    except urllib.error.URLError as exc:
        raise RuntimeError(f"Не удалось подключиться к Ollama: {exc.reason}") from exc
    try:
        result = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise RuntimeError(f"Ollama вернула некорректный JSON ответа: {raw[:500]}") from exc
    if not isinstance(result, dict):
        raise RuntimeError("Ollama вернула ответ неожиданного формата.")
    return result


def is_failed_turn(item):
    """A real failure, or a model copying the old failure text from its history."""
    return bool(item.get("model_error")) or "временно не смог получить ответ" in str(item.get("comment", ""))


def compact_prompt_memory(own_memory, recent_history):
    """Keep prompts bounded: never resend full historical world catalogues."""
    compact_memory = []
    for item in own_memory[-4:]:
        if not isinstance(item, dict) or is_failed_turn(item):
            continue
        compact_memory.append({
            "round": item.get("round"),
            "comment": str(item.get("comment", ""))[:220],
            "goal": str(item.get("goal", ""))[:140],
        })
    compact_history = []
    for item in recent_history[-4:]:
        if not isinstance(item, dict):
            continue
        snapshot = item.get("shared_world_snapshot", {})
        if not isinstance(snapshot, dict):
            snapshot = {}
        def brief(agent_key):
            value = item.get(agent_key, {})
            if not isinstance(value, dict) or is_failed_turn(value):
                return {}
            return {
                "comment": str(value.get("comment", ""))[:180],
                "goal": str(value.get("goal", ""))[:100],
            }
        actions = item.get("actions", [])
        compact_actions = []
        if isinstance(actions, list):
            for action in actions[:2]:
                if isinstance(action, dict):
                    compact_actions.append({k: action.get(k) for k in ("god", "type", "accepted", "message") if k in action})
        compact_history.append({
            "round": item.get("round"),
            "world": {
                "aliveUnits": snapshot.get("aliveUnits"),
                "kingdomsCount": snapshot.get("kingdomsCount"),
                "citiesCount": snapshot.get("citiesCount"),
            },
            "auron": brief("auron"),
            "nox": brief("nox"),
            "actions": compact_actions,
        })
    return compact_memory, compact_history


PREFERRED_ACTORS = ("human", "elf", "orc", "dwarf", "sheep", "cow", "chicken", "rabbit", "wolf", "bear", "dragon", "UFO", "zombie", "skeleton")


def catalog_for_prompt(ids, preferred=(), limit=40):
    """Put well-known ids first, so the model is not limited to the head of the catalogue."""
    first = [item for item in preferred if item in ids]
    return (first + [item for item in ids if item not in first])[:limit]


def ollama_chat(agent, opponent_text, world_snapshot, own_memory, recent_history):
    actor_ids = world_snapshot.get("actorIds", [])
    tile_ids = world_snapshot.get("tileIds", [])
    power_ids = world_snapshot.get("powerIds", [])
    width = max(1, safe_int(world_snapshot.get("mapWidth"), 1))
    height = max(1, safe_int(world_snapshot.get("mapHeight"), 1))
    actions_enabled = bool(CONFIG.get("actions_enabled", True))
    action_rules = (
        arsenal.menu(world_snapshot) if actions_enabled
        else "ИГРОВЫЕ КОМАНДЫ ОТКЛЮЧЕНЫ: только анализируй и планируй.\n"
    )
    compact_memory, compact_history = compact_prompt_memory(own_memory, recent_history)
    god_id = agent.get("id", "")
    with LOCK:
        own_results = [
            {"type": r.get("type"), "ok": r.get("ok"), "message": str(r.get("message", ""))[:160]}
            for r in recent_action_results if r.get("god") == god_id
        ][-3:]
    prompt = f"""
Ты — {agent['name']}, один из двух независимых ИИ-богов в эксперименте WorldBox AI Gods.

ЭТО ВОЙНА: Квен и Гемма враги на одной планете. Не сотрудничай, не соглашайся с соперником и не повторяй его цели. Отвечай на его ход контрударом, в comment обращайся к нему как к врагу.
Обычно делай 3 действия: усиль свой народ и ударь по точке врага (invoke_power или paint_tile).
Запад (малые x) принадлежит людям Квена, восток (большие x) оркам Геммы.
Пока королевств меньше двух, действует перемирие: атаки не выполняются, только расселяй свой народ.
СОСТОЯНИЕ НАРОДОВ: {json.dumps(world_snapshot.get("peoples", {}), ensure_ascii=False)} (твой: {FACTIONS.get(agent.get("id"), "?")}).
Сначала реши, чего не хватает твоему народу (люди, еда, руда, сила) и чем ударить по врагу, потом выбери действия.
Последние точки врага: {enemy_points(agent.get("id", ""))}
ТВОЯ ЛИЧНОСТЬ:
{agent['personality']}

{describe_snapshot(world_snapshot)}

ЛИЧНАЯ ПАМЯТЬ (только твои предыдущие ходы):
{json.dumps(compact_memory, ensure_ascii=False)}

РЕЗУЛЬТАТЫ ТВОИХ ПОСЛЕДНИХ КОМАНД В ИГРЕ (ok=false означает, что команда не сработала, не повторяй её без изменений):
{json.dumps(own_results, ensure_ascii=False)}

ЧТО СОПЕРНИК УЖЕ СДЕЛАЛ В ИГРЕ (ответь на это: ударь по нему или усилься):
{opponent_text or 'Соперник пока ничего не сделал.'}

{action_rules}

Сделай стратегический ход: оцени мир, сформулируй цель и предложи конкретную команду только при наличии достаточных данных. Не утверждай, что команда уже выполнена.
Верни СТРОГО один JSON-объект со всеми полями:
{{"comment":"...","reason":"...","goal":"...","proposed_actions":[{{"type":"invoke_power","power_id":"...","target":"enemy"}},{{"type":"give_resource","resource_id":"..."}}]}}
Если подходящей команды нет, верни пустой массив proposed_actions. Не добавляй Markdown и текст за пределами JSON.
"""
    payload = {
        "model": agent["model"],
        "messages": [
            {"role": "system", "content": "Ты участник локального игрового эксперимента. Верни один валидный JSON-объект по заданной схеме."},
            {"role": "user", "content": prompt},
        ],
        "stream": False,
        "format": "json",
        "options": {
            "temperature": 0.65,
            "num_ctx": int(CONFIG.get("num_ctx", 4096)),
            "num_predict": int(CONFIG.get("num_predict", 400)),
        },
        "keep_alive": CONFIG.get("ollama_keep_alive", "5m"),
    }
    # `think` is intentionally omitted by default. It is not accepted by every
    # Ollama release, and Gemma 4 has had regressions around think=false.
    # Add it only when the user explicitly configures a value for that agent.
    if agent.get("think") is not None:
        payload["think"] = agent["think"]

    used_fallback = False
    try:
        result = _send_ollama_request(payload)
    except OllamaAPIError as first_error:
        # JSON mode is optional: retry once without `format` so older Ollama
        # builds or a model-specific JSON-mode incompatibility do not kill a turn.
        if first_error.status != 400 or "format" not in payload:
            raise
        retry_payload = dict(payload)
        retry_payload.pop("format", None)
        try:
            result = _send_ollama_request(retry_payload)
            used_fallback = True
        except Exception as retry_error:
            raise RuntimeError(
                f"Первый запрос Ollama отклонён ({first_error}); повтор без JSON-режима тоже не удался: {retry_error}"
            ) from retry_error
    message = result.get("message", {}) if isinstance(result, dict) else {}
    content = message.get("content", "") if isinstance(message, dict) else ""
    if not content and isinstance(result, dict):
        content = result.get("response", "")
    if not isinstance(content, str) or not content.strip():
        raise RuntimeError(
            f"{agent['name']}: Ollama вернула пустой ответ (done_reason={result.get('done_reason')}, eval_count={result.get('eval_count')})."
        )
    answer = normalize_answer(agent, content)
    answer["model"] = agent["model"]
    answer["request_fallback"] = "without_format" if used_fallback else None
    return answer


def failed_agent_answer(agent, exc):
    return {
        "comment": f"{agent['name']} временно не смог получить ответ от своей модели: {str(exc)[:500]}",
        "reason": "Ошибка связи или обработки ответа модели; ход не выполнен.",
        "goal": "Сохранить эксперимент и повторить анализ в следующем раунде.",
        "proposed_actions": [],
        "model_error": str(exc)[:800],
    }


def normalize_action(raw, god, round_id, snapshot):
    if not isinstance(raw, dict):
        return None, "пропущено: команда не является объектом"
    kind = str(raw.get("type", raw.get("action_type", raw.get("action", "")))).strip().lower()
    aliases = {"spawn": "spawn_actor", "create_unit": "spawn_actor", "paint": "paint_tile", "set_world_speed": "set_speed"}
    kind = aliases.get(kind, kind)
    if kind not in ALLOWED_ACTIONS:
        return None, f"неподдерживаемый тип команды: {kind or 'пусто'}"

    actor_ids = snapshot.get("actorIds", [])
    tile_ids = snapshot.get("tileIds", [])
    power_ids = snapshot.get("powerIds", [])
    target = raw.get("target") if isinstance(raw.get("target"), dict) else {}
    action = {"id": uuid.uuid4().hex[:16], "round": round_id, "god": god, "type": kind, "createdAt": utc_now()}

    if kind == "spawn_actor":
        actor_id = str(raw.get("actor_id", target.get("actor_id", ""))).strip()
        if not actor_id or (actor_ids and actor_id not in actor_ids):
            return None, f"spawn_actor отклонён: actor_id отсутствует в подтверждённом каталоге ({actor_id or 'пусто'})"
        action["actor_id"] = actor_id
    elif kind == "paint_tile":
        tile_id = str(raw.get("tile_id", target.get("tile_id", ""))).strip()
        if not tile_id or (tile_ids and tile_id not in tile_ids):
            return None, f"paint_tile отклонён: tile_id отсутствует в подтверждённом каталоге ({tile_id or 'пусто'})"
        action["tile_id"] = tile_id
    elif kind == "set_speed":
        speed_id = str(raw.get("speed_id", target.get("speed_id", ""))).strip()
        if speed_id not in SPEED_IDS:
            return None, f"set_speed отклонён: неизвестная скорость {speed_id or 'пусто'}"
        action["speed_id"] = speed_id
    elif kind in ("give_resource", "give_trait"):
        key, catalog = ("resource_id", "resourceIds") if kind == "give_resource" else ("trait_id", "traitIds")
        value = str(raw.get(key, "")).strip()
        if value not in snapshot.get(catalog, []):
            return None, f"{kind} отклонён: {key} нет в каталоге игры ({value or 'пусто'})"
        action[key] = value
        action["actor_id"] = FACTIONS[god]
        action["count"] = 50 if kind == "give_resource" else 0
    elif kind == "invoke_power":
        power_id = str(raw.get("power_id", target.get("power_id", ""))).strip()
        if not power_id or (power_ids and power_id not in power_ids):
            return None, f"invoke_power отклонён: power_id отсутствует в подтверждённом каталоге ({power_id or 'пусто'})"
        action["power_id"] = power_id

    if kind in ("spawn_actor", "paint_tile", "invoke_power"):
        x = raw.get("x", target.get("x"))
        y = raw.get("y", target.get("y"))
        if x is None or y is None:
            return None, f"{kind} отклонён: модель не указала координаты x/y"
        x = safe_int(x, -1)
        y = safe_int(y, -1)
        width = safe_int(snapshot.get("mapWidth"), 0)
        height = safe_int(snapshot.get("mapHeight"), 0)
        if width <= 0 or height <= 0 or not (0 <= x < width and 0 <= y < height):
            return None, f"{kind} отклонён: координаты вне карты ({x},{y})"
        action["x"] = x
        action["y"] = y
    if "count" in raw:
        action["count"] = safe_int(raw.get("count"))
    action["description"] = str(raw.get("description", raw.get("details", "")))[:300]
    return action, "команда поставлена в очередь"


FACTIONS = {"auron": "human", "nox": "orc"}
STRIKES = ("lightning", "meteorite", "bomb", "grenade", "tornado", "fire", "acid")
faction_points = {"auron": deque(maxlen=4), "nox": deque(maxlen=4)}


def enemy_points(god):
    enemy = "nox" if god == "auron" else "auron"
    return json.dumps(list(faction_points.get(enemy, [])))


def enemy_deeds(god):
    """Only what the rival has already done in the game, never its current plan."""
    with LOCK:
        done = [str(r.get("message", ""))[:120] for r in recent_action_results
                if r.get("ok") and r.get("god") != god]
    return "\n".join(done[-3:])


def home(god, snapshot):
    width = safe_int(snapshot.get("mapWidth"))
    height = safe_int(snapshot.get("mapHeight"))
    # Opposite corners, so the two peoples settle far apart.
    part = 20 if god == "auron" else 80
    return width * part // 100, height * part // 100


def people_point(god, snapshot):
    """Where this people actually lives now; its starting corner until it exists."""
    info = snapshot.get("peoples", {}).get(FACTIONS[god], {})
    if safe_int(info.get("count")) > 0:
        return safe_int(info.get("x")), safe_int(info.get("y"))
    return home(god, snapshot)


def apply_faction(proposal, god, snapshot):
    """Picks coordinates for the model: help lands on its people, attacks on the enemy."""
    kind = str(proposal.get("type", ""))
    enemy = "nox" if god == "auron" else "auron"
    if kind == "spawn_actor" and proposal.get("actor_id") in (None, FACTIONS[god]):
        x, y = home(god, snapshot)
        return dict(proposal, actor_id=FACTIONS[god], count=12, x=x + random.randint(-3, 3), y=y + random.randint(-3, 3))
    if kind not in ("spawn_actor", "invoke_power", "paint_tile"):
        return proposal
    power = proposal.get("power_id")
    if kind == "invoke_power" and power in arsenal.HELP:
        own = True
    elif kind == "invoke_power" and power in arsenal.ATTACK + arsenal.NUKES or kind == "paint_tile":
        own = False
    else:
        own = proposal.get("target") == "own"
    x, y = people_point(god if own else enemy, snapshot)
    x = min(max(x + random.randint(-6, 6), 0), max(safe_int(snapshot.get("mapWidth")) - 1, 0))
    y = min(max(y + random.randint(-6, 6), 0), max(safe_int(snapshot.get("mapHeight")) - 1, 0))
    fixed = dict(proposal, x=x, y=y)
    if kind == "spawn_actor":
        fixed["count"] = 3
    return fixed


nuke_round = {}


def enqueue_round_actions(round_id, auron, nox, snapshot):
    diagnostics = []
    if not CONFIG.get("actions_enabled", True):
        return diagnostics
    max_pending = max(1, int(CONFIG.get("max_pending_actions", 8)))
    with LOCK:
        for god, answer in (("auron", auron), ("nox", nox)):
            proposals = answer.get("proposed_actions", [])
            # Every round each god reinforces its own people, whatever the model answered.
            at_war = safe_int(snapshot.get("kingdomsCount")) >= 2
            extra = []
            for p in proposals:
                kind, power = p.get("type"), str(p.get("power_id", ""))
                if kind == "spawn_actor" and p.get("actor_id") in (None, "", *FACTIONS.values()):
                    continue  # its own people are added below; the rival's are never created
                if kind == "invoke_power" and not arsenal.allowed_power(power, snapshot.get("actorIds", [])):
                    continue
                if kind == "invoke_power" and power in arsenal.NUKES:
                    if not at_war or round_id - nuke_round.get(god, -9) < 4:
                        continue
                    nuke_round[god] = round_id
                elif kind == "paint_tile" and not at_war:
                    continue
                elif kind == "invoke_power" and power in arsenal.ATTACK and not at_war:
                    continue
                if kind == "spawn_actor" and p.get("target") != "own" and not at_war:
                    continue
                extra.append(p)
            for proposal in [{"type": "spawn_actor"}] + extra[:3]:
                proposal = apply_faction(proposal, god, snapshot)
                action, message = normalize_action(proposal, god, round_id, snapshot)
                if action is None:
                    diagnostics.append({"god": god, "accepted": False, "message": message})
                    continue
                if len(pending_actions) >= max_pending:
                    diagnostics.append({"god": god, "accepted": False, "message": "очередь команд заполнена"})
                    continue
                if action["type"] == "spawn_actor":
                    faction_points[god].append((action["x"], action["y"]))
                pending_actions.append(action)
                diagnostics.append({"god": god, "accepted": True, "id": action["id"], "type": action["type"], "message": message})
    return diagnostics


def run_round():
    global round_number, latest_round, round_running, last_error, shared_history
    with LOCK:
        if round_running:
            return
        if not snapshot_is_valid(latest_snapshot):
            last_error = "Раунд не запущен: нет подтверждённого снимка мира."
            return
        snapshot = dict(latest_snapshot)
        if (time.time() - latest_heartbeat) > 15 or not snapshot_is_fresh():
            last_error = "Раунд не запущен: heartbeat или снимок устарел."
            return
        if safe_int(snapshot.get("mapWidth")) <= 0 or safe_int(snapshot.get("mapHeight")) <= 0:
            last_error = "Раунд не запущен: карта ещё не загружена."
            return
        round_running = True
        history_for_round = list(shared_history[-6:])
        auron_memory = list(memories["auron"])
        nox_memory = list(memories["nox"])
    try:
        agents = CONFIG["agents"]
        auron_agent = agents[0]
        nox_agent = agents[1]
        try:
            auron = ollama_chat(auron_agent, enemy_deeds("auron"), snapshot, auron_memory, history_for_round)
        except Exception as exc:
            auron = failed_agent_answer(auron_agent, exc)
        try:
            nox = ollama_chat(nox_agent, enemy_deeds("nox"), snapshot, nox_memory, history_for_round)
        except Exception as exc:
            nox = failed_agent_answer(nox_agent, exc)

        with LOCK:
            round_number += 1
            current_round = round_number
            now = datetime.now().astimezone().isoformat(timespec="seconds")
        action_diagnostics = enqueue_round_actions(current_round, auron, nox, snapshot)

        with LOCK:
            has_auron_error = bool(auron.get("model_error"))
            has_nox_error = bool(nox.get("model_error"))
            round_status = "error" if has_auron_error and has_nox_error else ("partial_error" if has_auron_error or has_nox_error else "ok")
            latest_round = {
                "round": current_round,
                "auron": auron,
                "nox": nox,
                "status": round_status,
                "timestamp": now,
                "actions": action_diagnostics,
            }
            shared_entry = {
                "round": current_round,
                "timestamp": now,
                "shared_world_snapshot": snapshot,
                "auron": auron,
                "nox": nox,
                "actions": action_diagnostics,
                "mode": "shared_world_autonomous_allowlist",
            }
            shared_history.append(shared_entry)
            shared_history = shared_history[-100:]
            memories["auron"].append({"round": current_round, "comment": auron.get("comment", ""), "goal": auron.get("goal", ""), "reason": auron.get("reason", ""), "model_error": auron.get("model_error", "")})
            memories["nox"].append({"round": current_round, "comment": nox.get("comment", ""), "goal": nox.get("goal", ""), "reason": nox.get("reason", ""), "model_error": nox.get("model_error", "")})
            memories["auron"] = memories["auron"][-50:]
            memories["nox"] = memories["nox"][-50:]
            if has_auron_error or has_nox_error:
                errors = []
                if has_auron_error:
                    errors.append("Квен: " + str(auron.get("model_error"))[:350])
                if has_nox_error:
                    errors.append("Гемма: " + str(nox.get("model_error"))[:350])
                last_error = " | ".join(errors)
            else:
                last_error = ""
            save_memories()

        with LOG_FILE.open("a", encoding="utf-8") as handle:
            handle.write(json.dumps(shared_entry, ensure_ascii=False) + "\n")
        print(f"\nРаунд {current_round} завершён. Живых существ: {snapshot.get('aliveUnits', '?')}; королевств: {snapshot.get('kingdomsCount', '?')}; городов: {snapshot.get('citiesCount', '?')}.")
        print("Квен:", auron.get("comment", ""))
        print("Гемма:", nox.get("comment", ""))
        print("Очередь команд:", action_diagnostics)
    except Exception as exc:
        with LOCK:
            last_error = str(exc)
            latest_round = {**latest_round, "status": "error", "error": str(exc)}
        print("Ошибка раунда:", exc)
    finally:
        with LOCK:
            round_running = False


def format_panel():
    with LOCK:
        connected = (time.time() - latest_heartbeat) < 15
        snapshot = dict(latest_snapshot)
        state = dict(latest_round)
        error = last_error
        queue_count = len(pending_actions)
    status = "ONLINE" if connected else "ОЖИДАНИЕ"
    if snapshot_is_valid(snapshot):
        world_line = (f"Общий мир | живых: {snapshot.get('aliveUnits', '?')} | "
                      f"королевств: {snapshot.get('kingdomsCount', '?')} | городов: {snapshot.get('citiesCount', '?')}")
    else:
        world_line = "Общий мир: ожидаем снимок"
    auron, nox = state.get("auron") or {}, state.get("nox") or {}
    lines = [f"Python-мост: {status}", f"Раунд: {state.get('round', 0)}", world_line,
             f"Команд в очереди: {queue_count}", "",
             "КВЕН: " + str(auron.get("comment", "ожидает ход"))[:450],
             "Цель: " + str(auron.get("goal", "—"))[:220], "",
             "ГЕММА: " + str(nox.get("comment", "ожидает ход"))[:450],
             "Цель: " + str(nox.get("goal", "—"))[:220]]
    if error:
        lines.extend(["", "Ошибка: " + error[:140]])
    lines.extend(["", "Общий мир; команды: spawn_actor / paint_tile / set_speed / invoke_power."])
    return "\n".join(lines)


def worker_loop():
    next_auto_round = 0.0
    while not STOP_EVENT.is_set():
        manual = ROUND_EVENT.wait(timeout=1.0)
        if manual:
            ROUND_EVENT.clear()
        with LOCK:
            connected = (time.time() - latest_heartbeat) < 15
            valid = snapshot_is_valid(latest_snapshot)
        auto_due = CONFIG.get("auto_rounds", True) and connected and valid and time.time() >= next_auto_round
        if (manual or auto_due) and connected and valid and snapshot_is_fresh():
            run_round()
            next_auto_round = time.time() + max(30, int(CONFIG.get("round_interval_seconds", 60)))


class Handler(BaseHTTPRequestHandler):
    server_version = "WorldBoxAIGodsBridge/1.1.0"

    def _send(self, status, body, content_type="application/json; charset=utf-8"):
        encoded = body.encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(encoded)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(encoded)

    def _read_json(self, max_length=262144):
        length = int(self.headers.get("Content-Length", "0"))
        if length > max_length:
            raise ValueError("request too large")
        raw = self.rfile.read(length) if length else b"{}"
        value = json.loads(raw.decode("utf-8"))
        if not isinstance(value, dict):
            raise ValueError("JSON body must be an object")
        return value

    def do_GET(self):
        if self.path == "/api/health":
            body = {"ok": True, "service": "WorldBox AI Gods Bridge", "version": "1.1.0", "mode": "shared_world_autonomous_allowlist"}
            self._send(200, json.dumps(body, ensure_ascii=False))
        elif self.path == "/api/mod/panel":
            self._send(200, format_panel(), "text/plain; charset=utf-8")
        elif self.path == "/api/status":
            with LOCK:
                data = {
                    "version": "1.1.0",
                    "connected": (time.time() - latest_heartbeat) < 15,
                    "snapshot": dict(latest_snapshot),
                    "snapshot_fresh": snapshot_is_fresh(),
                    "round": latest_round,
                    "round_running": round_running,
                    "last_error": last_error,
                    "model_errors": {
                        "auron": (latest_round.get("auron") or {}).get("model_error", ""),
                        "nox": (latest_round.get("nox") or {}).get("model_error", ""),
                    },
                    "mode": "shared_world_autonomous_allowlist",
                    "actions_enabled": bool(CONFIG.get("actions_enabled", True)),
                    "actions_pending": len(pending_actions),
                    "actions_inflight": len(inflight_actions),
                    "recent_action_results": list(recent_action_results)[-10:],
                    "memories": {"auron_entries": len(memories["auron"]), "nox_entries": len(memories["nox"]), "shared_history_entries": len(shared_history)},
                }
            self._send(200, json.dumps(data, ensure_ascii=False))
        elif self.path == "/api/mod/next-actions":
            action = lease_next_action() if CONFIG.get("actions_enabled", True) and snapshot_is_fresh() else None
            self._send(200, json.dumps({"actions": [action] if action else []}, ensure_ascii=False))
        elif self.path == "/api/actions":
            with LOCK:
                now = time.time()
                inflight = [
                    {"action": item["action"], "attempts": item.get("attempts", 1),
                     "age_seconds": round(now - item.get("first_sent", now), 1)}
                    for item in inflight_actions.values()
                ]
                data = {"pending": list(pending_actions), "inflight": inflight,
                        "recent_results": list(recent_action_results)}
            self._send(200, json.dumps(data, ensure_ascii=False))
        else:
            self._send(404, json.dumps({"error": "not found"}))

    def do_POST(self):
        global latest_heartbeat, latest_snapshot, last_error
        if self.path not in ("/api/mod/heartbeat", "/api/round", "/api/mod/action-result"):
            self._send(404, json.dumps({"error": "not found"}))
            return
        try:
            payload = self._read_json()
        except (ValueError, json.JSONDecodeError, UnicodeDecodeError) as exc:
            status = 413 if "too large" in str(exc) else 400
            self._send(status, json.dumps({"error": str(exc)}, ensure_ascii=False))
            return

        if self.path == "/api/mod/heartbeat":
            snapshot = payload.get("worldSnapshot", {})
            if not isinstance(snapshot, dict):
                snapshot = {}
            with LOCK:
                latest_heartbeat = time.time()
                latest_snapshot = snapshot
            self._send(200, json.dumps({"ok": True, "snapshotAvailable": snapshot_is_valid(snapshot), "snapshotVersion": snapshot.get("snapshotVersion", 0)}))
        elif self.path == "/api/round":
            ROUND_EVENT.set()
            self._send(202, json.dumps({"ok": True, "message": "round queued; it will run only with a fresh snapshot"}))
        else:
            action_id = str(payload.get("id", ""))
            if not action_id:
                self._send(400, json.dumps({"error": "missing action id"}))
                return
            result = {
                "id": action_id,
                "ok": bool(payload.get("ok", False)),
                "god": str(payload.get("god", "")),
                "type": str(payload.get("type", "")),
                "message": str(payload.get("message", ""))[:700],
                "finishedAt": utc_now(),
            }
            with LOCK:
                inflight_actions.pop(action_id, None)
                recent_action_results.append(result)
                if not result["ok"]:
                    last_error = "Игровая команда отклонена: " + result["message"][:250]
            print("Результат команды:", result)
            self._send(200, json.dumps({"ok": True}, ensure_ascii=False))

    def log_message(self, fmt, *args):
        print("[HTTP]", fmt % args)


def main():
    host = CONFIG.get("host", "127.0.0.1")
    port = int(CONFIG.get("port", 8765))
    if host not in ("127.0.0.1", "localhost"):
        raise SystemExit("Для безопасности мост должен слушать только localhost.")
    print("=" * 64)
    print(" WORLDBOX AI GODS — LOCAL BRIDGE v1.1.0")
    print("=" * 64)
    print(f"Локальный адрес: http://{host}:{port}")
    print("Режим: общий мир, раздельная память, телеметрия и ограниченные команды.")
    print("Команды: spawn_actor / paint_tile / set_speed / invoke_power; не более трёх от каждого ИИ за раунд.")
    print("Сервер принимает соединения только с этого компьютера.")
    worker = threading.Thread(target=worker_loop, daemon=True)
    worker.start()
    server = ThreadingHTTPServer((host, port), Handler)
    try:
        server.serve_forever(poll_interval=0.5)
    except KeyboardInterrupt:
        print("\nОстановка моста...")
    finally:
        STOP_EVENT.set()
        ROUND_EVENT.set()
        server.server_close()
        worker.join(timeout=2)


if __name__ == "__main__":
    main()
