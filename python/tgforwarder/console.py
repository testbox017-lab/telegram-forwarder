"""Вывод в консоль со строкой прогресса, ввод с клавиатуры, лог-файл."""
from __future__ import annotations

import asyncio
import logging
import logging.handlers
import shutil
import signal
import sys
import time

from .paths import LOG_PATH

LOG = logging.getLogger("forwarder")


class Console:
    """Вывод в консоль с одной обновляемой строкой прогресса."""

    def __init__(self):
        self.bar = ""

    def _clear(self):
        if self.bar:
            width = shutil.get_terminal_size((80, 20)).columns - 1
            sys.stdout.write("\r" + " " * width + "\r")

    def say(self, msg: str = "") -> None:
        """Сообщение в консоль и в лог."""
        self._clear()
        print(msg)
        if msg.strip():
            LOG.info(msg.strip())
        if self.bar:
            sys.stdout.write(self.bar)
            sys.stdout.flush()

    def progress(self, frac: float, started: float, note: str = "") -> None:
        width = 30
        frac = max(0.0, min(1.0, frac))
        filled = int(width * frac)
        elapsed = time.monotonic() - started
        eta = f"осталось ~{fmt_duration(elapsed / frac * (1 - frac))}" if 0.02 < frac < 1 else ""
        line = f"[{'#' * filled}{'-' * (width - filled)}] {frac:4.0%}  {note}  {eta}"
        self._clear()
        self.bar = line.rstrip()
        sys.stdout.write(self.bar)
        sys.stdout.flush()

    def status(self, text: str) -> None:
        """Обновляемая строка состояния (как прогресс, но без полосы)."""
        self._clear()
        self.bar = text
        sys.stdout.write(self.bar)
        sys.stdout.flush()

    def end_progress(self) -> None:
        if self.bar:
            sys.stdout.write("\n")
            self.bar = ""


CON = Console()


def fmt_duration(seconds: float) -> str:
    seconds = int(seconds)
    if seconds < 60:
        return f"{seconds} с"
    if seconds < 3600:
        return f"{seconds // 60} мин {seconds % 60:02d} с"
    return f"{seconds // 3600} ч {seconds % 3600 // 60:02d} мин"


# Поток с input() нельзя прервать. Если вопрос отменили (Ctrl+C посреди действия),
# поток продолжает ждать строку; следующий ask() не запускает второй поток (тогда
# введённая строка ушла бы «в никуда»), а дожидается ответа этого же.
_pending: asyncio.Future | None = None
_last_prompt = ""


async def ask(prompt: str) -> str:
    """input() в отдельном потоке, чтобы соединение с Telegram не простаивало."""
    global _pending, _last_prompt
    _last_prompt = prompt
    if _pending is None or _pending.done():
        _pending = asyncio.ensure_future(asyncio.to_thread(input, prompt))
    else:
        sys.stdout.write(prompt)
        sys.stdout.flush()
    try:
        # shield: отмена вопроса не отменяет ожидание строки — её подхватит следующий ask()
        return (await asyncio.shield(_pending)).strip()
    except EOFError:
        return ""


