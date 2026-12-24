namespace Forwarder.App;

/// <summary>Одно поле и «OK».</summary>
public static class InputDialog
{
    /// <param name="check">null — всё верно, иначе что не так</param>
    public static string? Ask(Window owner, string title, string text, string value = "", string? note = null, bool secret = false, Func<string, string?>? check = null)
    {
        string? result = null;
        var (w, _) = Build(owner, title, text, value, note, secret, check, s => result = s);
        w.ShowDialog();
        return result;
    }

    public static (Window Window, Button Ok) Build(Window owner, string title, string text, string value, string? note, bool secret, Func<string, string?>? check, Action<string> done)
    {
        Window w = null!;
        var box = new TextBox { Text = value, FontSize = 16 };
        var hidden = new PasswordBox { FontSize = 16 };
        var error = Ui.Text("", 13, brush: "SystemFillColorCriticalBrush");
        var ok = Ui.Button("OK", () =>
        {
            var s = secret ? hidden.Password : box.Text.Trim();
            error.Text = s == "" ? "Поле пустое." : check?.Invoke(s) ?? "";
            if (error.Text != "") return;
            done(s);
            w.Close();
        }, true);
        ok.IsDefault = true;
        FrameworkElement field = secret ? hidden : box;
        var body = Ui.Column(Ui.Text(text).With(bottom: 8), field, error.With(top: 6));
        if (note != null) body.Children.Insert(1, Ui.Text(note, 13, brush: "TextFillColorSecondaryBrush").With(bottom: 8));
        w = Ui.Dialog(owner, title, 460, double.NaN, body, ok, Ui.Button("Отмена", () => w.Close()));
        w.Loaded += (_, _) => { field.Focus(); box.SelectAll(); };
        return (w, ok);
    }
}

public static class LoginDialog
{
    private static (string Text, string Note) Words(string what) => what switch
    {
        "phone_number" => ("Номер телефона вашего аккаунта Telegram", "Вместе с кодом страны, например +79001234567. Номер и код уходят только в Telegram."),
        "verification_code" => ("Код из Telegram", "Telegram прислал его в приложение на другом вашем устройстве, а если его нет, то в SMS."),
        _ => ("Облачный пароль", "У аккаунта включена двухэтапная проверка. Это пароль, который вы сами задали в Telegram."),
    };

    public static string? Ask(Window owner, string what, int attempt)
    {
        var (text, note) = Words(what);
        return InputDialog.Ask(owner, "Вход в Telegram", text, note: (attempt > 1 ? "Не подошло, попробуйте ещё раз.\n" : "") + note, secret: what == "password");
    }
}

/// <summary>Первый запуск: перенести настройки из версии на Python или ввести ключи.</summary>
public static class SetupDialog
{
    public static Settings? Show(Window owner, string dir, Settings cfg)
    {
        Settings? result = null;
        Build(owner, cfg, PythonImport.FindNear(dir), s => result = s).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Settings cfg, string? python, Action<Settings> done)
    {
        Window w = null!;
        void Import(string folder)
        {
            try
            {
                var s = PythonImport.ReadSettings(folder);
                if (s.ApiId == 0 || s.ApiHash == "") { Ui.Warn(w, "В config.ini этой папки нет api_id и api_hash."); return; }
                done(s);
                w.Close();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BrokenFileException) { Ui.Warn(w, $"Не удалось прочитать настройки: {e.Message}"); }
        }

        void Choose()
        {
            var d = new Microsoft.Win32.OpenFolderDialog { Title = "Папка версии на Python (в ней лежит config.ini)" };
            if (d.ShowDialog(w) != true) return;
            if (PythonImport.Looks(d.FolderName)) Import(d.FolderName);
            else Ui.Warn(w, "В этой папке нет config.ini.");
        }

        var id = new TextBox { Text = cfg.ApiId == 0 ? "" : $"{cfg.ApiId}" };
        var hash = new PasswordBox();
        var ok = Ui.Button("Продолжить", () =>
        {
            if (!int.TryParse(id.Text.Trim(), out var n) || n <= 0) { Ui.Warn(w, "api_id — это число."); return; }
            var h = hash.Password.Trim();
            if (h.Length != 32 || !h.All(char.IsAsciiHexDigit)) { Ui.Warn(w, "api_hash — это 32 знака: цифры и буквы a–f."); return; }
            var s = cfg.Clone();
            (s.ApiId, s.ApiHash) = (n, h);
            done(s);
            w.Close();
        }, python == null);

        var first = Ui.Column(Ui.Text(python != null ? "Версия на Python уже настроена" : "Есть настроенная версия на Python?", 15, true).With(bottom: 4),
            Ui.Text("Перенесу ключи, выбранные чаты, фильтры и то, докуда уже переслано. Сама та версия не изменится и останется рабочей.").With(bottom: 10));
        if (python != null)
        {
            first.Children.Add(Ui.Small("Нашёл рядом: " + python).With(bottom: 8));
            first.Children.Add(Ui.Row(Ui.Button("Перенести настройки", () => Import(python), true), Ui.Button("Другая папка…", Choose)));
        }
        else first.Children.Add(Ui.Row(Ui.Button("Выбрать папку…", Choose)));

        var second = Ui.Column(Ui.Text("Или ввести ключи вручную", 15, true).With(bottom: 4),
            Ui.Text("Их выдаёт Telegram в разделе API development tools на странице:"), Ui.Link("my.telegram.org", "https://my.telegram.org").With(bottom: 6),
            Ui.Field("api_id", id, 90), Ui.Field("api_hash", hash, 90));
        w = Ui.Dialog(owner, "Первый запуск", 560, double.NaN, Ui.Column(Ui.Card(first).With(bottom: 12), Ui.Card(second)), ok, Ui.Button("Отмена", () => w.Close()));
        return w;
    }
}

