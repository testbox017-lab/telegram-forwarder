using TL;

namespace Forwarder.Core;

/// <summary>Вся пересылка: чтение истории, порции, повторы после сбоев. Разложена по файлам Engine.*.cs.
/// Ничего не знает про окно: пишет в IOutput, останавливается через CancellationToken.</summary>
public sealed partial class Engine
{
    private readonly ITelegram _tg;
    private readonly IOutput _out;
    private readonly Action<string> _log;
    private readonly string _dir;
    private readonly Action _saveSettings;

    public Settings Cfg { get; set; }
    public State State { get; }
    public SeenMedia Seen { get; }
    public ReplyMap Replies { get; }
    /// <summary>Идёт пауза или нет связи: программа ждёт, а не работает.</summary>
    public bool Resting { get; private set; }
    /// <summary>Живой режим всё проверил и ждёт следующей проверки: удобное время, чтобы обновить программу.</summary>
    public bool BetweenChecks { get; private set; }
    /// <summary>Пауза. В тестах — мгновенная.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public Engine(ITelegram tg, Settings cfg, string dir, IOutput output, Action<string> log, Action saveSettings)
    {
        (_tg, Cfg, _dir, _out, _log, _saveSettings) = (tg, cfg, dir, output, log, saveSettings);
        State = new State(Path.Combine(dir, "state.json"));
        Seen = new SeenMedia(Path.Combine(dir, "media_seen.json"), Say);
        Replies = new ReplyMap(Path.Combine(dir, "reply_map.tsv"), log);
    }

    private void Say(string text)
    {
        _out.Say(text);
        _log(text);
    }

    private Task Wait(double seconds, CancellationToken ct) => Delay(TimeSpan.FromSeconds(seconds), ct);

    /// <summary>Пауза с обратным отсчётом: show раз в секунду получает, сколько осталось.</summary>
    private async Task Wait(double seconds, Action<string> show, CancellationToken ct)
    {
        show(Fmt.Duration(seconds));
        var started = Environment.TickCount64;
        // await using ждёт конца последнего вызова: отсчёт не перепишет то, что появится в строке состояния после паузы
        await using var tick = new Timer(_ =>
        {
            var left = Math.Round(seconds - (Environment.TickCount64 - started) / 1000.0);
            if (left > 0) show(Fmt.Duration(left));
        }, null, 1000, 1000);
        Resting = true;
        try { await Delay(TimeSpan.FromSeconds(seconds), ct); }
        finally { Resting = false; }
    }

    // ---------------------------------------------------------------- запросы с повтором

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    /// <summary>Запрос на чтение: при обрыве сети ждём её и повторяем, при сбоях Telegram — с нарастающей паузой.</summary>
    private Task<T> Call<T>(Func<Task<T>> request, CancellationToken ct) => Repeat(() => request().WaitAsync(CallTimeout, ct), 2, ct);

