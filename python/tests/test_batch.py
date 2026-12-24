"""Пакетный режим: пауза между чатами, уведомление, несколько чатов."""
from __future__ import annotations

import tgforwarder.batch as batch
from tgforwarder import state
from tgforwarder.chatcache import CachedChat

from .fakes import Chat, FakeClient, TempDirCase, msg

DST = Chat(10, "Получатель")
A, B = Chat(1, "A"), Chat(2, "B")


class BatchTest(TempDirCase):
    async def test_batch_chat_pause_and_notify(self):
        c = FakeClient({1: [msg(1, "a"), msg(2, "b")], 2: [msg(1, "c")]})
        chats = {-1: A, -2: B}

        async def open_chat(client, cc):
            return chats[cc.id]
        notes = []

        async def notify(client, cfg, text, force=False):
            notes.append(text)
        old = batch.open_chat, batch.notify
        batch.open_chat, batch.notify = open_chat, notify
        try:
            queue = [CachedChat(-1, "A", "группа", 1), CachedChat(-2, "B", "группа", 2)]
            res = await batch.run_batch(c, self.cfg(chat_pause=77, batch_pause=5), DST, "Папка", queue)
        finally:
            batch.open_chat, batch.notify = old
        self.assertEqual(res.sent, 3)
        self.assertIn(77, self.sleeps)       # пауза между чатами — своя
        self.assertEqual(state.get_last_id(A, DST), 2)
        self.assertEqual(state.get_last_id(B, DST), 1)
        self.assertEqual(len(notes), 1)
        self.assertIn("Пакет закончен", notes[0])
