"""Правка текста при копировании (пункт «Копирование»): убрать ссылки, упоминания,
заменить слова, убрать текст целиком, добавить подпись.

Telegram хранит оформление (жирный, ссылки и т.п.) отдельно от текста, как
отрезки «с позиции N, длиной L» в единицах UTF-16. Поэтому текст правим вместе с
этими отрезками: всё, что сдвинулось, сдвигаем, а удалённое — убираем."""
from __future__ import annotations

import copy
import re
from dataclasses import dataclass, field

from telethon.helpers import add_surrogate, del_surrogate
from telethon.tl.types import (MessageEntityMention, MessageEntityMentionName,
                               MessageEntityTextUrl, MessageEntityUrl)

# Ссылки в тексте: http(s)://..., www...., t.me/..., telegram.me/...
URL_RE = re.compile(r"(?:https?://|www\.|(?<![\w.@])(?:t|telegram)\.me/)[^\s<>«»\"']+", re.I)
MENTION_RE = re.compile(r"(?<![\w@])@[A-Za-z][A-Za-z0-9_]{3,}")
TRAILING_PUNCT = ".,;:!?)]}»"
CAPTION_MAX = 1024  # предел подписи к медиа (без Telegram Premium)
TEXT_MAX = 4096     # предел текста сообщения


def utf16_len(text: str) -> int:
    """Длина так, как её считает Telegram (в единицах UTF-16)."""
    return len(add_surrogate(text or ""))


@dataclass
class TextRules:
    remove_text: bool = False      # убрать текст и подписи целиком
    remove_links: bool = False     # убрать ссылки (и скрытые ссылки в словах)
    remove_mentions: bool = False  # убрать @упоминания
    replace: list[tuple[str, str]] = field(default_factory=list)  # (что, на что), без учёта регистра
    append: str = ""               # подпись в конце каждого поста

    def active(self) -> bool:
        return bool(self.remove_text or self.remove_links or self.remove_mentions
                    or self.replace or self.append)


def parse_replace(value: str) -> list[tuple[str, str]]:
    """«старое => новое; ещё => » -> [(старое, новое), (ещё, '')]."""
    pairs = []
    for part in (value or "").split(";"):
        if "=>" not in part:
            continue
        old, new = part.split("=>", 1)
        old = old.strip()
        if old:
            pairs.append((old, new.strip()))
    return pairs


def replace_to_str(pairs: list[tuple[str, str]]) -> str:
    return "; ".join(f"{a} => {b}" for a, b in pairs)


def _apply_edits(text: str, entities: list, edits: list[tuple[int, int, str]]):
    """edits — непересекающиеся замены (начало, конец, новый текст) в строке
    с суррогатами (позиции = UTF-16). Возвращает новый текст и сдвинутые отрезки."""
    edits = sorted(edits)
    merged: list[tuple[int, int, str]] = []
    for s, e, r in edits:
        if merged and s < merged[-1][1]:
            ps, pe, pr = merged[-1]
            if not r and not pr:  # два удаления внахлёст — удаляем всё вместе
                merged[-1] = (ps, max(pe, e), "")
            continue  # иначе пересекается с предыдущей правкой — пропускаем
        merged.append((s, e, r))

    def new_pos(p: int, is_end: bool) -> int:
        shift = 0
        for s, e, r in merged:
            if e <= p:          # правка целиком до позиции
                shift += len(r) - (e - s)
            elif s < p:         # позиция внутри заменённого куска
                # начало отрезка — сразу после замены, конец — сразу перед ней
                return s + shift + (0 if is_end else len(r))
            else:
                break
        return p + shift

    out, pos = [], 0
    for s, e, r in merged:
        out.append(text[pos:s])
        out.append(r)
        pos = e
    out.append(text[pos:])
    new_text = "".join(out)

    new_entities = []
    for ent in entities or []:
        start = new_pos(ent.offset, False)
        end = new_pos(ent.offset + ent.length, True)
        if end > start:
            ent = copy.copy(ent)
            ent.offset, ent.length = start, end - start
            new_entities.append(ent)
    return new_text, new_entities


def _tidy(text: str, entities: list):
    """Убираем лишние пробелы и пустые строки, оставшиеся после удаления ссылок."""
    edits = []
    for m in re.finditer(r"[ \t]{2,}", text):
        edits.append((m.start() + 1, m.end(), ""))
    for m in re.finditer(r"\n{3,}", text):
        edits.append((m.start() + 2, m.end(), ""))
    for m in re.finditer(r"[ \t]+(?=\n)", text):
        edits.append((m.start(), m.end(), ""))
    text, entities = _apply_edits(text, entities, edits)
    # Пробелы и переводы строк по краям.
    lead = len(text) - len(text.lstrip())
    text, entities = _apply_edits(text, entities, [(0, lead, "")]) if lead else (text, entities)
    trail = len(text) - len(text.rstrip())
    if trail:
        text, entities = _apply_edits(text, entities, [(len(text) - trail, len(text), "")])
    return text, [e for e in entities if e.offset + e.length <= len(text)]


def transform(text: str, entities: list | None, rules: TextRules, last: bool = True):
    """Правит текст сообщения по правилам. last — это последний (или единственный)
    кусок поста: подпись добавляется только к нему.
    Возвращает (текст, отрезки оформления, изменилось ли что-то)."""
    text = text or ""
    entities = list(entities or [])
    if not rules.active():
        return text, entities, False
    orig = (text, [(type(e), e.offset, e.length) for e in entities])
    s = add_surrogate(text)
    if rules.remove_text:
        s, entities = "", []
    else:
        edits: list[tuple[int, int, str]] = []
        if rules.remove_links:
            for m in URL_RE.finditer(s):
                end = m.end()
                while end > m.start() and s[end - 1] in TRAILING_PUNCT:
                    end -= 1
                edits.append((m.start(), end, ""))
            # Ссылки, которые нашёл сам Telegram (в том числе без http, например site.ru/page).
            for e in entities:
                if isinstance(e, MessageEntityUrl):
                    edits.append((e.offset, e.offset + e.length, ""))
            # Скрытая ссылка в слове: слово оставляем, ссылку убираем.
            entities = [e for e in entities if not isinstance(e, (MessageEntityTextUrl, MessageEntityUrl))]
        if rules.remove_mentions:
            for m in MENTION_RE.finditer(s):
                edits.append((m.start(), m.end(), ""))
            entities = [e for e in entities if not isinstance(e, (MessageEntityMention,
                                                                  MessageEntityMentionName))]
        if edits:
            s, entities = _apply_edits(s, entities, edits)
        for old, new in rules.replace:
            old_s, new_s = add_surrogate(old), add_surrogate(new)
            found = [(m.start(), m.end(), new_s)
                     for m in re.finditer(re.escape(old_s), s, re.I)]
            if found:
                s, entities = _apply_edits(s, entities, found)
        if edits or rules.replace:
            s, entities = _tidy(s, entities)
    if rules.append and last:
        sig = add_surrogate(rules.append.replace("\\n", "\n"))
        s = f"{s}\n\n{sig}" if s else sig
    text = del_surrogate(s)
    changed = (text, [(type(e), e.offset, e.length) for e in entities]) != orig
    return text, entities, changed