/// <summary>Выбранный чат: из списка или по ссылке.</summary>
public sealed record ChatChoice(SavedChat? Chat, string Search)
{
    public Task<Core.Chat?> Open(Engine e, CancellationToken ct) => Chat != null ? e.Open(Chat.Peer, Chat.Name, ct) : e.OpenLink(Search, ct);
}

/// <summary>Список чатов с поиском и папками Telegram.</summary>
public static class ChatPicker
{
    private const string AllChats = "Все чаты";

    public static ChatChoice? Pick(Window owner, Shell shell, string title, string search = "")
    {
        ChatChoice? result = null;
        Build(owner, shell, title, search, c => result = c).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Shell shell, string title, string search, Action<ChatChoice> done)
    {
        Window w = null!;
        var box = new TextBox { Text = search };
        var folders = new ComboBox { MinWidth = 190, Margin = new(8, 0, 0, 0) };
        var list = new ListBox();
        var info = Ui.Small("");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        Button refresh = null!;
        refresh = Ui.Button("Обновить список", () => Load(true), tip: "Загрузить список групп, каналов и папок из Telegram");
        var ok = Ui.Button("Выбрать", Accept, true);
        ok.IsDefault = true;

        void Accept()
        {
            var text = box.Text.Trim();
            var chat = (list.SelectedItem as ListBoxItem)?.Tag as SavedChat;
            if (chat == null && Engine.LinkName(text) == null) { info.Text = "Выберите чат в списке или введите @имя либо ссылку t.me/имя."; return; }
            done(new(chat, text));
            w.Close();
        }

        void Fill()
        {
            list.Items.Clear();
            if (shell.Engine.SavedChats is not { } all) return;
            var from = folders.SelectedItem is string f && f != AllChats ? all.InFolder(f) : all.Chats;
            var text = box.Text.Trim();
            var found = from.Where(c => text == "" || c.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToList();
            foreach (var c in found)
            {
                var kind = Ui.Small(c.Kind);
                DockPanel.SetDock(kind, Dock.Right);
                var name = Ui.Text(c.Name);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.TextWrapping = TextWrapping.NoWrap;
                var item = new ListBoxItem { Tag = c, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new DockPanel { Children = { kind, name } } };
                item.MouseDoubleClick += (_, _) => { item.IsSelected = true; Accept(); };
                list.Items.Add(item);
            }
            info.Text = Engine.LinkName(text) != null && found.Count == 0 ? "Нажмите «Выбрать», чтобы открыть чат по ссылке."
                : $"Показано: {found.Count} из {all.Chats.Count}. Список от {all.Saved:dd.MM.yyyy HH:mm}.";
            if (found.Count == 1) list.SelectedIndex = 0;
        }

        void Folders()
        {
            var old = folders.SelectedItem as string ?? AllChats;
            folders.Items.Clear();
            folders.Items.Add(AllChats);
            foreach (var f in shell.Engine.SavedChats?.Folders ?? []) folders.Items.Add(f.Title);
            folders.SelectedItem = folders.Items.Contains(old) ? old : AllChats;
        }

        void Load(bool again)
        {
            refresh.IsEnabled = false;
            info.Text = "Загружаю список из Telegram, это может занять несколько минут…";
            shell.Run("Загружаю список чатов…", ct => shell.Engine.Chats(again, ct), good =>
            {
                refresh.IsEnabled = true;
                Folders();
                Fill();
                if (!good) info.Text = "Список не загрузился: " + shell.Window.LastLine;
            });
        }

        box.TextChanged += (_, _) => Fill();
        folders.SelectionChanged += (_, _) => Fill();
        var top = new DockPanel { Margin = new(0, 0, 0, 10) };
        DockPanel.SetDock(folders, Dock.Right);
        top.Children.Add(folders);
        top.Children.Add(box);
        var hint = Ui.Small("Поиск по названию, либо @имя или ссылка t.me/имя").With(bottom: 4);
        var bottom = new DockPanel { Margin = new(0, 8, 0, 0) };
        DockPanel.SetDock(refresh, Dock.Right);
        refresh.Margin = new(8, 0, 0, 0);
        bottom.Children.Add(refresh);
        bottom.Children.Add(info);
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(hint, Dock.Top), (top, Dock.Top), (bottom, Dock.Bottom)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(list);
        w = Ui.Dialog(owner, title, 620, 600, body, ok, Ui.Button("Отмена", () => w.Close()));
        Folders();
        Fill();
        w.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
            if (shell.Engine.SavedChats == null) Load(false);
        };
        return w;
    }
}