    /// <summary>Отправка с заранее заданными random_id. Если первая попытка всё-таки дошла, Telegram на повтор ответит
    /// RANDOM_ID_DUPLICATE, и сообщения не придут второй раз (тогда ответ — null).
    /// «Стоп» не обрывает уже ушедший запрос: сначала узнаём итог, чтобы записать прогресс.</summary>
    private async Task<UpdatesBase?> Send(Func<Task<UpdatesBase>> request, string what, CancellationToken ct)
    {
        async Task<UpdatesBase> Once()
        {
            ct.ThrowIfCancellationRequested();
            var task = request();
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            try { return await task.WaitAsync(CallTimeout, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { return await task.WaitAsync(StopGrace); }
                catch (TimeoutException) { throw new OperationCanceledException(ct); }
            }
        }
        try { return await Repeat(Once, 5, ct); }
        catch (RpcException e) when (Errors.IsDuplicate(e))
        {
            _log($"{what} уже были отправлены до сбоя, не повторяю");
            return null;
        }
    }

    private async Task<T> Repeat<T>(Func<Task<T>> attempt, int floodExtra, CancellationToken ct)
    {
        for (var trouble = 0; ;)
        {
            Exception error;
            try { return await attempt(); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && Errors.Kind(e) != Trouble.None) { error = e; }
            switch (Errors.Kind(error))
            {
                case Trouble.Flood:
                    var wait = ((RpcException)error).X + floodExtra;
                    Say($"Telegram просит подождать {Fmt.Duration(wait)} (защита от флуда), жду…");
                    await Wait(wait, left => _out.Status($"Жду ещё {left}: так попросил Telegram"), ct);
                    break;
                case Trouble.Network:
                    await WaitNetwork(error, ct);
                    break;
                default:
                    var pause = Math.Min(30 * Math.Pow(2, trouble++), 600);
                    _log($"Сбой Telegram: {error.Message}");
                    Say($"У Telegram временные неполадки. Жду {Fmt.Duration(pause)} и повторю. Прогресс сохранён, дублей не будет.");
                    await Wait(pause, left => _out.Status($"Неполадки у Telegram, повторю через {left}"), ct);
                    break;
            }
        }
    }

    /// <summary>Связь пропала: ждём сколько угодно, пока не вернётся, и подключаемся заново.</summary>
    private async Task WaitNetwork(Exception error, CancellationToken ct)
    {
        _log($"Обрыв: {error.GetType().Name}: {error.Message}");
        var started = Environment.TickCount64;
        var said = false;
        Resting = true;
        try
        {
            for (var pause = 2.0; ; pause = Math.Min(pause * 2, 60))
            {
                await Wait(pause, ct);
                try
                {
                    await _tg.Reconnect().WaitAsync(TimeSpan.FromSeconds(45), ct);
                    if (said) Say($"Связь восстановлена (не было {Fmt.Duration((Environment.TickCount64 - started) / 1000.0)}), продолжаю.");
                    return;
                }
                catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && Errors.Kind(e) != Trouble.None)
                {
                    _log($"Переподключение не удалось: {e.GetType().Name}: {e.Message}");
                    if (!said) Say("Нет связи с Telegram. Жду, пока появится интернет… Прогресс сохранён, ничего не потеряется.");
                    said = true;
                    _out.Status("Нет связи, жду интернет…");
                }
            }
        }
        finally { Resting = false; }
    }

    // ---------------------------------------------------------------- чаты

    private string ChatsPath => Path.Combine(_dir, "chats_cache.json");
    private ChatList? _chats;

    public ChatList? SavedChats => _chats ??= ChatList.Load(ChatsPath);

    public async Task<ChatList> Chats(bool refresh, CancellationToken ct)
    {
        if (!refresh && SavedChats is { } saved) return saved;
        Say("Загружаю из Telegram список групп, каналов, ботов и папок…");
        _out.Status("Загружаю список чатов…");
        var list = await Repeat(() => _tg.LoadChats().WaitAsync(TimeSpan.FromMinutes(10), ct), 2, ct);
        list.Save(ChatsPath);
        var bots = list.Chats.Count(c => c.IsBot);
        Say($"Загружено: групп и каналов — {list.Chats.Count - bots}, ботов — {bots}, папок — {list.Folders.Count}.");
        return _chats = list;
    }

    /// <summary>Свежие данные чата. null — не открылся (причина в журнале).</summary>
    public async Task<Chat?> Open(InputPeer peer, string name, CancellationToken ct)
    {
        try
        {
            if (await Call(() => _tg.Open(peer), ct) is { } chat) return chat;
            Say($"Не удалось открыть «{name}»: Telegram его не нашёл.");
        }
        catch (RpcException e) when (!Errors.NeedsLogin(e))
        {
            Say($"Не удалось открыть «{name}»: {Errors.Text(e)}. Возможно, вы вышли из этого чата. Обновите список чатов.");
        }
        return null;
    }

    public async Task<Chat?> OpenId(long id, CancellationToken ct)
    {
        if (id == 0) return null;
        var saved = (await Chats(false, ct)).ById(id) ?? (await Chats(true, ct)).ById(id);
        if (saved != null) return await Open(saved.Peer, saved.Name, ct);
        Say($"Чат {id} не найден в вашем списке. Выберите его заново.");
        return null;
    }

