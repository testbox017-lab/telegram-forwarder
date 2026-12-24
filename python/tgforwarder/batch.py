"""Пакетная пересылка (пункт 14 меню): все чаты папки Telegram по очереди в получателя
(и в дополнительных получателей, если они настроены)."""
from __future__ import annotations

import asyncio
from dataclasses import dataclass, field

from telethon import TelegramClient, functions, types, utils
from telethon.errors import ChatForwardsRestrictedError, RPCError

from .chatcache import get_cache, open_chat
from .chats import can_post, chat_title
from .config import save_config
from .console import CON, ask, fmt_duration
from .folders import pick_folder
from .network import is_tg_trouble, net_call
from .notify import notify
from .state import get_last_id, load_state
from .targets import can_post_cached, forward_all, get_targets


def _choose(ans: str, total: int) -> list[int] | None:
    """Разбирает ответ «какие чаты»: номера и диапазоны (3-7). None — ответ не понят."""
    picked: list[int] = []
    for part in ans.replace(",", " ").split():
        a, sep, b = part.partition("-")
        if a.isdigit() and (not sep or b.isdigit()):
            lo, hi = int(a), int(b) if sep else int(a)
            if not (1 <= lo <= hi <= total):
                return None
            picked += [i for i in range(lo - 1, hi) if i not in picked]
        else:
            return None
    return picked or None


def order_by_saved(chats: list, saved_ids: list[int]) -> list:
    """Чаты папки в сохранённом порядке (batch_chats). Пустой список — все чаты папки."""
    if not saved_ids:
        return list(chats)
    index = {c.id: c for c in chats}
    return [index[i] for i in saved_ids if i in index]


async def pick_batch(client: TelegramClient, cfg: dict, dst):
    """Выбор папки и чатов для пакета. Возвращает (папка, [чаты]) или None.
    Выбор запоминается в config.ini, чтобы запуск по расписанию (--auto) делал то же."""
    picked = await pick_folder(client, cfg.get("source_folder", ""))
    if picked is None:
        return None
    folder, chats = picked
    if folder != cfg.get("source_folder"):
        cfg["source_folder"] = folder
        cfg["batch_chats"] = []
        save_config(cfg)

    dst_id = utils.get_peer_id(dst)
    chats = [c for c in chats if c.id != dst_id]  # получателя самого в себя не пересылаем
    if not chats:
        print("В папке нет других чатов, кроме получателя.")
        return None

    print(f"\nПапка «{folder}» -> {chat_title(dst)}. Чаты будут пересланы по очереди:")
    for i, c in enumerate(chats, 1):
        print(f"  {i:>2}. {c.name}  [{c.kind}]")
    prev = order_by_saved(chats, cfg.get("batch_chats", []))
    if cfg.get("batch_chats") and prev:
        pos = {c.id: i for i, c in enumerate(chats, 1)}
        print("В прошлый раз выбраны: " + " ".join(str(pos[c.id]) for c in prev)
              + "  (ввод «как раньше» — те же)")
    while True:
        ans = await ask("\nEnter или «да» — все по порядку; номера через пробел или диапазон "
                        "(например 2 5 7-9) — только эти, в указанном порядке; «нет» — отмена: ")
        low = ans.lower()
        if low in ("нет", "н", "n", "no", "0"):
            return None
        if low in ("как раньше", "раньше") and cfg.get("batch_chats") and prev:
            queue = prev
            break
        if not ans or low in ("да", "д", "y", "yes", "все", "all"):
            queue = list(chats)
            cfg["batch_chats"] = []
            break
        order = _choose(ans, len(chats))
        if order:
            queue = [chats[i] for i in order]
            cfg["batch_chats"] = [c.id for c in queue]
            break
        print(f"Не понял. Номера от 1 до {len(chats)}.")
    save_config(cfg)
    return folder, queue


async def saved_batch(client: TelegramClient, cfg: dict, dst):
    """Папка и чаты из config.ini (для запуска без меню). None — папка не задана/не найдена."""
    folder = cfg.get("source_folder", "")
    if not folder:
        print("В config.ini не задана папка (source_folder). Выберите её в пункте 14 меню.")
        return None
    cache = await get_cache(client)
    if not any(t == folder for t, _ in cache.folders):
        print(f"Папка «{folder}» не найдена в сохранённом списке. Обновите список (пункт 13).")
        return None
    dst_id = utils.get_peer_id(dst)
    chats = [c for c in cache.folder_chats(folder) if c.id != dst_id]
    queue = order_by_saved(chats, cfg.get("batch_chats", []))
    if not queue:
        print(f"В папке «{folder}» нет выбранных для пакета чатов (возможно, они удалены из папки). "
              "Выберите чаты заново в пункте 14 меню.")
    return folder, queue


async def top_ids(client, chats: list) -> dict[int, int]:
    """Последний id сообщения в каждом чате — одним запросом на 100 чатов
    (GetPeerDialogs). {id чата: id}. Чего узнать не удалось — нет в ответе."""
    out: dict[int, int] = {}
    for i in range(0, len(chats), 100):
        part = chats[i:i + 100]
        req = functions.messages.GetPeerDialogsRequest(
            peers=[types.InputDialogPeer(peer=c.input_peer()) for c in part])
        try:
            res = await net_call(client, lambda: client(req))
        except (RPCError, ValueError, TypeError):
            continue  # не страшно: эти чаты просто проверятся обычным способом
        for d in getattr(res, "dialogs", []):
            try:
                out[utils.get_peer_id(d.peer)] = d.top_message
            except (TypeError, ValueError):
                pass
    return out


