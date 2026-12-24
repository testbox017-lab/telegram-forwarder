"""Связь с Telegram: ожидание сети, FloodWait, сбои Telegram, повтор запросов без дублей."""
from __future__ import annotations

import asyncio
import time

from telethon import errors, functions, helpers, types

from .console import CON, LOG, fmt_duration, stop_hint


# «Подождите N секунд»: обычный FloodWait, медленный режим в группе-получателе (SlowMode)
# и FloodPremiumWait — у всех есть .seconds, обрабатываем одинаково.
FLOOD_WAITS = tuple(getattr(errors, n) for n in (
    "FloodWaitError", "SlowModeWaitError", "FloodPremiumWaitError") if hasattr(errors, n))

# Обрыв интернета: Telethon бросает ConnectionError (это подкласс OSError) или TimeoutError.
NET_ERRORS = (OSError, asyncio.TimeoutError)
NET_CHECK_TIMEOUT = 30  # секунд на одну попытку переподключения


async def wait_network(client, err: Exception) -> None:
    """Связь с Telegram пропала: ждём сколько угодно, пока она не вернётся,
    и переподключаемся. Программа при этом не закрывается."""
    CON.say(f"\nНет связи с Telegram ({err.__class__.__name__}: {err}).")
    CON.say("Жду, пока появится интернет... Прогресс сохранён, ничего не потеряется. "
            f"Прервать: {stop_hint()}.")
    started = time.monotonic()
    delay, last_note = 5, started
    while True:
        await asyncio.sleep(delay)
        try:
            if not client.is_connected():
                await asyncio.wait_for(client.connect(), NET_CHECK_TIMEOUT)
            await asyncio.wait_for(client.get_me(), NET_CHECK_TIMEOUT)
        except NET_ERRORS as e:
            LOG.info(f"Переподключение не удалось: {e.__class__.__name__}: {e}")
            delay = min(delay * 2, 60)
            if time.monotonic() - last_note >= 300:
                last_note = time.monotonic()
                CON.say(f"Сети всё ещё нет ({fmt_duration(last_note - started)}), продолжаю ждать...")
            continue
        CON.say(f"Связь восстановлена (не было {fmt_duration(time.monotonic() - started)}), "
                "продолжаю.")
        return


async def connect_waiting(client) -> None:
    """Подключение при запуске. Если интернета ещё нет (например, программа запущена
    при входе в Windows, а Wi-Fi не успел подключиться), ждём сколько угодно."""
    started, delay = None, 5
    while True:
        try:
            await client.connect()
            if started is not None:
                CON.say(f"Связь появилась (ждал {fmt_duration(time.monotonic() - started)}), продолжаю.")
            return
        except NET_ERRORS as e:
            if started is None:
                started = time.monotonic()
                CON.say(f"Нет связи с Telegram ({e.__class__.__name__}: {e}). Жду, пока появится "
                        f"интернет... Прервать: {stop_hint()}.")
            else:
                LOG.info(f"Подключение не удалось: {e.__class__.__name__}: {e}")
            await asyncio.sleep(delay)
            delay = min(delay * 2, 60)


# Внутренние сбои на стороне Telegram ("Telegram is having internal issues",
# WorkerBusyTooLong, RpcCallFail и т.п.). Telethon сам повторяет запрос до 5 раз
# (тот же запрос, с теми же random_id), а потом бросает последнюю ошибку
# (raise_last_call_error=True в app.py) или ValueError("Request was unsuccessful N time(s)").
TG_TROUBLE = tuple(getattr(errors, n) for n in (
    "ServerError", "RpcCallFailError", "RpcMcgetFailError", "InterdcCallErrorError",
    "TimedOutError", "InterdcCallRichErrorError") if hasattr(errors, n))
TG_TROUBLE_CATCH = (ValueError, *TG_TROUBLE)
TG_TROUBLE_MAX_DELAY = 600  # не дольше 10 минут между попытками


def is_tg_trouble(e: Exception) -> bool:
    if isinstance(e, TG_TROUBLE):
        return True
    return isinstance(e, ValueError) and str(e).startswith("Request was unsuccessful")


async def wait_telegram(attempt: int, err: Exception) -> None:
    """У Telegram внутренние неполадки: ждём с нарастающей паузой (30 с, 1 мин,
    2 мин... до 10 мин) и даём повторить тот же запрос. Программа не закрывается."""
    delay = min(30 * 2 ** attempt, TG_TROUBLE_MAX_DELAY)
    LOG.info(f"Сбой Telegram (попытка {attempt + 1}): {err.__class__.__name__}: {err}")
    CON.say(f"\nУ Telegram временные неполадки на их стороне. Жду {fmt_duration(delay)} "
            f"и повторю. Прогресс сохранён, дублей не будет. Прервать: {stop_hint()}.")
    await asyncio.sleep(delay)


