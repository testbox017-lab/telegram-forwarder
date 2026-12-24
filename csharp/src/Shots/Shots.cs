// Снимки всех окон с выдуманными данными: Shots.exe папка. Telegram не нужен.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forwarder.App;

internal static class Shots
{
    [STAThread]
    private static void Main(string[] args)
    {
        var dir = args[0];
        Directory.CreateDirectory(dir);
        var app = Program.NewApp();
        app.Startup += async (_, _) =>
        {
            try { foreach (var dark in new[] { false, true }) { app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light; await All(dir, dark ? "dark-" : ""); } }
            catch (Exception e) { File.WriteAllText(Path.Combine(dir, "error.txt"), e.ToString()); }
            app.Shutdown();
        };
        app.Run();
    }

    private static async Task All(string dir, string prefix)
    {
        var data = Directory.CreateTempSubdirectory("shots").FullName;
        File.WriteAllText(Path.Combine(data, "state.json"), """{"1->10": 4821, "_skipped": {"1->10": {"sticker": [3,5,9], "poll": [12]}}, "_failed": {"1->10": [77]}}""");
        var names = new[] { "Новости города", "Книги и статьи", "Рецепты на каждый день", "Чат соседей", "Фотографии природы с очень длинным названием, которое не помещается в строку", "Клуб путешественников" };
        var list = new ChatList { Saved = new(2026, 12, 24, 10, 0, 0) };
        for (var i = 0; i < names.Length; i++) list.Chats.Add(new(-100 - i, names[i], i % 2 == 0 ? "канал" : "группа", 100 + i, 1));
        list.Folders.Add(new("📚 Чтение", [-100, -101, -102, -104]));
        list.Folders.Add(new("Дом", [-103]));
        for (var i = 0; i < 175; i++) list.Chats.Add(new(-1000 - i, $"{names[i % names.Length]} {i + 1}", "канал", 1000 + i, 1));
        list.Folders.Add(new("Большая папка", [.. Enumerable.Range(0, 175).Select(i => -1000L - i)]));
        list.Save(Path.Combine(data, "chats_cache.json"));
        var cfg = new Settings { ApiId = 1, ApiHash = "x", Folder = "📚 Чтение", FolderChats = [-102, -100], Copy = true, SkipDuplicates = true, Source = 1, Target = 10, Exclude = ["реклама"], PythonFolder = @"D:\Программы\SendMessage" };
        cfg.Routes.Add(new() { Chat = 5, Title = "Только видео", Types = ["video", "gif"] });
        var shell = new Shell(data, new NoTelegram(), cfg, new(1, ChatKind.Channel, "Новости города"), new(10, ChatKind.Channel, "Мой архив"));
        var main = shell.Window;
        main.Show();
        shell.Say("Вход выполнен: Тест.");
        shell.Say("Новости города → Мой архив: продолжаю после сообщения #4821.");
        shell.Say("Нет связи с Telegram. Жду, пока появится интернет…");
        main.EndJob();
        await Take(main, dir, prefix + "1-main", close: false);
        cfg.UseFolder = true;
        (cfg.Folder, cfg.FolderChats) = ("Большая папка", []);
        main.Refresh();
        await Take(main, dir, prefix + "1-main-folder", close: false);
        cfg.UseFolder = false;
        (cfg.Folder, cfg.FolderChats) = ("📚 Чтение", [-102, -100]);
        shell.Run("Пересылка…", ct => Task.Delay(-1, ct));
        shell.Progress(0.42, "Переслано: 1250, осталось ~14 мин 05 с (пауза между порциями)");
        await Take(main, dir, prefix + "2-running", close: false);
        shell.Stop();
        await Task.Delay(200);
        await Take(SetupDialog.Build(main, new(), @"D:\Программы\SendMessage", _ => { }), dir, prefix + "3-setup");
        await Take(InputDialog.Build(main, "Вход в Telegram", "Код из Telegram", "", "Telegram прислал его в приложение на другом вашем устройстве.", false, null, _ => { }).Window, dir, prefix + "4-login");
        await Take(ChatPicker.Build(main, shell, "Откуда пересылать", "", _ => { }), dir, prefix + "5-picker");
        await Take(FolderDialog.Build(main, shell, () => { }), dir, prefix + "6-folder");
        await Take(ResendDialog.Build(main, shell.Engine.State.Resendable("1->10"), _ => { }), dir, prefix + "7-resend");
        await Take(SettingsDialog.BuildRoute(main, cfg.Routes[0], () => { }), dir, prefix + "8-route");
        for (var i = 0; i < SettingsDialog.Tabs.Length; i++)
        {
            var w = SettingsDialog.Build(main, shell, null);
            ((TabControl)((DockPanel)w.Content).Children[1]).SelectedIndex = i;
            await Take(w, dir, $"{prefix}9-settings{i + 1}");
        }
        main.Hide();
    }

    private static async Task Take(Window w, string dir, string name, bool close = true)
    {
        if (!w.IsVisible) w.Show();
        await Task.Delay(350);
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)w.Content;
        var (cx, cy) = ((int)w.ActualWidth, (int)w.ActualHeight);
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            d.DrawRectangle(new SolidColorBrush(Application.Current.ThemeMode == ThemeMode.Dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243)), null, new(0, 0, cx, cy));
            d.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new(0, 0, cx, cy) }, null, new(root.Margin.Left, root.Margin.Top, cx, cy));
        }
        var bmp = new RenderTargetBitmap(cx, cy, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bmp) } };
        using (var f = File.Create(Path.Combine(dir, name + ".png"))) png.Save(f);
        if (close) w.Close();
    }
}
