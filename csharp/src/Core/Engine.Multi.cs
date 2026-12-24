using System.Net.Http.Json;
using TL;

namespace Forwarder.Core;

public sealed record Target(Chat Chat, Filter Filter, bool Main);

/// <summary>Итог по всем получателям одного источника. Stopped — остановка основного получателя или аккаунта.</summary>
public sealed class MultiResult
{
    public int Sent, Failed;
    public string? Stopped;
    public bool Account;
    public readonly List<(string Title, ForwardResult Result)> PerTarget = [];
}

public sealed partial class Engine
{
    private readonly Dictionary<long, (long At, Chat Chat)> _targets = [];
    private const long TargetTtl = 600_000;   // права в получателе перепроверяем не чаще раза в 10 минут

    /// <summary>Свежий получатель. «Нельзя писать» не запоминаем: вдруг права уже вернули.</summary>
    private async Task<Chat> CachedTarget(Chat dst, CancellationToken ct)
    {
        if (_targets.TryGetValue(dst.Id, out var hit) && Environment.TickCount64 - hit.At < TargetTtl) return hit.Chat;
        var now = await FreshTarget(dst, ct);
        if (now.NoPost == null) _targets[now.Id] = (Environment.TickCount64, now);
        return now;
    }

    /// <summary>Основной получатель и дополнительные со своими правилами.</summary>
    public async Task<List<Target>> Targets(Chat dst, CancellationToken ct)
    {
        var o = new List<Target> { new(await CachedTarget(dst, ct), Cfg.MainFilter(), true) };
        foreach (var r in Cfg.Routes.ToList())
        {
            if (o.Any(t => t.Chat.Id == r.Chat)) continue;
            var chat = _targets.TryGetValue(r.Chat, out var hit) ? hit.Chat : await OpenId(r.Chat, ct);
            if (chat == null) { Say($"Дополнительный получатель «{r.Title}» не найден, пропускаю."); continue; }
            o.Add(new(await CachedTarget(chat, ct), Cfg.RouteFilter(r), false));
        }
        return o;
    }

    /// <summary>Пересылает один источник всем получателям по очереди. У каждой пары свой прогресс.</summary>
    /// <param name="dead">id получателей, в которые писать уже нельзя (для пакета)</param>
    public async Task<MultiResult> ForwardAll(Chat src, List<Target> targets, CancellationToken ct, int? limit = null,
        bool dryRun = false, bool quiet = false, bool live = false, HashSet<long>? dead = null)
    {
        var res = new MultiResult();
        foreach (var t in targets)
        {
            if (t.Chat.Id == src.Id || dead?.Contains(t.Chat.Id) == true) continue;
            if (!t.Main && !dryRun && t.Chat.NoPost != null)
            {
                Say($"В «{t.Chat.Title}» писать нельзя ({t.Chat.NoPost}), пропускаю.");
                dead?.Add(t.Chat.Id);
                continue;
            }
            var r = await Forward(src, t.Chat, t.Filter, ct, limit, dryRun, quiet, live);
            res.PerTarget.Add((t.Chat.Title, r));
            res.Sent += r.Sent;
            res.Failed += r.Failed;
            if (r.Stopped == null) continue;
            _targets.Remove(t.Chat.Id);
            if (t.Main || r.Account) res.Stopped = r.Stopped;
            if (r.Account) { res.Account = true; break; }
            if (dead != null && (await FreshTarget(t.Chat, ct)).NoPost != null) dead.Add(t.Chat.Id);
        }
        return res;
    }

    /// <summary>Источник → все получатели, с уведомлением в конце.</summary>
    public async Task<bool> ForwardSource(Chat src, Chat dst, CancellationToken ct, int? limit = null, bool dryRun = false)
    {
        src = await Open(src.Peer, src.Title, ct) ?? src;
        var targets = await Targets(dst, ct);
        if (!dryRun && !Ready(src, targets[0].Chat)) return false;
        var res = await ForwardAll(src, targets, ct, limit, dryRun);
        if (dryRun) return true;
        var lines = string.Join("\n", res.PerTarget.Select(p => $"• {p.Title}: переслано {p.Result.Sent}"
            + (p.Result.Failed > 0 ? $", не удалось {p.Result.Failed}" : "") + (p.Result.Stopped != null ? $" — ОСТАНОВЛЕНО: {p.Result.Stopped}" : "")));
        var stopped = res.PerTarget.Any(p => p.Result.Stopped != null);
        if (stopped || res.Sent > 0)
            await Notify((stopped ? "⚠️ Пересылка ОСТАНОВЛЕНА" : "✅ Пересылка закончена") + $"\n\nИсточник: {src.Title}\n{lines}", ct);
        return !stopped;
    }

    // ---------------------------------------------------------------- пакет: чаты папки

