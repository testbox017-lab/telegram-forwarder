"""Прогресс пересылки: state.json (докуда переслано, что пропущено фильтром,
что не удалось отправить). Рядом хранится копия state.json.bak на случай порчи файла."""
from __future__ import annotations

import json
import sys

from .paths import STATE_PATH, SaveError, atomic_write_text


def _bak_path():
    return STATE_PATH.with_suffix(STATE_PATH.suffix + ".bak")


def state_key(src, dst) -> str:
    return f"{src.id}->{dst.id}"


def load_state() -> dict:
    try:
        return json.loads(STATE_PATH.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return {}
    except (OSError, ValueError) as e:
        # Файл повреждён (например, сбой диска): берём резервную копию.
        try:
            data = json.loads(_bak_path().read_text(encoding="utf-8"))
        except (OSError, ValueError):
            sys.exit(f"Не удалось прочитать {STATE_PATH.name}: {e}")
        print(f"Файл {STATE_PATH.name} повреждён ({e}). Беру резервную копию "
              f"{_bak_path().name}, прогресс сохранён.")
        return data


def save_state(state: dict) -> None:
    text = json.dumps(state, ensure_ascii=False, indent=2)
    atomic_write_text(STATE_PATH, text)
    try:
        atomic_write_text(_bak_path(), text)
    except SaveError:
        pass  # копия не главное: основной файл уже записан


def get_last_id(src, dst) -> int:
    return int(load_state().get(state_key(src, dst), 0))


def reset_progress(src, dst) -> None:
    state = load_state()
    key = state_key(src, dst)
    state.pop(key, None)
    state.get("_skipped", {}).pop(key, None)
    state.get("_failed", {}).pop(key, None)
    save_state(state)


def get_skipped(state: dict, key: str) -> dict:
    """Пропущенные фильтром типов: {тип: [id, ...]} для пары источник -> получатель."""
    return state.setdefault("_skipped", {}).setdefault(key, {})


def get_failed(state: dict, key: str) -> list:
    """Не удалось отправить (ошибка Telegram на отдельном посте): [id, ...]."""
    return state.setdefault("_failed", {}).setdefault(key, [])


def add_failed(state: dict, key: str, ids) -> None:
    lst = get_failed(state, key)
    lst.extend(i for i in ids if i not in lst)
    lst.sort()


def skipped_total(src, dst) -> int:
    sk = load_state().get("_skipped", {}).get(state_key(src, dst), {})
    return sum(len(v) for v in sk.values())


def failed_total(src, dst) -> int:
    return len(load_state().get("_failed", {}).get(state_key(src, dst), []))
