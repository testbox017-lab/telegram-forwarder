"""Отправка одной порции и разбор ошибок, при которых пересылку надо остановить.

Порция состоит из постов (Unit): одно сообщение или целый альбом. Альбом всегда
отправляется одним запросом, поэтому в получателе он остаётся альбомом —
и при пересылке, и при копировании, и при повторе после сбоя."""
from __future__ import annotations

import asyncio
from dataclasses import dataclass, field

from telethon import errors, functions, helpers, types, utils
from telethon.errors import ChatForwardsRestrictedError, RPCError

from .console import CON, LOG
from .network import forward_ids, input_peer, net_call, new_ids, reply_header, send_idempotent


# Ошибки, которые касаются не отдельного сообщения, а чата или аккаунта целиком.
# При них пересылку надо остановить, а не пропускать сообщения одно за другим.
FATAL_ERRORS = {
    errors.PeerIdInvalidError: "Telegram не принимает получателя. Чаще всего группу "
                               "преобразовали в супергруппу, удалили, или вас из неё удалили",
    errors.ChatIdInvalidError: "получатель больше не существует в прежнем виде "
                               "(возможно, группа стала супергруппой)",
    errors.ChannelInvalidError: "чат недоступен",
    errors.ChannelPrivateError: "чат стал закрытым или вас из него удалили",
    errors.ChatWriteForbiddenError: "вам запрещено писать в получателя",
    errors.ChatAdminRequiredError: "для отправки нужны права администратора",
    errors.UserBannedInChannelError: "вам ограничили отправку сообщений",
    errors.ChatRestrictedError: "чат ограничен",
    errors.ChatSendMediaForbiddenError: "в получателе запрещено отправлять медиа",
    errors.ChatSendPlainForbiddenError: "в получателе запрещено отправлять текст",
    errors.ChatGuestSendForbiddenError: "сначала нужно вступить в чат",
    errors.PeerFloodError: "Telegram временно ограничил ваш аккаунт за слишком частые "
                           "отправки (подождите несколько часов)",
}
# В получателе запрещён отдельный тип (фото, видео...): сообщение не уйдёт, но остальные — да.
# Такие посты запоминаются, и их можно дослать (пункт 10), когда запрет снимут.
TYPE_FORBIDDEN = {n: t for n, t in (
    ("ChatSendPhotosForbiddenError", "фото"), ("ChatSendVideosForbiddenError", "видео"),
    ("ChatSendDocsForbiddenError", "файлы"), ("ChatSendAudiosForbiddenError", "аудио"),
    ("ChatSendVoicesForbiddenError", "голосовые"), ("ChatSendRoundvideosForbiddenError", "кружки"),
    ("ChatSendStickersForbiddenError", "стикеры"), ("ChatSendGifsForbiddenError", "GIF"),
    ("ChatSendPollForbiddenError", "опросы"), ("ChatSendInlineForbiddenError", "сообщения ботов"),
) if hasattr(errors, n)}
MAX_FAILS_IN_ROW = 5
FILE_REF_ERRORS = (errors.FileReferenceExpiredError, errors.FileReferenceInvalidError,
                   errors.FileReferenceEmptyError)


class StopForwarding(Exception):
    """Пересылку нужно остановить. last_ok — последний успешно пересланный id в порции,
    failed — id, которые до остановки не удалось отправить."""

    def __init__(self, reason: str, last_ok: int | None = None, failed: list[int] | None = None):
        super().__init__(reason)
        self.reason = reason
        self.last_ok = last_ok
        self.failed = list(failed or [])


def fatal_reason(e: Exception) -> str | None:
    for cls, text in FATAL_ERRORS.items():
        if isinstance(e, cls):
            return text
    return None


def error_text(e: Exception) -> str:
    """Понятная причина, почему пост не отправился."""
    what = TYPE_FORBIDDEN.get(type(e).__name__)
    if what:
        return f"в получателе запрещено отправлять {what}"
    if isinstance(e, (errors.MediaCaptionTooLongError, errors.MessageTooLongError)):
        return "слишком длинный текст"
    return str(e)


@dataclass
class Unit:
    """Пост: одно сообщение или альбом (несколько сообщений с общим grouped_id)."""
    msgs: list
    # Для копирования с правкой текста: [(текст, оформление)] на каждое сообщение.
    # None — отправить как есть (переслать, или скопировать без изменений).
    edited: list[tuple[str, list]] | None = None
    keys: list[str] = field(default_factory=list)  # ключи медиа для пропуска дублей
    reply_to: int | None = None  # id в источнике, ответом на которое был пост

    @property
    def ids(self) -> list[int]:
        return [m.id for m in self.msgs]


def _input_media(msg):
    """InputMedia для повторной отправки того же файла (без скачивания). None — нельзя."""
    media = getattr(msg, "media", None)
    if media is None or isinstance(media, types.MessageMediaWebPage):
        return None
    try:
        return utils.get_input_media(media)
    except TypeError:
        return False


