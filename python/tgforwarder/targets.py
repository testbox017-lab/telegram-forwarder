"""Несколько получателей: основной (пункт 2 меню) и дополнительные со своими правилами.

Каждый дополнительный получатель ([route N] в config.ini) получает только посты,
подходящие под его правило (типы и слова; даты — общие). Прогресс у каждой пары
«источник -> получатель» свой, поэтому получатели друг другу не мешают."""
from __future__ import annotations

import time
from dataclasses import dataclass, field

from telethon import utils

from .chats import can_post, chat_title, resolve_chat
from .console import CON, ask
from .filters import Filter, main_filter
from .forwarding import ForwardResult, forward
from .msgtypes import MSG_TYPES


@dataclass
class Target:
    entity: object
    flt: Filter
    title: str
    main: bool = False


@dataclass
class MultiResult:
    sent: int = 0
    failed: int = 0
    stopped: str | None = None        # остановка основного получателя (или единственного)
    per_target: list[tuple[str, ForwardResult]] = field(default_factory=list)


def route_filter(cfg: dict, route: dict) -> Filter:
    return Filter(types=set(route.get("types") or MSG_TYPES),
                  date_from=cfg.get("date_from"), date_to=cfg.get("date_to"),
                  include_words=list(route.get("include_words") or []),
                  exclude_words=list(route.get("exclude_words") or []))


_resolved: dict[str, object] = {}  # уже найденные получатели, чтобы не искать каждый раз
_post_ok: dict[int, tuple[float, bool, str]] = {}  # id -> (когда проверено, можно ли, почему)
POST_OK_TTL = 600  # с. Права в получателе перепроверяем не чаще раза в 10 минут


async def can_post_cached(client, entity) -> tuple[bool, str]:
    """can_post, но не чаще раза в POST_OK_TTL для одного чата (живой режим проверяет
    получателей каждую минуту — лишние запросы к Telegram ни к чему).
    «Нельзя» не запоминается: вдруг права уже вернули."""
    pid = utils.get_peer_id(entity)
    hit = _post_ok.get(pid)
    if hit and time.monotonic() - hit[0] < POST_OK_TTL:
        return hit[1], hit[2]
    ok, why = await can_post(client, entity)
    if ok:
        _post_ok[pid] = (time.monotonic(), ok, why)
    else:
        _post_ok.pop(pid, None)
    return ok, why


def forget_post_ok(entity) -> None:
    _post_ok.pop(utils.get_peer_id(entity), None)


async def get_targets(client, cfg: dict, dst, extra: bool = True) -> list[Target]:
    """Основной получатель + дополнительные (если включены и нашлись)."""
    out = [Target(dst, main_filter(cfg), chat_title(dst), True)] if dst else []
    if not extra:
        return out
    used = {utils.get_peer_id(dst)} if dst else set()
    for route in cfg.get("routes", []):
        ref = route["target"]
        ent = _resolved.get(ref)
        if ent is None:
            ent = await resolve_chat(client, ref)
            if ent is None:
                CON.say(f"Дополнительный получатель {route.get('title') or ref} не найден, пропускаю.")
                continue
            _resolved[ref] = ent
        pid = utils.get_peer_id(ent)
        if pid in used:
            continue
        used.add(pid)
        out.append(Target(ent, route_filter(cfg, route), route.get("title") or chat_title(ent)))
    return out


async def forward_all(client, cfg: dict, src, dst, limit: int | None = None,
                      dry_run: bool = False, quiet: bool = False, live: bool = False,
                      targets: list[Target] | None = None, dead: set | None = None) -> MultiResult:
    """Пересылает источник во все получатели по очереди.
    dead — id получателей, в которые писать уже нельзя (пропускаются)."""
    if targets is None:
        targets = await get_targets(client, cfg, dst)
    res = MultiResult()
    src_id = utils.get_peer_id(src)
    for t in targets:
        tid = utils.get_peer_id(t.entity)
        if tid == src_id or (dead is not None and tid in dead):
            continue
        if not t.main and not dry_run:
            ok, why = await can_post_cached(client, t.entity)
            if not ok:
                CON.say(f"В получателя «{t.title}» писать нельзя ({why}), пропускаю.")
                if dead is not None:
                    dead.add(tid)
                continue
        r = await forward(client, cfg, src, t.entity, limit=limit, dry_run=dry_run,
                          flt=t.flt, quiet=quiet, live=live)
        res.per_target.append((t.title, r))
        res.sent += r.sent
        res.failed += r.failed
        if r.stopped:
            if t.main or len(targets) == 1:
                res.stopped = r.stopped
            forget_post_ok(t.entity)
            if dead is not None:
                ok, _ = await can_post(client, t.entity)
                if not ok:
                    dead.add(tid)
            if "аккаунт" in r.stopped:
                res.stopped = r.stopped
                break  # ограничение аккаунта касается всех получателей
    return res


async def pick_targets(client, cfg: dict, dst, what: str, allow_all: bool = False,
                       counts=None) -> list[Target]:
    """Выбор получателя, если кроме основного есть дополнительные. Возвращает список
    (пустой — отмена). counts(target) -> строка рядом с названием (например, сколько пропущено)."""
    targets = await get_targets(client, cfg, dst)
    if len(targets) <= 1:
        return targets
    print(f"\n{what}:")
    for i, t in enumerate(targets, 1):
        extra = f" — {counts(t)}" if counts else ""
        print(f"  {i}. {t.title}{' (основной)' if t.main else ''}{extra}")
    hint = ", «все» — все получатели" if allow_all else ""
    ans = await ask(f"Номер получателя{hint}, Enter — основной, «0» — отмена: ")
    if not ans:
        return targets[:1]
    if allow_all and ans.lower() in ("все", "all"):
        return targets
    if ans.isdigit() and 1 <= int(ans) <= len(targets):
        return [targets[int(ans) - 1]]
    return []


def describe_routes(cfg: dict) -> str:
    n = len(cfg.get("routes", []))
    return f"ещё {n}" if n else "нет"
