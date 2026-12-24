"""Меню «Настройки» (пункт 16): паузы, фильтры, копирование, дубли, получатели,
уведомления, запуск по расписанию."""
from __future__ import annotations

import os
import subprocess

from telethon import utils

from .chats import can_post, chat_title, pick_chat
from .config import save_config
from .console import CON, ask, fmt_duration
from .dedupe import SEEN, dst_key, learn_from_target
from .filters import main_filter, parse_date, parse_words
from .msgtypes import MSG_TYPES, types_label
from .notify import notify
from .paths import BASE_DIR
from .textedit import TextRules, parse_replace, replace_to_str

YES = ("да", "д", "y", "yes", "1", "вкл")
TASK_NAME = "Telegram forwarder"
STARTUP_BAT = "Telegram forwarder.bat"


def onoff(v: bool) -> str:
    return "ВКЛЮЧЕНО" if v else "выключено"


async def pick_types(types: set[str], title: str = "Какие сообщения пересылать") -> set[str]:
    """Выбор типов: номера переключают тип. Возвращает новый набор."""
    keys = list(MSG_TYPES)
    types = set(types)
    while True:
        print(f"\n{title} ([x] — пересылать):")
        for i, k in enumerate(keys, 1):
            print(f"  {i:>2}. [{'x' if k in types else ' '}] {MSG_TYPES[k]}")
        ans = await ask("\nНомера через пробел, чтобы переключить; «все», «ничего»; Enter — готово: ")
        if not ans:
            break
        low = ans.lower()
        if low in ("все", "all"):
            types = set(keys)
            continue
        if low in ("ничего", "none"):
            types = set()
            continue
        for part in ans.replace(",", " ").split():
            if part.isdigit() and 1 <= int(part) <= len(keys):
                types ^= {keys[int(part) - 1]}
    if not types:
        print("Не выбрано ни одного типа, возвращаю «все».")
        types = set(keys)
    return types


async def ask_number(prompt: str, current: float, lo: float, hi: float) -> float:
    ans = await ask(f"{prompt} (сейчас {current:g}, Enter — оставить): ")
    if not ans:
        return current
    try:
        v = float(ans.replace(",", "."))
    except ValueError:
        print("Нужно число.")
        return current
    if not lo <= v <= hi:
        print(f"Нужно число от {lo:g} до {hi:g}.")
        return current
    return v


async def ask_words(prompt: str, current: list[str]) -> list[str]:
    now = ", ".join(current) if current else "пусто"
    ans = await ask(f"{prompt}\n  сейчас: {now}\n  Слова через запятую, «-» — очистить, "
                    "Enter — оставить: ")
    if not ans:
        return current
    if ans == "-":
        return []
    return parse_words(ans)


async def ask_date(prompt: str, current):
    now = current.strftime("%d.%m.%Y") if current else "без ограничения"
    while True:
        ans = await ask(f"{prompt} (сейчас: {now}; например 01.03.2024; «-» — убрать; "
                        "Enter — оставить): ")
        if not ans:
            return current
        if ans == "-":
            return None
        try:
            return parse_date(ans)
        except ValueError as e:
            print(f"Не понял: {e}.")


# ---------------------------------------------------------------- разделы

async def edit_pauses(cfg: dict) -> None:
    cfg["batch_size"] = int(await ask_number("Сообщений в одной порции, 10..100",
                                             cfg["batch_size"], 10, 100))
    cfg["batch_pause"] = await ask_number("Пауза между порциями, секунд",
                                          cfg["batch_pause"], 0, 86400)
    cfg["chat_pause"] = await ask_number("Пауза между чатами в пакетном режиме (пункт 14), секунд",
                                         cfg["chat_pause"], 0, 86400)
    if cfg["batch_pause"] < 10:
        print("Внимание: очень частые отправки могут привести к ограничению аккаунта (PeerFlood).")
    save_config(cfg)
    print("Сохранено.")


