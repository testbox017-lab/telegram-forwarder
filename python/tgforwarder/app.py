"""Запуск: разбор параметров командной строки, вход в Telegram, меню или пересылка."""
from __future__ import annotations

import argparse
import asyncio
import sys

from telethon import TelegramClient
from telethon.errors import ChatForwardsRestrictedError

from . import lock
from .chats import chat_title, refresh_target, resolve_chat
from .checks import check, ready
from .config import load_config
from .console import CON, LOG, setup_logging
from .menu import menu
from .network import connect_waiting
from .notify import notify, notify_single
from .paths import BASE_DIR
from .state import reset_progress
from .targets import forward_all


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description="Пересылка сообщений Telegram")
    parser.add_argument("--check", action="store_true", help="проверить вход и доступ к чатам")
    parser.add_argument("--dry-run", action="store_true", help="показать порции, ничего не пересылая")
    parser.add_argument("--run", action="store_true", help="переслать источник без меню")
    parser.add_argument("--batch", action="store_true",
                        help="пакетно переслать чаты папки из config.ini (source_folder) без меню")
    parser.add_argument("--live", action="store_true",
                        help="после пересылки остаться включённой и пересылать новые сообщения")
    parser.add_argument("--auto", action="store_true",
                        help="сделать то, что задано в config.ini, раздел [auto] (для планировщика)")
    parser.add_argument("--limit", type=int, default=None, help="не больше N сообщений за запуск")
    parser.add_argument("--reset", action="store_true", help="забыть, докуда переслано")
    return parser.parse_args(argv)


async def run_without_menu(client, cfg, args) -> int:
    from .batch import run_batch, saved_batch
    from .live import live_loop

    task = cfg["auto_task"] if args.auto else ("folder" if args.batch else "source")
    live = args.live or (args.auto and cfg["auto_live"])
    dst = await resolve_chat(client, cfg["target"])
    if dst:
        dst = await refresh_target(client, cfg, dst)
    if not dst:
        print("Получатель не выбран. Запустите программу без параметров и выберите его (пункт 2).")
        return 1
    if task == "folder":
        picked = await saved_batch(client, cfg, dst)
        if not picked or not picked[1]:
            return 1
        folder, queue = picked
        if live:
            await live_loop(client, cfg, dst, folder=folder, queue=queue)
            return 1
        res = await run_batch(client, cfg, dst, folder, queue)
        return 1 if res.stopped else 0

    src = await resolve_chat(client, cfg["source"])
    if not src:
        print("Источник не выбран. Запустите программу без параметров и выберите его (пункт 1).")
        return 1
    if not await ready(client, src, dst):
        await notify(client, cfg, f"⚠️ Пересылка не началась: нет доступа к «{chat_title(src)}» "
                                  f"или «{chat_title(dst)}». Проверьте пункт 3 меню.")
        return 1
    try:
        if live:
            await live_loop(client, cfg, dst, src=src)
            return 1
        res = await forward_all(client, cfg, src, dst, limit=args.limit)
    except ChatForwardsRestrictedError:
        CON.end_progress()
        CON.say("Telegram запретил пересылку из этого чата (защищённый контент).")
        return 1
    await notify_single(client, cfg, src, res)
    return 1 if res.stopped else 0


async def main(argv=None) -> int:
    args = parse_args(argv)
    interactive = not (args.check or args.dry_run or args.run or args.reset
                       or args.batch or args.live or args.auto)

    setup_logging()
    if not lock.acquire():
        print("Программа уже запущена (в другом окне или планировщиком). "
              "Закройте её или дождитесь окончания.")
        LOG.info("Второй запуск отменён: программа уже работает")
        return 2
    cfg = await load_config(interactive)
    # Свои попытки переподключения Telethon делает недолго, а дальше обрыв сети
    # ловим сами (wait_network): ждём интернет сколько угодно и продолжаем.
    client = TelegramClient(str(BASE_DIR / cfg["session"]), cfg["api_id"], cfg["api_hash"],
                            connection_retries=5, retry_delay=3, timeout=20,
                            # После своих повторов Telethon отдаёт настоящую ошибку
                            # (например RandomIdDuplicateError), а не безликий ValueError.
                            raise_last_call_error=True)
    client.flood_sleep_threshold = 0  # FloodWait обрабатываем сами, с сообщением
    # Если интернета ещё нет (запуск при входе в Windows, после сна), ждём его.
    await connect_waiting(client)
    # При первом входе Telethon спросит номер телефона и код из Telegram.
    if not interactive:
        if not await client.is_user_authorized():
            await client.disconnect()
            print("Вход в Telegram ещё не выполнен. Запустите start.bat без параметров и "
                  "войдите (номер телефона и код).")
            return 1
    async with client:
        if interactive:
            await menu(client, cfg)
            return 0
        if args.check:
            src = await resolve_chat(client, cfg["source"])
            dst = await resolve_chat(client, cfg["target"])
            return 0 if await check(client, src, dst) else 1
        if args.reset or args.dry_run:
            src = await resolve_chat(client, cfg["source"])
            dst = await resolve_chat(client, cfg["target"])
            if not (src and dst):
                print("Источник или получатель не выбран. Запустите программу без параметров.")
                return 1
            if args.reset:
                reset_progress(src, dst)
                CON.say("Прогресс сброшен.")
            if args.dry_run:
                await forward_all(client, cfg, src, dst, limit=args.limit, dry_run=True)
            if not (args.run or args.batch or args.live or args.auto):
                return 0
        try:
            return await run_without_menu(client, cfg, args)
        except (KeyboardInterrupt, asyncio.CancelledError):
            raise
        except Exception as e:
            CON.end_progress()
            LOG.exception("Аварийная остановка")
            await notify(client, cfg, f"❌ Программа остановилась из-за ошибки: "
                                      f"{e.__class__.__name__}: {e}\nПодробности в forwarder.log.")
            raise


def run() -> None:
    try:
        sys.exit(asyncio.run(main()))
    except KeyboardInterrupt:
        CON.end_progress()
        print("\nОстановлено. Следующий запуск продолжит с последней пересланной порции.")
