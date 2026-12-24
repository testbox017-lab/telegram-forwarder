"""Главное меню программы."""
from __future__ import annotations

import asyncio

from telethon import TelegramClient, utils
from telethon.errors import ChatForwardsRestrictedError, RPCError

from .batch import forward_folder, pick_batch
from .chatcache import peek_cache, refresh_cache
from .chats import can_post, chat_title, pick_chat, refresh_target, resolve_chat
from .checks import check, ready
from .config import save_config
from .console import CON, MenuInterrupts, ask
from .folders import pick_folder
from .filters import main_filter
from .forwarding import send_skipped
from .live import live_loop
from .msgtypes import MSG_TYPES, types_label
from .notify import notify_single
from .settings import pick_types, settings_menu
from .targets import forward_all, pick_targets
from .network import NET_ERRORS, is_tg_trouble, wait_network
from .state import failed_total, get_last_id, reset_progress, skipped_total


# ================================================================ меню

MENU = """
  1. Выбрать источник (откуда пересылать)
  2. Выбрать получателя (куда пересылать)
  3. Проверить доступ
  4. Пробный прогон (ничего не пересылает)
  5. Переслать всё новое
  6. Переслать несколько сообщений
  7. Начать заново (забыть, что уже переслано)
  8. Отмечать прочитанным в источнике: {mark}  (переключить)
  9. Какие типы сообщений пересылать: {types}
 10. Дослать пропущенные фильтром и неотправленные
 11. Выбрать источник по последнему фильтру: {last_filter}
 12. Выбрать источник из папки Telegram{last_folder}
 13. Обновить список групп, каналов, ботов и папок ({cache_info})
 14. Пакетно: переслать все чаты папки Telegram по очереди в получателя
 15. Живой режим: переслать новое и дальше пересылать новые сообщения сразу
 16. Настройки: паузы, фильтры, копирование, дубли, получатели, уведомления, расписание
  0. Выход"""


def cache_info() -> str:
    cache = peek_cache()
    return f"сохранён {cache.saved_label()}" if cache else "ещё не загружен"


async def menu(client: TelegramClient, cfg: dict) -> None:
    # Ctrl+C в меню не закрывает программу, а прерывает пункт и возвращает сюда.
    with MenuInterrupts() as intr:
        await _menu(client, cfg, intr)