async def edit_dates(cfg: dict) -> None:
    print("\nПересылать только сообщения за эти даты (включительно). Остальные пропускаются, "
          "а прогресс идёт дальше: если потом расширить даты назад, нажмите «Начать заново» "
          "(пункт 7) — уже пересланное при этом придёт повторно.")
    cfg["date_from"] = await ask_date("С какой даты", cfg.get("date_from"))
    cfg["date_to"] = await ask_date("По какую дату", cfg.get("date_to"))
    if cfg["date_from"] and cfg["date_to"] and cfg["date_from"] > cfg["date_to"]:
        cfg["date_from"], cfg["date_to"] = cfg["date_to"], cfg["date_from"]
    save_config(cfg)
    print(f"Фильтр: {main_filter(cfg).describe()} (сохранено)")


async def edit_words(cfg: dict) -> None:
    print("\nСлова ищутся в тексте и подписях без учёта регистра, можно часть слова. "
          "Пропущенные по словам дослать позже нельзя (в отличие от фильтра типов).")
    cfg["include_words"] = await ask_words("Пересылать ТОЛЬКО посты, где есть хотя бы одно из слов",
                                           cfg.get("include_words", []))
    cfg["exclude_words"] = await ask_words("НЕ пересылать посты, где есть любое из слов",
                                           cfg.get("exclude_words", []))
    save_config(cfg)
    print(f"Фильтр: {main_filter(cfg).describe()} (сохранено)")


async def edit_mode(cfg: dict) -> None:
    print("\n  1. Пересылать (с пометкой «Переслано из…») — как раньше")
    print("  2. Копировать (без пометки; можно менять и убирать текст и ссылки, пункт 5)")
    ans = await ask("Выберите (Enter — оставить): ")
    if ans in ("1", "2"):
        cfg["mode"] = "copy" if ans == "2" else "forward"
        save_config(cfg)
    print("Режим: " + ("копирование" if cfg["mode"] == "copy" else "пересылка") + " (сохранено)")
    if cfg["mode"] == "copy":
        print("Из чатов с запретом пересылки копировать тоже нельзя, они по-прежнему пропускаются.")


def rules_label(r: TextRules) -> str:
    parts = []
    if r.remove_text:
        parts.append("текст убирается")
    if r.remove_links:
        parts.append("без ссылок")
    if r.remove_mentions:
        parts.append("без @упоминаний")
    if r.replace:
        parts.append(f"замен: {len(r.replace)}")
    if r.append:
        parts.append("с подписью")
    return ", ".join(parts) if parts else "без изменений"


async def edit_copy_rules(cfg: dict) -> None:
    r: TextRules = cfg["copy_rules"]
    while True:
        print(f"\nПравка текста при копировании (сейчас: {rules_label(r)}):")
        print(f"  1. Убрать весь текст и подписи: {onoff(r.remove_text)}")
        print(f"  2. Убрать ссылки: {onoff(r.remove_links)}")
        print(f"  3. Убрать @упоминания: {onoff(r.remove_mentions)}")
        print(f"  4. Замены: {replace_to_str(r.replace) or 'нет'}")
        print(f"  5. Подпись в конце поста: {r.append or 'нет'}")
        if cfg["mode"] != "copy":
            print("  (Сейчас режим «пересылка»: правка работает только в режиме копирования, пункт 4.)")
        ans = await ask("Номер — изменить, Enter — готово: ")
        if not ans:
            break
        if ans == "1":
            r.remove_text = not r.remove_text
        elif ans == "2":
            r.remove_links = not r.remove_links
        elif ans == "3":
            r.remove_mentions = not r.remove_mentions
        elif ans == "4":
            v = await ask("Замены в виде «старое => новое; ещё => другое» (пустое «=>» — удалить "
                          "слово), «-» — убрать все: ")
            if v == "-":
                r.replace = []
            elif v:
                r.replace = parse_replace(v)
                if not r.replace:
                    print("Не понял. Пример: Канал Вася => Мой канал; реклама =>")
        elif ans == "5":
            v = await ask("Текст подписи (\\n — новая строка), «-» — без подписи: ")
            if v == "-":
                r.append = ""
            elif v:
                r.append = v.replace("\\n", "\n")
        save_config(cfg)
    print(f"Правка текста: {rules_label(r)} (сохранено)")


