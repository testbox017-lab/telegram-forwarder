using System.Text;

namespace Forwarder.Core;

/// <summary>Файл программы не удалось записать (диск, права, антивирус). Не IOException, чтобы не путать с обрывом сети.</summary>
public sealed class SaveException(string message, Exception inner) : Exception(message, inner);

/// <summary>Файл программы испорчен и не читается: продолжать нельзя, иначе потеряется прогресс.</summary>
public sealed class BrokenFileException(string message) : Exception(message);

public static class Files
{
    /// <summary>Запись через временный файл: при выключении ПК посреди записи остаётся либо старый файл, либо новый,
    /// но никогда не обрезанный. Файл, на миг занятый антивирусом или OneDrive, ждём.</summary>
    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        try
        {
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.Write(new UTF8Encoding(false).GetBytes(text));
                f.Flush(flushToDisk: true);
            }
            Retry(() => File.Move(tmp, path, overwrite: true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SaveException($"не удалось записать {Path.GetFileName(path)}: {e.Message}", e);
        }
    }

    /// <summary>Содержимое файла или null, если файла нет. Занятый файл — не пустой: ждём и читаем снова.</summary>
    public static string? Read(string path)
    {
        string? text = null;
        Retry(() => text = File.Exists(path) ? File.ReadAllText(path) : null);
        return text;
    }

    private static void Retry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 19) { Thread.Sleep(250); }
        }
    }
}

/// <summary>Журнал forwarder.log: 5 МБ × 3 прежних файла.</summary>
public sealed class LogFile(string path)
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private const int Backups = 3;
    private readonly Lock _lock = new();

    public string Path => path;

    public void Write(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_lock)
        {
            try
            {
                Rotate();
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text.Trim()}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // журнал не важнее пересылки
        }
    }

    private void Rotate()
    {
        if (!File.Exists(path) || new FileInfo(path).Length < MaxBytes) return;
        for (var i = Backups; i > 0; i--)
        {
            var from = i == 1 ? path : $"{path}.{i - 1}";
            if (File.Exists(from)) File.Move(from, $"{path}.{i}", overwrite: true);
        }
    }
}

/// <summary>Куда программа пишет о ходе работы. В окне это журнал, полоса и строка состояния.</summary>
public interface IOutput
{
    void Say(string text);
    void Progress(double fraction, string note);
    void Status(string text);
    void EndProgress();
}

public static class Fmt
{
    public static string Duration(double seconds)
    {
        var s = (long)Math.Max(0, seconds);
        return s < 60 ? $"{s} с" : s < 3600 ? $"{s / 60} мин {s % 60:00} с" : $"{s / 3600} ч {s % 3600 / 60:00} мин";
    }
}

/// <summary>Защита от двух одновременных запусков. Блокирует тот же байт того же файла, что и версия на Python,
/// поэтому замечает и её, если она запущена из этой папки.</summary>
public sealed class FolderLock : IDisposable
{
    private readonly FileStream _file;
    private FolderLock(FileStream file) => _file = file;

    public static FolderLock? TryTake(string folder)
    {
        FileStream? f = null;
        try
        {
            f = new FileStream(System.IO.Path.Combine(folder, "forwarder.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (!OperatingSystem.IsMacOS()) f.Lock(0, 1);
            return new FolderLock(f);
        }
        catch (IOException) { f?.Dispose(); return null; }
    }

    public void Dispose() => _file.Dispose();
}
