using System.Globalization;

namespace Forwarder.Core;

/// <summary>Перенос из версии на Python: config.ini, state.json, media_seen.json и список чатов.
/// Файлы той версии только читаются. Вход в аккаунт не переносится: у сессий разный формат.</summary>
public static class PythonImport
{
    public static bool Looks(string folder) => File.Exists(Path.Combine(folder, "config.ini"));

    /// <summary>Папка версии на Python рядом: эта папка, соседние или выше на один-два уровня.</summary>
    public static string? FindNear(string appFolder)
    {
        for (var (d, i) = (new DirectoryInfo(appFolder), 0); d != null && i < 3; d = d.Parent, i++)
            if (Looks(d.FullName) && File.Exists(Path.Combine(d.FullName, "forwarder.py"))) return d.FullName;
        return null;
    }

    public static Settings ReadSettings(string folder)
    {
        var ini = ParseIni(Files.Read(Path.Combine(folder, "config.ini")) ?? "");
        string S(string sec, string key, string def = "") => ini.GetValueOrDefault((sec, key), def);
        bool B(string sec, string key) => S(sec, key).ToLowerInvariant() is "yes" or "true" or "on" or "1";
        double D(string sec, string key, double def) =>
            double.TryParse(S(sec, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        long L(string sec, string key) => long.TryParse(S(sec, key), out var v) ? v : 0;
        DateOnly? Date(string key) => Filter.TryDate(S("filters", key), out var d) ? d : null;
        HashSet<string> Types(string sec)
        {
            var known = MsgTypes.Full();
            var t = Filter.Words(S(sec, "types", "all").ToLowerInvariant()).Where(known.Contains).ToHashSet();
            return t.Count == 0 ? known : t;
        }

        var pause = D("forwarding", "batch_pause", 30);
        var s = new Settings
        {
            ApiId = (int)L("telegram", "api_id"), ApiHash = S("telegram", "api_hash"),
            Source = L("chats", "source"), Target = L("chats", "target"),
            SourceSearch = S("chats", "source_filter"), Folder = S("chats", "source_folder"),
            FolderChats = [.. S("chats", "batch_chats").Split([',', ';']).Select(p => long.TryParse(p.Trim(), out var v) ? v : 0).Where(v => v != 0)],
            BatchSize = (int)Math.Clamp(D("forwarding", "batch_size", 50), 10, 100), BatchPause = pause, ChatPause = D("forwarding", "chat_pause", pause),
            MarkRead = B("forwarding", "mark_read"), Types = Types("forwarding"), Copy = S("forwarding", "mode").Equals("copy", StringComparison.OrdinalIgnoreCase),
            SkipDuplicates = B("forwarding", "skip_duplicates"), KeepReplies = B("forwarding", "keep_replies"),
            DateFrom = Date("date_from"), DateTo = Date("date_to"),
            Include = Filter.Words(S("filters", "include_words")), Exclude = Filter.Words(S("filters", "exclude_words")),
            Rules = new TextRules
            {
                RemoveText = B("copy", "remove_text"), RemoveLinks = B("copy", "remove_links"), RemoveMentions = B("copy", "remove_mentions"),
                Replace = ReplaceRule.Parse(S("copy", "replace")), Append = S("copy", "append_text").Replace("\\n", "\n"),
            },
            Notify = B("notify", "enabled"), NotifyTo = S("notify", "to", "me") is "" ? "me" : S("notify", "to", "me"), BotToken = S("notify", "bot_token"),
            AutoFolder = S("auto", "task") == "folder", AutoLive = B("auto", "live"), LiveInterval = Math.Max(10, D("auto", "live_interval", 60)),
            PythonFolder = folder,
        };
        foreach (var sec in ini.Keys.Select(k => k.Section).Where(k => k.StartsWith("route")).Distinct())
            if (L(sec, "target") is var id and not 0)
                s.Routes.Add(new Route { Chat = id, Title = S(sec, "title"), Types = Types(sec), Include = Filter.Words(S(sec, "include_words")), Exclude = Filter.Words(S(sec, "exclude_words")) });
        return s;
    }

    /// <summary>Копирует вспомогательные файлы, которых у нас ещё нет.</summary>
    public static void CopyFiles(string from, string to)
    {
        foreach (var name in (string[])["media_seen.json", "chats_cache.json"])
            if (File.Exists(Path.Combine(from, name)) && !File.Exists(Path.Combine(to, name)))
                File.Copy(Path.Combine(from, name), Path.Combine(to, name));
    }

    private static Dictionary<(string Section, string Key), string> ParseIni(string text)
    {
        var o = new Dictionary<(string, string), string>();
        var section = "";
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim();
            if (line == "" || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line.EndsWith(']')) { section = line[1..^1].Trim().ToLowerInvariant(); continue; }
            var at = line.IndexOfAny(['=', ':']);
            if (at > 0) o[(section, line[..at].Trim().ToLowerInvariant())] = line[(at + 1)..].Trim();
        }
        return o;
    }
}