async def copy_unit(client, dst, src, unit: Unit, on_wait, reply_to: int | None = None,
                    _retry: bool = True) -> dict[int, int]:
    """Отправляет пост заново (копия) с изменённым текстом.
    Возвращает {id в источнике: id в получателе}."""
    peer = await input_peer(client, dst)
    what = f"#{unit.ids[0]}" + (f"..#{unit.ids[-1]}" if len(unit.ids) > 1 else "")
    medias = [_input_media(m) for m in unit.msgs]
    if any(m is False for m in medias) or (len(unit.msgs) > 1 and None in medias):
        # Такое (игру, кубик, историю и т.п.) заново не отправить — копируем как есть.
        LOG.info(f"{what}: этот тип нельзя отправить заново, копирую без правки текста")
        return await forward_ids(client, dst, src, unit.ids, on_wait, drop_author=True,
                                 reply_to=reply_to)
    reply = reply_header(reply_to)
    rids = [helpers.generate_random_long() for _ in unit.msgs]
    try:
        if len(unit.msgs) == 1:
            msg, (text, ents) = unit.msgs[0], unit.edited[0]
            if medias[0] is None:
                req = functions.messages.SendMessageRequest(
                    peer=peer, message=text, entities=ents or None, random_id=rids[0],
                    reply_to=reply, invert_media=getattr(msg, "invert_media", None) or None)
            else:
                req = functions.messages.SendMediaRequest(
                    peer=peer, media=medias[0], message=text, entities=ents or None,
                    random_id=rids[0], reply_to=reply,
                    invert_media=getattr(msg, "invert_media", None) or None)
        else:
            req = functions.messages.SendMultiMediaRequest(peer=peer, reply_to=reply, multi_media=[
                types.InputSingleMedia(media=m, message=t, entities=e or None, random_id=r)
                for m, (t, e), r in zip(medias, unit.edited, rids)])
        result = await send_idempotent(client, req, on_wait, what)
        return new_ids(result, dict(zip(rids, unit.ids)))
    except FILE_REF_ERRORS:
        if not _retry:
            raise
        # Ссылка на файл устарела (сообщение прочитано давно) — перечитываем и повторяем.
        fresh = await net_call(client, lambda: client.get_messages(src, ids=unit.ids))
        if any(m is None for m in fresh):
            raise
        return await copy_unit(client, dst, src, Unit(fresh, unit.edited, unit.keys, unit.reply_to),
                               on_wait, reply_to, False)


async def _send_group(client, dst, src, group: list[Unit], copy: bool, on_wait,
                      reply_to: int | None = None) -> dict[int, int]:
    """Несколько постов подряд одним запросом (если их не надо править) или один пост с правкой."""
    if len(group) == 1 and group[0].edited is not None:
        return await copy_unit(client, dst, src, group[0], on_wait, reply_to)
    return await forward_ids(client, dst, src, [i for u in group for i in u.ids], on_wait,
                             drop_author=copy, reply_to=reply_to)


def _groups(units: list[Unit]) -> list[list[Unit]]:
    """Посты без правки текста и без ответа — одним запросом; остальные — по одному."""
    out: list[list[Unit]] = []
    for u in units:
        if u.edited is None and u.reply_to is None and out and out[-1][0].edited is None \
                and out[-1][0].reply_to is None:
            out[-1].append(u)
        else:
            out.append([u])
    return out


async def send_units(client, dst, src, units: list[Unit], on_wait, copy: bool = False,
                     id_map: dict | None = None, reply_lookup=None) -> list[int]:
    """Отправляет порцию постов по порядку. Возвращает id сообщений, которые отправить
    не удалось. Если проблема не в отдельных постах, а в чате, бросает StopForwarding.
    id_map — сюда добавляется {id в источнике: id в получателе};
    reply_lookup(id в источнике) -> id в получателе — для сохранения ответов (reply)."""
    failed: list[int] = []
    in_row, last_ok = 0, None
    groups = _groups(units)
    sent_map: dict[int, int] = id_map if id_map is not None else {}

    def reply_for(group: list[Unit]) -> int | None:
        r = group[0].reply_to
        if r is None:
            return None
        return sent_map.get(r) or (reply_lookup(r) if reply_lookup else None)

    async def send(group: list[Unit]):
        sent_map.update(await _send_group(client, dst, src, group, copy, on_wait, reply_for(group)))

    def stop(reason: str, e: Exception):
        return StopForwarding(reason, last_ok, failed)

    def fail(u_ids: list[int], e: Exception):
        nonlocal in_row
        failed.extend(u_ids)
        in_row += 1
        CON.say(f"Не удалось отправить #{u_ids[0]}: {error_text(e)} (можно дослать, пункт 10)")
        LOG.info(f"#{u_ids[0]}..#{u_ids[-1]}: {e}")
        if in_row >= MAX_FAILS_IN_ROW:
            raise stop(f"{MAX_FAILS_IN_ROW} постов подряд не отправляются ({error_text(e)})", e) from e

    try:
        for gi, group in enumerate(groups):
            ids = [i for u in group for i in u.ids]
            if gi:
                await asyncio.sleep(1)  # между отдельными запросами внутри порции
            try:
                await send(group)
                LOG.info(f"{'Скопировано' if copy else 'Переслано'} {len(ids)}: #{ids[0]}..#{ids[-1]}")
                in_row, last_ok = 0, ids[-1]
                continue
            except ChatForwardsRestrictedError:
                raise
            except RPCError as e:
                reason = fatal_reason(e)
                if reason:
                    LOG.info(f"Порция #{ids[0]}..#{ids[-1]}: {e}")
                    raise stop(reason, e) from e
                if len(group) == 1:
                    fail(ids, e)
                    continue
                # Порция целиком не прошла: пробуем по одному посту, чтобы пропустить
                # только проблемные. Альбом при этом не разрывается.
                LOG.info(f"Порция #{ids[0]}..#{ids[-1]} не прошла ({e}), отправляю по одному посту")
            for u in group:
                try:
                    await send([u])
                    in_row, last_ok = 0, u.ids[-1]
                except ChatForwardsRestrictedError:
                    raise
                except RPCError as e2:
                    reason = fatal_reason(e2)
                    if reason:
                        raise stop(reason, e2) from e2
                    fail(u.ids, e2)
                await asyncio.sleep(1)
    except ChatForwardsRestrictedError as e:
        # Источник запретил пересылку посреди порции: запоминаем, что успело уйти.
        e.last_ok, e.failed = last_ok, failed
        raise
    return failed