    /// <summary>Последние id в чатах — одним запросом на 100 чатов. Чего узнать не удалось, того нет в ответе.</summary>
    private async Task<Dictionary<long, int>> TopIds(List<SavedChat> chats, CancellationToken ct)
    {
        var o = new Dictionary<long, int>();
        foreach (var part in chats.Chunk(100))
        {
            try { foreach (var (id, top) in await Call(() => _tg.TopMessages([.. part.Select(c => c.Peer)]), ct)) o[id] = top; }
            catch (RpcException e) when (!Errors.NeedsLogin(e)) { _log($"Последние сообщения: {e.Message}"); }   // эти чаты проверим обычным способом
        }
        return o;
    }

    public sealed class BatchResult
    {
        public int Sent;
        public string? Stopped;
        public readonly List<(string Chat, string Text)> Lines = [];
    }

    /// <summary>Пересылает чаты по очереди. Прогресс у каждого свой, поэтому прерванный пакет можно просто запустить снова.</summary>
    /// <param name="quiet">живой режим: молчать о чатах без нового и открывать только те, где оно есть</param>
    public async Task<BatchResult> Batch(string folder, List<SavedChat> queue, Chat dst, CancellationToken ct,
        bool quiet = false, bool live = false, Dictionary<long, Chat>? opened = null)
    {
        var res = new BatchResult();
        var targets = await Targets(dst, ct);
        dst = targets[0].Chat;
        if (dst.NoPost != null)
        {
            Say($"Нельзя писать в «{dst.Title}»: {dst.NoPost}.");
            res.Stopped = dst.NoPost;
            return res;
        }
        queue = [.. queue.Where(c => c.Id != dst.Id)];
        var top = quiet ? await TopIds(queue, ct) : [];
        var dead = new HashSet<long>();
        for (var n = 0; n < queue.Count; n++)
        {
            var c = queue[n];
            ct.ThrowIfCancellationRequested();
            if (top.TryGetValue(c.Id, out var newest) && targets.All(t => State.LastId($"{c.RawId}->{t.Chat.RawId}") >= newest)) continue;
            if (!quiet) Say($"── Чат {n + 1} из {queue.Count}: {c.Name} ({c.Kind})");
            Chat? src = opened?.GetValueOrDefault(c.Id);
            if (src == null)
            {
                src = await Open(c.Peer, c.Name, ct);
                if (src == null) { res.Lines.Add((c.Name, "пропущен: не открылся")); continue; }
                if (opened != null) opened[c.Id] = src;
            }
            if (src.Protected)
            {
                if (!quiet) Say("В этом чате запрещена пересылка (защищённый контент), пропускаю.");
                res.Lines.Add((c.Name, "пропущен: запрещена пересылка"));
                continue;
            }
            MultiResult r;
            try { r = await ForwardAll(src, targets, ct, quiet: quiet, live: live, dead: dead); }
            catch (ProtectedSourceException e)
            {
                Say($"«{c.Name}»: {e.Message}, пропускаю.");
                res.Lines.Add((c.Name, "пропущен: запрещена пересылка"));
                continue;
            }
            catch (RpcException e) when (!Errors.NeedsLogin(e))
            {
                Say($"Ошибка Telegram в чате «{c.Name}»: {Errors.Text(e)}. Пропускаю.");
                res.Lines.Add((c.Name, $"пропущен: {Errors.Text(e)}"));
                opened?.Remove(c.Id);
                continue;
            }
            res.Sent += r.Sent;
            if (r.Stopped != null)
            {
                // Дело в аккаунте или получателе — дальше идти незачем. Получатель в порядке — значит, в этом источнике.
                if (r.Account || dead.Contains(dst.Id))
                {
                    res.Stopped = r.Stopped;
                    res.Lines.Add((c.Name, $"остановлено: {r.Stopped}"));
                    break;
                }
                res.Lines.Add((c.Name, $"прервано: {r.Stopped} (переслано {r.Sent})"));
                continue;
            }
            res.Lines.Add((c.Name, r.Sent > 0 ? $"переслано {r.Sent}" : "нового нет"));
            if (n < queue.Count - 1 && r.Sent > 0)
            {
                await Wait(Cfg.ChatPause, left => _out.Status($"Пауза между чатами: {left}"), ct);
            }
        }
        if (quiet && res.Stopped == null) return res;
        var summary = $"Папка «{folder}» → {dst.Title}: чатов {res.Lines.Count} из {queue.Count}, переслано сообщений: {res.Sent}.";
        Say(summary);
        foreach (var (chat, text) in res.Lines) Say($"  • {chat}: {text}");
        if (res.Stopped != null) Say($"Пакет ОСТАНОВЛЕН: {res.Stopped}. Исправьте причину и запустите снова: уже пересланное повторно не придёт.");
        if (!quiet)
            await Notify((res.Stopped != null ? $"⚠️ Пакет ОСТАНОВЛЕН: {res.Stopped}" : "✅ Пакет закончен") + $"\n\n{summary}\n"
                + string.Join("\n", res.Lines.Select(l => $"• {l.Chat}: {l.Text}")), ct);
        return res;
    }

