using System.Diagnostics;
using System.Text;

namespace Forwarder.App;

/// <summary>Главное окно: откуда, куда, действия, ход работы и журнал.</summary>
public sealed class MainWindow : Window
{
    private const int MaxLines = 2000;
    private readonly Shell _shell;
    private readonly TextBlock _src = Ui.Text("", 16, true), _srcInfo = Ui.Small(""), _dst = Ui.Text("", 16, true), _dstInfo = Ui.Small("");
    private readonly TextBlock _mode = Ui.Small(""), _status = Ui.Text("");
    private readonly ProgressBar _bar = new() { Maximum = 1, Height = 6 };
    private readonly TextBox _logBox = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 120,
    };
    private readonly Queue<string> _lines = new();
    private readonly Button _login, _update, _stop, _resend, _learn;
    private readonly List<Button> _needBoth = [], _needReady = [], _oneChat = [];
    private readonly RadioButton _single = new() { Content = "Один чат", FontSize = 14 }, _folder = new() { Content = "Чаты папки", FontSize = 14 };

    public string LastLine { get; private set; } = "";

    public MainWindow(Shell shell)
    {
        _shell = shell;
        (Title, Width, Height, MinWidth, MinHeight) = ($"{Program.Title} {Program.Version}", 900, 720, 640, 560);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Button B(List<Button>? group, string text, Action click, bool accent = false, string? tip = null)
        {
            var b = Ui.Button(text, click, accent, tip);
            ToolTipService.SetShowOnDisabled(b, true);
            group?.Add(b);
            return b;
        }

        var cards = new Grid();
        cards.ColumnDefinitions.Add(new());
        cards.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        cards.ColumnDefinitions.Add(new());
        void Place(UIElement e, int col) { Grid.SetColumn(e, col); cards.Children.Add(e); }
        _single.Click += (_, _) => UseFolder(false);
        _folder.Click += (_, _) => UseFolder(true);
        Place(Side("Откуда", _src, _srcInfo, B(_needReady, "Выбрать…", () => { if (_shell.Cfg.UseFolder) UseFolder(true, choose: true); else Pick(true); }),
            _single.With(right: 16), _folder), 0);
        var arrow = Ui.Text("→", 22);
        arrow.Margin = new(12, 0, 12, 0);
        Place(arrow, 1);
        Place(Side("Куда", _dst, _dstInfo, B(_needReady, "Выбрать…", () => Pick(false))), 2);

        _login = B(null, "Войти в Telegram", _shell.AskKeysAndConnect, true);
        _update = B(null, "Обновить", _shell.UpdateNow, true);
        _stop = B(null, "Стоп", () => { _shell.Stop(); SetStatus("Останавливаю: жду ответа Telegram…"); });
        _resend = B(null, "Дослать пропущенные…", Resend, tip: "Сообщения, которые пропустил фильтр типов или не удалось отправить");
        _learn = B(_needReady, "Запомнить медиа получателя", () => _shell.Run("Просматриваю получателя…", ct => _shell.Engine.LearnMedia(_shell.Dst!, ct)),
            tip: "Запоминает фото и видео, которые уже есть в получателе, чтобы не присылать их ещё раз");
        var main = Ui.Row(_login, _update,
            B(_needBoth, "Переслать всё новое", Everything, true, "Один раз: всё, что ещё не переслано, от старых к новым"),
            B(_needBoth, "Живой режим", () => _shell.StartLive(_shell.Cfg.UseFolder ? _shell.Engine.SavedQueue() : null), tip: "Дослать старое и сразу пересылать новое, пока не нажмёте «Стоп»"),
            _stop);
        var more = Ui.Row(
            B(_oneChat, "Проверить доступ", () => _shell.Run("Проверяю…", ct => _shell.Engine.Check(_shell.Src, _shell.Dst, ct))),
            B(_oneChat, "Только часть…", Part, tip: "Переслать только указанное число сообщений"),
            B(_oneChat, "Пробный прогон", () => Forward(null, dry: true), tip: "Показывает, что будет переслано, но ничего не отправляет"),
            _resend, _learn,
            B(_oneChat, "Начать заново…", Reset, tip: "Забыть прогресс и пересылать с самого старого сообщения"),
            B(_needReady, "Настройки…", OpenSettings),
            B(null, "Файл журнала", OpenLog));

        var bottom = Ui.Column(_status.With(bottom: 6), _bar.With(bottom: 10));
        var top = Ui.Column(cards, _mode.With(top: 8, bottom: 10, left: 2), main, more.With(bottom: 4), bottom);
        var dock = new DockPanel { Margin = new(18) };
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        dock.Children.Add(_logBox);
        Content = dock;
        Closing += (_, e) =>
        {
            if (!_shell.HideInsteadOfClose()) return;
            e.Cancel = true;
            Hide();
        };
        Refresh();
    }

    private static Border Side(string head, TextBlock title, TextBlock info, Button pick, params UIElement[] choice)
    {
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.NoWrap;
        info.MinHeight = 34;
        info.VerticalAlignment = VerticalAlignment.Top;
        pick.Margin = new(0, 8, 0, 0);
        return Ui.Card(Ui.Column(Ui.Small(head), Ui.Row(choice).With(top: 4), title.With(top: 2, bottom: 2), info, pick));
    }

    // ---------------------------------------------------------------- состояние

    public void Refresh()
    {
        var (src, dst, busy, ready) = (_shell.Src, _shell.Dst, _shell.Busy, _shell.Ready);
        var many = _shell.Cfg.UseFolder;
        var queue = many ? _shell.Engine.SavedQueue() : null;
        (_single.IsChecked, _folder.IsChecked) = (!many, many);
        _single.IsEnabled = _folder.IsEnabled = ready && !busy;
        _src.Text = many ? $"Папка «{_shell.Cfg.Folder}»" : src?.Title ?? "Не выбрано";
        _dst.Text = dst?.Title ?? "Не выбрано";
        _src.ToolTip = _src.Text;
        _dst.ToolTip = _dst.Text;
        _dstInfo.Text = dst == null ? "" : dst.KindName + (dst.NoPost != null ? $", писать нельзя: {dst.NoPost}" : "");
        var waiting = 0;
        if (many)
        {
            _srcInfo.Text = queue is not { Count: > 0 } ? "Чаты не выбраны" : $"Чатов: {queue.Count}, пересылаются по очереди\n" + string.Join(", ", queue.Select(c => c.Name));
            _srcInfo.ToolTip = _srcInfo.Text;
        }
        else if (!busy)   // пока идёт пересылка, прогресс меняется в другом потоке
        {
            _srcInfo.Text = src == null ? "" : src.KindName + (src.Protected ? ", пересылка запрещена" : "");
            if (src != null && dst != null)
            {
                var (state, key) = (_shell.Engine.State, State.Key(src, dst));
                var last = state.LastId(key);
                waiting = state.SkippedCount(key) + state.FailedCount(key);
                _srcInfo.Text += last == 0 ? "\nЕщё ничего не переслано" : $"\nПереслано до сообщения #{last}" + (waiting > 0 ? $", можно дослать: {waiting}" : "");
            }
        }
        _logBox.FontSize = Math.Clamp(_shell.Cfg.LogFontSize, 10, 30);
        var mode = _shell.Cfg.Summary();
        _mode.Text = mode.Count == 0 ? "Обычная пересылка всех сообщений." : "Включено: " + string.Join("; ", mode) + ".";
        _login.Visibility = ready || busy ? Visibility.Collapsed : Visibility.Visible;
        _update.Visibility = _shell.NewVersion != null && !_shell.UpdateWanted ? Visibility.Visible : Visibility.Collapsed;
        _update.Content = $"Обновить до {_shell.NewVersion?.Version}";
        _learn.Visibility = _shell.Cfg.SkipDuplicates && dst != null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in _needReady) b.IsEnabled = ready && !busy;
        foreach (var b in _needBoth) b.IsEnabled = ready && !busy && dst != null && (many ? queue is { Count: > 0 } : src != null);
        // Эти действия относятся к одному чату
        foreach (var b in _oneChat.Append(_resend)) b.Visibility = many ? Visibility.Collapsed : Visibility.Visible;
        foreach (var b in _oneChat) b.IsEnabled = ready && !busy && src != null && dst != null;
        _resend.IsEnabled = ready && !busy && src != null && dst != null && (waiting > 0 || _shell.Cfg.Routes.Count > 0);
        _stop.IsEnabled = busy;
    }

    public void EndJob()
    {
        SetProgress(null, _shell.Ready ? "Готово к работе." : "Вход в Telegram не выполнен.");
        Refresh();
    }

    public void SetStatus(string text) => _status.Text = text;

    /// <summary>null — полоса пустая.</summary>
    public void SetProgress(double? fraction, string note)
    {
        _bar.Value = fraction ?? 0;
        if (note != "") _status.Text = note;
    }

    public void AddLine(string text)
    {
        LastLine = text;
        var line = $"{DateTime.Now:HH:mm}  {text}\n";
        _lines.Enqueue(line);
        // Прокрутку вниз не навязываем, если человек читает строки выше
        var follow = _logBox.VerticalOffset + _logBox.ViewportHeight >= _logBox.ExtentHeight - 4;
        if (_lines.Count > MaxLines)
        {
            while (_lines.Count > MaxLines * 3 / 4) _lines.Dequeue();
            _logBox.Text = new StringBuilder().AppendJoin("", _lines).ToString();
        }
        else _logBox.AppendText(line);
        if (follow) _logBox.ScrollToEnd();
    }

    public void Post(Action action) => Dispatcher.BeginInvoke(action);

    // ---------------------------------------------------------------- действия

    private void Forward(int? limit, bool dry = false)
    {
        var (src, dst) = (_shell.Src!, _shell.Dst!);
        Task Job(CancellationToken ct) => _shell.Engine.ForwardSource(src, dst, ct, limit, dry);
        if (dry) _shell.Run("Пробный прогон…", Job);
        else _shell.RunForwarding("Пересылка…", Job);
    }

    private void Part()
    {
        var text = InputDialog.Ask(this, "Переслать часть", "Сколько сообщений переслать?", "100", check: s => int.TryParse(s, out var n) && n > 0 ? null : "Введите число больше нуля.");
        if (text != null) Forward(int.Parse(text));
    }

    private void Pick(bool source)
    {
        var cfg = _shell.Cfg;
        var choice = ChatPicker.Pick(this, _shell, source ? "Откуда пересылать" : "Куда пересылать", source ? cfg.SourceSearch : "");
        if (choice == null) return;
        _shell.Run("Открываю чат…", async ct =>
        {
            if (await choice.Open(_shell.Engine, ct) is not { } chat) return;
            if (chat.Id == (source ? _shell.Dst : _shell.Src)?.Id) { _shell.Say("Источник и получатель не могут быть одним чатом."); return; }
            if (source) (_shell.Src, _shell.Cfg.Source, _shell.Cfg.SourceSearch) = (chat, chat.Id, choice.Search);
            else (_shell.Dst, _shell.Cfg.Target) = (chat, chat.Id);
            _shell.Save();
            _shell.Say($"{(source ? "Источник" : "Получатель")}: {chat.Title} ({chat.KindName}).");
            if (source && chat.Protected) _shell.Say("В этом чате запрещена пересылка, Telegram не даст переслать сообщения.");
            if (!source && chat.NoPost != null) _shell.Say($"Писать сюда нельзя: {chat.NoPost}.");
        });
    }

    /// <summary>«Один чат» или «Чаты папки». Чаты папки ещё не выбирали — сразу спрашиваем какие.</summary>
    private void UseFolder(bool on, bool choose = false)
    {
        if (!on || !choose && _shell.Engine.SavedQueue() is { Count: > 0 } || FolderDialog.Show(this, _shell)) _shell.Cfg.UseFolder = on;
        _shell.Save();
        Refresh();
    }

    private void Everything()
    {
        if (!_shell.Cfg.UseFolder) { Forward(null); return; }
        var (folder, queue, dst) = (_shell.Cfg.Folder, _shell.Engine.SavedQueue()!, _shell.Dst!);
        _shell.RunForwarding("Пересылка чатов папки…", ct => _shell.Engine.Batch(folder, queue, dst, ct));
    }

    /// <summary>У каждого получателя свой прогресс. Если их несколько, спрашиваем, о каком речь.</summary>
    private void WithTarget(string title, Action<Core.Chat> then)
    {
        var routes = _shell.Cfg.Routes;
        if (routes.Count == 0) { then(_shell.Dst!); return; }
        if (TargetDialog.Ask(this, title, [_shell.Dst!.Title, .. routes.Select(r => r.Title)]) is not { } n) return;
        if (n == 0) { then(_shell.Dst!); return; }
        Core.Chat? chat = null;
        _shell.Run("Открываю чат…", async ct => chat = await _shell.Engine.OpenId(routes[n - 1].Chat, ct), _ => { if (chat != null) then(chat); });
    }

    private void Resend() => WithTarget("Дослать пропущенные", dst =>
    {
        var src = _shell.Src!;
        var waiting = _shell.Engine.State.Resendable(State.Key(src, dst));
        if (waiting.Count == 0) { _shell.Say($"Для «{dst.Title}» досылать нечего."); return; }
        if (ResendDialog.Ask(this, waiting) is { Count: > 0 } kinds) _shell.RunForwarding("Досылаю…", ct => _shell.Engine.Resend(src, dst, kinds, ct));
    });

    private void Reset() => WithTarget("Начать заново", dst =>
    {
        var src = _shell.Src!;
        if (!Ui.Ask(this, $"Забыть, что уже переслано из «{src.Title}» в «{dst.Title}»?\n\nСледующая пересылка начнётся с самого старого сообщения, и всё пересланное раньше придёт ещё раз. Отменить это нельзя.")) return;
        _shell.Engine.State.Reset(State.Key(src, dst));
        _shell.Say($"Прогресс «{src.Title}» → «{dst.Title}» сброшен.");
        Refresh();
    });

    private void OpenSettings() => SettingsDialog.Show(this, _shell);

    private void OpenLog()
    {
        if (File.Exists(_shell.LogPath)) Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { _shell.LogPath } });
    }
}