async def learn_dups(client, cfg: dict, dst) -> None:
    if not dst:
        print("Сначала выберите получателя (пункт 2).")
        return
    print(f"\nПросмотрю всю историю «{chat_title(dst)}» и запомню фото, видео и файлы, "
          "которые там уже есть, чтобы не присылать их повторно. Это только чтение.")
    if (await ask("Начать? (да/нет): ")).lower() not in YES:
        return
    added = await learn_from_target(client, dst, lambda n: CON.status(f"просмотрено {n} сообщений..."))
    CON.end_progress()
    print(f"Готово: запомнено новых медиа {added}, всего для этого получателя "
          f"{len(SEEN.for_dst(dst_key(dst)))}.")


async def edit_routes(client, cfg: dict, dst) -> None:
    from .targets import route_filter
    while True:
        routes = cfg["routes"]
        print("\nДополнительные получатели. Каждый получает те же сообщения из источника, "
              "но только подходящие под его правило (типы и слова; даты — общие).")
        print(f"  Основной: {chat_title(dst) if dst else '— не выбран —'} "
              f"— {main_filter(cfg).describe()}")
        for i, rt in enumerate(routes, 1):
            print(f"  {i}. {rt.get('title') or rt['target']} — {route_filter(cfg, rt).describe()}")
        if not routes:
            print("  (дополнительных пока нет)")
        ans = await ask("\n«+» — добавить, номер — изменить правило, «-номер» — удалить, Enter — готово: ")
        if not ans:
            return
        if ans == "+":
            chat = await pick_chat(client, "Дополнительный получатель", bots=False)
            if chat is None:
                continue
            pid = utils.get_peer_id(chat)
            if (dst and pid == utils.get_peer_id(dst)) or any(rt["target"] == str(pid) for rt in routes):
                print("Этот чат уже в списке получателей.")
                continue
            ok, why = await can_post(client, chat)
            if not ok:
                print(f"Внимание: сюда писать нельзя ({why}).")
            rt = {"target": str(pid), "title": chat_title(chat), "types": set(MSG_TYPES),
                  "include_words": [], "exclude_words": []}
            routes.append(rt)
            await edit_route_rule(rt)
            save_config(cfg)
        elif ans.startswith("-") and ans[1:].isdigit() and 1 <= int(ans[1:]) <= len(routes):
            rt = routes.pop(int(ans[1:]) - 1)
            save_config(cfg)
            print(f"Удалён: {rt.get('title') or rt['target']}. Его прогресс сохранён в state.json.")
        elif ans.isdigit() and 1 <= int(ans) <= len(routes):
            await edit_route_rule(routes[int(ans) - 1])
            save_config(cfg)
        else:
            print("Не понял.")


async def edit_route_rule(rt: dict) -> None:
    print(f"\nПравило для «{rt.get('title') or rt['target']}».")
    rt["types"] = await pick_types(rt.get("types") or set(MSG_TYPES), "Какие типы сюда отправлять")
    rt["include_words"] = await ask_words("Только посты с одним из слов", rt.get("include_words", []))
    rt["exclude_words"] = await ask_words("Кроме постов с любым из слов", rt.get("exclude_words", []))
    print(f"Типы: {types_label(rt['types'])}. Сохранено.")


async def edit_notify(client, cfg: dict) -> None:
    while True:
        print(f"\nУведомления в Telegram, когда пересылка или пакет закончились или остановились: "
              f"{onoff(cfg['notify'])}")
        print("  1. Включить/выключить")
        print(f"  2. Куда: {'бот (со звуком)' if cfg['notify_bot_token'] else cfg['notify_to']}")
        print("  3. Отправить пробное уведомление")
        ans = await ask("Номер, Enter — готово: ")
        if not ans:
            return
        if ans == "1":
            cfg["notify"] = not cfg["notify"]
        elif ans == "2":
            print("  me — в «Избранное» (придёт без звука, ведь это вы пишете себе);\n"
                  "  @username или id — в этот чат;\n"
                  "  бот — чтобы уведомление приходило со звуком: создайте бота у @BotFather,\n"
                  "        напишите своему боту /start и введите сюда его токен.")
            v = await ask("me / @username / id / токен бота (Enter — оставить): ")
            if v:
                if ":" in v and v.split(":")[0].isdigit():
                    cfg["notify_bot_token"] = v
                else:
                    cfg["notify_bot_token"] = ""
                    cfg["notify_to"] = v
        elif ans == "3":
            if await notify(client, cfg, "Это пробное уведомление. Всё работает.", force=True):
                print("Отправлено, проверьте Telegram.")
            continue
        save_config(cfg)


