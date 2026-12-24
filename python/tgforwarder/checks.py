"""Проверка доступа к источнику и получателю."""
from __future__ import annotations

from telethon import TelegramClient

from .chats import can_post, chat_kind, chat_title


async def check(client: TelegramClient, src, dst) -> bool:
    me = await client.get_me()
    print(f"\nВход выполнен: {chat_title(me)} (@{me.username or '-'})\n")
    ok = True

    if src is None:
        print("[ИСТОЧНИК] не выбран или не найден")
        ok = False
    else:
        total = (await client.get_messages(src, limit=0)).total
        oldest = await client.get_messages(src, limit=1, reverse=True)
        newest = await client.get_messages(src, limit=1)
        print(f"[ИСТОЧНИК] {chat_title(src)} ({chat_kind(src)})")
        print(f"  Сообщений в истории: {total}")
        if oldest:
            print(f"  Самое старое: #{oldest[0].id} от {oldest[0].date:%Y-%m-%d %H:%M}")
            print(f"  Самое новое:  #{newest[0].id} от {newest[0].date:%Y-%m-%d %H:%M}")
        if getattr(src, "noforwards", False):
            print("  ВНИМАНИЕ: в источнике запрещена пересылка (защищённый контент).")
            ok = False
        else:
            print("  Пересылка из источника разрешена.")

    print()
    if dst is None:
        print("[ПОЛУЧАТЕЛЬ] не выбран или не найден")
        ok = False
    else:
        allowed, reason = await can_post(client, dst)
        print(f"[ПОЛУЧАТЕЛЬ] {chat_title(dst)} ({chat_kind(dst)})")
        print(f"  Отправка сообщений: {'можно' if allowed else 'НЕЛЬЗЯ'} ({reason})")
        ok = ok and allowed

    print("\nИтог: " + ("всё готово к пересылке." if ok else "есть проблемы, см. выше."))
    return ok


async def ready(client, src, dst) -> bool:
    if getattr(src, "noforwards", False):
        print("В источнике запрещена пересылка, Telegram не даст переслать сообщения.")
        return False
    allowed, reason = await can_post(client, dst)
    if not allowed:
        print(f"Нельзя писать в получателя: {reason}.")
        return False
    return True
