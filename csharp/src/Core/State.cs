using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forwarder.Core;

/// <summary>Прогресс (state.json): докуда переслано, что пропущено фильтром типов, что не удалось отправить.
/// Формат тот же, что у версии на Python. Рядом копия state.json.bak на случай порчи файла.</summary>
public sealed class State
{
    public const string FailedKind = "_failed";
    private readonly string _path;
    public Dictionary<string, int> Last { get; } = [];
    public Dictionary<string, Dictionary<string, SortedSet<int>>> Skipped { get; } = [];
    public Dictionary<string, SortedSet<int>> Failed { get; } = [];

    public State(string path)
    {
        _path = path;
        if (Files.Read(path) is not { } text) return;
        try { Parse(text); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            Last.Clear();
            Skipped.Clear();
            Failed.Clear();
            try { Parse(Files.Read(path + ".bak") ?? throw new FormatException("нет копии")); }
            catch (Exception e2) when (e2 is JsonException or InvalidOperationException or FormatException)
            {
                throw new BrokenFileException($"Файл прогресса {Path.GetFileName(path)} не читается, копия тоже: {e.Message}");
            }
        }
    }

    private void Parse(string text)
    {
        var root = JsonNode.Parse(text)!.AsObject();
        foreach (var (key, value) in root)
        {
            if (key == "_skipped")
                foreach (var (pair, kinds) in value!.AsObject())
                    Skipped[pair] = kinds!.AsObject().ToDictionary(k => k.Key, k => Ids(k.Value!));
            else if (key == "_failed")
                foreach (var (pair, ids) in value!.AsObject()) Failed[pair] = Ids(ids!);
            else if (key.Contains("->")) Last[key] = value!.GetValue<int>();
        }
    }

    private static SortedSet<int> Ids(JsonNode n) => [.. n.AsArray().Select(i => i!.GetValue<int>())];

    public void Save()
    {
        var root = new Dictionary<string, object>();
        foreach (var (k, v) in Last) root[k] = v;
        root["_skipped"] = Skipped.Where(p => p.Value.Count > 0).ToDictionary();
        root["_failed"] = Failed.Where(p => p.Value.Count > 0).ToDictionary();
        var text = JsonSerializer.Serialize(root, Settings.Json);
        Files.WriteAtomic(_path, text);
        try { Files.WriteAtomic(_path + ".bak", text); }
        catch (SaveException) { }   // копия не главное: основной файл уже записан
    }

    public static string Key(Chat src, Chat dst) => $"{src.RawId}->{dst.RawId}";
    public int LastId(string key) => Last.GetValueOrDefault(key);
    public int SkippedCount(string key) => Skipped.TryGetValue(key, out var k) ? k.Values.Sum(v => v.Count) : 0;
    public int FailedCount(string key) => Failed.TryGetValue(key, out var f) ? f.Count : 0;

    public void AddSkipped(string key, string type, int id)
    {
        if (!Skipped.TryGetValue(key, out var kinds)) Skipped[key] = kinds = [];
        if (!kinds.TryGetValue(type, out var ids)) kinds[type] = ids = [];
        ids.Add(id);
    }

    public void AddFailed(string key, IEnumerable<int> ids)
    {
        if (!Failed.TryGetValue(key, out var f)) Failed[key] = f = [];
        f.UnionWith(ids);
    }

    /// <summary>Что можно дослать: тип (или FailedKind) → id.</summary>
    public Dictionary<string, int[]> Resendable(string key)
    {
        var o = new Dictionary<string, int[]>();
        if (Skipped.TryGetValue(key, out var kinds))
            foreach (var (code, _) in MsgTypes.All)
                if (kinds.TryGetValue(code, out var ids) && ids.Count > 0) o[code] = [.. ids];
        if (FailedCount(key) > 0) o[FailedKind] = [.. Failed[key]];
        return o;
    }

    public void Forget(string key, string kind, int id)
    {
        if (kind == FailedKind) { if (Failed.TryGetValue(key, out var f)) f.Remove(id); }
        else if (Skipped.TryGetValue(key, out var kinds) && kinds.TryGetValue(kind, out var ids) && ids.Remove(id) && ids.Count == 0)
            kinds.Remove(kind);
    }

    public void Reset(string key)
    {
        Last.Remove(key);
        Skipped.Remove(key);
        Failed.Remove(key);
        Save();
    }

    /// <summary>Группа-получатель стала супергруппой: прогресс переходит на новый id.</summary>
    public void MoveTarget(long oldId, long newId)
    {
        Move(Last, oldId, newId);
        Move(Skipped, oldId, newId);
        Move(Failed, oldId, newId);
        Save();
    }

