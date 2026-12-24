"""Чаты: названия, поиск, выбор из списка, права на отправку."""
from __future__ import annotations

from telethon import TelegramClient, utils
from telethon.errors import RPCError
from telethon.tl.types import Channel, Chat, PeerChannel, PeerChat, User

from .chatcache import REFRESH_WORDS, get_cache, open_chat, peek_cache, refresh_cache
from .config import save_config
from .console import CON, ask
from .network import net_call
from .state import load_state, save_state


def chat_title(entity) -> str:
    if isinstance(entity, User):
        return " ".join(filter(None, [entity.first_name, entity.last_name])) or str(entity.id)
    return getattr(entity, "title", None) or str(entity.id)


def chat_kind(entity) -> str:
    if isinstance(entity, Channel):
        return "канал" if entity.broadcast else "группа"
    if isinstance(entity, Chat):
        return "группа"
    if isinstance(entity, User) and entity.bot:
        return "бот"
    return "личный чат"


def _looks_like_link(text: str) -> bool:
    low = text.lower()
    return low.startswith("@") or "t.me/" in low or "telegram.me/" in low


async def open_by_link(client: TelegramClient, text: str):
    """Чат по @username или ссылке t.me/... (например, бот, которого нет в списке)."""
    try:
        return await client.get_entity(text.strip())
    except (ValueError, RPCError) as e:
        print(f"Не удалось найти «{text}»: {e}")
        return None


async def resolve_chat(client: TelegramClient, value: str):
    """Находит чат по @username, ссылке или числовому id. None, если не задан или не найден."""
    if not value:
        return None
    try:
        ref = int(value)
    except ValueError:
        ref = value
    try:
        return await net_call(client, lambda: client.get_entity(ref))
    except RPCError as e:
        # Например, вас удалили из чата или он стал закрытым: не падаем, просто «не выбран».
        print(f"Не удалось открыть чат {value}: {e}")
        return None
    except ValueError:
        pass
    # Числовой id ещё не в кэше сессии. Сначала ищем в сохранённом списке чатов,
    # и только если там нет — загружаем список диалогов из Telegram.
    cache = peek_cache()
    known = cache.by_id(ref) if cache and isinstance(ref, int) else None
    if known:
        try:
            return await net_call(client, lambda: client.get_entity(known.input_peer()))
        except (ValueError, RPCError):
            pass
    try:
        await refresh_cache(client)  # заодно обновит сохранённый список
        return await net_call(client, lambda: client.get_entity(ref))
    except (ValueError, RPCError) as e:
        print(f"Не удалось найти чат {value}: {e}")
        return None


async def refresh_target(client: TelegramClient, cfg: dict, dst):
    """Обычную группу Telegram может преобразовать в супергруппу: у неё появляется
    новый id, а старый перестаёт принимать сообщения. Находим новую и переключаемся,
    сохраняя прогресс пересылки."""
    if not isinstance(dst, Chat):
        return dst
    try:
        fresh = await client.get_entity(PeerChat(dst.id))
    except (ValueError, RPCError):
        return dst
    moved = getattr(fresh, "migrated_to", None)
    if not moved or not hasattr(moved, "channel_id"):
        return fresh
    try:
        new = await client.get_entity(moved)  # InputChannel с access_hash, кэш не нужен
    except (ValueError, RPCError):
        try:
            new = await client.get_entity(PeerChannel(moved.channel_id))
        except (ValueError, RPCError):
            CON.say(f"Группа «{chat_title(dst)}» стала супергруппой, но открыть её не удалось. "
                    "Выберите получателя заново (пункт 2).")
            return dst
    from . import msgmap
    from .dedupe import SEEN
    state = load_state()
    old_tail, new_tail = f"->{dst.id}", f"->{new.id}"
    for store in (state, state.get("_skipped", {}), state.get("_failed", {})):
        for k in list(store):
            if k.endswith(old_tail):
                store.setdefault(k[: -len(old_tail)] + new_tail, store[k])
    save_state(state)
    # Список уже отправленных медиа (пропуск дублей) переходит вместе с получателем.
    old_seen = SEEN.for_dst(str(dst.id))
    if old_seen:
        SEEN.for_dst(str(new.id)).update(old_seen)
        SEEN.save()
    msgmap.forget_target(old_tail)
    cfg["target"] = str(utils.get_peer_id(new))
    save_config(cfg)
    CON.say(f"Группа «{chat_title(dst)}» была преобразована в супергруппу. "
            "Переключаюсь на неё, прогресс пересылки сохранён.")
    return new