    /// <summary>Чат по @username или ссылке t.me/имя.</summary>
    public async Task<Chat?> OpenLink(string link, CancellationToken ct)
    {
        var name = LinkName(link);
        if (name == null) { Say($"Не понял ссылку «{link}». Нужно @имя или https://t.me/имя."); return null; }
        try
        {
            var chat = await Call(() => _tg.Resolve(name), ct);
            if (chat == null) { Say($"«{link}» не найден."); return null; }
            Remember(chat);
            return chat;
        }
        catch (RpcException e) when (!Errors.NeedsLogin(e)) { Say($"Не удалось найти «{link}»: {Errors.Text(e)}."); return null; }
    }

    public static string? LinkName(string link)
    {
        var m = System.Text.RegularExpressions.Regex.Match(link.Trim(), @"^(?:@|(?:https?://)?(?:www\.)?(?:t|telegram)\.me/(?:s/)?)([A-Za-z]\w{3,})(?:[/?].*)?$");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Чата по ссылке может не быть в списке: дописываем, чтобы найти его при следующем запуске.</summary>
    private void Remember(Chat c)
    {
        if (SavedChats is not { } list || list.ById(c.Id) != null) return;
        // Для личного чата вид «бот» даёт верный адрес InputPeerUser
        list.Chats.Add(new(c.Id, c.Title, c.Kind is ChatKind.User ? "бот" : c.KindName, c.RawId, c.Kind == ChatKind.Group ? null : c.AccessHash));
        list.Save(ChatsPath);
    }

    /// <summary>Свежие права получателя. Обычную группу Telegram мог преобразовать в супергруппу: у неё новый id,
    /// а старый перестаёт принимать сообщения. Переходим на новую с сохранением прогресса.</summary>
    public async Task<Chat> FreshTarget(Chat dst, CancellationToken ct)
    {
        var now = await Open(dst.Peer, dst.Title, ct);
        if (now == null) return dst with { NoPost = "чат не открывается" };
        if (now.MovedTo == null || await Open(now.MovedTo, dst.Title, ct) is not { } moved) return now;
        State.MoveTarget(dst.RawId, moved.RawId);
        Seen.MoveTarget(dst.RawId, moved.RawId);
        Replies.ForgetTarget(dst.RawId);
        if (Cfg.Target == dst.Id) Cfg.Target = moved.Id;
        foreach (var r in Cfg.Routes.Where(r => r.Chat == dst.Id)) r.Chat = moved.Id;
        _saveSettings();
        Remember(moved);
        Say($"Группа «{dst.Title}» стала супергруппой. Переключаюсь на неё, прогресс сохранён.");
        return moved;
    }

    /// <summary>Проверка доступа: пишет всё, что узнала.</summary>
    public async Task Check(Chat? src, Chat? dst, CancellationToken ct)
    {
        var ok = src != null && dst != null;
        if (src == null) Say("Источник не выбран.");
        else
        {
            src = await Open(src.Peer, src.Title, ct) ?? src;
            var total = await Call(() => _tg.Count(src.Peer), ct);
            Say($"Источник: {src.Title} ({src.KindName}), сообщений в истории: {total}.");
            var newest = (await Call(() => _tg.History(src.Peer, 0, default, 0, 1), ct)).FirstOrDefault();
            if (newest != null) Say($"  Самое новое: #{newest.ID} от {newest.Date.ToLocalTime():dd.MM.yyyy HH:mm}.");
            Say(src.Protected ? "  В источнике запрещена пересылка (защищённый контент)." : "  Пересылка из источника разрешена.");
            ok &= !src.Protected;
        }
        if (dst == null) Say("Получатель не выбран.");
        else
        {
            dst = await FreshTarget(dst, ct);
            Say($"Получатель: {dst.Title} ({dst.KindName}). " + (dst.NoPost == null ? $"Писать можно: {dst.PostRole}." : $"Писать НЕЛЬЗЯ: {dst.NoPost}."));
            ok &= dst.NoPost == null;
        }
        Say(ok ? "Всё готово к пересылке." : "Есть проблемы, см. выше.");
    }

    private bool Ready(Chat src, Chat dst)
    {
        if (src.Protected) Say($"В «{src.Title}» запрещена пересылка, Telegram не даст переслать сообщения.");
        else if (dst.NoPost != null) Say($"Нельзя писать в «{dst.Title}»: {dst.NoPost}.");
        else return true;
        return false;
    }
}
