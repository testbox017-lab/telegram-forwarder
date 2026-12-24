"""Пути к файлам программы (все лежат рядом с forwarder.py)."""
from __future__ import annotations

from pathlib import Path

# Папка программы: на уровень выше пакета tgforwarder.
BASE_DIR = Path(__file__).resolve().parent.parent
CONFIG_PATH = BASE_DIR / "config.ini"
STATE_PATH = BASE_DIR / "state.json"
LOG_PATH = BASE_DIR / "forwarder.log"
CACHE_PATH = BASE_DIR / "chats_cache.json"  # сохранённый список групп, каналов и папок
SEEN_PATH = BASE_DIR / "media_seen.json"  # какие медиа уже отправлены (пропуск дублей)
LOCK_PATH = BASE_DIR / "forwarder.lock"   # защита от двух одновременных запусков
MAP_PATH = BASE_DIR / "msg_map.sqlite"    # какие сообщения источника стали какими в получателе


class SaveError(RuntimeError):
    """Файл программы не удалось записать (диск, права, антивирус).
    Не OSError, чтобы не путать с обрывом сети."""


def atomic_write_text(path: Path, text: str) -> None:
    """Запись через временный файл и os.replace: при выключении ПК посреди записи
    остаётся либо старый файл, либо новый, но никогда не обрезанный."""
    import os
    import time
    tmp = path.with_suffix(path.suffix + ".tmp")
    try:
        tmp.write_text(text, encoding="utf-8")
        for attempt in range(20):
            try:
                os.replace(tmp, path)
                return
            except PermissionError:
                # В Windows файл иногда на миг занят антивирусом или OneDrive.
                if attempt == 19:
                    raise
                time.sleep(0.5)
    except OSError as e:
        raise SaveError(f"не удалось записать {path.name}: {e}") from e
