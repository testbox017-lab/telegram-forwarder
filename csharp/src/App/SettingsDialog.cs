using System.Globalization;

namespace Forwarder.App;

/// <summary>Настройки по вкладкам. Меняется копия, в дело она идёт только по «Сохранить».</summary>
public static class SettingsDialog
{
    public static readonly string[] Tabs = ["Пересылка", "Фильтр", "Копирование", "Ещё получатели", "Уведомления", "Запуск", "Аккаунт", "Обновление"];

    public static void Show(Window owner, Shell shell) => Build(owner, shell, Autorun.Task()).ShowDialog();

    private static TextBox Box(string value, double width = double.NaN) =>
        new() { Text = value, Width = width, HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
    private static TextBox Lines(string value) => new() { Text = value, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    private static CheckBox Check(string text, bool on, string? note = null)
    {
        var body = Ui.Column(Ui.Text(text));
        if (note != null) body.Children.Add(Ui.Small(note));
        return new CheckBox { Content = body, IsChecked = on, Margin = new(0, 3, 0, 3) };
    }

    private static string Num(double v) => v.ToString("0.##", CultureInfo.CurrentCulture);
    private static double Read(TextBox b, string name, double min, double max) =>
        double.TryParse(b.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max
            ? v : throw new FormatException($"«{name}»: нужно число от {Num(min)} до {Num(max)}.");
    private static DateOnly? ReadDate(TextBox b, string name) =>
        Filter.TryDate(b.Text, out var d) ? d : throw new FormatException($"«{name}»: нужна дата вида 31.12.2026 или пустое поле.");

    /// <summary>Галочки типов сообщений. Возвращает панель и чтение выбора.</summary>
    private static (Panel Panel, Func<HashSet<string>> Read) Types(HashSet<string> now)
    {
        var p = new WrapPanel();
        foreach (var (code, name) in MsgTypes.All)
            p.Children.Add(new CheckBox { Content = name, Tag = code, IsChecked = now.Count == 0 || now.Contains(code), MinWidth = 205, FontSize = 14 });
        return (p, () =>
        {
            var t = p.Children.Cast<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToHashSet();
            return t.Count > 0 ? t : throw new FormatException("Отметьте хотя бы один тип сообщений.");
        });
    }

    /// <param name="task">задача Планировщика: нет, наша, чужая</param>
    public static Window Build(Window owner, Shell shell, bool? task)
    {
        Window w = null!;
        var s = shell.Cfg.Clone();

        // Пересылка
        var size = Box($"{s.BatchSize}", 90);
        var pause = Box(Num(s.BatchPause), 90);
        var chatPause = Box(Num(s.ChatPause), 90);
        var read = Check("Отмечать пересланное прочитанным", s.MarkRead);
        var dups = Check("Не присылать одинаковые фото, видео и файлы", s.SkipDuplicates, "Запоминается всё, что уже отправлено в получателя.");
        var replies = Check("Сохранять ответы", s.KeepReplies, "Ответ на сообщение останется ответом и в получателе. Отправка идёт медленнее.");
        var font = Box(Num(s.LogFontSize), 90);
        var common = Ui.Column(Ui.Field("Сообщений в порции (10–100)", size), Ui.Field("Пауза между порциями, секунд", pause), Ui.Field("Пауза между чатами папки, секунд", chatPause),
            Ui.Small("Чем больше пауза, тем реже Telegram просит подождать.").With(bottom: 10), read, dups, replies,
            Ui.Head("Окно"), Ui.Field("Размер шрифта журнала (10–30)", font));

        // Фильтр
        var (types, readTypes) = Types(s.Types);
        var from = Box(s.DateFrom?.ToString("dd.MM.yyyy") ?? "", 130);
        var to = Box(s.DateTo?.ToString("dd.MM.yyyy") ?? "", 130);
        var include = Box(string.Join(", ", s.Include));
        var exclude = Box(string.Join(", ", s.Exclude));
        var filter = Ui.Column(Ui.Head("Какие сообщения пересылать").With(bottom: 4), types, Ui.Small("Пропущенное из-за типа можно дослать потом."),
            Ui.Head("Даты"), Ui.Field("С какого дня", from), Ui.Field("По какой день", to),
            Ui.Head("Слова через запятую"), Ui.Field("Только с этими словами", include), Ui.Field("Кроме сообщений со словами", exclude));

        // Копирование
        var copy = Check("Копировать без пометки «Переслано из…»", s.Copy, "Сообщения придут от вашего имени. Правки ниже работают только при копировании.");
        var noText = Check("Убирать весь текст", s.Rules.RemoveText);
        var noLinks = Check("Убирать ссылки", s.Rules.RemoveLinks);
        var noNames = Check("Убирать @упоминания", s.Rules.RemoveMentions);
        var replace = Lines(string.Join("\n", s.Rules.Replace.Select(r => $"{r.Old} => {r.New}")));
        var append = Lines(s.Rules.Append);
        var rules = Ui.Column(noText, noLinks, noNames, Ui.Text("Замены, по одной в строке: старое => новое").With(top: 8, bottom: 4), replace, Ui.Text("Подпись в конце сообщения").With(top: 10, bottom: 4), append);
        void Dim() => rules.IsEnabled = copy.IsChecked == true;
        copy.Click += (_, _) => Dim();
        Dim();

        // Дополнительные получатели
        var routes = new ListBox { MinHeight = 140 };
        void FillRoutes()
        {
            routes.Items.Clear();
            foreach (var r in s.Routes) routes.Items.Add(new ListBoxItem { Tag = r, Content = Ui.Column(Ui.Text(r.Title == "" ? $"{r.Chat}" : r.Title), Ui.Small(s.RouteFilter(r) with { From = null, To = null } is var f ? f.Describe() : "")) });
        }
        Route? Selected() => (routes.SelectedItem as ListBoxItem)?.Tag as Route;
        void Edit() { if (Selected() is { } r && EditRoute(w, r)) FillRoutes(); }
        void Add()
        {
            if (ChatPicker.Pick(w, shell, "Ещё один получатель") is not { } c) return;
            shell.Run("Открываю чат…", async ct =>
            {
                var chat = await c.Open(shell.Engine, ct);
                w.Dispatcher.Invoke(() =>
                {
                    if (chat == null) Ui.Warn(w, "Чат не открылся.");
                    else if (chat.Id == s.Target || s.Routes.Any(r => r.Chat == chat.Id)) Ui.Warn(w, "Этот получатель уже есть.");
                    else if (new Route { Chat = chat.Id, Title = chat.Title } is var r && EditRoute(w, r)) { s.Routes.Add(r); FillRoutes(); }
                });
            });
        }
        FillRoutes();
        var more = Ui.Column(Ui.Text("Каждое сообщение источника уйдёт и сюда, если подходит под правило. У каждого получателя свой прогресс.").With(bottom: 8), routes,
            Ui.Row(Ui.Button("Добавить…", Add), Ui.Button("Правило…", Edit), Ui.Button("Убрать", () => { if (Selected() is { } r) { s.Routes.Remove(r); FillRoutes(); } })).With(top: 10));

        // Запуск
        var single = new RadioButton { Content = "Выбранный источник", IsChecked = !s.AutoFolder, FontSize = 14 };
        var folder = new RadioButton { Content = "Чаты папки" + (s.Folder == "" ? " (сначала выберите их в главном окне)" : $" «{s.Folder}»"), IsChecked = s.AutoFolder, IsEnabled = s.Folder != "", FontSize = 14 };
        var live = Check("Остаться в живом режиме", s.AutoLive, "Программа работает в трее и пересылает новое, пока вы её не закроете.");
        var interval = Box(Num(s.LiveInterval), 90);
        var plan = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var t in (string[])[task switch { null => "Не запускать", true => "Оставить как сейчас", false => "Оставить версию на Python" }, "Каждый день в указанное время", "Раз в несколько часов", .. task != null ? ["Убрать из расписания"] : (string[])[]])
            plan.Items.Add(t);
        plan.SelectedIndex = 0;
        var when = Box("09:00", 90);
        var whenRow = Ui.Field("Время", when);
        void Plan()
        {
            whenRow.Visibility = plan.SelectedIndex is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)whenRow.Children[0]).Text = plan.SelectedIndex == 2 ? "Каждые сколько часов (1–23)" : "Время (ЧЧ:ММ)";
            when.Text = plan.SelectedIndex == 2 ? "3" : "09:00";
        }
        plan.SelectionChanged += (_, _) => Plan();
        Plan();
        var logon = Check("Запускать при входе в Windows", Autorun.AtLogon, Autorun.PythonAtLogon ? "Сейчас так запускается версия на Python. Если включить, она запускаться перестанет." : null);
        var start = Ui.Column(Ui.Head("Что делать при автоматическом запуске").With(bottom: 4), single, folder, live, Ui.Field("Проверять новое каждые, секунд", interval),
            Ui.Head("По расписанию"), Ui.Small(task switch { null => "Сейчас расписания нет.", true => "Расписание уже есть.", false => "Сейчас по расписанию запускается версия на Python. Новое расписание заменит её." }).With(bottom: 6), plan, whenRow,
            Ui.Head("Вместе с Windows"), logon);

        // Обновление
        var autoUpdate = Check("Обновлять программу автоматически", s.AutoUpdate, "Новая версия ставится, когда программа свободна. В живом режиме это пауза между проверками, после обновления он продолжится сам.");

        // Уведомления
        var notify = Check("Писать в Telegram, когда пересылка закончилась или остановилась", s.Notify);
        var notifyTo = Box(s.NotifyTo);
        var token = new PasswordBox { Password = s.BotToken };
        var note = Ui.Column(notify, Ui.Field("Кому", notifyTo, 160), Ui.Small("me — в «Избранное», либо @имя или id чата.").With(bottom: 10), Ui.Field("Токен бота", token, 160),
            Ui.Small("Не обязателен. С токеном сообщение пришлёт ваш бот, и оно будет со звуком: от самого себя Telegram присылает молча. Сначала напишите боту /start. Токен хранится зашифрованным.").With(bottom: 10),
            Ui.Button("Сохранить и проверить", () =>
            {
                if (!Save()) return;
                w.Close();
                shell.Run("Отправляю уведомление…", async ct => { if (await shell.Engine.Notify("Проверка уведомлений: всё работает.", ct, true)) shell.Say("Уведомление отправлено."); });
            }).With(top: 4));
        ((Button)note.Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;

        // Аккаунт
        var account = Ui.Column(Ui.Text("Вход в Telegram хранится рядом с программой, в файле telegram.session. Он даёт полный доступ к аккаунту: никому не передавайте этот файл.").With(bottom: 12),
            Ui.Row(Ui.Button("Войти заново…", () =>
            {
                if (!Ui.Ask(w, "Забыть текущий вход и войти заново? Понадобится код из Telegram.\n\nПрежний вход останется в списке устройств Telegram, его можно завершить там.")) return;
                w.Close();
                shell.LoginAgain();
            })),
            Ui.Small(s.PythonFolder == "" ? "" : $"Связана с версией на Python: {s.PythonFolder}. Перед пересылкой программа забирает её прогресс и не работает одновременно с ней."));

        var checkedInfo = Ui.Text("");
        Button check = null!;
        check = Ui.Button("Проверить сейчас", async () =>
        {
            check.IsEnabled = false;
            checkedInfo.Text = "Проверяю…";
            await shell.CheckUpdate(text => checkedInfo.Text = text);
            if (shell.NewVersion != null && shell.UpdateWanted) checkedInfo.Text += "\nПока открыты настройки, она не установится.";
            check.IsEnabled = true;
        });
        var update = Ui.Column(Ui.Text($"Установлена версия {Program.Version}.").With(bottom: 8), autoUpdate,
            Ui.Row(check).With(top: 10), checkedInfo.With(top: 2));

        bool Save()
        {
            try
            {
                s.BatchSize = (int)Read(size, "Сообщений в порции", 10, 100);
                s.BatchPause = Read(pause, "Пауза между порциями", 0, 86400);
                s.ChatPause = Read(chatPause, "Пауза между чатами папки", 0, 86400);
                s.AutoUpdate = autoUpdate.IsChecked == true;
                s.LogFontSize = Read(font, "Размер шрифта журнала", 10, 30);
                (s.MarkRead, s.SkipDuplicates, s.KeepReplies) = (read.IsChecked == true, dups.IsChecked == true, replies.IsChecked == true);
                s.Types = readTypes();
                (s.DateFrom, s.DateTo) = (ReadDate(from, "С какого дня"), ReadDate(to, "По какой день"));
                if (s.DateFrom > s.DateTo) throw new FormatException("Начальная дата позже конечной.");
                (s.Include, s.Exclude) = (Filter.Words(include.Text), Filter.Words(exclude.Text));
                var bad = replace.Text.Split('\n').FirstOrDefault(l => l.Trim() != "" && ReplaceRule.Parse(l).Count == 0);
                if (bad != null) throw new FormatException($"Не понял замену «{bad.Trim()}». Нужно: старое => новое");
                s.Copy = copy.IsChecked == true;
                s.Rules = new() { RemoveText = noText.IsChecked == true, RemoveLinks = noLinks.IsChecked == true, RemoveMentions = noNames.IsChecked == true, Replace = ReplaceRule.Parse(replace.Text.Replace("\r", "")), Append = append.Text.Replace("\r", "").Trim() };
                (s.Notify, s.NotifyTo, s.BotToken) = (notify.IsChecked == true, notifyTo.Text.Trim() is "" ? "me" : notifyTo.Text.Trim(), token.Password.Trim());
                (s.AutoFolder, s.AutoLive, s.LiveInterval) = (folder.IsChecked == true, live.IsChecked == true, Read(interval, "Проверять новое каждые", 10, 86400));
                if (!Schedule()) return false;
                shell.Apply(s);
                return true;
            }
            catch (Exception e) when (e is FormatException or SaveException or IOException or UnauthorizedAccessException) { Ui.Warn(w, e.Message); return false; }
        }

        bool Schedule()
        {
            (bool Ok, string Text) r = plan.SelectedIndex switch
            {
                1 => TimeOnly.TryParseExact(when.Text.Trim(), ["HH:mm", "H:mm"], out var at) ? Autorun.Daily(at) : throw new FormatException("Время нужно в виде 09:00."),
                2 => Autorun.Hourly((int)Read(when, "Каждые сколько часов", 1, 23)),
                3 => Autorun.RemoveTask(),
                _ => (true, ""),
            };
            if (!r.Ok) { Ui.Warn(w, "Планировщик Windows не принял задачу: " + r.Text); return false; }
            if (Autorun.AtLogon != (logon.IsChecked == true)) Autorun.AtLogon = logon.IsChecked == true;
            if (logon.IsChecked == true && Autorun.PythonAtLogon) Autorun.RemovePythonAtLogon();
            return true;
        }

        var tabs = new TabControl();
        foreach (var (name, body) in Tabs.Zip((UIElement[])[common, filter, Ui.Column(copy, rules), more, note, start, account, update]))
            tabs.Items.Add(new TabItem { Header = name, Content = Ui.Scroll(new Border { Child = body, Padding = new(4, 14, 0, 8) }) });
        var ok = Ui.Button("Сохранить", () => { if (Save()) w.Close(); }, true);
        return w = Ui.Dialog(owner, "Настройки", 760, 640, tabs, ok, Ui.Button("Отмена", () => w.Close()));
    }

    /// <summary>Правило дополнительного получателя. true — «OK».</summary>
    private static bool EditRoute(Window owner, Route r)
    {
        var saved = false;
        BuildRoute(owner, r, () => saved = true).ShowDialog();
        return saved;
    }

    public static Window BuildRoute(Window owner, Route r, Action done)
    {
        Window w = null!;
        var (types, read) = Types(r.Types);
        var include = Box(string.Join(", ", r.Include));
        var exclude = Box(string.Join(", ", r.Exclude));
        var ok = Ui.Button("OK", () =>
        {
            try { r.Types = read(); }
            catch (FormatException e) { Ui.Warn(w, e.Message); return; }
            (r.Include, r.Exclude) = (Filter.Words(include.Text), Filter.Words(exclude.Text));
            done();
            w.Close();
        }, true);
        return w = Ui.Dialog(owner, $"Что отправлять в «{r.Title}»", 680, double.NaN, Ui.Column(types, Ui.Head("Слова через запятую"), Ui.Field("Только с этими словами", include), Ui.Field("Кроме сообщений со словами", exclude)),
            ok, Ui.Button("Отмена", () => w.Close()));
    }
}
