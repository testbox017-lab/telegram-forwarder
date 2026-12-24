"""Поддельный клиент Telegram для тестов: история сообщений в памяти, запись отправок."""
from __future__ import annotations

import asyncio
import contextlib
import io
import shutil
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

from telethon.tl import functions, types

import tgforwarder.dedupe as dedupe
import tgforwarder.msgmap as msgmap
import tgforwarder.paths as paths
import tgforwarder.state as state
from tgforwarder.config import _fill_defaults

T0 = datetime(2024, 1, 1, 12, 0, tzinfo=timezone.utc)


def photo(pid: int):
    return types.MessageMediaPhoto(photo=types.Photo(
        id=pid, access_hash=1, file_reference=b"x", date=T0, sizes=[], dc_id=2))


def video(did: int, size: int = 10_000_000):
    return types.MessageMediaDocument(document=types.Document(
        id=did, access_hash=1, file_reference=b"x", date=T0, mime_type="video/mp4", size=size,
        dc_id=2, attributes=[types.DocumentAttributeVideo(duration=5, w=10, h=10)]))


def msg(mid: int, text: str = "", media=None, gid=None, date=None, entities=None, service=False,
        reply=None):
    peer = types.PeerChannel(1)
    if service:
        return types.MessageService(id=mid, peer_id=peer, date=date or T0,
                                    action=types.MessageActionPinMessage())
    return types.Message(id=mid, peer_id=peer, date=date or T0 + timedelta(minutes=mid),
                         message=text, media=media, grouped_id=gid, entities=entities,
                         reply_to=types.MessageReplyHeader(reply_to_msg_id=reply) if reply else None)


def Chat(cid: int, title: str):
    return types.Chat(id=cid, title=title, photo=types.ChatPhotoEmpty(), participants_count=1,
                      date=T0, version=1)


class FakeClient:
    def __init__(self, history: dict):
        self.history = history  # {chat.id: [Message, ...]} по возрастанию id
        self.sent: list = []    # запросы отправки
        self.fail_once: dict = {}  # тип запроса -> исключение (бросить один раз)
        self.fail_ids: set = set()  # id, пересылка которых всегда падает
        self.next_id = 1000         # id новых сообщений в получателе
        self.calls: list = []       # все запросы (в том числе GetPeerDialogs)

    def is_connected(self):
        return True

    async def connect(self):
        pass

    async def get_me(self):
        return types.User(id=777, first_name="me")

    async def get_input_entity(self, e):
        return e

    async def get_messages(self, chat, limit=None, ids=None):
        hist = self.history.get(chat.id, [])
        if ids is not None:
            by_id = {m.id: m for m in hist}
            return [by_id.get(i) for i in ids]
        return list(reversed(hist))[:limit]

    async def iter_messages(self, chat, reverse=True, min_id=0, max_id=0, offset_date=None):
        for m in list(self.history.get(chat.id, [])):
            if m.id > min_id and (not max_id or m.id < max_id) and \
                    (offset_date is None or m.date > offset_date):
                yield m

    async def send_read_acknowledge(self, *a, **k):
        pass

    async def get_permissions(self, *a):
        class P:
            is_banned = False
            is_creator = True
        return P()

    async def __call__(self, req):
        self.calls.append(req)
        exc = self.fail_once.pop(type(req), None)
        if exc:
            raise exc
        if isinstance(req, functions.messages.GetPeerDialogsRequest):
            return self.peer_dialogs(req)
        if isinstance(req, functions.messages.ForwardMessagesRequest) and \
                self.fail_ids & set(req.id):
            from telethon import errors
            raise errors.MessageIdInvalidError(req)
        self.sent.append(req)
        # Как настоящий Telegram: новые id в получателе по random_id.
        if isinstance(req, functions.messages.SendMultiMediaRequest):
            rids = [m.random_id for m in req.multi_media]
        else:
            rids = req.random_id if isinstance(req.random_id, list) else [req.random_id]
        ups = []
        for r in rids:
            self.next_id += 1
            ups.append(types.UpdateMessageID(id=self.next_id, random_id=r))
        return types.Updates(updates=ups, users=[], chats=[], date=T0, seq=0)

    def peer_dialogs(self, req):
        dialogs = []
        for dp in req.peers:
            p = dp.peer
            cid = getattr(p, "channel_id", None) or getattr(p, "chat_id", None)
            hist = self.history.get(cid, [])
            peer = types.PeerChannel(cid) if hasattr(p, "channel_id") else types.PeerChat(cid)
            dialogs.append(SimpleNamespace(peer=peer, top_message=hist[-1].id if hist else 0))
        return SimpleNamespace(dialogs=dialogs)

    # что отправлено, в удобном виде
    def forwarded_ids(self, to=None):
        out = []
        for r in self.sent:
            if isinstance(r, functions.messages.ForwardMessagesRequest) and \
                    (to is None or r.to_peer is to):
                out.append(list(r.id))
        return out


class TempDirCase(unittest.IsolatedAsyncioTestCase):
    """Все файлы программы (state.json и т.п.) — во временной папке, паузы — мгновенные."""

    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        self._patches = [
            (state, "STATE_PATH", self.tmp / "state.json"),
            (dedupe, "SEEN_PATH", self.tmp / "media_seen.json"),
            (paths, "MAP_PATH", self.tmp / "msg_map.sqlite"),
        ]
        self._old = [(m, n, getattr(m, n)) for m, n, _ in self._patches]
        for m, n, v in self._patches:
            setattr(m, n, v)
        dedupe.SEEN.__init__()
        self._out = contextlib.redirect_stdout(io.StringIO())
        self._out.__enter__()
        self._sleep = asyncio.sleep
        self.sleeps: list = []

        async def no_sleep(sec=0, *a, **k):
            self.sleeps.append(sec)
            await self._sleep(0)
        asyncio.sleep = no_sleep

    def tearDown(self):
        msgmap.close()
        asyncio.sleep = self._sleep
        self._out.__exit__(None, None, None)
        for m, n, v in self._old:
            setattr(m, n, v)
        shutil.rmtree(self.tmp, ignore_errors=True)

    def cfg(self, **kw):
        c = _fill_defaults({"api_id": 1, "api_hash": "x", "batch_size": 10, "batch_pause": 0})
        c.update(kw)
        return c
