namespace Forwarder.Core;

/// <summary>Версия на Python осталась на ПК и может работать. Перед каждой пересылкой забираем её прогресс, если он ушёл дальше,
/// и держим её файл блокировки: вместе обе программы прислали бы одно и то же дважды.</summary>
public static class PythonLink
{
    /// <summary>Блокировка на время пересылки. Running — версия на Python сейчас открыта, начинать нельзя.</summary>
    public static (IDisposable? Lock, bool Running) Begin(Settings cfg, State state, Action<string> say, Action saveSettings)
    {
        var folder = cfg.PythonFolder;
        if (folder == "" || !Directory.Exists(folder)) return (null, false);
        if (FolderLock.TryTake(folder) is not { } hold) return (null, true);
        try { Sync(cfg, state, say, saveSettings); }
        catch { hold.Dispose(); throw; }
        return (hold, false);
    }

    /// <summary>Переносит прогресс, если файл той версии изменился с прошлого раза (иначе «Начать заново» отменилось бы).</summary>
    public static void Sync(Settings cfg, State state, Action<string> say, Action saveSettings)
    {
        var file = new FileInfo(Path.Combine(cfg.PythonFolder, "state.json"));
        if (!file.Exists || file.LastWriteTimeUtc == cfg.PythonStateAt) return;
        var at = file.LastWriteTimeUtc;
        var n = state.Merge(new State(file.FullName));
        if (n > 0) say($"Перенесён прогресс из версии на Python, чатов: {n}.");
        cfg.PythonStateAt = at;
        saveSettings();
    }
}
