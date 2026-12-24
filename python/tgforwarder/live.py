"""Живой режим: после пересылки старых сообщений программа остаётся включённой
и раз в live_interval секунд досылает новые.

Новые сообщения не ловятся «на лету», а программа регулярно проверяет источники
тем же способом, что и обычная пересылка. Поэтому работают все фильтры, дубли,
альбомы и прогресс, а после обрыва интернета ничего не теряется: что пришло,
пока связи не было, будет переслано при первой же проверке."""
from __future__ import annotations

import asyncio
from datetime import datetime

from telethon.errors import ChatForwardsRestrictedError, RPCError

from .batch import run_batch
from .chats import chat_title
from .console import CON, fmt_duration, stop_hint
from .network import NET_ERRORS, is_tg_trouble, wait_network
from .notify import notify
from .sending import fatal_reason
from .targets import forward_all


async def live_loop(client, cfg: dict, dst, src=None, folder: str = "", queue=None,
                    first_pass: bool = True) -> str | None:
    """src — один источник, или folder+queue — чаты папки. Работает до Ctrl+C
    или до остановки из-за получателя/аккаунта (тогда возвращает причину)."""
    interval = cfg.get("live_interval", 60)
    what = f"«{chat_title(src)}»" if src is not None else f"чаты папки «{folder}» ({len(queue)})"
    opened: dict = {}

    async def one_pass(quiet: bool):
        if src is not None:
            r = await forward_all(client, cfg, src, dst, quiet=quiet, live=True)
            return r.sent, r.stopped
        r = await run_batch(client, cfg, dst, folder, queue, quiet=quiet, live=True,
                            opened=opened, send_notify=not quiet)
        return r.sent, r.stopped

    CON.say(f"\nЖИВОЙ РЕЖИМ: {what} -> {chat_title(dst)}.")
    CON.say(f"Сначала дошлю всё, что ещё не переслано, затем буду проверять новые сообщения "
            f"каждые {fmt_duration(interval)}. Остановить: {stop_hint()} (ничего не потеряется).")
    total, quiet, trouble = 0, not first_pass, 0
    while True:
        try:
            sent, stopped = await one_pass(quiet)
            trouble = 0
        except ChatForwardsRestrictedError:
            CON.end_progress()
            stopped = "Telegram запретил пересылку из источника (защищённый контент)"
            sent = 0
        except NET_ERRORS as e:
            CON.end_progress()
            await wait_network(client, e)
            continue
        except (RPCError, ValueError) as e:
            CON.end_progress()
            if isinstance(e, ValueError) and not is_tg_trouble(e):
                raise
            reason = fatal_reason(e) if not is_tg_trouble(e) else None
            if reason and src is not None:
                # Источник недоступен (вас удалили, канал закрыт...) — ждать бесполезно.
                stopped = f"источник: {reason}"
                CON.say(f"\nЖивой режим ОСТАНОВЛЕН: {stopped}.")
                await notify(client, cfg, f"⚠️ Живой режим остановлен: {stopped}\n"
                                          f"{what} -> {chat_title(dst)}, переслано за сеанс: {total}.")
                return stopped
            delay = min(60 * 2 ** trouble, 600)
            trouble += 1
            CON.say(f"Ошибка Telegram ({e.__class__.__name__}: {e}). Повторю через "
                    f"{fmt_duration(delay)}.")
            await asyncio.sleep(delay)
            continue
        total += sent
        if stopped:
            CON.end_progress()
            CON.say(f"\nЖивой режим ОСТАНОВЛЕН: {stopped}.")
            await notify(client, cfg, f"⚠️ Живой режим остановлен: {stopped}\n"
                                      f"{what} -> {chat_title(dst)}, переслано за сеанс: {total}.")
            return stopped
        quiet = True
        CON.status(f"Живой режим: проверено в {datetime.now():%H:%M:%S}, переслано за сеанс "
                   f"{total}. Жду новых сообщений... ({stop_hint()})")
        await asyncio.sleep(interval)