def has_news(c, top: dict[int, int], targets, state: dict) -> bool:
    """Есть ли в чате c сообщения новее, чем переслано во всех получателей."""
    newest = top.get(c.id)
    if newest is None:
        return True  # не знаем — проверим как обычно
    return any(int(state.get(f"{c.raw_id}->{t.entity.id}", 0)) < newest for t in targets)


@dataclass
class BatchResult:
    sent: int = 0
    stopped: str | None = None
    lines: list[tuple[str, str]] = field(default_factory=list)  # (название, итог)


async def run_batch(client: TelegramClient, cfg: dict, dst, folder: str, queue: list,
                    quiet: bool = False, live: bool = False, opened: dict | None = None,
                    send_notify: bool = True) -> BatchResult:
    """Пересылает по очереди чаты queue в получателя dst (и дополнительных получателей).

    Для каждого чата прогресс свой (как при обычной пересылке), поэтому прерванный
    пакет можно запустить снова: готовые чаты пройдут мгновенно, остальные продолжатся.
    quiet/live — для живого режима: молчать про чаты без новых сообщений.
    opened — уже открытые чаты {id: entity}, чтобы не запрашивать их каждый раз."""
    allowed, reason = await can_post_cached(client, dst)
    if not allowed:
        CON.say(f"Нельзя писать в получателя: {reason}.")
        return BatchResult(stopped=reason)
    targets = await get_targets(client, cfg, dst)
    # В живом режиме сначала одним запросом узнаём, в каких чатах есть новое, и открываем
    # только их — иначе каждая проверка стоила бы по нескольку запросов на каждый чат.
    top = await top_ids(client, queue) if quiet else {}
    state = load_state() if top else {}
    dead: set[int] = set()
    chat_pause = cfg.get("chat_pause", cfg["batch_pause"])
    res = BatchResult()
    if not quiet and chat_pause != cfg["batch_pause"]:
        CON.say(f"Пауза между чатами: {fmt_duration(chat_pause)}")
    for n, c in enumerate(queue, 1):
        if not quiet:
            CON.say(f"\n{'#' * 60}\n Чат {n} из {len(queue)}: {c.name}  [{c.kind}]\n{'#' * 60}")
        if top and not has_news(c, top, targets, state):
            continue
        src = opened.get(c.id) if opened is not None else None
        if src is None:
            src = await open_chat(client, c)
            if src is None:
                res.lines.append((c.name, "пропущен: не открылся"))
                continue
            if opened is not None:
                opened[c.id] = src
        if getattr(src, "noforwards", False):
            if not quiet:
                CON.say("В этом чате запрещена пересылка (защищённый контент), пропускаю.")
            res.lines.append((c.name, "пропущен: запрещена пересылка"))
            continue
        try:
            r = await forward_all(client, cfg, src, dst, quiet=quiet, live=live,
                                  targets=targets, dead=dead)
        except ChatForwardsRestrictedError:
            CON.end_progress()
            CON.say(f"«{c.name}»: Telegram запретил пересылку (защищённый контент), пропускаю.")
            res.lines.append((c.name, "пропущен: запрещена пересылка"))
            continue
        except RPCError as e:
            CON.end_progress()
            if is_tg_trouble(e):
                raise  # общие неполадки Telegram — остановка, меню подскажет, что делать
            CON.say(f"Ошибка Telegram в чате «{c.name}»: {e}. Пропускаю.")
            res.lines.append((c.name, f"пропущен: ошибка {e.__class__.__name__}"))
            continue
        res.sent += r.sent
        main_id = utils.get_peer_id(dst)
        if r.stopped:
            # Остановка из-за получателя или аккаунта касается всех чатов — дальше не идём.
            # Если же получатель в порядке, значит, дело в этом источнике: идём к следующему.
            ok, why = await can_post(client, dst)
            if not ok or "аккаунт" in r.stopped or main_id in dead:
                res.stopped = r.stopped if ok else why
                res.lines.append((c.name, f"остановлено: {r.stopped}"))
                break
            res.lines.append((c.name, f"прервано: {r.stopped} (переслано {r.sent})"))
            continue
        last = get_last_id(src, dst)
        res.lines.append((c.name, f"переслано {r.sent}" if r.sent
                          else f"новых нет (всё до #{last} уже переслано)" if last else "сообщений нет"))
        if n < len(queue) and r.sent:
            await asyncio.sleep(chat_pause)

    if quiet and not res.stopped:
        return res
    done = len(res.lines)
    summary = (f"Пакет «{folder}» -> {chat_title(dst)}: обработано чатов {done} из {len(queue)}, "
               f"переслано сообщений {res.sent}.")
    CON.say(f"\n{'=' * 60}\n{summary}")
    for name, text in res.lines:
        CON.say(f"  • {name}: {text}")
    if res.stopped:
        CON.say(f"\nПакет ОСТАНОВЛЕН: {res.stopped}.\nИсправьте причину и запустите пакет снова: "
                "уже пересланное повторно не придёт, пересылка продолжится с того же места.")
    if send_notify:
        body = summary + "\n" + "\n".join(f"• {nm}: {t}" for nm, t in res.lines)
        if res.stopped:
            body = f"⚠️ Пакет ОСТАНОВЛЕН: {res.stopped}\n\n" + body
        else:
            body = "✅ Пакет закончен\n\n" + body
        await notify(client, cfg, body)
    return res


async def forward_folder(client: TelegramClient, cfg: dict, dst) -> None:
    """Пункт 14 меню: выбрать папку и чаты и переслать их по очереди."""
    picked = await pick_batch(client, cfg, dst)
    if picked is None:
        return
    folder, queue = picked
    await run_batch(client, cfg, dst, folder, queue)