async def net_call(client, make_coro):
    """Выполняет запрос к Telegram; при обрыве сети ждёт её и повторяет,
    при внутренних сбоях Telegram ждёт с нарастающей паузой и повторяет."""
    trouble = 0
    while True:
        try:
            return await make_coro()
        except FLOOD_WAITS as e:
            CON.say(f"Telegram просит подождать {fmt_duration(e.seconds + 2)} (защита от флуда), жду...")
            await asyncio.sleep(e.seconds + 2)
        except NET_ERRORS as e:
            await wait_network(client, e)
        except TG_TROUBLE_CATCH as e:
            if not is_tg_trouble(e):
                raise
            await wait_telegram(trouble, e)
            trouble += 1


async def iter_history(client, src, min_id: int, on_wait, offset_date=None, max_id: int = 0):
    """Сообщения от старых к новым после min_id (и после offset_date, если задана),
    до max_id (не включая; 0 — до самого нового).
    Если Telegram просит подождать (FloodWait) или пропал интернет, ждём и
    продолжаем чтение с того же места."""
    last = min_id
    trouble = 0
    while True:
        try:
            async for msg in client.iter_messages(src, reverse=True, min_id=last,
                                                  max_id=max_id, offset_date=offset_date):
                last = msg.id
                trouble = 0
                yield msg
            return
        except TG_TROUBLE_CATCH as e:
            if not is_tg_trouble(e):
                raise
            await wait_telegram(trouble, e)
            trouble += 1
        except FLOOD_WAITS as e:
            wait = e.seconds + 2
            on_wait(wait)
            await asyncio.sleep(wait)
        except NET_ERRORS as e:
            await wait_network(client, e)


async def send_idempotent(client, request, on_wait, what: str):
    """Отправляет запрос с заранее заданными random_id. При FloodWait ждёт и повторяет,
    при обрыве сети ждёт её и повторяет тот же запрос с теми же random_id:
    если первая попытка всё-таки дошла, Telegram ответит RANDOM_ID_DUPLICATE
    и сообщения не придут в получателя второй раз.
    Возвращает ответ Telegram (None, если отправлено ещё прошлой попыткой)."""
    trouble = 0
    while True:
        try:
            return await client(request)
        except errors.RandomIdDuplicateError:
            # random_id генерируются заново для каждой отправки, поэтому «уже использован»
            # значит одно: наша же прошлая попытка (до сбоя/обрыва) дошла. Повторять не надо.
            LOG.info(f"{what} уже были отправлены до сбоя, не повторяю")
            return None
        except FLOOD_WAITS as e:
            wait = e.seconds + 5
            on_wait(wait)
            await asyncio.sleep(wait)
        except NET_ERRORS as e:
            await wait_network(client, e)
        except TG_TROUBLE_CATCH as e:
            if not is_tg_trouble(e):
                raise
            # Запрос мог дойти, несмотря на ошибку, поэтому повторяем с теми же random_id.
            await wait_telegram(trouble, e)
            trouble += 1


async def input_peer(client, entity):
    """get_input_entity с ожиданием сети (обычно берётся из кэша сессии без запроса)."""
    return await net_call(client, lambda: client.get_input_entity(entity))


def new_ids(result, rid_to_src: dict) -> dict[int, int]:
    """Из ответа Telegram: {id в источнике: id нового сообщения в получателе}."""
    out = {}
    for u in getattr(result, "updates", None) or []:
        if isinstance(u, types.UpdateMessageID) and u.random_id in rid_to_src:
            out[rid_to_src[u.random_id]] = u.id
    return out


def reply_header(reply_to: int | None):
    return types.InputReplyToMessage(reply_to_msg_id=reply_to) if reply_to else None


async def forward_ids(client, dst, src, ids: list[int], on_wait, drop_author: bool = False,
                      reply_to: int | None = None) -> dict[int, int]:
    """Пересылает список id одним запросом (без дублей при повторах, см. send_idempotent).
    drop_author — без пометки «Переслано из…» (режим копирования).
    reply_to — id сообщения в получателе, ответом на которое сделать пересланное.
    Возвращает {id в источнике: id в получателе}, насколько Telegram их сообщил."""
    rids = [helpers.generate_random_long() for _ in ids]
    request = functions.messages.ForwardMessagesRequest(
        from_peer=await input_peer(client, src),
        id=ids,
        to_peer=await input_peer(client, dst),
        random_id=rids,
        drop_author=drop_author or None,
        reply_to=reply_header(reply_to),
    )
    result = await send_idempotent(client, request, on_wait, f"#{ids[0]}..#{ids[-1]}")
    return new_ids(result, dict(zip(rids, ids)))
