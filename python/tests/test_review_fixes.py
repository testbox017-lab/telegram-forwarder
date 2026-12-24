"""Тесты исправлений после проверки кода 13.12.2026: альбомы в живом режиме, end_id,
неудачные посты и их досылка, обрыв сети при проверке прав, копирование, ответы,
резервная копия state.json, экономный живой режим по папке."""
from __future__ import annotations

from datetime import datetime, timedelta, timezone

from telethon import errors
from telethon.tl import functions
from telethon.tl.types import MessageEntityUrl, MessageMediaWebPage, WebPageEmpty

import tgforwarder.batch as batch
import tgforwarder.forwarding as fwd
from tgforwarder import state
from tgforwarder.chatcache import CachedChat
from tgforwarder.chats import can_post
from tgforwarder.forwarding import chunk_posts, forward, group_posts, make_unit, send_skipped
from tgforwarder.sending import error_text
from tgforwarder.textedit import TextRules, transform

from .fakes import Chat, FakeClient, TempDirCase, msg, photo

SRC, DST = Chat(1, "Источник"), Chat(10, "Получатель")


class FixesTest(TempDirCase):
    async def test_live_holds_first_part_of_fresh_album(self):
        now = datetime.now(timezone.utc)
        hist = [msg(1, "a", date=now - timedelta(minutes=5)), msg(2, "", photo(1), gid=9, date=now)]
        c = FakeClient({SRC.id: hist})
        await forward(c, self.cfg(), SRC, DST, live=True, quiet=True)
        self.assertEqual(c.forwarded_ids(), [[1]])
        self.assertEqual(state.get_last_id(SRC, DST), 1)

    async def test_reads_only_up_to_end_id(self):
        class Growing(FakeClient):
            async def iter_messages(self, chat, **kw):
                async for m in super().iter_messages(chat, **kw):
                    if m.id == 2:  # во время пересылки в источник пришло новое сообщение
                        self.history[chat.id].append(msg(4, "новое"))
                    yield m
        c = Growing({SRC.id: [msg(1, "a"), msg(2, "b"), msg(3, "c")]})
        await forward(c, self.cfg(), SRC, DST)
        self.assertEqual(c.forwarded_ids(), [[1, 2, 3]])
        self.assertEqual(state.get_last_id(SRC, DST), 3)

    async def test_failed_are_saved_and_can_be_resent(self):
        c = FakeClient({SRC.id: [msg(1, "a"), msg(2, "b"), msg(3, "c")]})
        c.fail_ids = {2}
        res = await forward(c, self.cfg(), SRC, DST)
        self.assertEqual((res.sent, res.failed), (2, 1))
        self.assertEqual(state.load_state()["_failed"]["1->10"], [2])
        self.assertEqual(state.failed_total(SRC, DST), 1)
        c.fail_ids, c.sent = set(), []

        async def ask(prompt):
            return "все"
        old = fwd.ask
        fwd.ask = ask
        try:
            await send_skipped(c, self.cfg(), SRC, DST)
        finally:
            fwd.ask = old
        self.assertEqual(c.forwarded_ids(), [[2]])
        self.assertEqual(state.failed_total(SRC, DST), 0)

    async def test_resend_keeps_album_in_one_request(self):
        posts = group_posts([msg(i, "", photo(i), gid=5 if i > 8 else None) for i in range(1, 13)])
        chunks = chunk_posts(posts, 10)
        self.assertEqual([sum(len(p) for p in ch) for ch in chunks], [8, 4])

    async def test_can_post_waits_for_network(self):
        class Flaky(FakeClient):
            tries = 0

            async def get_permissions(self, *a):
                Flaky.tries += 1
                if Flaky.tries == 1:
                    raise ConnectionError("нет сети")
                return await super().get_permissions(*a)
        ok, _ = await can_post(Flaky({}), DST)
        self.assertTrue(ok)
        self.assertEqual(Flaky.tries, 2)

    def test_copy_link_only_post_is_dropped(self):
        m = msg(1, "https://example.com/x")
        m.media = MessageMediaWebPage(webpage=WebPageEmpty(id=1))
        self.assertIsNone(make_unit([m], TextRules(remove_links=True)))

    def test_copy_removes_links_found_by_telegram(self):
        text, ents, _ = transform("смотри site.ru/page тут", [MessageEntityUrl(7, 12)],
                                  TextRules(remove_links=True))
        self.assertEqual((text, ents), ("смотри тут", []))

    def test_copy_signature_dropped_when_too_long(self):
        m = msg(1, "я" * 1020, photo(1))
        u = make_unit([m], TextRules(append="подпись канала"))
        self.assertIsNone(u.edited)  # без подписи текст не изменился — уйдёт как есть
        u = make_unit([msg(2, "коротко", photo(2))], TextRules(append="подпись канала"))
        self.assertTrue(u.edited[0][0].endswith("подпись канала"))

    async def test_keep_replies(self):
        c = FakeClient({SRC.id: [msg(1, "вопрос"), msg(2, "ещё"), msg(3, "ответ", reply=1)]})
        await forward(c, self.cfg(keep_replies=True), SRC, DST)
        reqs = [r for r in c.sent if isinstance(r, functions.messages.ForwardMessagesRequest)]
        self.assertEqual([list(r.id) for r in reqs], [[1, 2], [3]])
        self.assertEqual(reqs[1].reply_to.reply_to_msg_id, 1001)  # копия сообщения 1
        # ответ на сообщение из прошлого запуска — тоже по сохранённому соответствию
        c.history[SRC.id].append(msg(4, "поздний ответ", reply=2))
        c.sent.clear()
        await forward(c, self.cfg(keep_replies=True), SRC, DST)
        self.assertEqual(c.sent[0].reply_to.reply_to_msg_id, 1002)

    async def test_state_backup_used_when_file_broken(self):
        state.save_state({"1->10": 5})
        state.STATE_PATH.write_text("{битый", encoding="utf-8")
        self.assertEqual(state.get_last_id(SRC, DST), 5)

    def test_type_forbidden_text(self):
        self.assertIn("фото", error_text(errors.ChatSendPhotosForbiddenError(None)))

    async def test_live_folder_opens_only_chats_with_news(self):
        A, B = Chat(1, "A"), Chat(2, "B")
        c = FakeClient({1: [msg(1, "a")], 2: [msg(1, "b")]})
        opened_calls = []

        async def open_chat(client, cc):
            opened_calls.append(cc.id)
            return {-1: A, -2: B}[cc.id]
        old = batch.open_chat
        batch.open_chat = open_chat
        try:
            queue = [CachedChat(-1, "A", "группа", 1), CachedChat(-2, "B", "группа", 2)]
            await batch.run_batch(c, self.cfg(), DST, "Папка", queue, send_notify=False)
            opened_calls.clear()
            c.history[2].append(msg(2, "новое"))
            res = await batch.run_batch(c, self.cfg(), DST, "Папка", queue, quiet=True, live=True,
                                        send_notify=False)
        finally:
            batch.open_chat = old
        self.assertEqual(opened_calls, [-2])  # в A нового нет — даже не открывали
        self.assertEqual(res.sent, 1)

    async def test_connect_waits_for_network(self):
        from tgforwarder.network import connect_waiting

        class Offline(FakeClient):
            tries = 0

            async def connect(self):
                Offline.tries += 1
                if Offline.tries < 3:
                    raise ConnectionError("нет сети")
        await connect_waiting(Offline({}))
        self.assertEqual(Offline.tries, 3)

    async def test_forwards_restricted_mid_batch_keeps_sent_part(self):
        class Protected(FakeClient):
            async def __call__(self, req):
                if isinstance(req, functions.messages.SendMessageRequest):
                    raise errors.ChatForwardsRestrictedError(req)
                return await super().__call__(req)
        # пост 2 правится (копия с подписью), посты 1 и 3 — без правки
        c = Protected({SRC.id: [msg(1, "a"), msg(2, "реклама"), msg(3, "c")]})
        cfg = self.cfg(mode="copy", copy_rules=TextRules(replace=[("реклама", "текст")]))
        with self.assertRaises(errors.ChatForwardsRestrictedError):
            await forward(c, cfg, SRC, DST)
        self.assertEqual(state.get_last_id(SRC, DST), 1)
