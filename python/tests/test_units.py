"""Тесты отдельных функций (без Telegram).

Запуск из папки программы:  .venv\\Scripts\\python.exe -m unittest discover -s tests
"""
from __future__ import annotations

import unittest
from datetime import date, datetime, timezone

from telethon.tl.types import MessageEntityBold, MessageEntityTextUrl, MessageEntityUrl

from tgforwarder import batch, config, dedupe, filters, msgtypes, textedit

from .fakes import msg, photo, video

OLD_CONFIG = """\
[telegram]
api_id = 123
api_hash = abc
session = forwarder

[chats]
source = -1001
target = -1002
source_filter = 50%
source_folder = Новости

[forwarding]
batch_size = 40
batch_pause = 20
mark_read = yes
types = photo, video
"""


class ConfigTest(unittest.TestCase):
    def test_old_config_still_reads(self):
        cfg = config.parse_config(OLD_CONFIG)
        self.assertEqual(cfg["source_filter"], "50%")
        self.assertEqual(cfg["batch_size"], 40)
        self.assertEqual(cfg["chat_pause"], 20)  # по умолчанию = batch_pause
        self.assertEqual(cfg["types"], {"photo", "video"})
        self.assertEqual(cfg["mode"], "forward")
        self.assertFalse(cfg["skip_duplicates"])
        self.assertEqual(cfg["routes"], [])
        self.assertFalse(cfg["copy_rules"].active())

    def test_roundtrip(self):
        cfg = config.parse_config(OLD_CONFIG)
        cfg["mode"] = "copy"
        cfg["date_from"] = date(2024, 3, 1)
        cfg["include_words"] = ["скидка", "акция"]
        cfg["copy_rules"].remove_links = True
        cfg["copy_rules"].replace = [("Вася", "Петя"), ("реклама", "")]
        cfg["copy_rules"].append = "Подпись\nвторая строка"
        cfg["notify"] = True
        cfg["auto_task"] = "folder"
        cfg["batch_chats"] = [-1003, -1004]
        cfg["routes"] = [{"target": "-1009", "title": "Видео", "types": {"video"},
                          "include_words": [], "exclude_words": ["спам"]}]
        again = config.parse_config(config.render_config(cfg))
        for k in ("mode", "date_from", "include_words", "notify", "auto_task", "batch_chats",
                  "source_filter", "source_folder"):
            self.assertEqual(again[k], cfg[k], k)
        self.assertEqual(again["copy_rules"], cfg["copy_rules"])
        self.assertEqual(again["routes"], cfg["routes"])


class TextEditTest(unittest.TestCase):
    def test_remove_links_keeps_bold(self):
        text = "Смотри https://example.com/x тут 😀 жирный"
        bold_at = len("Смотри https://example.com/x тут 😀 ".encode("utf-16-le")) // 2
        ents = [MessageEntityUrl(7, 21), MessageEntityBold(bold_at, 6)]
        out, new, changed = textedit.transform(text, ents, textedit.TextRules(remove_links=True))
        self.assertTrue(changed)
        self.assertEqual(out, "Смотри тут 😀 жирный")
        self.assertEqual(len(new), 1)
        b = new[0]
        u16 = out.encode("utf-16-le")
        self.assertEqual(u16[b.offset * 2:(b.offset + b.length) * 2].decode("utf-16-le"), "жирный")

    def test_hidden_link_dropped_word_kept(self):
        out, new, ch = textedit.transform("жми сюда", [MessageEntityTextUrl(4, 4, "http://a")],
                                          textedit.TextRules(remove_links=True))
        self.assertEqual(out, "жми сюда")
        self.assertEqual(new, [])
        self.assertTrue(ch)

    def test_replace_and_signature(self):
        rules = textedit.TextRules(replace=[("канал вася", "Мой канал")], append="— подпись")
        out, ents, ch = textedit.transform("Подпишись на Канал Вася!", [MessageEntityBold(13, 10)],
                                           rules)
        self.assertEqual(out, "Подпишись на Мой канал!\n\n— подпись")
        self.assertEqual((ents[0].offset, ents[0].length), (13, 9))

    def test_mentions_and_remove_text(self):
        out, _, _ = textedit.transform("от @some_channel привет", [],
                                       textedit.TextRules(remove_mentions=True))
        self.assertEqual(out, "от привет")
        out, ents, ch = textedit.transform("всё", [MessageEntityBold(0, 3)],
                                           textedit.TextRules(remove_text=True))
        self.assertEqual((out, ents, ch), ("", [], True))

    def test_inactive_rules_change_nothing(self):
        out, ents, ch = textedit.transform("x https://a.b", None, textedit.TextRules())
        self.assertEqual((out, ch), ("x https://a.b", False))

    def test_parse_replace(self):
        self.assertEqual(textedit.parse_replace("а => б; в =>; мусор"), [("а", "б"), ("в", "")])


class FiltersTest(unittest.TestCase):
    def test_words(self):
        f = filters.Filter(include_words=["Скидка"], exclude_words=["казино"])
        self.assertTrue(f.text_ok("Большая СКИДКА сегодня"))
        self.assertFalse(f.text_ok("просто пост"))
        self.assertFalse(f.text_ok("скидка в казино"))

    def test_dates(self):
        f = filters.Filter(date_from=date(2024, 3, 1), date_to=date(2024, 3, 31))
        self.assertTrue(f.too_old(datetime(2024, 2, 1, tzinfo=timezone.utc)))
        self.assertFalse(f.too_old(datetime(2024, 3, 15, tzinfo=timezone.utc)))
        self.assertTrue(f.too_new(datetime(2024, 4, 10, tzinfo=timezone.utc)))
        self.assertEqual(filters.parse_date("01.03.2024"), date(2024, 3, 1))
        with self.assertRaises(ValueError):
            filters.parse_date("вчера")


class MiscTest(unittest.TestCase):
    def test_choose(self):
        self.assertEqual(batch._choose("2 5 7-9", 10), [1, 4, 6, 7, 8])
        self.assertIsNone(batch._choose("11", 10))
        self.assertIsNone(batch._choose("abc", 10))

    def test_order_by_saved(self):
        class C:
            def __init__(self, i):
                self.id = i
        chats = [C(1), C(2), C(3)]
        self.assertEqual([c.id for c in batch.order_by_saved(chats, [3, 9, 1])], [3, 1])
        self.assertEqual([c.id for c in batch.order_by_saved(chats, [])], [1, 2, 3])

    def test_media_keys(self):
        self.assertEqual(dedupe.media_keys(msg(1, media=photo(77))), ["p77"])
        self.assertEqual(dedupe.media_keys(msg(1, media=video(5, 2_000_000))),
                         ["d5", "s2000000:video/mp4"])
        self.assertEqual(dedupe.media_keys(msg(1, "текст")), [])

    def test_msg_types(self):
        self.assertEqual(msgtypes.msg_type(msg(1, media=photo(1))), "photo")
        self.assertEqual(msgtypes.msg_type(msg(1, media=video(1))), "video")
        self.assertEqual(msgtypes.msg_type(msg(1, "hi")), "text")


class LockTest(unittest.TestCase):
    def test_second_instance_refused(self):
        import tempfile
        from pathlib import Path
        from tgforwarder import lock
        old, old_h = lock.LOCK_PATH, lock._handle
        lock.LOCK_PATH = Path(tempfile.mkdtemp()) / "x.lock"
        try:
            self.assertTrue(lock.acquire())
            first = lock._handle
            self.assertFalse(lock.acquire())
            first.close()
        finally:
            lock.LOCK_PATH, lock._handle = old, old_h


if __name__ == "__main__":
    unittest.main()
