"""Пересылка истории от старых к новым и досылка пропущенных фильтром."""
from __future__ import annotations

import asyncio
import time
from collections import Counter
from dataclasses import dataclass
from datetime import datetime, timezone

from telethon.errors import ChatForwardsRestrictedError, RPCError
from telethon.tl.types import MessageMediaWebPage, MessageService

from . import msgmap
from .chats import chat_title
from .checks import ready
from .console import CON, LOG, ask, fmt_duration, stop_hint
from .dedupe import SEEN, dst_key, media_keys
from .filters import Filter, main_filter
from .msgtypes import MSG_TYPES, format_counts, msg_type
from .network import FLOOD_WAITS, NET_ERRORS, iter_history, net_call
from .sending import StopForwarding, Unit, send_units
from .state import add_failed, get_failed, get_last_id, get_skipped, load_state, save_state, state_key
from .textedit import CAPTION_MAX, TEXT_MAX, TextRules, transform, utf16_len

FRESH_ALBUM = 60  # с. В живом режиме альбом моложе этого ждёт следующей проверки:
                  # Telegram мог ещё не получить все его фото.


@dataclass
class ForwardResult:
    sent: int = 0                  # переслано за этот запуск
    stopped: str | None = None     # причина остановки (StopForwarding), если была
    failed: int = 0                # не удалось отправить (пропущены)


def copy_rules(cfg: dict) -> TextRules:
    if cfg.get("mode") != "copy":
        return TextRules()
    return cfg.get("copy_rules") or TextRules()


def has_media(m) -> bool:
    """Есть ли у сообщения своё медиа (превью ссылки — не медиа: его не отправить отдельно)."""
    media = getattr(m, "media", None)
    return media is not None and not isinstance(media, MessageMediaWebPage)


def reply_src_id(msgs: list) -> int | None:
    """id сообщения источника, ответом на которое был пост (None — не ответ)."""
    for m in msgs:
        r = getattr(m, "reply_to", None)
        rid = getattr(r, "reply_to_msg_id", None) if r is not None else None
        if rid and not getattr(r, "reply_to_peer_id", None):  # ответ в другом чате — не наш
            return rid
    return None


def make_unit(msgs: list, rules: TextRules, keys: list[str] | None = None,
              replies: bool = False) -> Unit | None:
    """Пост для отправки. При копировании с правкой текста готовит новый текст.
    None — после правки ничего не осталось (текст без медиа и текст убран).
    replies — запомнить, ответом на какое сообщение был пост."""
    unit = Unit(list(msgs), None, keys or [], reply_src_id(msgs) if replies else None)
    if not rules.active():
        return unit
    # Подпись добавляем к последнему куску с текстом (в альбоме текст обычно у одного фото).
    with_text = [i for i, m in enumerate(msgs) if getattr(m, "message", "")]
    sig_at = with_text[-1] if with_text else 0
    edited, changed = [], False
    for i, m in enumerate(msgs):
        src_text, src_ents = getattr(m, "message", "") or "", getattr(m, "entities", None)
        text, ents, ch = transform(src_text, src_ents, rules, last=(i == sig_at))
        limit = CAPTION_MAX if has_media(m) else TEXT_MAX
        if i == sig_at and rules.append and utf16_len(text) > limit:
            # С подписью текст не влезает в предел Telegram — отправляем без подписи.
            text, ents, ch = transform(src_text, src_ents, rules, last=False)
            LOG.info(f"#{m.id}: подпись не добавлена — текст и так слишком длинный")
        edited.append((text, ents))
        changed = changed or ch
    if len(msgs) == 1 and not has_media(msgs[0]) and not edited[0][0].strip():
        return None
    if changed:
        unit.edited = edited
    return unit


