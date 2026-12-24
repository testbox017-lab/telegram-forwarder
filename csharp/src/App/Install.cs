using System.Diagnostics;

namespace Forwarder.App;

/// <summary>Замена .exe новой версией. Работающий файл заменить нельзя, поэтому это делает сама скачанная версия:
/// ждёт, пока прежняя закроется, копирует себя на её место и запускает.</summary>
public static class Install
{
    public static string Exe => Path.Combine(Program.Dir, "TelegramForwarder.exe");
    public static string Fresh => Path.Combine(Program.Dir, "TelegramForwarder.new.exe");
    private static string Old => Path.Combine(Program.Dir, "TelegramForwarder.old.exe");

    /// <param name="restart">с чем снова открыть программу; null — не открывать</param>
    public static void Begin(string[]? restart) =>
        Process.Start(new ProcessStartInfo(Fresh, ["--install", $"{Environment.ProcessId}", .. restart ?? ["--none"]]) { UseShellExecute = false });

    public static int Run(int pid, string[] restart, LogFile log)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.WaitForExit(60_000)) { log.Write("Обновление: прежняя версия не закрылась"); return 1; }
        }
        catch (ArgumentException) { }   // уже закрылась
        var code = 0;
        for (var left = 20; ; left--)
        {
            try { Updater.Replace(Fresh, Exe, Old); break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Файл ещё держит антивирус или закрывающаяся программа
                if (left > 0) { Thread.Sleep(500); continue; }
                log.Write("Обновление не установилось: " + e.Message);
                code = 1;
                break;
            }
        }
        if (restart is not ["--none"]) Process.Start(new ProcessStartInfo(Exe, code == 0 ? ["--updated", .. restart] : restart) { UseShellExecute = false });
        return code;
    }

    /// <summary>Убирает скачанный файл: установщик к этому времени закрывается.</summary>
    public static async Task Clean()
    {
        for (var i = 0; i < 10 && File.Exists(Fresh); i++)
        {
            try { File.Delete(Fresh); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }
}
