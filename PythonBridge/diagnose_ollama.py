# -*- coding: utf-8 -*-
"""Проверяет локальный Ollama и каждую модель из bridge_config.json."""
import json
from pathlib import Path
from urllib.request import Request, urlopen
from urllib.error import HTTPError, URLError

ROOT = Path(__file__).resolve().parent
CONFIG = json.loads((ROOT / "bridge_config.json").read_text(encoding="utf-8"))
BASE = CONFIG.get("ollama_url", "http://127.0.0.1:11434/api/chat").rsplit("/api/", 1)[0]


def get_json(url):
    with urlopen(url, timeout=8) as response:
        return json.loads(response.read().decode("utf-8"))


def post_json(url, payload):
    request = Request(url, data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                      headers={"Content-Type": "application/json"}, method="POST")
    with urlopen(request, timeout=int(CONFIG.get("request_timeout_seconds", 120))) as response:
        return json.loads(response.read().decode("utf-8"))


print("=== Ollama: локальная диагностика ===")
try:
    print("Версия:", get_json(BASE + "/api/version"))
except Exception as exc:
    print("Не удалось получить версию:", exc)

try:
    tags = get_json(BASE + "/api/tags")
    installed = {item.get("name") for item in tags.get("models", [])}
    print("Установленные модели:", ", ".join(sorted(x for x in installed if x)) or "список пуст")
except Exception as exc:
    installed = set()
    print("Не удалось прочитать список моделей:", exc)

for agent in CONFIG.get("agents", []):
    model = agent.get("model", "")
    print(f"\n--- Проверка {agent.get('name', model)} / {model} ---")
    if model not in installed and model + ":latest" not in installed:
        print("ПРЕДУПРЕЖДЕНИЕ: точное имя модели не найдено в /api/tags.")
    payload = {
        "model": model,
        "messages": [{"role": "user", "content": 'Ответь только JSON: {"comment":"Связь работает"}'}],
        "stream": False,
        "options": {"temperature": 0.1, "num_predict": 100},
    }
    if agent.get("think") is not None:
        payload["think"] = agent["think"]
    try:
        result = post_json(BASE + "/api/chat", payload)
        message = result.get("message", {}) if isinstance(result, dict) else {}
        print("УСПЕХ. Ответ модели:", (message.get("content") or "")[:400])
        if not message.get("content"):
            print("ВНИМАНИЕ: поле message.content пустое. Полный ответ:", json.dumps(result, ensure_ascii=False)[:1000])
    except HTTPError as exc:
        try:
            body = exc.read().decode("utf-8", errors="replace")
        except Exception:
            body = "не удалось прочитать тело ошибки"
        print(f"HTTP {exc.code}: {body[:1500]}")
    except URLError as exc:
        print("Ошибка подключения:", exc.reason)
    except Exception as exc:
        print("Ошибка диагностики:", repr(exc))

print("\nДиагностика завершена. Это тест API без игровых команд.")
input("Нажми Enter для выхода...")
