"""Список групп, каналов, чатов с ботами и папок Telegram, сохранённый в chats_cache.json.

Загружать все диалоги из Telegram долго, поэтому список загружается один раз
и потом берётся из файла. Обновить его: пункт 13 меню или «обновить» в списке чатов."""
from __future__ import annotations

import json
from dataclasses import asdict, dataclass, field
from datetime import datetime

from telethon import TelegramClient, functions
from telethon.errors import RPCError
from telethon.tl.types import (Channel, DialogFilter, DialogFilterChatlist, InputPeerChannel,
                               InputPeerChat, InputPeerUser, User)

from .paths import CACHE_PATH, SaveError, atomic_write_text

CACHE_VERSION = 2  # 2: добавлены личные чаты с ботами
REFRESH_WORDS = ("обновить", "refresh")  # ввод в списке чатов/папок


@dataclass
class CachedChat:
    """Группа, канал или чат с ботом из сохранённого списка."""
    id: int            # «полный» id, как в config.ini (-100... для каналов и супергрупп)
    name: str
    kind: str          # «канал» / «группа» / «бот»
    raw_id: int        # id без префикса, для запроса в Telegram
    access_hash: int | None = None  # None у обычных (не супер-) групп

    def input_peer(self):
        if self.kind == "бот":
            return InputPeerUser(self.raw_id, self.access_hash or 0)
        if self.access_hash is None:
            return InputPeerChat(self.raw_id)
        return InputPeerChannel(self.raw_id, self.access_hash)


@dataclass
class ChatCache:
    saved: str = ""                                   # когда загружен, ISO-время
    chats: list[CachedChat] = field(default_factory=list)
    folders: list[tuple[str, list[int]]] = field(default_factory=list)  # (название, [id])

    def saved_label(self) -> str:
        try:
            return datetime.fromisoformat(self.saved).strftime("%d.%m.%Y %H:%M")
        except ValueError:
            return "?"

    def by_id(self, chat_id: int) -> CachedChat | None:
        return next((c for c in self.chats if c.id == chat_id), None)

    def folder_chats(self, title: str) -> list[CachedChat]:
        ids = next((ids for t, ids in self.folders if t == title), [])
        index = {c.id: c for c in self.chats}
        return [index[i] for i in ids if i in index]


def is_bot_chat(entity) -> bool:
    return isinstance(entity, User) and bool(entity.bot)


_memory: ChatCache | None = None  # уже прочитанный файл, чтобы не читать его каждый раз
_file_read = False


def _cached_chat(d) -> CachedChat:
    ent = d.entity
    if isinstance(ent, Channel):
        return CachedChat(d.id, d.name or str(ent.id), "канал" if ent.broadcast else "группа",
                          ent.id, ent.access_hash)
    if isinstance(ent, User):
        name = d.name or str(ent.id)
        if ent.username:
            name += f" (@{ent.username})"
        return CachedChat(d.id, name, "бот", ent.id, ent.access_hash)
    return CachedChat(d.id, d.name or str(ent.id), "группа", ent.id)


def _read_file() -> ChatCache | None:
    try:
        data = json.loads(CACHE_PATH.read_text(encoding="utf-8"))
        if data.get("version") != CACHE_VERSION:
            return None
        return ChatCache(
            saved=data["saved"],
            chats=[CachedChat(**c) for c in data["chats"]],
            folders=[(f["title"], [int(i) for i in f["chats"]]) for f in data["folders"]],
        )
    except FileNotFoundError:
        return None
    except (OSError, ValueError, KeyError, TypeError) as e:
        print(f"Файл {CACHE_PATH.name} повреждён ({e}), загружу список заново.")
        return None


def _write_file(cache: ChatCache) -> None:
    data = {
        "version": CACHE_VERSION,
        "saved": cache.saved,
        "chats": [asdict(c) for c in cache.chats],
        "folders": [{"title": t, "chats": ids} for t, ids in cache.folders],
    }
    try:
        atomic_write_text(CACHE_PATH, json.dumps(data, ensure_ascii=False, indent=1))
    except SaveError as e:
        # Не страшно: список просто загрузится заново в следующий раз.
        print(f"Не удалось сохранить список чатов: {e}")


async def refresh_cache(client: TelegramClient) -> ChatCache:
    """Загружает из Telegram все группы, каналы, чаты с ботами и папки и сохраняет в файл."""
    from .folders import folder_members  # здесь, чтобы не было циклического импорта

    global _memory
    from .network import net_call
    print("\nЗагружаю из Telegram список групп, каналов, ботов и папок...")
    dialogs = [d for d in await net_call(client, lambda: client.get_dialogs())
               if d.is_group or d.is_channel or is_bot_chat(d.entity)]
    res = await net_call(client, lambda: client(functions.messages.GetDialogFiltersRequest()))
    filters = [f for f in getattr(res, "filters", res)
               if isinstance(f, (DialogFilter, DialogFilterChatlist))]
    cache = ChatCache(
        saved=datetime.now().isoformat(timespec="seconds"),
        chats=[_cached_chat(d) for d in dialogs],
        folders=folder_members(filters, dialogs),
    )
    _write_file(cache)
    _memory = cache
    bots = sum(c.kind == "бот" for c in cache.chats)
    print(f"Сохранено: {len(cache.chats) - bots} групп и каналов, {bots} чатов с ботами, "
          f"{len(cache.folders)} папок.")
    return cache


async def get_cache(client: TelegramClient) -> ChatCache:
    """Сохранённый список; если его ещё нет — загружает из Telegram."""
    cache = peek_cache()
    if cache is None:
        return await refresh_cache(client)
    return cache


def peek_cache() -> ChatCache | None:
    """Сохранённый список без обращения к Telegram (None, если его нет)."""
    global _memory, _file_read
    if _memory is None and not _file_read:
        _file_read = True  # файл читаем один раз за запуск, дальше — из памяти
        _memory = _read_file()
    return _memory


async def open_chat(client: TelegramClient, chat: CachedChat):
    """Полные данные чата из Telegram (одним коротким запросом). None, если не открылся."""
    try:
        return await client.get_entity(chat.input_peer())
    except (ValueError, RPCError) as e:
        print(f"Не удалось открыть «{chat.name}»: {e}\n"
              "Возможно, вы вышли из этого чата. Обновите список (пункт 13 меню).")
        return None
