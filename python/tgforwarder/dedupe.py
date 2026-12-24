"""Пропуск дублей: одно и то же медиа (фото, видео, файл) в получателя отправляется один раз,
даже если оно пришло из разных каналов.

У Telegram одинаковый файл, пересланный или выложенный повторно, сохраняет свой id,
поэтому ключ — id фото/файла. Для больших файлов (видео, документы) ещё и
«размер + тип файла»: так ловятся и одинаковые видео, загруженные заново.
Что уже отправлено в каждого получателя, хранится в media_seen.json."""
from __future__ import annotations

import json

from telethon.tl.types import MessageMediaDocument, MessageMediaPhoto

from .paths import SEEN_PATH, atomic_write_text

BIG_FILE = 512 * 1024  # от этого размера одинаковые размер+тип считаем одним файлом


def media_keys(msg) -> list[str]:
    media = getattr(msg, "media", None)
    if isinstance(media, MessageMediaPhoto) and getattr(media.photo, "id", None):
        return [f"p{media.photo.id}"]
    if isinstance(media, MessageMediaDocument) and getattr(media.document, "id", None):
        doc = media.document
        keys = [f"d{doc.id}"]
        size = getattr(doc, "size", 0) or 0
        if size >= BIG_FILE:
            keys.append(f"s{size}:{getattr(doc, 'mime_type', '')}")
        return keys
    return []


class SeenMedia:
    """Ключи медиа, уже отправленных в каждого получателя: {id получателя: [ключи]}."""

    def __init__(self):
        self.data: dict[str, set[str]] = {}
        self._loaded = False

    def load(self) -> None:
        if self._loaded:
            return
        self._loaded = True
        try:
            raw = json.loads(SEEN_PATH.read_text(encoding="utf-8"))
            self.data = {k: set(v) for k, v in raw.items()}
        except FileNotFoundError:
            self.data = {}
        except (OSError, ValueError, AttributeError) as e:
            print(f"Файл {SEEN_PATH.name} повреждён ({e}), начинаю список дублей заново.")
            self.data = {}

    def for_dst(self, dst_key: str) -> set[str]:
        self.load()
        return self.data.setdefault(dst_key, set())

    def save(self) -> None:
        if not self._loaded:
            return
        atomic_write_text(SEEN_PATH, json.dumps({k: sorted(v) for k, v in self.data.items()}))


SEEN = SeenMedia()


def dst_key(dst) -> str:
    return str(dst.id)


async def learn_from_target(client, dst, on_progress=None) -> int:
    """Запоминает все медиа, которые уже есть в получателе (например, переслано раньше,
    до включения пропуска дублей). Возвращает, сколько новых ключей добавлено."""
    from .network import iter_history  # здесь, чтобы не было циклического импорта
    seen = SEEN.for_dst(dst_key(dst))
    before = len(seen)
    n = 0
    async for msg in iter_history(client, dst, 0, lambda s: None):
        seen.update(media_keys(msg))
        n += 1
        if on_progress and n % 500 == 0:
            on_progress(n)
    SEEN.save()
    return len(seen) - before