/// <summary>Чаты папки Telegram: какие и в каком порядке пересылать.</summary>
public static class FolderDialog
{
    public sealed record Choice(string Folder, List<SavedChat> Queue, bool Live);

    public static Choice? Show(Window owner, Shell shell)
    {
        if (shell.Engine.SavedChats is not { Folders.Count: > 0 })
        {
            Ui.Warn(owner, "Список папок пуст. Нажмите «Выбрать…» у источника и обновите список чатов.");
            return null;
        }
        if (shell.Dst == null) { Ui.Warn(owner, "Сначала выберите, куда пересылать."); return null; }
        Choice? result = null;
        Build(owner, shell, c => result = c).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Shell shell, Action<Choice> done)
    {
        Window w = null!;
        var cfg = shell.Cfg;
        var chats = shell.Engine.SavedChats!;
        var folders = new ComboBox();
        foreach (var f in chats.Folders) folders.Items.Add(f.Title);
        folders.SelectedItem = folders.Items.Contains(cfg.Folder) ? cfg.Folder : folders.Items[0];
        var list = new ListBox();
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var info = Ui.Small("");
        List<Button> run = [];
        string Folder() => (string)folders.SelectedItem;
        List<SavedChat> InFolder() => [.. chats.InFolder(Folder()).Where(c => c.Id != cfg.Target)];
        List<SavedChat> Queue() => [.. list.Items.Cast<ListBoxItem>().Where(i => ((CheckBox)i.Content).IsChecked == true).Select(i => (SavedChat)i.Tag)];

        void Count()
        {
            var n = Queue().Count;
            info.Text = $"Выбрано чатов: {n} из {list.Items.Count}. Пересылаются по очереди сверху вниз.";
            foreach (var b in run) b.IsEnabled = n > 0;
        }

        void Fill()
        {
            list.Items.Clear();
            var all = InFolder();
            var chosen = Folder() == cfg.Folder ? ChatList.Order(all, cfg.FolderChats) : all;
            foreach (var c in chosen.Concat(all.Except(chosen)))
            {
                var name = Ui.Text($"{c.Name}  ({c.Kind})");
                (name.TextTrimming, name.TextWrapping) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);
                var check = new CheckBox { Content = name, IsChecked = chosen.Contains(c), FontSize = 14 };
                check.Click += (_, _) => Count();
                list.Items.Add(new ListBoxItem { Tag = c, Content = check });
            }
            Count();
        }

