"""Пересылка сообщений из одной группы/канала Telegram в другую.

Обычный запуск: двойной щелчок по start.bat (или `python forwarder.py`),
дальше всё через меню.

Запуск без меню (для планировщика и т.п.):
  python forwarder.py --check        проверить вход и доступ к чатам
  python forwarder.py --dry-run      показать порции, ничего не пересылая
  python forwarder.py --run          переслать источник во всех получателей
  python forwarder.py --run --limit 100   переслать не больше 100 сообщений
  python forwarder.py --batch        пакетно: чаты папки из config.ini (source_folder)
  python forwarder.py --run --live   переслать и остаться: пересылать новые сразу
  python forwarder.py --auto         сделать то, что задано в config.ini [auto]
  python forwarder.py --reset        забыть прогресс (начать с самого старого)
scheduled.bat — то же, что --auto, но без «Нажмите любую клавишу» в конце.
"""

from tgforwarder.app import run

if __name__ == "__main__":
    run()