    /// <summary>Чаты папки, выбранные для пакета. null — папки нет в списке.</summary>
    public List<SavedChat>? SavedQueue()
    {
        if (SavedChats is not { } l || l.Folders.All(f => f.Title != Cfg.Folder)) return null;
        return ChatList.Order([.. l.InFolder(Cfg.Folder).Where(c => c.Id != Cfg.Target)], Cfg.FolderChats);
    }

    // ---------------------------------------------------------------- живой режим

    /// <summary>Досылает всё старое, а потом раз в LiveInterval проверяет новое. Проверка — та же пересылка, поэтому работают
    /// все фильтры и прогресс, а пришедшее во время обрыва не теряется. Работает до «Стоп» или до остановки из-за чата.</summary>
    public async Task Live(Chat dst, CancellationToken ct, Chat? src = null, string folder = "", List<SavedChat>? queue = null)
    {
        var what = src != null ? $"«{src.Title}»" : $"чаты папки «{folder}» ({queue!.Count})";
        if (src != null)
        {
            src = await Open(src.Peer, src.Title, ct) ?? src;
            dst = await CachedTarget(dst, ct);
            if (!Ready(src, dst)) return;
        }
        Say($"Живой режим: {what} → {dst.Title}. Сначала дошлю ещё не пересланное, затем буду проверять новое каждые {Fmt.Duration(Cfg.LiveInterval)}.");
        var opened = new Dictionary<long, Chat>();
        var total = 0;
        for (var quiet = false; ; quiet = true)
        {
            string? stopped;
            try
            {
                if (src != null)
                {
                    var r = await ForwardAll(src, await Targets(dst, ct), ct, quiet: quiet, live: true);
                    (total, stopped) = (total + r.Sent, r.Stopped);
                }
                else
                {
                    var r = await Batch(folder, queue!, dst, ct, quiet, live: true, opened);
                    (total, stopped) = (total + r.Sent, r.Stopped);
                }
            }
            catch (ProtectedSourceException e) { stopped = e.Message; }
            catch (RpcException e) when (Errors.AsStop(e) is { } s) { stopped = "источник: " + s.Message; }
            if (stopped != null)
            {
                _out.EndProgress();
                Say($"Живой режим ОСТАНОВЛЕН: {stopped}. Переслано за сеанс: {total}.");
                await Notify($"⚠️ Живой режим остановлен: {stopped}\n{what} → {dst.Title}, переслано за сеанс: {total}.", ct);
                return;
            }
            var (at, sent) = (DateTime.Now, total);
            BetweenChecks = true;
            try { await Wait(Math.Max(10, Cfg.LiveInterval), left => _out.Status($"Живой режим: проверено в {at:HH:mm:ss}, переслано за сеанс: {sent}. Следующая проверка через {left}"), ct); }
            finally { BetweenChecks = false; }
        }
    }

    // ---------------------------------------------------------------- уведомления

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Уведомление в Telegram: в «Избранное», в чат или от своего бота (со звуком). Ошибки не мешают пересылке.</summary>
    public async Task<bool> Notify(string text, CancellationToken ct, bool force = false)
    {
        if (!Cfg.Notify && !force) return false;
        text = "📨 Пересылка сообщений\n\n" + text;
        if (text.Length > 3900) text = text[..3900] + "\n…";
        try
        {
            if (Cfg.BotToken != "")
            {
                using var answer = await Http.PostAsJsonAsync($"https://api.telegram.org/bot{Cfg.BotToken}/sendMessage",
                    new { chat_id = await _tg.SelfId(), text }, ct);
                if (answer.IsSuccessStatusCode) return true;
                Say($"Бот не смог отправить уведомление (код {(int)answer.StatusCode}). Проверьте токен и что вы написали боту /start.");
                return false;
            }
            var to = Cfg.NotifyTo.Trim();
            InputPeer? peer = to is "" or "me" ? InputPeer.Self
                : long.TryParse(to, out var id) ? (await OpenId(id, ct))?.Peer : (await OpenLink(to, ct))?.Peer;
            if (peer == null) return false;
            await _tg.SendText(peer, text, [], WTelegram.Helpers.RandomLong(), null, false).WaitAsync(CallTimeout, ct);
            return true;
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Текст ошибки HTTP может содержать адрес с токеном — пишем только вид
            Say($"Не удалось отправить уведомление: {(e is RpcException r ? Errors.Text(r) : e.GetType().Name)}.");
            return false;
        }
    }
}