    private static void Move<T>(Dictionary<string, T> d, long oldId, long newId)
    {
        var tail = $"->{oldId}";
        foreach (var k in d.Keys.Where(k => k.EndsWith(tail)).ToList()) d.TryAdd(k[..^tail.Length] + $"->{newId}", d[k]);
    }

    /// <summary>Добавляет прогресс другой версии программы: по каждой паре берётся та, что ушла дальше.
    /// Возвращает, сколько пар обновилось.</summary>
    public int Merge(State other)
    {
        var changed = 0;
        foreach (var (k, v) in other.Last)
        {
            if (LastId(k) >= v) continue;
            changed++;
            Last[k] = v;
            // Списки «дослать» берём у той версии, что ушла дальше: у неё они полнее
            if (other.Skipped.TryGetValue(k, out var s)) Skipped[k] = s; else Skipped.Remove(k);
            if (other.Failed.TryGetValue(k, out var f)) Failed[k] = f; else Failed.Remove(k);
        }
        if (changed > 0) Save();
        return changed;
    }
}

/// <summary>Медиа, уже отправленные в каждого получателя (media_seen.json), — чтобы не присылать их второй раз.</summary>
public sealed class SeenMedia(string path, Action<string> warn)
{
    private const long BigFile = 512 * 1024;   // от этого размера одинаковые размер и тип считаем одним файлом
    private Dictionary<string, HashSet<string>>? _data;

    /// <summary>Одинаковый файл в Telegram сохраняет id при пересылке; у больших ещё и «размер + тип»:
    /// так ловятся одинаковые видео, загруженные заново.</summary>
    public static List<string> Keys(TL.Message m) => m.media switch
    {
        TL.MessageMediaPhoto { photo: TL.Photo p } => [$"p{p.id}"],
        TL.MessageMediaDocument { document: TL.Document d } =>
            d.size >= BigFile ? [$"d{d.id}", $"s{d.size}:{d.mime_type}"] : [$"d{d.id}"],
        _ => [],
    };

    private Dictionary<string, HashSet<string>> Data()
    {
        if (_data != null) return _data;
        try { _data = JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(Files.Read(path) ?? "{}"); }
        catch (JsonException e) { warn($"Файл {Path.GetFileName(path)} испорчен ({e.Message}), начинаю список дублей заново."); }
        return _data ??= [];
    }

    public HashSet<string> For(long dst)
    {
        var d = Data();
        if (!d.TryGetValue($"{dst}", out var set)) d[$"{dst}"] = set = [];
        return set;
    }

    public void MoveTarget(long oldId, long newId)
    {
        if (For(oldId).Count == 0) return;
        For(newId).UnionWith(For(oldId));
        Save();
    }

    public void Save() { if (_data != null) Files.WriteAtomic(path, JsonSerializer.Serialize(_data)); }
}

/// <summary>Какое сообщение источника каким стало в получателе (reply_map.tsv) — чтобы ответы указывали на свои сообщения.
/// Строки только дописываются: их могут быть десятки тысяч.</summary>
public sealed class ReplyMap(string path, Action<string> log)
{
    private Dictionary<(string, int), int>? _map;

    private Dictionary<(string, int), int> Map()
    {
        if (_map != null) return _map;
        _map = [];
        foreach (var line in (Files.Read(path) ?? "").Split('\n'))
        {
            var p = line.Split('\t');
            if (p.Length == 3 && int.TryParse(p[1], out var s) && int.TryParse(p[2], out var d)) _map[(p[0], s)] = d;
        }
        return _map;
    }

    public int? Find(string key, int src) => Map().TryGetValue((key, src), out var d) ? d : null;

    public void Add(string key, IEnumerable<KeyValuePair<int, int>> ids)
    {
        var fresh = ids.Where(p => Find(key, p.Key) != p.Value).ToList();
        if (fresh.Count == 0) return;
        foreach (var (s, d) in fresh) Map()[(key, s)] = d;
        try { File.AppendAllText(path, string.Concat(fresh.Select(p => $"{key}\t{p.Key}\t{p.Value}\n"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"Не удалось записать {Path.GetFileName(path)}: {e.Message}"); }
    }

    /// <summary>История супергруппы начинается заново: на старые сообщения ответить уже нельзя.</summary>
    public void ForgetTarget(long dst)
    {
        var old = Map().Keys.Where(k => k.Item1.EndsWith($"->{dst}")).ToList();
        if (old.Count == 0) return;
        foreach (var k in old) Map().Remove(k);
        Files.WriteAtomic(path, string.Concat(Map().Select(p => $"{p.Key.Item1}\t{p.Key.Item2}\t{p.Value}\n")));
    }
}