class MenuInterrupts:
    """Ctrl+C в меню: прерывает текущее действие и возвращает в главное меню,
    а не закрывает программу. На самом главном меню Ctrl+C ничего не делает
    (выход — пункт 0). Без меню (--run, планировщик) Ctrl+C закрывает программу,
    как раньше.

    Обработчик SIGINT только просит цикл asyncio отменить задачу меню; отмена
    приходит в действие как CancelledError, меню ловит её (catch()) и продолжает."""

    active: "MenuInterrupts | None" = None

    def __init__(self):
        self.loop = None
        self.task = None
        self.busy = False       # идёт действие пункта меню
        self.requested = False  # отмену уже попросили, она ещё не дошла
        self._old = None

    def __enter__(self):
        self.loop = asyncio.get_running_loop()
        self.task = asyncio.current_task()
        self._old = signal.getsignal(signal.SIGINT)
        signal.signal(signal.SIGINT, self._on_sigint)
        MenuInterrupts.active = self
        return self

    def __exit__(self, *exc):
        MenuInterrupts.active = None
        signal.signal(signal.SIGINT, self._old if self._old is not None else signal.default_int_handler)
        return False

    def _on_sigint(self, signum, frame):
        self.loop.call_soon_threadsafe(self._interrupt)

    def _interrupt(self):
        if self.busy:
            if not self.requested:
                self.requested = True
                self.task.cancel()
        else:
            CON.end_progress()
            sys.stdout.write("\nДля выхода из программы выберите 0.\n" + _last_prompt)
            sys.stdout.flush()

    def start(self):
        self.busy = True

    def stop(self):
        self.busy = False

    def catch(self) -> bool:
        """Вызывать в except CancelledError: True — это наш Ctrl+C, можно продолжать."""
        if not self.requested:
            return False
        self.requested = False
        self.busy = False
        uncancel = getattr(self.task, "uncancel", None)  # Python 3.11+
        if uncancel:
            uncancel()
        return True


def stop_hint() -> str:
    """Что делает Ctrl+C сейчас: в меню — возврат в меню, без меню — выход."""
    return "Ctrl+C — в главное меню" if MenuInterrupts.active else "Ctrl+C — выход"


class TelethonLogHandler(logging.Handler):
    """Сообщения самой библиотеки Telethon. Без этого Python печатает их как есть,
    прямо поверх строки прогресса. Пишем их в лог, а в консоль выводим понятной
    строкой на русском."""

    def emit(self, record: logging.LogRecord) -> None:
        try:
            msg = record.getMessage()
        except Exception:
            return
        LOG.info(f"Telethon: {msg}")
        if msg.startswith("Telegram is having internal issues"):
            name = record.args[0] if isinstance(record.args, tuple) and record.args else ""
            if name == "RandomIdDuplicateError":
                return  # порция уже дошла с прошлой попытки; это не сбой, пишем только в лог
            CON.say(f"Серверы Telegram перегружены ({name}). Повторяю ту же порцию "
                    "через пару секунд: без дублей и без пропусков.")
        elif record.levelno >= logging.ERROR:
            CON.say(f"Telethon: {msg}")
        # Остальные предупреждения Telethon (обрывы связи и т.п.) только в лог:
        # о них программа и так сообщает своими словами.


# Лог не растёт бесконечно: когда forwarder.log доходит до LOG_MAX_BYTES, он
# переименовывается в forwarder.log.1 (прежний .1 становится .2 и т.д.), а самый
# старый файл сверх LOG_BACKUPS удаляется. Всего на диске не больше ~20 МБ лога.
LOG_MAX_BYTES = 5 * 1024 * 1024
LOG_BACKUPS = 3


class SafeRotatingFileHandler(logging.handlers.RotatingFileHandler):
    """Если старый лог открыт в другой программе и Windows не даёт его
    переименовать, просто пишем дальше в тот же файл и пробуем позже,
    а не сыплем ошибками в консоль."""

    def doRollover(self) -> None:
        try:
            super().doRollover()
        except OSError:
            if self.stream is None:
                self.stream = self._open()


def setup_logging() -> None:
    LOG.setLevel(logging.INFO)
    if not LOG.handlers:
        fh = SafeRotatingFileHandler(LOG_PATH, maxBytes=LOG_MAX_BYTES,
                                     backupCount=LOG_BACKUPS, encoding="utf-8")
        fh.setFormatter(logging.Formatter("%(asctime)s  %(message)s", "%Y-%m-%d %H:%M:%S"))
        LOG.addHandler(fh)
    LOG.propagate = False
    tl = logging.getLogger("telethon")
    tl.setLevel(logging.WARNING)
    if not any(isinstance(h, TelethonLogHandler) for h in tl.handlers):
        tl.addHandler(TelethonLogHandler())
    tl.propagate = False