async def forward(client, cfg, src, dst, limit: int | None = None,
                  dry_run: bool = False, flt: Filter | None = None,
                  quiet: bool = False, live: bool = False) -> ForwardResult:
    """Читает историю от старых к новым и пересылает по ходу чтения, порциями.
    Альбом (несколько фото в одном посте) никогда не разрывается.
    flt — фильтр для этого получателя (по умолчанию — общий из настроек).
    quiet — не писать ничего, если новых сообщений нет (живой режим).
    live — живой режим: свежий альбом подождёт следующей проверки."""
    flt = flt or main_filter(cfg)
    last_id = get_last_id(src, dst)
    batch_size = max(10, min(cfg["batch_size"], 100))
    pause = cfg["batch_pause"]
    copy = cfg.get("mode") == "copy"
    rules = copy_rules(cfg)
    seen = SEEN.for_dst(dst_key(dst)) if cfg.get("skip_duplicates") else None
    replies = bool(cfg.get("keep_replies"))
    state = load_state()
    key = state_key(src, dst)
    id_map: dict[int, int] = {}  # отправленные в этом запуске: id в источнике -> в получателе

    header = [f"\n{chat_title(src)}  ->  {chat_title(dst)}",
              f"Продолжаю после сообщения #{last_id}" if last_id else "Начинаю с самого старого сообщения"]
    header_shown = False

    def show_header():
        nonlocal header_shown
        if not header_shown:
            header_shown = True
            for line in header:
                CON.say(line)

    if not quiet:
        show_header()
    newest = await net_call(client, lambda: client.get_messages(src, limit=1))
    end_id = newest[0].id if newest else 0
    if end_id <= last_id:
        if not quiet:
            CON.say("Новых сообщений для пересылки нет.")
        return ForwardResult()
    if not quiet:
        if dry_run:
            CON.say("Пробный прогон: ничего не пересылается, только показываю порции.")
        else:
            print(f"Остановить можно в любой момент: {stop_hint()}. "
                  "Следующая пересылка продолжит с того же места.\n")
        if not flt.is_empty():
            CON.say(f"Фильтр: {flt.describe()}")
        if copy:
            CON.say("Режим: копирование (без пометки «Переслано из…»)")

    started = time.monotonic()
    sent = service = protected = by_date = by_words = dups = emptied = 0
    failed: list[int] = []
    kind: dict[int, str] = {}      # id -> тип, для лога и итога
    sent_types: Counter = Counter()
    filtered: Counter = Counter()  # пропущено фильтром типов
    pending_skip: list[tuple[int, str]] = []  # (id, тип), ещё не записанные в state
    run_seen: set[str] = set()     # медиа, уже поставленные в очередь в этом запуске

    def commit_skipped(upto: int):
        """Запоминаем пропущенные фильтром до позиции upto, чтобы их можно было дослать."""
        nonlocal pending_skip
        sk = get_skipped(state, key)
        keep = []
        for mid, t in pending_skip:
            if mid <= upto:
                ids = sk.setdefault(t, [])
                if mid not in ids:
                    ids.append(mid)
            else:
                keep.append((mid, t))
        pending_skip = keep

    batches_sent = 0
    read_pos = last_id

    def show(note: str = ""):
        if quiet and not header_shown:
            return
        frac = (read_pos - last_id) / (end_id - last_id)
        CON.progress(frac, started, f"переслано {sent}  {note}")

    def on_wait(seconds):
        CON.say(f"Telegram просит подождать {fmt_duration(seconds)} (защита от флуда), жду...")
        show("ожидание")

    async def mark_read(max_id: int):
        """По желанию отмечаем пересланное прочитанным в источнике."""
        if not cfg.get("mark_read"):
            return
        try:
            await client.send_read_acknowledge(src, max_id=max_id)
        except FLOOD_WAITS as e:
            LOG.info(f"Отметка прочитанным пропущена (FloodWait {e.seconds} с)")
        except (RPCError, ValueError, *NET_ERRORS) as e:
            LOG.info(f"Не удалось отметить прочитанным: {e}")

    def remember_sent(units: list[Unit], upto: int, bad: list[int]):
        """Отмечаем отправленное: прогресс, пропущенные фильтром, неудачные (их можно
        дослать), медиа для пропуска дублей, соответствие id для ответов."""
        nonlocal sent
        done_units = [u for u in units if u.ids[-1] <= upto]
        for u in done_units:
            ok_ids = [i for i in u.ids if i not in bad]
            sent += len(u.ids)
            sent_types.update(kind.pop(i, "other") for i in ok_ids)
            if seen is not None and ok_ids:
                seen.update(u.keys)
        failed.extend(i for i in bad if i <= upto and i not in failed)
        if bad:
            add_failed(state, key, [i for i in bad if i <= upto])
        state[key] = upto
        commit_skipped(upto)
        save_state(state)
        if seen is not None:
            SEEN.save()
        if replies:
            msgmap.remember(key, {s: d for s, d in id_map.items() if s <= upto})

    async def flush(units: list[Unit]):
        nonlocal batches_sent, sent
        if not units:
            return
        show_header()
        ids = [i for u in units for i in u.ids]
        if dry_run:
            CON.say(f"  порция {batches_sent + 1}: {len(ids)} сообщ., #{ids[0]}..#{ids[-1]}")
            sent += len(ids)
            sent_types.update(kind.pop(i, "other") for i in ids)
        else:
            if batches_sent:
                show("пауза")
                await asyncio.sleep(pause)
            show("отправка")
            try:
                bad = await send_units(client, dst, src, units, on_wait, copy=copy, id_map=id_map,
                                       reply_lookup=(lambda r: msgmap.lookup(key, r)) if replies else None)
            except (StopForwarding, ChatForwardsRestrictedError) as stop:
                last_ok = getattr(stop, "last_ok", None)
                if last_ok:  # часть порции успела уйти — запоминаем её
                    remember_sent(units, last_ok, getattr(stop, "failed", []))
                    await mark_read(last_ok)
                raise
            for mid in ids:
                if mid not in bad:
                    LOG.info(f"  #{mid}: {MSG_TYPES[kind.get(mid, 'other')]}")
            remember_sent(units, ids[-1], bad)
            await mark_read(ids[-1])
        batches_sent += 1
        show()

    batch: list[Unit] = []
    batch_len = 0
    stopped_by_limit = False

    async def add_unit(unit: Unit) -> bool:
        """Добавляет пост (или альбом) в порцию. False, если достигнут лимит."""
        nonlocal batch, batch_len
        n = len(unit.msgs)
        if limit is not None and sent + batch_len > 0 and sent + batch_len + n > limit:
            return False
        if batch and batch_len + n > batch_size:
            await flush(batch)
            batch, batch_len = [], 0
        batch.append(unit)
        batch_len += n
        for u in unit.keys:
            run_seen.add(u)
        return True

    async def posts():
        """Посты по порядку: одиночные сообщения и альбомы целиком."""
        cur, gid = [], None
        offset = flt.date_from_utc() if not last_id else None  # сразу к нужной дате
        # Только до end_id: что пришло во время пересылки, дошлёт следующий запуск
        # (иначе альбом, который ещё догружается, мог бы уйти по частям).
        async for msg in iter_history(client, src, last_id, on_wait, offset_date=offset,
                                      max_id=end_id + 1):
            g = getattr(msg, "grouped_id", None)
            if cur and g and g == gid:
                cur.append(msg)
                continue
            if cur:
                yield cur
            cur, gid = [msg], g
        if cur:
            yield cur

    show()
    last_done = last_id  # последний пост, по которому всё решено (отправлен или пропущен)
    try:
        reads = 0
        async for msgs in posts():
            if limit is not None and sent + batch_len >= limit:
                stopped_by_limit = True
                break
            reads += len(msgs)
            read_pos = msgs[-1].id
            if reads % 100 < len(msgs):
                show()
            # Служебные («вступил в группу», «закреплено») и защищённые — пропускаем.
            keep = []
            for m in msgs:
                if isinstance(m, MessageService):
                    service += 1
                elif getattr(m, "noforwards", False):
                    protected += 1
                else:
                    keep.append(m)
            if not keep:
                last_done = msgs[-1].id
                continue
            date = keep[0].date
            if date and flt.too_new(date):
                break  # дальше только ещё более новые — для этого фильтра история закончилась
            if date and flt.too_old(date):
                by_date += 1
                last_done = msgs[-1].id
                continue
            if flt.has_text_rules() and not flt.text_ok(" ".join(m.message or "" for m in keep)):
                by_words += 1
                last_done = msgs[-1].id
                continue
            parts = []
            for m in keep:
                t = msg_type(m)
                if t in flt.types:
                    kind[m.id] = t
                    parts.append(m)
                else:
                    filtered[t] += 1
                    pending_skip.append((m.id, t))
            keys: list[str] = []
            if seen is not None:
                fresh = []
                for m in parts:
                    mk = media_keys(m)
                    if mk and any(k in seen or k in run_seen for k in mk):
                        dups += 1
                        kind.pop(m.id, None)
                        continue
                    fresh.append(m)
                    keys += mk
                parts = fresh
            if not parts:
                last_done = msgs[-1].id
                continue
            unit = make_unit(parts, rules, keys, replies)
            if unit is None:
                emptied += 1
                last_done = msgs[-1].id
                continue
            # Свежий альбом (даже если пока пришла только его первая часть) ждёт следующей проверки.
            if live and getattr(msgs[-1], "grouped_id", None) and msgs[-1].date and \
                    (datetime.now(timezone.utc) - msgs[-1].date).total_seconds() < FRESH_ALBUM:
                stopped_by_limit = True  # свежий альбом — дошлём при следующей проверке
                break
            if not await add_unit(unit):
                stopped_by_limit = True
                break
            last_done = msgs[-1].id
        await flush(batch)
        if not stopped_by_limit:
            read_pos = end_id
            # Всё прочитано: запоминаем позицию, чтобы не перечитывать пропущенное в конце.
            # Только до последнего реально обработанного поста: то, что придёт позже,
            # останется непрочитанным и будет переслано при следующем запуске.
            if not dry_run and last_done > state.get(key, 0):
                state[key] = last_done
                commit_skipped(last_done)
                save_state(state)
                await mark_read(last_done)
    except StopForwarding as stop:
        CON.end_progress()
        show_header()
        last = state.get(key, 0) if not dry_run else last_id
        CON.say(f"\nПересылка ОСТАНОВЛЕНА: {stop.reason}.")
        CON.say(f"Переслано за этот запуск: {sent}. Прогресс сохранён: до сообщения #{last}, "
                "дальше ничего не пропущено.")
        CON.say("Проверьте получателя (пункт 3 меню) и запустите пересылку снова — "
                "она продолжится с этого места.")
        if failed:
            CON.say(f"Не удалось отправить: {len(failed)} — их можно дослать (пункт 10).")
        return ForwardResult(sent - len(failed), stop.reason, len(failed))
    show()
    CON.end_progress()

    if quiet and not header_shown:
        return ForwardResult()  # ничего не отправлено, пропущенное не показываем
    if service:
        CON.say(f"Пропущено служебных (вход/выход участников, закрепы и т.п.): {service}")
    if protected:
        CON.say(f"Пропущено с запретом пересылки: {protected}")
    if by_date:
        CON.say(f"Пропущено по дате: {by_date} постов")
    if by_words:
        CON.say(f"Пропущено по словам: {by_words} постов")
    if filtered:
        CON.say(f"Пропущено фильтром типов: {sum(filtered.values())} ({format_counts(filtered)})")
    if dups:
        CON.say(f"Пропущено дублей (это медиа уже есть в получателе): {dups}")
    if emptied:
        CON.say(f"Пропущено текстовых, от которых после правки ничего не осталось: {emptied}")
    if sent_types:
        CON.say(f"{'Было бы переслано' if dry_run else 'Переслано'} по типам: {format_counts(sent_types)}")
    if dry_run:
        CON.say(f"Пробный прогон: было бы переслано {sent}, порций: {batches_sent}.")
    elif sent:
        CON.say(f"Готово за {fmt_duration(time.monotonic() - started)}: "
                f"переслано {sent - len(failed)} из {sent}"
                + (f", не удалось {len(failed)} (их можно дослать, пункт 10)" if failed else "") + ".")
    else:
        CON.say("Новых сообщений для пересылки нет.")
    return ForwardResult(sent - len(failed), None, len(failed))