def _scheduler_cmd(kind: str, value: str = "") -> list[str]:
    bat = str(BASE_DIR / "scheduled.bat")
    base = ["schtasks", "/Create", "/F", "/TN", TASK_NAME, "/TR", f'"{bat}"']
    if kind == "daily":
        return base + ["/SC", "DAILY", "/ST", value]
    return base + ["/SC", "HOURLY", "/MO", value]


def _run(cmd: list[str]) -> bool:
    print("  > " + " ".join(cmd))
    if os.name != "nt":
        print("  (это команда для Windows, здесь не запускаю)")
        return False
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, encoding="oem", errors="replace")
    except OSError as e:
        print(f"Не удалось запустить: {e}")
        return False
    out = (r.stdout + r.stderr).strip()
    if out:
        print("  " + out)
    return r.returncode == 0


def _startup_dir():
    appdata = os.environ.get("APPDATA")
    if not appdata:
        return None
    from pathlib import Path
    return Path(appdata) / "Microsoft" / "Windows" / "Start Menu" / "Programs" / "Startup"


async def edit_auto(cfg: dict) -> None:
    while True:
        task = "чаты папки «%s» (как пункт 14)" % cfg["source_folder"] if cfg["auto_task"] == "folder" \
            else "источник из пункта 1 во всех получателей"
        print("\nЗапуск без меню (scheduled.bat или start.bat --auto) берёт всё из config.ini.")
        print(f"  1. Что пересылать: {task}")
        print(f"  2. Живой режим после пересылки: {onoff(cfg['auto_live'])}")
        print(f"  3. Как часто проверять новые в живом режиме: {fmt_duration(cfg['live_interval'])}")
        print("  4. Создать задачу в планировщике Windows: каждый день в заданное время")
        print("  5. Создать задачу в планировщике Windows: каждые N часов")
        print("  6. Запускать при входе в Windows (удобно для живого режима)")
        print("  7. Удалить задачу планировщика и запуск при входе")
        ans = await ask("Номер, Enter — готово: ")
        if not ans:
            return
        if ans == "1":
            v = await ask("1 — источник (пункт 1), 2 — пакет из папки (пункт 14): ")
            if v in ("1", "2"):
                cfg["auto_task"] = "folder" if v == "2" else "source"
                if v == "2" and not cfg["source_folder"]:
                    print("Папку и чаты выберите один раз в пункте 14 меню — выбор запомнится.")
        elif ans == "2":
            cfg["auto_live"] = not cfg["auto_live"]
            if cfg["auto_live"]:
                print("Программа будет работать, пока её не закроют. Не запускайте её по расписанию "
                      "часто: если она уже работает, второй запуск просто завершится.")
        elif ans == "3":
            cfg["live_interval"] = await ask_number("Секунд между проверками, 10..3600",
                                                    cfg["live_interval"], 10, 3600)
        elif ans == "4":
            v = await ask("Время, например 09:30: ")
            parts = v.split(":")
            if len(parts) == 2 and all(p.isdigit() for p in parts) and int(parts[0]) < 24 \
                    and int(parts[1]) < 60:
                if _run(_scheduler_cmd("daily", f"{int(parts[0]):02d}:{int(parts[1]):02d}")):
                    print(f"Готово: задача «{TASK_NAME}» в планировщике Windows.")
            else:
                print("Не понял время.")
        elif ans == "5":
            v = await ask("Через сколько часов повторять (1..23): ")
            if v.isdigit() and 1 <= int(v) <= 23:
                if _run(_scheduler_cmd("hourly", v)):
                    print(f"Готово: задача «{TASK_NAME}» в планировщике Windows.")
            else:
                print("Нужно число от 1 до 23.")
        elif ans == "6":
            d = _startup_dir()
            if d is None or not d.exists():
                print("Не нашёл папку автозагрузки Windows.")
            else:
                (d / STARTUP_BAT).write_text(
                    f'@echo off\r\nstart "Telegram forwarder" /min "{BASE_DIR / "scheduled.bat"}"\r\n',
                    encoding="cp866", errors="replace")
                print(f"Готово: программа будет запускаться при входе в Windows ({d / STARTUP_BAT}).")
        elif ans == "7":
            _run(["schtasks", "/Delete", "/F", "/TN", TASK_NAME])
            d = _startup_dir()
            if d is not None and (d / STARTUP_BAT).exists():
                (d / STARTUP_BAT).unlink()
                print("Запуск при входе в Windows убран.")
        save_config(cfg)