async def _menu(client: TelegramClient, cfg: dict, intr: MenuInterrupts) -> None:
    src = await resolve_chat(client, cfg["source"])
    dst = await resolve_chat(client, cfg["target"])
    if dst:
        dst = await refresh_target(client, cfg, dst)
    while True:
        print("\n" + "=" * 60)
        print(f" Источник:   {chat_title(src) if src else '— не выбран —'}")
        print(f" Получатель: {chat_title(dst) if dst else '— не выбран —'}")
        if src and dst:
            last = get_last_id(src, dst)
            print(f" Прогресс:   {'переслано до сообщения #' + str(last) if last else 'ещё ничего не переслано'}")
            nsk = skipped_total(src, dst)
            if nsk:
                print(f" Пропущено фильтром (можно дослать, пункт 10): {nsk}")
            nfl = failed_total(src, dst)
            if nfl:
                print(f" Не удалось отправить (можно дослать, пункт 10): {nfl}")
        extras = []
        if cfg.get("routes"):
            extras.append(f"доп. получателей: {len(cfg['routes'])}")
        if cfg.get("mode") == "copy":
            extras.append("КОПИРОВАНИЕ без пометки «Переслано из…»")
        flt = main_filter(cfg)
        if flt.has_dates() or flt.has_text_rules():
            extras.append("фильтр: " + "; ".join(p for p in flt.describe().split("; ")
                                                  if not p.startswith("типы")))
        if cfg.get("skip_duplicates"):
            extras.append("без дублей")
        if cfg.get("keep_replies"):
            extras.append("с ответами")
        if extras:
            print(" Настройки:  " + ", ".join(extras))
        print("=" * 60 + MENU.format(
            mark="ВКЛЮЧЕНО" if cfg.get("mark_read") else "выключено",
            types=types_label(cfg.get("types", set(MSG_TYPES))),
            last_filter=f"«{cfg['source_filter']}»" if cfg.get("source_filter") else "— пока нет —",
            last_folder=f" (последняя: «{cfg['source_folder']}»)" if cfg.get("source_folder") else "",
            cache_info=cache_info()))
        try:
            choice = await ask("\nВыберите пункт: ")
        except asyncio.CancelledError:
            if not intr.catch():  # отмена не от Ctrl+C — закрываемся как обычно
                raise
            continue

        intr.start()
        try:
            try:
                if choice == "0" or choice.lower() in ("q", "exit", "выход"):
                    return
                elif choice in ("1", "2", "11", "12"):
                    if choice == "11" and not cfg.get("source_filter"):
                        print("Сохранённого фильтра пока нет. В пункте 1 введите часть названия, "
                              "и он запомнится.")
                        continue
                    is_src = choice in ("1", "11", "12")
                    what = "Источник" if is_src else "Получатель"
                    if is_src:
                        def remember_filter(q: str):
                            if q != cfg.get("source_filter"):
                                cfg["source_filter"] = q
                                save_config(cfg)
                        if choice == "12":
                            picked = await pick_folder(client, cfg.get("source_folder", ""))
                            if picked is None:
                                continue
                            folder, folder_chats = picked
                            if folder != cfg.get("source_folder"):
                                cfg["source_folder"] = folder
                                save_config(cfg)
                            chat = await pick_chat(client, f"Откуда пересылать, папка «{folder}»",
                                                   on_query=remember_filter, dialogs=folder_chats)
                        else:
                            chat = await pick_chat(client, "Откуда пересылать",
                                                   query=cfg["source_filter"] if choice == "11" else "",
                                                   on_query=remember_filter)
                    else:
                        chat = await pick_chat(client, "Куда пересылать", bots=False)
                    if chat is None:
                        continue
                    if is_src:
                        if getattr(chat, "noforwards", False):
                            print("Внимание: в этом чате запрещена пересылка, переслать из него не получится.")
                        src = chat
                        cfg["source"] = str(utils.get_peer_id(chat))
                    else:
                        allowed, reason = await can_post(client, chat)
                        if not allowed:
                            print(f"Внимание: сюда писать нельзя ({reason}).")
                        dst = chat
                        cfg["target"] = str(utils.get_peer_id(chat))
                    save_config(cfg)
                    print(f"{what}: {chat_title(chat)} (сохранено)")
                elif choice == "3":
                    if dst:
                        dst = await refresh_target(client, cfg, dst)
                    await check(client, src, dst)
                elif choice == "10":
                    if not (src and dst):
                        print("Сначала выберите источник и получателя (пункты 1 и 2).")
                    else:
                        dst = await refresh_target(client, cfg, dst)
                        picked = await pick_targets(
                            client, cfg, dst, "В какого получателя досылать",
                            counts=lambda t: f"можно дослать {skipped_total(src, t.entity) + failed_total(src, t.entity)}")
                        for t in picked:
                            await send_skipped(client, cfg, src, t.entity)
                elif choice == "13":
                    await refresh_cache(client)
                elif choice == "14":
                    if not dst:
                        print("Сначала выберите получателя (пункт 2).")
                    else:
                        dst = await refresh_target(client, cfg, dst)
                        await forward_folder(client, cfg, dst)
                elif choice == "9":
                    cfg["types"] = await pick_types(cfg["types"])
                    save_config(cfg)
                    print(f"Пересылать: {types_label(cfg['types'])} (сохранено)")
                elif choice == "16":
                    await settings_menu(client, cfg, dst)
                elif choice == "15":
                    if not dst:
                        print("Сначала выберите получателя (пункт 2).")
                        continue
                    dst = await refresh_target(client, cfg, dst)
                    print("\n  1. Текущий источник" + (f": {chat_title(src)}" if src else " (не выбран)"))
                    print("  2. Чаты папки Telegram (выбор как в пункте 14)")
                    v = await ask("Что пересылать (Enter — отмена): ")
                    if v == "1":
                        if not src:
                            print("Сначала выберите источник (пункт 1).")
                        elif await ready(client, src, dst):
                            await live_loop(client, cfg, dst, src=src)
                    elif v == "2":
                        picked = await pick_batch(client, cfg, dst)
                        if picked:
                            await live_loop(client, cfg, dst, folder=picked[0], queue=picked[1])
                elif choice == "8":
                    cfg["mark_read"] = not cfg.get("mark_read")
                    save_config(cfg)
                    print("Пересланное будет отмечаться прочитанным в источнике." if cfg["mark_read"]
                          else "Отметка прочитанным выключена: источник останется как есть.")
                elif choice in ("4", "5", "6", "7"):
                    if not (src and dst):
                        print("Сначала выберите источник и получателя (пункты 1 и 2).")
                        continue
                    dst = await refresh_target(client, cfg, dst)
                    if choice == "4":
                        await forward_all(client, cfg, src, dst, dry_run=True)
                    elif choice == "5":
                        if await ready(client, src, dst):
                            res = await forward_all(client, cfg, src, dst)
                            await notify_single(client, cfg, src, res)
                    elif choice == "6":
                        n = await ask("Сколько сообщений переслать: ")
                        if not n.isdigit() or int(n) < 1:
                            print("Нужно целое число больше нуля.")
                            continue
                        if await ready(client, src, dst):
                            res = await forward_all(client, cfg, src, dst, limit=int(n))
                            await notify_single(client, cfg, src, res)
                    elif choice == "7":
                        picked = await pick_targets(client, cfg, dst, "Для какого получателя начать заново",
                                                    allow_all=True)
                        if not picked:
                            continue
                        names = ", ".join(f"«{t.title}»" for t in picked)
                        ans = await ask(f"Для {names} следующая пересылка начнётся с самого старого "
                                        "сообщения, и уже пересланное придёт повторно. Точно? (да/нет): ")
                        if ans.lower() in ("да", "д", "y", "yes"):
                            for t in picked:
                                reset_progress(src, t.entity)
                            CON.say(f"Прогресс сброшен: {names}.")
                elif choice:
                    print("Нет такого пункта.")
            except ChatForwardsRestrictedError:
                CON.end_progress()
                CON.say("Telegram запретил пересылку из этого чата (защищённый контент).")
            except RPCError as e:
                CON.end_progress()
                if is_tg_trouble(e):
                    CON.say("У Telegram временные неполадки. Подождите немного и запустите пересылку "
                            "снова, она продолжится с того же места.")
                else:
                    CON.say(f"Ошибка Telegram: {e}")
            except NET_ERRORS as e:
                CON.end_progress()
                await wait_network(client, e)
            except ValueError as e:
                if not is_tg_trouble(e):
                    raise
                CON.end_progress()
                CON.say("У Telegram временные неполадки. Подождите немного и запустите пересылку "
                        "снова, она продолжится с того же места.")
        except asyncio.CancelledError:
            if not intr.catch():
                raise
            CON.end_progress()
            CON.say("\nПрервано (Ctrl+C). Возврат в главное меню. Уже пересланное сохранено, "
                    "следующая пересылка продолжит с того же места.")
        finally:
            intr.stop()