# ================================================================ досылка пропущенных

def group_posts(msgs: list) -> list[list]:
    """Сообщения (по порядку) -> посты: подряд идущие части одного альбома вместе."""
    out: list[list] = []
    for m in msgs:
        g = getattr(m, "grouped_id", None)
        if out and g and getattr(out[-1][0], "grouped_id", None) == g:
            out[-1].append(m)
        else:
            out.append([m])
    return out


FAILED = "_failed"  # «тип» для досылки: посты, которые раньше не удалось отправить


def chunk_posts(posts: list[list], size: int) -> list[list[list]]:
    """Посты -> порции не больше size сообщений; альбом никогда не делится между порциями."""
    out: list[list[list]] = []
    n = 0
    for p in posts:
        if out and n + len(p) <= size:
            out[-1].append(p)
            n += len(p)
        else:
            out.append([p])
            n = len(p)
    return out


async def send_skipped(client, cfg, src, dst) -> None:
    """Досылает сообщения, ранее пропущенные фильтром типов или не отправленные из-за ошибки."""
    state = load_state()
    key = state_key(src, dst)
    sk = get_skipped(state, key)
    fl = get_failed(state, key)
    avail = [t for t in MSG_TYPES if sk.get(t)] + ([FAILED] if fl else [])
    if not avail:
        print("Пропущенных фильтром и неотправленных сообщений нет.")
        return

    def label(t):
        return "не удалось отправить раньше" if t == FAILED else MSG_TYPES[t]

    def ids_of(t):
        return fl if t == FAILED else sk[t]

    print(f"\nМожно дослать в «{chat_title(dst)}»:")
    for i, t in enumerate(avail, 1):
        print(f"  {i}. {label(t)}: {len(ids_of(t))}")
    ans = await ask("\nКакие дослать? Номера через пробел, «все», Enter — отмена: ")
    if not ans:
        return
    if ans.lower() in ("все", "all"):
        chosen = avail
    else:
        chosen = [avail[int(x) - 1] for x in ans.replace(",", " ").split()
                  if x.isdigit() and 1 <= int(x) <= len(avail)]
    if not chosen:
        print("Ничего не выбрано.")
        return
    if not await ready(client, src, dst):
        return

    type_of: dict[int, str] = {}
    for t in chosen:
        for mid in ids_of(t):
            type_of.setdefault(mid, t)
    todo = sorted(type_of)
    total = len(todo)
    batch_size = max(10, min(cfg["batch_size"], 100))
    pause = cfg["batch_pause"]
    copy = cfg.get("mode") == "copy"
    rules = copy_rules(cfg)
    replies = bool(cfg.get("keep_replies"))
    seen = SEEN.for_dst(dst_key(dst)) if cfg.get("skip_duplicates") else None
    CON.say(f"\nДосылаю {total} сообщ. ({', '.join(label(t) for t in chosen)}) "
            "от старых к новым. В получателе они окажутся после уже пересланных.")
    started = time.monotonic()
    done, failed = 0, []

    def on_wait(seconds):
        CON.say(f"Telegram просит подождать {fmt_duration(seconds)} (защита от флуда), жду...")

    def forget(ids):
        for mid in ids:
            t = type_of.get(mid)
            lst = ids_of(t) if t and (t == FAILED or t in sk) else None
            if lst is not None and mid in lst:
                lst.remove(mid)
                if t != FAILED and not lst:
                    del sk[t]

    # Читаем все нужные сообщения (по 100 за запрос), затем собираем альбомы и делим на порции.
    msgs = []
    for i in range(0, total, 100):
        part = todo[i:i + 100]
        got = await net_call(client, lambda: client.get_messages(src, ids=part))
        forget([mid for mid, m in zip(part, got) if m is None])  # удалены в источнике
        msgs += [m for m in got if m is not None]
    save_state(state)
    if len(msgs) < total:
        CON.say(f"Удалены в источнике (досылать нечего): {total - len(msgs)}")
        total = len(msgs)
    if not msgs:
        return
    chunks = chunk_posts(group_posts(msgs), batch_size)
    id_map: dict[int, int] = {}
    for ci, chunk_posts_ in enumerate(chunks):
        chunk = [m.id for p in chunk_posts_ for m in p]
        if ci:
            CON.progress(done / total, started, f"дослано {done}  пауза")
            await asyncio.sleep(pause)
        CON.progress(done / total, started, f"дослано {done}  отправка")
        units = [u for u in (make_unit(p, rules, None, replies) for p in chunk_posts_) if u is not None]
        try:
            bad = await send_units(client, dst, src, units, on_wait, copy=copy, id_map=id_map,
                                   reply_lookup=(lambda r: msgmap.lookup(key, r)) if replies else None) \
                if units else []
        except StopForwarding as stop:
            if stop.last_ok:
                forget([mid for mid in chunk if mid <= stop.last_ok and mid not in stop.failed])
            save_state(state)
            CON.end_progress()
            CON.say(f"Досылка ОСТАНОВЛЕНА: {stop.reason}. Недосланные остались в списке.")
            return
        failed += bad
        forget([mid for mid in chunk if mid not in bad])  # неудачные остаются в списке
        if bad:
            add_failed(state, key, bad)
            for mid in bad:  # теперь они в списке «не удалось», а не в списке типа
                t = type_of.get(mid)
                if t and t != FAILED and mid in sk.get(t, []):
                    sk[t].remove(mid)
                    if not sk[t]:
                        del sk[t]
        save_state(state)
        if seen is not None:
            for p in chunk_posts_:
                if not any(m.id in bad for m in p):
                    seen.update(k for m in p for k in media_keys(m))
            SEEN.save()
        if replies:
            msgmap.remember(key, id_map)
        done += len(chunk)
        CON.progress(done / total, started, f"дослано {done}")
    CON.end_progress()
    CON.say(f"Дослано {total - len(failed)} из {total}"
            + (f", не удалось {len(failed)} (остались в списке, см. forwarder.log)" if failed else "")
            + ".")
