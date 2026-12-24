"""Уведомления в Telegram: пересылка закончилась или остановилась из-за ошибки.

По умолчанию сообщение уходит в «Избранное» вашего аккаунта (приходит без звука,
ведь вы пишете сами себе). Если в настройках указан токен своего бота
(создаётся у @BotFather), сообщение придёт от бота — со звуком, как обычное.
Боту нужно один раз написать /start, иначе Telegram не даст ему вам написать."""
from __future__ import annotations

import asyncio
import json
import urllib.error
import urllib.parse
import urllib.request

from .chats import chat_title
from .console import CON, LOG

MAX_LEN = 3900  # у Telegram предел 4096 символов


def _bot_send(token: str, chat_id: int, text: str) -> None:
    data = urllib.parse.urlencode({"chat_id": chat_id, "text": text}).encode()
    req = urllib.request.Request(f"https://api.telegram.org/bot{token}/sendMessage", data=data)
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            json.load(r)
    except urllib.error.HTTPError as e:
        try:
            desc = json.load(e).get("description", "")
        except ValueError:
            desc = ""
        raise RuntimeError(desc or str(e)) from e


async def notify(client, cfg: dict, text: str, force: bool = False) -> bool:
    """Отправляет уведомление, если они включены. Ошибки не мешают работе программы."""
    if not (cfg.get("notify") or force):
        return False
    text = "📨 Пересылка сообщений\n\n" + text
    if len(text) > MAX_LEN:
        text = text[:MAX_LEN] + "\n…"
    try:
        token = cfg.get("notify_bot_token", "")
        if token:
            me = await client.get_me()
            await asyncio.to_thread(_bot_send, token, me.id, text)
        else:
            to = cfg.get("notify_to") or "me"
            if to.lstrip("-").isdigit():
                to = int(to)
            await client.send_message(to, text, link_preview=False)
        LOG.info(f"Уведомление отправлено: {text[:200]!r}")
        return True
    except Exception as e:  # noqa: BLE001 — уведомление никогда не должно ронять пересылку
        CON.say(f"Не удалось отправить уведомление: {e}")
        if cfg.get("notify_bot_token"):
            CON.say("Проверьте токен бота и что вы написали боту /start.")
        return False


def summary_text(src, res) -> str:
    lines = [f"Источник: {chat_title(src)}"]
    for title, r in res.per_target:
        line = f"• {title}: переслано {r.sent}"
        if r.failed:
            line += f", не удалось {r.failed}"
        if r.stopped:
            line += f" — ОСТАНОВЛЕНО: {r.stopped}"
        lines.append(line)
    return "\n".join(lines)


async def notify_single(client, cfg, src, res) -> None:
    """Уведомление после пересылки одного источника (если что-то переслано или остановлено)."""
    if res.stopped or any(r.stopped for _, r in res.per_target):
        await notify(client, cfg, "⚠️ Пересылка ОСТАНОВЛЕНА\n\n" + summary_text(src, res))
    elif res.sent:
        await notify(client, cfg, "✅ Пересылка закончена\n\n" + summary_text(src, res))
