"""Фильтры: какие посты пересылать (типы, даты, слова)."""
from __future__ import annotations

from dataclasses import dataclass, field
from datetime import date, datetime, timedelta, timezone

from .msgtypes import MSG_TYPES, types_label

# Даты в config.ini и в меню: 2024-03-01 или 01.03.2024. Время — по часам компьютера.
DATE_FORMATS = ("%Y-%m-%d", "%d.%m.%Y", "%d.%m.%y")


def parse_date(value: str) -> date | None:
    value = (value or "").strip()
    if not value:
        return None
    for fmt in DATE_FORMATS:
        try:
            return datetime.strptime(value, fmt).date()
        except ValueError:
            pass
    raise ValueError(f"не понял дату «{value}», нужно например 2024-03-01 или 01.03.2024")


def date_to_str(d: date | None) -> str:
    return d.isoformat() if d else ""


def parse_words(value: str) -> list[str]:
    """«скидка, акция,  промокод» -> ['скидка', 'акция', 'промокод']."""
    return [w.strip() for w in (value or "").split(",") if w.strip()]


def words_to_str(words: list[str]) -> str:
    return ", ".join(words)


def _local_tz():
    return datetime.now().astimezone().tzinfo or timezone.utc


@dataclass
class Filter:
    types: set[str] = field(default_factory=lambda: set(MSG_TYPES))
    date_from: date | None = None   # включительно
    date_to: date | None = None     # включительно
    include_words: list[str] = field(default_factory=list)  # нужно хотя бы одно
    exclude_words: list[str] = field(default_factory=list)  # ни одного из них

    def all_types(self) -> bool:
        return self.types >= set(MSG_TYPES)

    def has_text_rules(self) -> bool:
        return bool(self.include_words or self.exclude_words)

    def has_dates(self) -> bool:
        return bool(self.date_from or self.date_to)

    def is_empty(self) -> bool:
        return self.all_types() and not self.has_text_rules() and not self.has_dates()

    # --- даты: в Telegram время в UTC, сравниваем по местному дню
    def _day(self, dt: datetime) -> date:
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        return dt.astimezone(_local_tz()).date()

    def too_old(self, dt: datetime) -> bool:
        return bool(self.date_from and self._day(dt) < self.date_from)

    def too_new(self, dt: datetime) -> bool:
        return bool(self.date_to and self._day(dt) > self.date_to)

    def date_from_utc(self) -> datetime | None:
        """Начало дня date_from в UTC (чтобы сразу перейти к нужному месту истории)."""
        if not self.date_from:
            return None
        start = datetime.combine(self.date_from, datetime.min.time(), _local_tz())
        return start.astimezone(timezone.utc) - timedelta(seconds=1)

    def text_ok(self, text: str) -> bool:
        low = (text or "").lower()
        if self.include_words and not any(w.lower() in low for w in self.include_words):
            return False
        if any(w.lower() in low for w in self.exclude_words):
            return False
        return True

    def dates_label(self) -> str:
        if not self.has_dates():
            return "без ограничения"
        a = self.date_from.strftime("%d.%m.%Y") if self.date_from else "…"
        b = self.date_to.strftime("%d.%m.%Y") if self.date_to else "…"
        return f"даты {a} – {b}"

    def describe(self) -> str:
        parts = []
        if not self.all_types():
            parts.append(f"типы: {types_label(self.types)}")
        if self.has_dates():
            parts.append(self.dates_label())
        if self.include_words:
            parts.append("со словами: " + ", ".join(self.include_words))
        if self.exclude_words:
            parts.append("без слов: " + ", ".join(self.exclude_words))
        return "; ".join(parts) if parts else "все сообщения"


def main_filter(cfg: dict) -> Filter:
    """Фильтр основного получателя: из настроек [forwarding] и [filters]."""
    return Filter(types=set(cfg.get("types") or MSG_TYPES),
                  date_from=cfg.get("date_from"), date_to=cfg.get("date_to"),
                  include_words=list(cfg.get("include_words") or []),
                  exclude_words=list(cfg.get("exclude_words") or []))
