"""Тесты пересылки на поддельном клиенте: порядок, альбомы, прогресс, фильтры,
копирование, дубли, несколько получателей, живой режим."""
from __future__ import annotations

from datetime import date, datetime, timedelta, timezone

from telethon import errors
from telethon.tl.types import MessageEntityUrl

from tgforwarder import state
from tgforwarder.dedupe import SEEN
from tgforwarder.forwarding import forward
from tgforwarder.targets import forward_all
from tgforwarder.textedit import TextRules

from .fakes import Chat, FakeClient, TempDirCase, msg, photo, video

SRC, SRC2, DST, DST2 = Chat(1, "Источник"), Chat(2, "Второй"), Chat(10, "Получатель"), Chat(11, "Видео")


def album(start: int, n: int, gid: int, text: str = ""):
    return [msg(start + i, text if i == 0 else "", photo(1000 * gid + i), gid=gid) for i in range(n)]


class ForwardTest(TempDirCase):
    async def test_all_in_order_albums_kept_whole(self):
        hist = [msg(i, f"t{i}") for i in range(1, 9)] + album(9, 4, gid=1) + [msg(13, "x")]
        c = FakeClient({SRC.id: hist})
        res = await forward(c, self.cfg(), SRC, DST)
        sent = c.forwarded_ids()
        self.assertEqual([i for b in sent for i in b], list(range(1, 14)))
        # порция по 10: альбом 9..12 не разорван между порциями
        self.assertTrue(any(b[-4:] == [9, 10, 11, 12] or b[:4] == [9, 10, 11, 12] for b in sent))
        self.assertEqual(res.sent, 13)
        self.assertEqual(state.get_last_id(SRC, DST), 13)
        # Повторный запуск — ничего нового.
        c.sent.clear()
        res = await forward(c, self.cfg(), SRC, DST)
        self.assertEqual((res.sent, c.sent), (0, []))

    async def test_service_and_limit(self):
        hist = [msg(1, "a"), msg(2, service=True)] + album(3, 3, gid=2) + [msg(6, "b")]
        c = FakeClient({SRC.id: hist})
        await forward(c, self.cfg(), SRC, DST, limit=2)
        # альбом из 3 не влезает в лимит 2 — уйдёт только первое сообщение
        self.assertEqual(c.forwarded_ids(), [[1]])
        self.assertEqual(state.get_last_id(SRC, DST), 1)
        await forward(c, self.cfg(), SRC, DST)
        self.assertEqual(c.forwarded_ids()[-1], [3, 4, 5, 6])

    async def test_filters_dates_words_types(self):
        d = lambda day: datetime(2024, 3, day, 12, tzinfo=timezone.utc)  # noqa: E731
        hist = [msg(1, "скидка старая", date=d(1)), msg(2, "скидка", date=d(10)),
                msg(3, "просто", date=d(11)), msg(4, "скидка фото", photo(5), date=d(12)),
                msg(5, "скидка поздно", date=d(25))]
        cfg = self.cfg(date_from=date(2024, 3, 5), date_to=date(2024, 3, 20),
                       include_words=["скидка"], types={"text"})
        c = FakeClient({SRC.id: hist})
        await forward(c, cfg, SRC, DST)
        self.assertEqual(c.forwarded_ids(), [[2]])
        # фото пропущено фильтром типов — его можно дослать (пункт 10)
        self.assertEqual(state.load_state()["_skipped"]["1->10"], {"photo": [4]})
        # дошли до даты «по» — прогресс на последнем подходящем
        self.assertEqual(state.get_last_id(SRC, DST), 4)

    async def test_copy_without_changes_uses_drop_author(self):
        c = FakeClient({SRC.id: [msg(1, "a"), msg(2, "b")]})
        await forward(c, self.cfg(mode="copy"), SRC, DST)
        self.assertEqual(len(c.sent), 1)
        self.assertTrue(c.sent[0].drop_author)

    async def test_copy_with_edits(self):
        hist = [msg(1, "без ссылок"), msg(2, "тут https://x.y ссылка", entities=[MessageEntityUrl(4, 11)]),
                msg(3, "фото http://a.b", photo(9))] + album(4, 2, gid=3, text="альбом t.me/chan")
        cfg = self.cfg(mode="copy", copy_rules=TextRules(remove_links=True))
        c = FakeClient({SRC.id: hist})
        res = await forward(c, cfg, SRC, DST)
        kinds = [type(r).__name__ for r in c.sent]
        self.assertEqual(kinds, ["ForwardMessagesRequest", "SendMessageRequest",
                                 "SendMediaRequest", "SendMultiMediaRequest"])
        self.assertEqual(c.sent[1].message, "тут ссылка")
        self.assertEqual(c.sent[1].entities, None)
        self.assertEqual(c.sent[2].message, "фото")
        self.assertEqual([m.message for m in c.sent[3].multi_media], ["альбом", ""])
        self.assertEqual(res.sent, 5)
        self.assertEqual(state.get_last_id(SRC, DST), 5)

    async def test_copy_text_removed_skips_plain_text(self):
        c = FakeClient({SRC.id: [msg(1, "текст"), msg(2, "подпись", photo(1))]})
        await forward(c, self.cfg(mode="copy", copy_rules=TextRules(remove_text=True)), SRC, DST)
        self.assertEqual([type(r).__name__ for r in c.sent], ["SendMediaRequest"])
        self.assertEqual(c.sent[0].message, "")

    async def test_duplicates_across_sources(self):
        c = FakeClient({SRC.id: [msg(1, "", photo(7)), msg(2, "", video(8))],
                        SRC2.id: [msg(1, "", photo(7)), msg(2, "новое", photo(9)), msg(3, "", photo(9))]})
        cfg = self.cfg(skip_duplicates=True)
        await forward(c, cfg, SRC, DST)
        await forward(c, cfg, SRC2, DST)
        self.assertEqual(c.forwarded_ids(), [[1, 2], [2]])
        self.assertEqual(state.get_last_id(SRC2, DST), 3)
        SEEN.__init__()  # как после перезапуска программы: читается из файла
        self.assertIn("p9", SEEN.for_dst("10"))

    async def test_failed_batch_retried_per_post_album_whole(self):
        hist = [msg(1, "a")] + album(2, 3, gid=4) + [msg(5, "b")]
        c = FakeClient({SRC.id: hist})
        c.fail_ids = {5}
        res = await forward(c, self.cfg(), SRC, DST)
        self.assertEqual(c.forwarded_ids(), [[1], [2, 3, 4]])
        self.assertEqual((res.sent, res.failed), (4, 1))
        self.assertEqual(state.get_last_id(SRC, DST), 5)

    async def test_fatal_error_stops_and_keeps_progress(self):
        class Once(FakeClient):
            calls = 0

            async def __call__(self, req):
                Once.calls += 1
                if Once.calls == 2:
                    raise errors.ChatWriteForbiddenError(req)
                await super().__call__(req)
        c2 = Once({SRC.id: [msg(i, "x") for i in range(1, 16)]})
        res = await forward(c2, self.cfg(), SRC, DST)
        self.assertIsNotNone(res.stopped)
        self.assertEqual(state.get_last_id(SRC, DST), 10)

    async def test_live_holds_fresh_album(self):
        now = datetime.now(timezone.utc)
        hist = [msg(1, "a", date=now - timedelta(minutes=5)),
                msg(2, "", photo(1), gid=9, date=now), msg(3, "", photo(2), gid=9, date=now)]
        c = FakeClient({SRC.id: hist})
        await forward(c, self.cfg(), SRC, DST, live=True, quiet=True)
        self.assertEqual(c.forwarded_ids(), [[1]])
        self.assertEqual(state.get_last_id(SRC, DST), 1)
        await forward(c, self.cfg(), SRC, DST)  # не живой режим — альбом уходит
        self.assertEqual(c.forwarded_ids()[-1], [2, 3])

    async def test_quiet_when_nothing_new(self):
        c = FakeClient({SRC.id: [msg(1, "a")]})
        await forward(c, self.cfg(), SRC, DST)
        res = await forward(c, self.cfg(), SRC, DST, quiet=True)
        self.assertEqual(res.sent, 0)


class RoutesTest(TempDirCase):
    async def test_route_gets_only_its_types(self):
        import tgforwarder.targets as targets
        hist = [msg(1, "текст"), msg(2, "", video(5)), msg(3, "", photo(6))]
        c = FakeClient({SRC.id: hist})
        cfg = self.cfg(routes=[{"target": "-11", "title": "Видео", "types": {"video"},
                                "include_words": [], "exclude_words": []}])
        targets._resolved["-11"] = DST2
        try:
            res = await forward_all(c, cfg, SRC, DST)
        finally:
            targets._resolved.clear()
        self.assertEqual(c.forwarded_ids(to=DST), [[1, 2, 3]])
        self.assertEqual(c.forwarded_ids(to=DST2), [[2]])
        self.assertEqual(res.sent, 4)
        self.assertEqual(state.get_last_id(SRC, DST2), 3)
