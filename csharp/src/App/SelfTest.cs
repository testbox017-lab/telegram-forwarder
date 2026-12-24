using System.Text;

namespace Forwarder.App;

/// <summary>Самопроверка собранного .exe: TelegramForwarder.exe --selftest файл. Аккаунт и настройки не трогает.</summary>
public static class SelfTest
{
    public static int Run(string report)
    {
        var o = new StringBuilder();
        var ok = true;
        void Step(string name, Action check)
        {
            try { check(); o.AppendLine("OK   " + name); }
            catch (Exception e) { ok = false; o.AppendLine($"FAIL {name}: {e}"); }
        }
        static void Must(bool x) { if (!x) throw new InvalidOperationException("не совпало"); }

        var dir = Directory.CreateTempSubdirectory("forwarder").FullName;
        Step("шифрование ключей (DPAPI)", () => { Must(Dpapi.Unprotect(Dpapi.Protect("ключ")) == "ключ"); Must(Dpapi.Unprotect("AAAA") == null); });
        Step("настройки", () =>
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"), Dpapi.Protect, Dpapi.Unprotect);
            store.Save(new() { ApiId = 5, ApiHash = "секрет", Folder = "Папка 📁" });
            var s = store.Load();
            Must(s is { ApiId: 5, ApiHash: "секрет", Folder: "Папка 📁" } && !File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("секрет"));
        });
        Step("блокировка второй копии", () =>
        {
            using (var first = FolderLock.TryTake(dir)) { Must(first != null); Must(FolderLock.TryTake(dir) == null); }
            using var again = FolderLock.TryTake(dir);
            Must(again != null);
        });
        Step("библиотека Telegram", () =>
        {
            using var c = new WTelegram.Client(w => w switch { "api_id" => "1", "api_hash" => new string('0', 32), "session_pathname" => Path.Combine(dir, "t.session"), _ => null });
            Must(c.User == null);
        });
        Step("окно", () => { Program.NewApp(); Must(new Shell(dir, new(Path.Combine(dir, "t.log"))).Window.Content != null); });
        try { Directory.Delete(dir, true); } catch (IOException) { }
        File.WriteAllText(report, o.ToString());
        return ok ? 0 : 1;
    }
}
