"""Защита от двух одновременных запусков.

Если программа уже работает (например, открыто меню, а планировщик Windows
запустил её ещё раз), второй экземпляр не должен трогать ту же сессию Telegram
и тот же state.json. Пока программа работает, файл forwarder.lock заблокирован;
после закрытия (даже аварийного) Windows снимает блокировку сама."""
from __future__ import annotations

import os

from .paths import LOCK_PATH

_handle = None


def acquire() -> bool:
    """True — мы единственный запуск. False — программа уже работает."""
    global _handle
    try:
        f = open(LOCK_PATH, "a+")
    except OSError:
        return True  # не можем даже открыть файл — не мешаем работе
    try:
        if os.name == "nt":
            import msvcrt
            f.seek(0)
            msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(f.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        f.close()
        return False
    _handle = f
    return True
