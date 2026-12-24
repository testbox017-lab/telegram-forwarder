"""Ctrl+C в меню: возврат в главное меню вместо выхода из программы."""
from __future__ import annotations

import asyncio
import builtins
import os
import queue
import signal
import sys
import unittest

import tgforwarder.console as console
import tgforwarder.menu as menu_mod

from .fakes import Chat, TempDirCase

SRC, DST = Chat(1, "Источник"), Chat(10, "Получатель")


@unittest.skipIf(sys.platform == "win32", "os.kill(SIGINT) в тестах — только Linux/macOS")
class CtrlCTest(TempDirCase):
    def setUp(self):
        super().setUp()
        self.lines: queue.Queue = queue.Queue()
        self.input_calls = 0
        self._old_input = builtins.input

        def fake_input(prompt=""):
            self.input_calls += 1
            return self.lines.get(timeout=10)
        builtins.input = fake_input
        console._pending = None
        self.started = asyncio.Event()
        self.forwarded = []

        async def resolve_chat(client, ref):
            return {"src": SRC, "dst": DST}.get(ref)

        async def same(client, cfg, dst):
            return dst

        async def yes(*a, **k):
            return True

        async def nothing(*a, **k):
            return None

        async def hang(client, cfg, src, dst, **kw):
            self.forwarded.append(kw)
            self.started.set()
            await self._sleep(100)  # «долгая пересылка»
        self._menu_patches = {"resolve_chat": resolve_chat, "refresh_target": same, "ready": yes,
                              "notify_single": nothing, "forward_all": hang}
        self._menu_old = {k: getattr(menu_mod, k) for k in self._menu_patches}
        for k, v in self._menu_patches.items():
            setattr(menu_mod, k, v)

    def tearDown(self):
        for k, v in self._menu_old.items():
            setattr(menu_mod, k, v)
        builtins.input = self._old_input
        super().tearDown()

    def ctrl_c(self):
        os.kill(os.getpid(), signal.SIGINT)

    async def run_menu(self, driver):
        cfg = self.cfg(source="src", target="dst")
        self.sigint_before = signal.getsignal(signal.SIGINT)
        await asyncio.wait_for(asyncio.gather(menu_mod.menu(None, cfg), driver()), 10)

    def out(self) -> str:
        return sys.stdout.getvalue()

    async def test_ctrl_c_during_forwarding_returns_to_menu(self):
        async def driver():
            self.lines.put("5")
            await self.started.wait()
            self.ctrl_c()
            await self._sleep(0.2)
            self.lines.put("0")
        await self.run_menu(driver)
        self.assertEqual(len(self.forwarded), 1)
        self.assertIn("Возврат в главное меню", self.out())
        self.assertEqual(self.input_calls, 2)  # меню спросило снова, программа не закрылась
        self.assertIs(signal.getsignal(signal.SIGINT), self.sigint_before)  # обработчик вернули

    async def test_ctrl_c_on_main_menu_does_not_exit(self):
        async def driver():
            await self._sleep(0.2)
            self.ctrl_c()
            await self._sleep(0.2)
            self.lines.put("0")
        await self.run_menu(driver)
        self.assertIn("Для выхода из программы выберите 0", self.out())

    async def test_ctrl_c_during_question_keeps_single_input(self):
        """Прервали посреди вопроса внутри пункта (пункт 6: «Сколько сообщений»):
        следующий ввод попадает в главное меню, второй поток input() не создаётся."""
        async def driver():
            self.lines.put("6")
            while self.input_calls < 2:
                await self._sleep(0.02)
            self.ctrl_c()
            await self._sleep(0.2)
            self.lines.put("0")  # это уже ответ главному меню
        await self.run_menu(driver)
        self.assertEqual(self.input_calls, 2)
        self.assertEqual(self.forwarded, [])
        self.assertIn("Возврат в главное меню", self.out())

    async def test_stop_hint(self):
        self.assertEqual(console.stop_hint(), "Ctrl+C — выход")
        with console.MenuInterrupts():
            self.assertEqual(console.stop_hint(), "Ctrl+C — в главное меню")
