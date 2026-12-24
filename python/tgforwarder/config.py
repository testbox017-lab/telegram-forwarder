"""Настройки программы: config.ini."""
from __future__ import annotations

import configparser
import sys

from .console import ask
from .filters import date_to_str, parse_date, parse_words, words_to_str
from .msgtypes import MSG_TYPES, parse_types, types_to_str
from .paths import CONFIG_PATH, atomic_write_text
from .textedit import TextRules, parse_replace, replace_to_str


CONFIG_TEMPLATE = """\
; Настройки пересылки. Всё это удобнее менять в меню программы (пункт 16 «Настройки»).

[telegram]
; Ключи с https://my.telegram.org
api_id = {api_id}
api_hash = {api_hash}
; Файл сессии ({session}.session) даёт доступ к аккаунту, никому его не передавайте.
session = {session}

[chats]
; @username, ссылка https://t.me/... или числовой id (-100...)
source = {source}
target = {target}
; Последний фильтр (поиск по названию) при выборе источника, пункт 11 меню
source_filter = {source_filter}
; Последняя папка Telegram, из которой выбирали источник (пункты 12 и 14 меню)
source_folder = {source_folder}
; Какие чаты папки пересылать пакетом (id через запятую; пусто — все чаты папки)
batch_chats = {batch_chats}

[forwarding]
; Сколько сообщений в одной порции (10..100)
batch_size = {batch_size}
; Пауза между порциями, в секундах
batch_pause = {batch_pause:g}
; Пауза между чатами в пакетном режиме (пункт 14), в секундах
chat_pause = {chat_pause:g}
; Отмечать пересланные сообщения прочитанными в источнике (yes/no)
mark_read = {mark_read_str}
; Какие типы пересылать: all или через запятую из списка:
; text, photo, video, gif, voice, video_note, audio, document, sticker, poll, location, contact, other
types = {types_str}
; forward — пересылать с пометкой «Переслано из…»; copy — копировать без пометки
mode = {mode}
; Не отправлять в получателя одно и то же фото/видео/файл второй раз (yes/no)
skip_duplicates = {skip_duplicates_str}
; Сохранять ответы: если в источнике сообщение — ответ на другое, в получателе тоже (yes/no)
keep_replies = {keep_replies_str}

[filters]
; Только сообщения с этой даты и по эту дату включительно (2024-03-01), пусто — без ограничения
date_from = {date_from_str}
date_to = {date_to_str}
; Только посты, где есть хотя бы одно из слов (через запятую), пусто — все
include_words = {include_words_str}
; Пропускать посты, где есть любое из этих слов (через запятую)
exclude_words = {exclude_words_str}

[copy]
; Только для mode = copy. Убрать весь текст и подписи (yes/no)
remove_text = {remove_text_str}
; Убрать ссылки (yes/no)
remove_links = {remove_links_str}
; Убрать @упоминания (yes/no)
remove_mentions = {remove_mentions_str}
; Замены текста: старое => новое; ещё => другое   (без учёта регистра)
replace = {replace_str}
; Подпись в конце каждого поста (\\n — новая строка), пусто — без подписи
append_text = {append_text}

[notify]
; Сообщать в Telegram, когда пересылка закончилась или остановилась (yes/no)
enabled = {notify_str}
; Куда: me — «Избранное» (без звука), или @username / id чата
to = {notify_to}
; Необязательно: токен своего бота от @BotFather — тогда сообщение придёт от бота, со звуком
bot_token = {notify_bot_token}

[auto]
; Что делать при запуске без меню (start.bat --auto или scheduled.bat):
; source — переслать источник из [chats]; folder — пакетно чаты папки source_folder
task = {auto_task}
; После пересылки остаться включённой и пересылать новые сообщения (живой режим, yes/no)
live = {auto_live_str}
; Как часто в живом режиме проверять новые сообщения, в секундах
live_interval = {live_interval:g}
"""

ROUTE_TEMPLATE = """
[route {n}]
; Дополнительный получатель и правило: какие сообщения сюда отправлять
target = {target}
title = {title}
types = {types_str}
include_words = {include_words_str}
exclude_words = {exclude_words_str}
"""

DEFAULTS = {
    "session": "forwarder", "source": "", "target": "", "source_filter": "",
    "source_folder": "", "batch_chats": [],
    "batch_size": 50, "batch_pause": 30.0, "chat_pause": 30.0, "mark_read": False,
    "types": None, "mode": "forward", "skip_duplicates": False,
    "keep_replies": False,
    "date_from": None, "date_to": None, "include_words": [], "exclude_words": [],
    "copy_rules": None,
    "notify": False, "notify_to": "me", "notify_bot_token": "",
    "auto_task": "source", "auto_live": False, "live_interval": 60.0,
    "routes": [],
}


def yn(v: bool) -> str:
    return "yes" if v else "no"


def _fill_defaults(cfg: dict) -> dict:
    for k, v in DEFAULTS.items():
        if k not in cfg:
            cfg[k] = list(v) if isinstance(v, list) else v
    if cfg.get("types") is None:
        cfg["types"] = set(MSG_TYPES)
    if cfg.get("copy_rules") is None:
        cfg["copy_rules"] = TextRules()
    return cfg


