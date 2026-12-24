using TL;
using Chat = Forwarder.Core.Chat;

namespace Forwarder.App;

/// <summary>Всё приложение без самих окон: настройки, подключение, текущее действие (одно за раз).</summary>
public sealed class Shell : IOutput
{
    private readonly string _dir;
    private readonly LogFile _log;
    private readonly SettingsStore _store;
    private TelegramConnection? _telegram;
    private CancellationTokenSource? _stop;
    private Task _job = Task.CompletedTask;
    private Tray? _tray;
    private bool _dropSession;      // вход сброшен на стороне Telegram: файл входа больше не годится
    private bool _opened;           // окно показывали: программа нужна человеку, сама не закрывается
    private bool _waiting;          // ждём сеть при входе
    private bool _quitting;

    public Settings Cfg { get; private set; }
    public Engine Engine { get; private set; }
    public MainWindow Window { get; }
    public Chat? Src { get; set; }
    public Chat? Dst { get; set; }
    /// <summary>Вход выполнен.</summary>
    public bool Ready { get; private set; }
    public bool Busy => _stop != null;
    /// <summary>Идёт работа, а не пауза и не ожидание сети: значок в трее движется.</summary>
    public bool Working => Busy && !Engine.Resting && !_waiting;
    public string LogPath => _log.Path;
    private string SessionPath => Path.Combine(_dir, "telegram.session");

    public Shell(string dir, LogFile log)
    {
        (_dir, _log) = (dir, log);
        _store = new(Path.Combine(dir, "settings.json"), Dpapi.Protect, Dpapi.Unprotect);
        Cfg = _store.Load();
        TelegramConnection.LogTo(log.Write);
        Engine = NewEngine(new NoTelegram());
        Window = new(this);
    }

    /// <summary>Для снимков экранов: готовое состояние без Telegram.</summary>
    public Shell(string dir, ITelegram tg, Settings cfg, Chat src, Chat dst)
    {
        (_dir, _log) = (dir, new(Path.Combine(dir, "forwarder.log")));
        _store = new(Path.Combine(dir, "settings.json"), s => s, s => s);
        (Cfg, Src, Dst, Ready) = (cfg, src, dst, true);
        Engine = NewEngine(tg);
        Window = new(this);
    }

    private Engine NewEngine(ITelegram tg) => new(tg, Cfg, _dir, this, _log.Write, Save);
    public void Save() => _store.Save(Cfg);

    // ---------------------------------------------------------------- запуск

    /// <param name="args">--auto — по расписанию; --updated, --tray, --live source|folder — после обновления</param>
    public void Start(string[] args)
    {
        var auto = args.Contains("--auto");
        _tray = new(this);
        if (args.Contains("--updated")) Say($"Программа обновлена до версии {Program.Version}.");
        if (args.Contains("--tray")) _opened = true;   // работала спрятанной, такой и остаётся
        else if (!auto) ShowWindow();
        _ = Updates();
        if (Cfg.ApiId == 0 || Cfg.ApiHash == "")
        {
            if (auto) { Quit(1); return; }
            if (!Setup()) { Quit(); return; }
        }
        if (auto) Connect(ask: false, then: Auto);
        else if (Array.IndexOf(args, "--live") is >= 0 and var at) Connect(ask: false, then: () => Resume(args.ElementAtOrDefault(at + 1) == "folder"));
        else Connect(ask: !args.Contains("--tray"));
    }

    // ---------------------------------------------------------------- обновление

    private readonly Updater _updater = new(Program.UpdateSource, new(Program.Version));
    private bool _downloaded, _checking;
    /// <summary>Найдена новая версия.</summary>
    public UpdateInfo? NewVersion { get; private set; }
    /// <summary>Человек согласился обновить (или включено автоматическое обновление).</summary>
    public bool UpdateWanted { get; private set; }