        void Move(int by)
        {
            var i = list.SelectedIndex;
            if (i < 0 || i + by < 0 || i + by >= list.Items.Count) return;
            var item = list.Items[i];
            list.Items.RemoveAt(i);
            list.Items.Insert(i + by, item);
            list.SelectedIndex = i + by;
            list.ScrollIntoView(item);
        }

        void Check(bool on)
        {
            foreach (ListBoxItem i in list.Items) ((CheckBox)i.Content).IsChecked = on;
            Count();
        }

        void Remember()
        {
            var (queue, all) = (Queue(), InFolder());
            cfg.Folder = Folder();
            // Вся папка по порядку — пустой список: новые чаты папки тогда попадут в пересылку сами
            cfg.FolderChats = queue.SequenceEqual(all) ? [] : [.. queue.Select(c => c.Id)];
            shell.Save();
        }

        Button Go(string text, bool live, bool accent)
        {
            var b = Ui.Button(text, () => { Remember(); done(new(Folder(), Queue(), live)); w.Close(); }, accent);
            run.Add(b);
            return b;
        }

        var save = Ui.Button("Запомнить", () => { Remember(); w.Close(); }, tip: "Сохранить выбор для запуска по расписанию, ничего не пересылая");
        run.Add(save);
        folders.SelectionChanged += (_, _) => Fill();
        var side = Ui.Column(Ui.Button("▲ Выше", () => Move(-1)), Ui.Button("▼ Ниже", () => Move(1)), Ui.Button("Выбрать все", () => Check(true)).With(top: 14, bottom: 8), Ui.Button("Снять все", () => Check(false)));
        foreach (Button b in side.Children) { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Margin = new(10, b.Margin.Top, 0, 8); }
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(Ui.Field("Папка Telegram", folders, 130).With(bottom: 10), Dock.Top), (info.With(top: 8), Dock.Bottom), (side, Dock.Right)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(list);
        var start = Go("Переслать", false, true);
        w = Ui.Dialog(owner, $"Чаты папки → {shell.Dst?.Title}", 680, 580, body, start, Go("Живой режим", true, false), save, Ui.Button("Отмена", () => w.Close()));
        Fill();
        return w;
    }
}

/// <summary>Выбор одного из нескольких получателей. Возвращает номер.</summary>
public static class TargetDialog
{
    public static int? Ask(Window owner, string title, IReadOnlyList<string> names)
    {
        int? result = null;
        Window w = null!;
        var list = new ListBox { ItemsSource = names, SelectedIndex = 0, MaxHeight = 300 };
        var ok = Ui.Button("Дальше", () => { result = list.SelectedIndex; w.Close(); }, true);
        ok.IsDefault = true;
        w = Ui.Dialog(owner, title, 460, double.NaN, Ui.Column(Ui.Text("Для какого получателя?").With(bottom: 8), list), ok, Ui.Button("Отмена", () => w.Close()));
        w.ShowDialog();
        return result;
    }
}

/// <summary>Что дослать из пропущенного.</summary>
public static class ResendDialog
{
    public static List<string>? Ask(Window owner, Dictionary<string, int[]> kinds)
    {
        List<string>? result = null;
        Build(owner, kinds, r => result = r).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Dictionary<string, int[]> kinds, Action<List<string>> done)
    {
        Window w = null!;
        var boxes = kinds.Select(k => new CheckBox
        {
            Tag = k.Key, FontSize = 14, IsChecked = k.Key == State.FailedKind,
            Content = $"{(k.Key == State.FailedKind ? "не удалось отправить" : MsgTypes.Name(k.Key))}: {k.Value.Length}",
        }).ToList();
        var ok = Ui.Button("Дослать", () => { done([.. boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag)]); w.Close(); }, true);
        void Update() => ok.IsEnabled = boxes.Any(b => b.IsChecked == true);
        foreach (var b in boxes) b.Click += (_, _) => Update();
        Update();
        return w = Ui.Dialog(owner, "Дослать пропущенные", 460, double.NaN,
            Ui.Column([Ui.Text("Эти сообщения пропустил фильтр типов или не принял Telegram. Отмеченные придут в конец получателя, после уже пересланных.").With(bottom: 8), .. boxes]),
            ok, Ui.Button("Отмена", () => w.Close()));
    }
}