SETTINGS_MENU = """
Настройки:
  1. Порции и паузы: по {batch_size} сообщ., пауза {batch_pause}, между чатами пакета {chat_pause}
  2. Фильтр по датам: {dates}
  3. Фильтр по словам: {words}
  4. Пересылка или копирование: {mode}
  5. Правка текста при копировании: {rules}
  6. Пропуск дублей медиа (одно фото/видео в получателя только один раз): {dups}
  7. Запомнить медиа, которые уже есть в получателе (для пропуска дублей)
  8. Дополнительные получатели и правила: {routes}
  9. Уведомления в Telegram: {notify}
 10. Запуск без меню и по расписанию: {auto}
 11. Сохранять ответы (reply) в получателе: {replies}
  0. Назад"""


async def settings_menu(client, cfg: dict, dst) -> None:
    while True:
        f = main_filter(cfg)
        dates = f.dates_label()
        words = []
        if f.include_words:
            words.append("только со словами: " + ", ".join(f.include_words))
        if f.exclude_words:
            words.append("без слов: " + ", ".join(f.exclude_words))
        print(SETTINGS_MENU.format(
            batch_size=cfg["batch_size"], batch_pause=fmt_duration(cfg["batch_pause"]),
            chat_pause=fmt_duration(cfg["chat_pause"]), dates=dates,
            words="; ".join(words) or "нет",
            mode="копирование" if cfg["mode"] == "copy" else "пересылка",
            rules=rules_label(cfg["copy_rules"]), dups=onoff(cfg["skip_duplicates"]),
            routes=f"{len(cfg['routes'])}" if cfg["routes"] else "нет",
            notify=onoff(cfg["notify"]), replies=onoff(cfg.get("keep_replies")),
            auto=("пакет из папки" if cfg["auto_task"] == "folder" else "источник")
                 + (" + живой режим" if cfg["auto_live"] else "")))
        ans = await ask("\nВыберите пункт: ")
        if ans in ("", "0"):
            return
        if ans == "1":
            await edit_pauses(cfg)
        elif ans == "2":
            await edit_dates(cfg)
        elif ans == "3":
            await edit_words(cfg)
        elif ans == "4":
            await edit_mode(cfg)
        elif ans == "5":
            await edit_copy_rules(cfg)
        elif ans == "6":
            cfg["skip_duplicates"] = not cfg["skip_duplicates"]
            save_config(cfg)
            print(f"Пропуск дублей: {onoff(cfg['skip_duplicates'])}.")
            if cfg["skip_duplicates"]:
                print("Программа помнит только то, что отправила сама после включения. Чтобы не "
                      "повторить то, что уже лежит в получателе, выполните пункт 7.")
        elif ans == "7":
            await learn_dups(client, cfg, dst)
        elif ans == "8":
            await edit_routes(client, cfg, dst)
        elif ans == "9":
            await edit_notify(client, cfg)
        elif ans == "10":
            await edit_auto(cfg)
        elif ans == "11":
            cfg["keep_replies"] = not cfg.get("keep_replies")
            save_config(cfg)
            print(f"Сохранять ответы: {onoff(cfg['keep_replies'])}.")
            if cfg["keep_replies"]:
                print("Если в источнике сообщение — ответ на другое, в получателе оно тоже будет "
                      "ответом на свою копию. Работает для сообщений, пересланных после включения.\n"
                      "Посты-ответы отправляются отдельными запросами, поэтому в группах с "
                      "обсуждениями пересылка станет медленнее.")
        else:
            print("Нет такого пункта.")
