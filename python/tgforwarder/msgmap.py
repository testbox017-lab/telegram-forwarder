"""Соответствие сообщений: какое сообщение источника каким стало в получателе.

Нужно, чтобы ответы (reply) в получателе указывали на свои сообщения: если в
источнике сообщение Б — ответ на А, то в получателе копия Б будет ответом на копию А.
Хранится в msg_map.sqlite (входит в Python, ставить ничего не нужно)."""
from __future__ import annotations

import sqlite3

from . import paths
from .console import LOG

_conn: sqlite3.Connection | None = None
_conn_path = None


def _db() -> sqlite3.Connection | None:
    global _conn, _conn_path
    if _conn is not None and _conn_path == paths.MAP_PATH:
        return _conn
    try:
        _conn = sqlite3.connect(str(paths.MAP_PATH))
        _conn.execute("CREATE TABLE IF NOT EXISTS map (pair TEXT, src INTEGER, dst INTEGER, "
                      "PRIMARY KEY (pair, src))")
        _conn_path = paths.MAP_PATH
    except sqlite3.Error as e:
        LOG.info(f"msg_map.sqlite недоступен: {e}")
        _conn = None
    return _conn


def close() -> None:
    global _conn, _conn_path
    if _conn is not None:
        _conn.close()
    _conn, _conn_path = None, None


def remember(pair: str, ids: dict[int, int]) -> None:
    db = _db()
    if db is None or not ids:
        return
    try:
        with db:
            db.executemany("INSERT OR REPLACE INTO map VALUES (?, ?, ?)",
                           [(pair, s, d) for s, d in ids.items()])
    except sqlite3.Error as e:
        LOG.info(f"Не удалось записать msg_map.sqlite: {e}")


def lookup(pair: str, src_id: int) -> int | None:
    db = _db()
    if db is None:
        return None
    try:
        row = db.execute("SELECT dst FROM map WHERE pair = ? AND src = ?", (pair, src_id)).fetchone()
    except sqlite3.Error:
        return None
    return row[0] if row else None


def forget_pair(pair: str) -> None:
    db = _db()
    if db is None:
        return
    try:
        with db:
            db.execute("DELETE FROM map WHERE pair = ?", (pair,))
    except sqlite3.Error:
        pass


def forget_target(tail: str) -> None:
    """Группа-получатель стала супергруппой: её история начинается заново,
    ответить на старые сообщения уже нельзя — забываем их."""
    db = _db()
    if db is None:
        return
    try:
        with db:
            db.execute("DELETE FROM map WHERE pair LIKE ?", (f"%{tail}",))
    except sqlite3.Error:
        pass
