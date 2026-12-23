# -*- coding: utf-8 -*-
"""Что могут делать боги. В игру уходят только id, которые есть в каталоге самой игры."""
import random

ATTACK = ("lightning", "meteorite", "bomb", "grenade", "napalm_bomb", "tornado", "earthquake", "fire", "acid",
          "lava", "heatray", "plague", "madness", "curse", "crab_bomb")
NUKES = ("atomic_bomb", "czar_bomba", "antimatter_bomb")
HELP = ("blessing", "rain", "fertilizer_plants", "fertilizer_trees", "fruit_bush", "wheat", "shield", "powerup",
        "clone_rain", "coffee_rain")
# Силы интерфейса и те, что уничтожают весь мир.
BANNED_PARTS = ("toggle", "inspect", "finger", "history", "magnet", "pause", "clock", "debug", "save", "load",
                "world_law", "map_", "grey_goo", "infinity_coin", "brush", "selected", "camera")
SUMMONS = ("sheep", "cow", "chicken", "rabbit", "wolf", "bear", "dragon", "UFO", "zombie", "skeleton", "demon")
TRAITS = ("strong", "tough", "fast", "giant", "immortal", "regeneration", "fire_proof", "genius", "veteran", "lucky")
RESOURCES = ("wheat", "bread", "meat", "fish", "berries", "wood", "stone", "common_metals", "gold", "silver",
             "mythril", "adamantine")


def allowed_power(power_id, actor_ids):
    return power_id not in actor_ids and not any(part in power_id for part in BANNED_PARTS)


def _pick(preferred, catalog, limit=16):
    return [item for item in preferred if item in catalog][:limit]


def menu(snapshot):
    powers = [p for p in snapshot.get("powerIds", []) if allowed_power(p, snapshot.get("actorIds", []))]
    known = set(ATTACK + NUKES + HELP)
    rest = [p for p in powers if p not in known]
    resources = snapshot.get("resourceIds", [])
    traits = snapshot.get("traitIds", [])
    lines = [
        "ДЕЙСТВИЯ (выбери до 3 РАЗНЫХ, id бери только из списков):",
        f"invoke_power (power_id, target='enemy'|'own'). Атаки: {_pick(ATTACK, powers)}",
        f"  Ядерное оружие (редко, после начала войны): {_pick(NUKES, powers)}",
        f"  Помощь и еда (target='own'): {_pick(HELP, powers)}",
        f"  Другие силы игры (пробуй новое): {random.sample(rest, min(15, len(rest)))}",
        f"give_resource (resource_id) - руда, еда, дерево в твои города: {_pick(RESOURCES, resources) or resources[:12]}",
        f"give_trait (trait_id) - усилить весь свой народ: {_pick(TRAITS, traits) or traits[:12]}",
        f"spawn_actor (actor_id, target) - животные на еду себе или чудовища врагу: {_pick(SUMMONS, snapshot.get('actorIds', []))}",
        "Свой народ создаётся каждый раунд сам, отдельно просить не нужно.",
    ]
    return "\n".join(lines) + "\n"