async def can_post(client: TelegramClient, entity) -> tuple[bool, str]:
    """Можно ли с нашего аккаунта отправлять сообщения в чат."""
    if isinstance(entity, User):
        return True, "личный чат"
    if getattr(entity, "left", False):
        return False, "вы не состоите в этом чате"
    try:
        # net_call: при обрыве сети или сбое Telegram ждём и повторяем, а не отвечаем
        # «писать нельзя» — иначе короткий обрыв останавливал бы пакет и живой режим.
        perms = await net_call(client, lambda: client.get_permissions(entity, "me"))
    except Exception as e:  # noqa: BLE001
        return False, f"не удалось получить права: {e}"
    if perms.is_banned:
        return False, "вы заблокированы в этом чате"
    if perms.is_creator:
        return True, "вы создатель"
    if isinstance(entity, Channel) and entity.broadcast:
        if perms.post_messages:
            return True, "вы админ с правом публикации"
        return False, "это канал, а вы не админ с правом публикации"
    if perms.is_admin:
        return True, "вы админ"
    banned = getattr(entity, "default_banned_rights", None)
    if banned is not None and banned.send_messages:
        return False, "в группе участникам запрещено писать"
    return True, "вы участник"


async def pick_chat(client: TelegramClient, what: str, query: str = "", on_query=None,
                    dialogs=None, bots: bool = True):
    """Список ваших групп, каналов и чатов с ботами с номерами. Возвращает чат или None.

    Список берётся из сохранённого файла (chats_cache.json), а не из Telegram каждый раз.
    query - начальный фильтр по названию; on_query(q) вызывается при каждом новом фильтре.
    dialogs - готовый список (например, чаты одной папки); если не задан, берутся все.
    bots - показывать ли чаты с ботами (для получателя не нужны).
    Можно ввести и @username или ссылку t.me/..., тогда чат ищется прямо в Telegram."""
    in_folder = dialogs is not None
    cache = await get_cache(client)
    if not in_folder:
        dialogs = cache.chats
    if not bots:
        dialogs = [d for d in dialogs if d.kind != "бот"]
    if not dialogs:
        print("Не найдено ни одной группы или канала. "
              "Если вы недавно вступили в группу, обновите список (пункт 13 меню).")
        if in_folder:
            return None
        ans = await ask("Можно ввести @username или ссылку t.me/... (Enter — отмена): ")
        return await open_by_link(client, ans) if ans and _looks_like_link(ans) else None
    page = 40
    while True:
        shown = [d for d in dialogs if query.lower() in d.name.lower()]
        print(f"\n{what}" + (f" (поиск: «{query}»)" if query else "")
              + f", список от {cache.saved_label()}:")
        for i, d in enumerate(shown[:page], 1):
            print(f"  {i:>2}. {d.name}  [{d.kind}]")
        if not shown:
            print("  ничего не найдено")
        elif len(shown) > page:
            print(f"  ... и ещё {len(shown) - page}. Введите часть названия, чтобы найти нужный.")
        hint = "" if in_folder else ", «обновить» — загрузить из Telegram заново"
        ans = await ask(f"\nНомер чата, часть названия для поиска, @username{hint}, "
                        "или Enter для отмены: ")
        if not ans:
            return None
        if not in_folder and ans.lower() in REFRESH_WORDS:
            cache = await refresh_cache(client)
            dialogs = [d for d in cache.chats if bots or d.kind != "бот"]
            continue
        if _looks_like_link(ans):
            entity = await open_by_link(client, ans)
            if entity is not None:
                return entity
            continue
        if ans.isdigit() and 1 <= int(ans) <= min(len(shown), page):
            entity = await open_chat(client, shown[int(ans) - 1])
            if entity is None:
                continue
            return entity
        if ans.isdigit() and shown and not any(ans in d.name for d in dialogs):
            print(f"Нет чата с номером {ans}. Выберите от 1 до {min(len(shown), page)}.")
            continue
        query = "" if ans == "*" else ans
        if on_query and query:
            on_query(query)
