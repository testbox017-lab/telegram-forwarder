"""Типы сообщений (текст, фото, видео...) и фильтр по типам."""
from __future__ import annotations

from collections import Counter

from telethon.tl.types import MessageMediaWebPage


MSG_TYPES = {
    "text": "текст",
    "photo": "фото",
    "video": "видео",
    "gif": "GIF",
    "voice": "голосовое",
    "video_note": "кружок (видеосообщение)",
    "audio": "аудио/музыка",
    "document": "файл",
    "sticker": "стикер",
    "poll": "опрос",
    "location": "геопозиция",
    "contact": "контакт",
    "other": "другое",
}


def msg_type(msg) -> str:
    if isinstance(getattr(msg, "media", None), MessageMediaWebPage):
        return "text"  # текст со ссылкой: картинка превью — не отдельное фото
    if getattr(msg, "sticker", None):
        return "sticker"
    if getattr(msg, "gif", None):
        return "gif"
    if getattr(msg, "video_note", None):
        return "video_note"
    if getattr(msg, "voice", None):
        return "voice"
    if getattr(msg, "video", None):
        return "video"
    if getattr(msg, "audio", None):
        return "audio"
    if getattr(msg, "photo", None):
        return "photo"
    if getattr(msg, "poll", None):
        return "poll"
    if getattr(msg, "geo", None) or getattr(msg, "venue", None):
        return "location"
    if getattr(msg, "contact", None):
        return "contact"
    if getattr(msg, "document", None):
        return "document"
    if getattr(msg, "message", None):
        return "text"  # в том числе текст с превью ссылки
    return "other"


def parse_types(value: str) -> set[str]:
    value = (value or "").strip().lower()
    if not value or value == "all":
        return set(MSG_TYPES)
    return {t.strip() for t in value.split(",") if t.strip() in MSG_TYPES}


def types_to_str(types: set[str]) -> str:
    if types >= set(MSG_TYPES):
        return "all"
    return ", ".join(t for t in MSG_TYPES if t in types)


def types_label(types: set[str]) -> str:
    if types >= set(MSG_TYPES):
        return "все"
    excluded = [MSG_TYPES[t] for t in MSG_TYPES if t not in types]
    if len(excluded) < len(MSG_TYPES) / 2:
        return "все, кроме: " + ", ".join(excluded)
    return ", ".join(MSG_TYPES[t] for t in MSG_TYPES if t in types) or "ничего"


def format_counts(counts: Counter) -> str:
    return ", ".join(f"{MSG_TYPES[t]} {n}" for t, n in counts.most_common() if n > 0)