    private async Task Updates()
    {
        await Install.Clean();
        _ = WatchFree();
        // Нет связи — повторяем через полчаса, иначе раз в шесть часов
        await Task.Delay(TimeSpan.FromSeconds(5));
        while (!_quitting) await Task.Delay(await CheckUpdate() ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30));
    }

    /// <summary>Не DispatcherTimer: у него низкий приоритет, и занятое окно может его надолго отложить.</summary>
    private async Task WatchFree()
    {
        while (!_quitting)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            InstallWhenFree();
        }
    }

    /// <summary>false — проверить не удалось.</summary>
    /// <param name="tell">куда, кроме журнала, написать итог: проверку попросил человек</param>
    public async Task<bool> CheckUpdate(Action<string>? tell = null)
    {
        void Tell(string text) { Say(text); tell?.Invoke(text); }
        if (_checking) { tell?.Invoke("Проверка уже идёт, итог будет в журнале."); return true; }
        _checking = true;
        try
        {
            if (!_downloaded && await _updater.Check() is { } found && found != NewVersion)
            {
                NewVersion = found;
                Window.Refresh();
                Tell($"Вышла новая версия {found.Version}." + (Cfg.AutoUpdate ? " Поставлю её, как только программа освободится." : " Нажмите «Обновить»."));
            }
            else if (tell != null) Tell(NewVersion == null ? $"У вас последняя версия, {Program.Version}." : $"Версия {NewVersion.Version} уже найдена.");
            if (NewVersion != null && (Cfg.AutoUpdate || UpdateWanted)) await Download();
            return true;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.Write($"Обновление: {e.Message}");
            if (tell != null || UpdateWanted) Tell("Не удалось проверить или скачать обновление. Попробую позже.");
            return false;
        }
        finally
        {
            _checking = false;
            Window.Refresh();
        }
    }

    private async Task Download()
    {
        UpdateWanted = true;
        if (_downloaded) return;
        await _updater.Download(NewVersion!, Install.Fresh);
        _downloaded = true;
    }

    /// <summary>Кнопка «Обновить».</summary>
    public async void UpdateNow()
    {
        UpdateWanted = true;
        Window.Refresh();
        if (Busy && _live == null) Say("Обновлю программу, когда закончится текущая работа.");
        await CheckUpdate();
        InstallWhenFree();
    }

    /// <summary>Пересылку не прерываем: ждём её конца, а в живом режиме — паузы между проверками, и потом его возвращаем.</summary>
    private void InstallWhenFree()
    {
        if (!_downloaded || _quitting || Window.OwnedWindows.Count > 0 || Busy && !(_live != null && Engine.BetweenChecks)) return;
        Say($"Ставлю версию {NewVersion!.Version}, программа откроется снова…");
        string[] restart = _live == "auto" ? ["--auto"] : [.. _live != null ? ["--live", _live] : (string[])[], .. Window.IsVisible ? (string[])[] : ["--tray"]];
        if (_live == "auto" && Window.IsVisible) restart = ["--live", Cfg.AutoFolder ? "folder" : "source"];
        Quit(restart: restart);
    }

    // ---------------------------------------------------------------- живой режим

    private string? _live;   // что идёт в живом режиме: source, folder, auto (по расписанию)

    /// <param name="queue">чаты папки; null — выбранный источник</param>
    public void StartLive(List<SavedChat>? queue)
    {
        if (Busy) return;
        var (src, dst) = (Src, Dst!);
        _live = queue != null ? "folder" : "source";
        Cfg.UseFolder = queue != null;   // после обновления окно показывает то, что идёт
        RunForwarding("Живой режим…", ct => queue != null ? Engine.Live(dst, ct, folder: Cfg.Folder, queue: queue) : Engine.Live(dst, ct, src), _ => _live = null);
    }

    /// <summary>После обновления продолжаем живой режим.</summary>
    private void Resume(bool folder)
    {
        var queue = folder ? Engine.SavedQueue() : null;
        if (Dst == null || (folder ? queue is not { Count: > 0 } : Src == null)) Say("Не удалось продолжить живой режим, включите его снова.");
        else StartLive(queue);
    }

    /// <summary>Первый запуск: ключи или перенос из версии на Python. false — отменили.</summary>
    private bool Setup()
    {
        var r = SetupDialog.Show(Window, _dir, Cfg);
        if (r == null) return false;
        if (r.PythonFolder != "") PythonImport.CopyFiles(r.PythonFolder, _dir);
        // .exe лежит в самой папке той версии: файл прогресса у них общий, а блокировку мы уже держим
        if (string.Equals(Path.GetFullPath(r.PythonFolder == "" ? "нет" : r.PythonFolder).TrimEnd('\\'), Path.GetFullPath(_dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) r.PythonFolder = "";
        Cfg = r;
        Save();
        Engine = NewEngine(new NoTelegram());
        if (r.PythonFolder != "")
        {
            PythonLink.Sync(Cfg, Engine.State, Say, Save);
            Say("Настройки и прогресс перенесены из версии на Python. Осталось войти в аккаунт.");
        }
        Window.Refresh();
        return true;
    }

    /// <summary>Подключение, вход и открытие выбранных чатов.</summary>
    public void Connect(bool ask = true, Action? then = null)
    {
        Ready = false;
        Run("Подключение…", async ct =>
        {
            if (_dropSession) { await DropConnection(); File.Delete(SessionPath); _dropSession = false; }
            await DropConnection();
            _telegram = new(Cfg.ApiId, Cfg.ApiHash, SessionPath);
            Engine = NewEngine(_telegram);
            Say("Подключаюсь к Telegram…");
            var me = await Login(ask ? Prompt : null, ct);
            Say($"Вход выполнен: {Chat.UserName(me)}.");
            Src = await Engine.OpenId(Cfg.Source, ct);
            Dst = await Engine.OpenId(Cfg.Target, ct);
            Ready = true;
        }, ok =>
        {
            if (ok) then?.Invoke();
            else if (!ask) ShowWindow();   // запуск по расписанию без входа: пусть человек увидит, что нужно войти
        });
    }

    private async Task<User> Login(LoginPrompt? prompt, CancellationToken ct)
    {
        for (var (pause, said) = (3, false); ; pause = Math.Min(pause * 2, 60))
        {
            // Вопросы при входе задаёт поток библиотеки, поэтому сам вход — тоже не в потоке окна
            try { return await Task.Run(() => _telegram!.Login(prompt), ct).WaitAsync(ct); }
            catch (BrokenFileException) { _dropSession = true; throw; }
            catch (RpcException e) when (e.Message is "PHONE_NUMBER_INVALID" or "PHONE_NUMBER_UNOCCUPIED" && prompt != null)
            {
                Say("Telegram не знает такого номера, введите ещё раз.");
            }
            catch (Exception e) when (Errors.Kind(e) is Trouble.Network or Trouble.Telegram && !ct.IsCancellationRequested)
            {
                _log.Write($"Подключение: {e.GetType().Name}: {e.Message}");
                if (!said) Say("Нет связи с Telegram. Жду, пока появится интернет…");
                said = true;
                _waiting = true;
                try { await Task.Delay(TimeSpan.FromSeconds(pause), ct); }
                finally { _waiting = false; }
            }
        }
    }

    private string? Prompt(string what, int attempt) => Window.Dispatcher.Invoke(() =>
    {
        ShowWindow();
        return LoginDialog.Ask(Window, what, attempt);
    });

    private async Task DropConnection()
    {
        if (_telegram is { } t) await t.DisposeAsync();
        _telegram = null;
    }

    // ---------------------------------------------------------------- действия

    /// <summary>Запускает действие в фоне. done вызывается в потоке окна.</summary>
    public void Run(string name, Func<CancellationToken, Task> job, Action<bool>? done = null)
    {
        if (Busy || _quitting) return;
        var stop = _stop = new();
        Window.Refresh();
        Window.SetStatus(name);
        _job = Go();

        async Task Go()
        {
            var ok = false;
            try
            {
                await Task.Run(() => job(stop.Token));
                ok = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Say("Остановлено."); }
            catch (Exception e) { Explain(e); }
            _stop = null;
            stop.Dispose();
            if (_quitting) return;
            Window.EndJob();
            done?.Invoke(ok);
        }
    }

    private void Explain(Exception e)
    {
        if (Errors.NeedsLogin(e))
        {
            Ready = false;
            _dropSession = e is RpcException;
            Say("Вход в аккаунт сброшен или не выполнен. Нажмите «Войти в Telegram».");
            return;
        }
        switch (e)
        {
            case LoginCancelledException: Say("Вход отменён. Чтобы войти, нажмите «Войти в Telegram»."); break;
            case RpcException { Message: "API_ID_INVALID" or "API_ID_PUBLISHED_FLOOD" }:
                Say("Telegram не принимает api_id и api_hash. Нажмите «Войти в Telegram» и введите их заново.");
                Cfg.ApiHash = "";
                _dropSession = true;
                break;
            case RpcException { Code: 420 } r: Say($"Слишком много попыток. Telegram просит подождать {Fmt.Duration(r.X)}."); break;
            case RpcException r: Say($"Ошибка Telegram: {Errors.Text(r)}."); break;
            case BrokenFileException when _dropSession: Say(e.Message.TrimEnd('.') + ". Нажмите «Войти в Telegram», чтобы войти заново."); break;
            case ProtectedSourceException or StopForwardingException or SaveException or BrokenFileException: Say(e.Message.TrimEnd('.') + "."); break;
            default:
                _log.Write("Сбой: " + e);
                Say($"Ошибка: {e.Message.TrimEnd('.')}. Подробности в журнале.");
                break;
        }
    }

    /// <summary>Действие, которое отправляет сообщения: следит за версией на Python и сообщает о конце, если окно скрыто.</summary>
    public void RunForwarding(string name, Func<CancellationToken, Task> job, Action<bool>? done = null) => Run(name, async ct =>
    {
        var (hold, running) = PythonLink.Begin(Cfg, Engine.State, Say, Save);
        if (running)
        {
            Say("Сейчас открыта версия на Python. Закройте её и повторите: вместе они пришлют сообщения дважды.");
            return;
        }
        using (hold) await job(ct);
        // Группа-получатель во время пересылки могла стать супергруппой с новым id
        if (Dst != null && Dst.Id != Cfg.Target) Dst = await Engine.OpenId(Cfg.Target, ct) ?? Dst;
    }, ok =>
    {
        if (!Window.IsVisible) _tray?.Say(Window.LastLine);
        done?.Invoke(ok);
    });

    /// <summary>То, что выбрано в «Настройки → Запуск».</summary>
    public void Auto()
    {
        var queue = Cfg.AutoFolder ? Engine.SavedQueue() : null;
        if (Dst == null || (Cfg.AutoFolder ? queue is not { Count: > 0 } : Src == null))
        {
            Say(Dst == null ? "Получатель не выбран." : Cfg.AutoFolder ? "Чаты папки не выбраны: выберите их в главном окне, в «Откуда»." : "Источник не выбран.");
            if (!_opened) Quit(1);
            return;
        }
        var (src, dst) = (Src, Dst);
        if (Cfg.AutoLive) _live = "auto";
        RunForwarding("Пересылка по расписанию…", ct =>
            Cfg.AutoLive ? queue != null ? Engine.Live(dst, ct, folder: Cfg.Folder, queue: queue) : Engine.Live(dst, ct, src)
            : queue != null ? Engine.Batch(Cfg.Folder, queue, dst, ct) : Engine.ForwardSource(src!, dst, ct),
            ok => { _live = null; if (!_opened) Quit(ok ? 0 : 1); });
    }

    /// <summary>Пришло время по расписанию, а программа уже открыта: выполняем в ней, если она свободна.</summary>
    public void AutoWhileOpen() { if (Ready && !Busy) Auto(); }

    public void Stop() => _stop?.Cancel();

    public void LoginAgain()
    {
        _dropSession = true;
        AskKeysAndConnect();
    }

    /// <summary>Настройки заменяются целиком и только пока ничего не пересылается.</summary>
    public void Apply(Settings s)
    {
        Cfg = Engine.Cfg = s;
        Save();
        Window.Refresh();
    }

    public void AskKeysAndConnect()
    {
        if ((Cfg.ApiId == 0 || Cfg.ApiHash == "") && !Setup()) return;
        Connect();
    }

    // ---------------------------------------------------------------- окно и выход

    public void ShowWindow()
    {
        _opened = true;
        Window.Show();
        if (Window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(Window);
        Window.Activate();
    }

    /// <summary>Крестик прячет окно в трей, выход — в меню значка. true — окно только спрятать.</summary>
    public bool HideInsteadOfClose()
    {
        if (_quitting || _tray == null) return false;
        if (!Cfg.TrayHintShown)
        {
            Cfg.TrayHintShown = true;
            Save();
            _tray.Say("Программа осталась в трее. Открыть её можно щелчком по значку, закрыть — правой кнопкой по нему.");
        }
        return true;
    }

    /// <param name="restart">обновление: с чем снова открыть программу</param>
    public async void Quit(int code = 0, string[]? restart = null)
    {
        if (_quitting) return;
        _quitting = true;
        foreach (Window w in Window.OwnedWindows) w.Close();
        Window.Hide();
        Stop();
        // Ждём, пока уже ушедшая порция запишется в прогресс
        await Task.WhenAny(_job, Task.Delay(TimeSpan.FromSeconds(12)));
        await Task.WhenAny(DropConnection(), Task.Delay(TimeSpan.FromSeconds(3)));
        _tray?.Dispose();
        // Скачанное обновление ставим и при обычном выходе, но программу тогда не открываем
        try { if (_downloaded) Install.Begin(restart); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { _log.Write("Обновление не запустилось: " + e.Message); }
        Application.Current.Shutdown(code);
    }

    // ---------------------------------------------------------------- вывод (из любого потока)

    public void Say(string text)
    {
        _log.Write(text);
        ((IOutput)this).Say(text);
    }

    /// <summary>То, что говорит Engine: в журнал он пишет сам.</summary>
    void IOutput.Say(string text) => Window.Post(() => Window.AddLine(text));
    public void Progress(double fraction, string note) => Window.Post(() => { Window.SetProgress(fraction, note); _tray?.Tip(note); });
    public void Status(string text) => Window.Post(() => { Window.SetStatus(text); _tray?.Tip(text); });
    public void EndProgress() => Window.Post(() => Window.SetProgress(null, ""));
}

/// <summary>До подключения: любой запрос — «нет связи».</summary>
public sealed class NoTelegram : ITelegram
{
    private static Exception No => new LoginRequiredException();
    public Task Reconnect() => throw No;
    public Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit) => throw No;
    public Task<int> Count(InputPeer peer) => throw No;
    public Task<MessageBase[]> ById(InputPeer peer, int[] ids) => throw No;
    public Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo) => throw No;
    public Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) => throw No;
    public Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) => throw No;
    public Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo) => throw No;
    public Task MarkRead(InputPeer peer, int maxId) => throw No;
    public Task<Chat?> Open(InputPeer peer) => throw No;
    public Task<Chat?> Resolve(string username) => throw No;
    public Task<Dictionary<long, int>> TopMessages(InputPeer[] peers) => throw No;
    public Task<ChatList> LoadChats() => throw No;
    public Task<long> SelfId() => throw No;
}