def render_config(cfg: dict) -> str:
    cfg = _fill_defaults(cfg)
    r: TextRules = cfg["copy_rules"]
    text = CONFIG_TEMPLATE.format(
        **{k: v for k, v in cfg.items() if k not in ("batch_chats",)},
        batch_chats=", ".join(str(i) for i in cfg["batch_chats"]),
        mark_read_str=yn(cfg.get("mark_read")),
        types_str=types_to_str(cfg["types"]),
        skip_duplicates_str=yn(cfg["skip_duplicates"]),
        keep_replies_str=yn(cfg["keep_replies"]),
        date_from_str=date_to_str(cfg["date_from"]), date_to_str=date_to_str(cfg["date_to"]),
        include_words_str=words_to_str(cfg["include_words"]),
        exclude_words_str=words_to_str(cfg["exclude_words"]),
        remove_text_str=yn(r.remove_text), remove_links_str=yn(r.remove_links),
        remove_mentions_str=yn(r.remove_mentions), replace_str=replace_to_str(r.replace),
        append_text=r.append.replace("\n", "\\n"),
        notify_str=yn(cfg["notify"]), auto_live_str=yn(cfg["auto_live"]),
    )
    for n, route in enumerate(cfg["routes"], 1):
        text += ROUTE_TEMPLATE.format(
            n=n, target=route["target"], title=route.get("title", ""),
            types_str=types_to_str(route.get("types") or set(MSG_TYPES)),
            include_words_str=words_to_str(route.get("include_words", [])),
            exclude_words_str=words_to_str(route.get("exclude_words", [])))
    return text


def save_config(cfg: dict) -> None:
    atomic_write_text(CONFIG_PATH, render_config(cfg))


async def first_setup() -> dict:
    print("Первый запуск: нужны ключи api_id и api_hash с https://my.telegram.org")
    print("(раздел API development tools).\n")
    while True:
        api_id = await ask("api_id: ")
        if api_id.isdigit():
            break
        print("api_id должен быть числом.")
    api_hash = ""
    while not api_hash:
        api_hash = await ask("api_hash: ")
    cfg = _fill_defaults({"api_id": int(api_id), "api_hash": api_hash})
    save_config(cfg)
    print(f"\nНастройки сохранены в {CONFIG_PATH.name}.\n")
    return cfg


def _ids(value: str) -> list[int]:
    out = []
    for part in (value or "").replace(";", ",").split(","):
        part = part.strip()
        if part.lstrip("-").isdigit():
            out.append(int(part))
    return out


def parse_config(text: str) -> dict:
    """Разбирает текст config.ini. Ключей, которых нет (старый файл), берутся по умолчанию."""
    cp = configparser.ConfigParser(interpolation=None)
    cp.read_string(text)
    g, gi, gf, gb = cp.get, cp.getint, cp.getfloat, cp.getboolean
    batch_pause = gf("forwarding", "batch_pause", fallback=30)
    cfg = {
        "api_id": gi("telegram", "api_id"),
        "api_hash": g("telegram", "api_hash").strip(),
        "session": g("telegram", "session", fallback="forwarder").strip() or "forwarder",
        "source": g("chats", "source", fallback="").strip(),
        "target": g("chats", "target", fallback="").strip(),
        "source_filter": g("chats", "source_filter", fallback="").strip(),
        "source_folder": g("chats", "source_folder", fallback="").strip(),
        "batch_chats": _ids(g("chats", "batch_chats", fallback="")),
        "batch_size": gi("forwarding", "batch_size", fallback=50),
        "batch_pause": batch_pause,
        "chat_pause": gf("forwarding", "chat_pause", fallback=batch_pause),
        "mark_read": gb("forwarding", "mark_read", fallback=False),
        "types": parse_types(g("forwarding", "types", fallback="all")),
        "mode": "copy" if g("forwarding", "mode", fallback="forward").strip().lower() == "copy"
                else "forward",
        "skip_duplicates": gb("forwarding", "skip_duplicates", fallback=False),
        "keep_replies": gb("forwarding", "keep_replies", fallback=False),
        "date_from": parse_date(g("filters", "date_from", fallback="")),
        "date_to": parse_date(g("filters", "date_to", fallback="")),
        "include_words": parse_words(g("filters", "include_words", fallback="")),
        "exclude_words": parse_words(g("filters", "exclude_words", fallback="")),
        "copy_rules": TextRules(
            remove_text=gb("copy", "remove_text", fallback=False),
            remove_links=gb("copy", "remove_links", fallback=False),
            remove_mentions=gb("copy", "remove_mentions", fallback=False),
            replace=parse_replace(g("copy", "replace", fallback="")),
            append=g("copy", "append_text", fallback="").strip().replace("\\n", "\n"),
        ),
        "notify": gb("notify", "enabled", fallback=False),
        "notify_to": g("notify", "to", fallback="me").strip() or "me",
        "notify_bot_token": g("notify", "bot_token", fallback="").strip(),
        "auto_task": "folder" if g("auto", "task", fallback="source").strip().lower() == "folder"
                     else "source",
        "auto_live": gb("auto", "live", fallback=False),
        "live_interval": max(10.0, gf("auto", "live_interval", fallback=60)),
        "routes": [],
    }
    for sec in cp.sections():
        if not sec.lower().startswith("route"):
            continue
        target = g(sec, "target", fallback="").strip()
        if not target:
            continue
        cfg["routes"].append({
            "target": target,
            "title": g(sec, "title", fallback="").strip(),
            "types": parse_types(g(sec, "types", fallback="all")),
            "include_words": parse_words(g(sec, "include_words", fallback="")),
            "exclude_words": parse_words(g(sec, "exclude_words", fallback="")),
        })
    return cfg


async def load_config(interactive: bool) -> dict:
    if not CONFIG_PATH.exists():
        if not interactive:
            sys.exit("Не найден config.ini. Запустите программу без параметров для настройки.")
        return await first_setup()
    try:
        cfg = parse_config(CONFIG_PATH.read_text(encoding="utf-8-sig"))
    except (configparser.Error, ValueError) as e:
        sys.exit(f"Ошибка в config.ini: {e}")
    if not cfg["api_hash"]:
        sys.exit("В config.ini не заполнен api_hash.")
    return cfg
