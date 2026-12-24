"""Папки Telegram (пункт 12 меню)."""
from __future__ import annotations

from datetime import datetime, timezone

from telethon import TelegramClient, utils
from telethon.tl.types import Channel, Chat, DialogFilterChatlist, User

from .chatcache import REFRESH_WORDS, get_cache, refresh_cache
from .console import ask


def folder_title(f) -> str:
    title = getattr(f.title, "text", f.title)  # в новых версиях Telegram это TextWithEntities
    return f"{f.emoticon} {title}" if getattr(f, "emoticon", None) else str(title)


def _peer_ids(peers) -> list[int]:
    ids = []
    for p in peers or []:
        try:
            ids.append(utils.get_peer_id(p))
        except (TypeError, ValueError):
            pass  # InputPeerSelf («Избранное») и т.п. — нам не нужны
    return ids


def in_folder(f, d, pinned: set[int], include: set[int], exclude: set[int]) -> bool:
    """Входит ли диалог d в папку f — по тем же правилам, что в самом Telegram."""
    pid = d.id
    if pid in pinned or pid in include:
        return True  # «всегда показывать» сильнее любых исключений
    if pid in exclude or isinstance(f, DialogFilterChatlist):
        return False  # в папке-ссылке (chatlist) только явно добавленные чаты
    ent = d.entity
    if isinstance(ent, Channel) and ent.broadcast:
        ok = bool(f.broadcasts)
    elif isinstance(ent, (Channel, Chat)):
        ok = bool(f.groups)
    elif isinstance(ent, User) and ent.bot:
        ok = bool(f.bots)
    else:
        return False
    if not ok:
        return False
    if f.exclude_archived and d.folder_id == 1:
        return False
    if f.exclude_read and not d.unread_count and not getattr(d.dialog, "unread_mark", False):
        return False
    if f.exclude_muted:
        mute = getattr(getattr(d.dialog, "notify_settings", None), "mute_until", None)
        if mute and mute > datetime.now(timezone.utc):
            return False
    return True


def folder_members(filters, dialogs) -> list[tuple[str, list[int]]]:
    """Состав папок Telegram: [(название, [id групп и каналов]), ...]."""
    folders = []
    for f in filters:
        pinned_order = _peer_ids(f.pinned_peers)
        pinned, include = set(pinned_order), set(_peer_ids(f.include_peers))
        exclude = set(_peer_ids(getattr(f, "exclude_peers", None)))
        chats = [d for d in dialogs if in_folder(f, d, pinned, include, exclude)]
        # Закреплённые в папке — сверху, в том же порядке, что в Telegram.
        pos = {pid: i for i, pid in enumerate(pinned_order)}
        chats.sort(key=lambda d: pos.get(d.id, len(pos)))
        folders.append((folder_title(f), [d.id for d in chats]))
    return folders


async def pick_folder(client: TelegramClient, last: str = ""):
    """Список папок Telegram (из сохранённого списка). Возвращает (название, чаты) или None."""
    cache = await get_cache(client)
    while True:
        folders = [(title, cache.folder_chats(title)) for title, _ in cache.folders]
        if not folders:
            print("Папок в Telegram нет. Их можно создать в настройках Telegram: «Папки с чатами».\n"
                  "Если вы их только что создали, обновите список (пункт 13 меню).")
            return None
        print(f"\nПапки Telegram (список от {cache.saved_label()}; "
              "в скобках — сколько в папке групп, каналов и ботов):")
        for i, (title, chats) in enumerate(folders, 1):
            mark = "   <- последняя" if last and title == last else ""
            print(f"  {i:>2}. {title}  ({len(chats)}){mark}")
        while True:
            ans = await ask("\nНомер папки, «обновить» — загрузить из Telegram заново, "
                            "или Enter для отмены: ")
            if not ans:
                return None
            if ans.lower() in REFRESH_WORDS:
                cache = await refresh_cache(client)
                break
            if ans.isdigit() and 1 <= int(ans) <= len(folders):
                title, chats = folders[int(ans) - 1]
                if not chats:
                    print("В этой папке нет групп, каналов и ботов. Выберите другую.")
                    continue
                return title, chats
            print("Нет папки с таким номером.")
