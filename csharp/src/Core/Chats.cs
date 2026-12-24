using System.Text.Json;
using System.Text.Json.Serialization;
using TL;

namespace Forwarder.Core;

public enum ChatKind { Channel, Supergroup, Group, Bot, User }

/// <summary>Группа, канал или чат с ботом — со свежими правами из Telegram.</summary>
public sealed record Chat(long RawId, ChatKind Kind, string Title, long AccessHash = 0)
{
    /// <summary>Источник запрещает пересылку (защищённый контент).</summary>
    public bool Protected { get; init; }
    /// <summary>Почему сюда нельзя писать; null — можно.</summary>
    public string? NoPost { get; init; }
    public string PostRole { get; init; } = "";
    /// <summary>Обычная группа стала супергруппой: новый чат.</summary>
    public InputPeerChannel? MovedTo { get; init; }

    public long Id => FullId(Kind, RawId);
    public string KindName => Name(Kind);

    public InputPeer Peer => Kind switch
    {
        ChatKind.Channel or ChatKind.Supergroup => new InputPeerChannel(RawId, AccessHash),
        ChatKind.Group => new InputPeerChat(RawId),
        _ => new InputPeerUser(RawId, AccessHash),
    };

    public static string Name(ChatKind k) => k switch
    {
        ChatKind.Channel => "канал", ChatKind.Bot => "бот", ChatKind.User => "личный чат", _ => "группа",
    };

    /// <summary>Полный id, как в Telegram-ботах и версии на Python: -100… у каналов и супергрупп, минус у обычных групп.</summary>
    public static long FullId(ChatKind kind, long raw) => kind switch
    {
        ChatKind.Channel or ChatKind.Supergroup => -1_000_000_000_000 - raw,
        ChatKind.Group => -raw,
        _ => raw,
    };

    public static long FullId(Peer p) => p switch
    {
        PeerChannel c => FullId(ChatKind.Channel, c.channel_id),
        PeerChat c => FullId(ChatKind.Group, c.chat_id),
        _ => p.ID,
    };

    public static long FullId(InputPeer p) => p switch
    {
        InputPeerChannel c => FullId(ChatKind.Channel, c.channel_id),
        InputPeerChat c => FullId(ChatKind.Group, c.chat_id),
        _ => p.ID,
    };

    public static Chat? From(IPeerInfo? info) => info switch
    {
        Channel c => FromChannel(c),
        TL.Chat c => FromGroup(c),
        ChannelForbidden c => new(c.id, c.flags.HasFlag(ChannelForbidden.Flags.broadcast) ? ChatKind.Channel : ChatKind.Supergroup, c.title, c.access_hash)
            { NoPost = "чат закрыт для вас" },
        ChatForbidden c => new(c.id, ChatKind.Group, c.title) { NoPost = "чат закрыт для вас" },
        User u => new(u.id, u.IsBot ? ChatKind.Bot : ChatKind.User, UserName(u), u.access_hash) { PostRole = "личный чат" },
        _ => null,
    };

    public static string UserName(User u)
    {
        var name = $"{u.first_name} {u.last_name}".Trim();
        return name == "" ? $"{u.id}" : name;
    }

    private static Chat FromChannel(Channel c)
    {
        var broadcast = c.flags.HasFlag(Channel.Flags.broadcast);
        var banned = c.banned_rights?.flags ?? 0;
        var defaults = c.default_banned_rights?.flags ?? 0;
        var creator = c.flags.HasFlag(Channel.Flags.creator);
        var admin = c.admin_rights;
        var no = creator ? null
            : c.flags.HasFlag(Channel.Flags.left) ? "вы не состоите в этом чате"
            : (banned & (ChatBannedRights.Flags.view_messages | ChatBannedRights.Flags.send_messages)) != 0 ? "вам запрещено писать в этом чате"
            : broadcast && admin?.flags.HasFlag(ChatAdminRights.Flags.post_messages) != true ? "это канал, а вы не админ с правом публикации"
            : admin == null && defaults.HasFlag(ChatBannedRights.Flags.send_messages) ? "в группе участникам запрещено писать"
            : null;
        return new(c.id, broadcast ? ChatKind.Channel : ChatKind.Supergroup, c.title, c.access_hash)
        {
            Protected = c.flags.HasFlag(Channel.Flags.noforwards), NoPost = no,
            PostRole = creator ? "вы создатель" : broadcast ? "вы админ с правом публикации" : admin != null ? "вы админ" : "вы участник",
        };
    }

    private static Chat FromGroup(TL.Chat c)
    {
        var creator = c.flags.HasFlag(TL.Chat.Flags.creator);
        var no = creator ? null
            : c.flags.HasFlag(TL.Chat.Flags.left) ? "вы не состоите в этом чате"
            : c.admin_rights == null && c.default_banned_rights?.flags.HasFlag(ChatBannedRights.Flags.send_messages) == true
                ? "в группе участникам запрещено писать" : null;
        return new(c.id, ChatKind.Group, c.title)
        {
            Protected = c.flags.HasFlag(TL.Chat.Flags.noforwards), NoPost = no,
            PostRole = creator ? "вы создатель" : c.admin_rights != null ? "вы админ" : "вы участник",
            MovedTo = c.migrated_to is InputChannel m ? new InputPeerChannel(m.channel_id, m.access_hash) : null,
        };
    }
}

/// <summary>Чат из сохранённого списка (chats_cache.json, формат версии на Python).</summary>
public sealed record SavedChat(
    [property: JsonPropertyName("id")] long Id, [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind, [property: JsonPropertyName("raw_id")] long RawId,
    [property: JsonPropertyName("access_hash")] long? AccessHash)
{
    [JsonIgnore]
    public InputPeer Peer => Kind == "бот" ? new InputPeerUser(RawId, AccessHash ?? 0)
        : AccessHash is { } h ? new InputPeerChannel(RawId, h) : new InputPeerChat(RawId);
    [JsonIgnore] public bool IsBot => Kind == "бот";
}

public sealed record SavedFolder([property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("chats")] List<long> Chats);

/// <summary>Список групп, каналов, ботов и папок. Загружать его из Telegram долго, поэтому он хранится в файле.</summary>
public sealed class ChatList
{
    private const int FormatVersion = 2;
    [JsonPropertyName("version")] public int Version { get; set; } = FormatVersion;
    [JsonPropertyName("saved")] public DateTime Saved { get; set; }
    [JsonPropertyName("chats")] public List<SavedChat> Chats { get; set; } = [];
    [JsonPropertyName("folders")] public List<SavedFolder> Folders { get; set; } = [];

    public SavedChat? ById(long id) => Chats.FirstOrDefault(c => c.Id == id);

    public List<SavedChat> InFolder(string title)
    {
        var index = Chats.DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        return [.. (Folders.FirstOrDefault(f => f.Title == title)?.Chats ?? []).Where(index.ContainsKey).Select(i => index[i])];
    }

    /// <summary>Чаты в сохранённом порядке; пустой список id — все чаты папки.</summary>
    public static List<SavedChat> Order(List<SavedChat> chats, IReadOnlyCollection<long> ids) =>
        ids.Count == 0 ? [.. chats] : [.. ids.Select(i => chats.FirstOrDefault(c => c.Id == i)).OfType<SavedChat>()];

    public static ChatList? Load(string path)
    {
        try
        {
            var l = JsonSerializer.Deserialize<ChatList>(Files.Read(path) ?? "null");
            return l?.Version == FormatVersion ? l : null;
        }
        catch (JsonException) { return null; }   // загрузится из Telegram заново
    }

    public void Save(string path) => Files.WriteAtomic(path, JsonSerializer.Serialize(this, Settings.Json));

    public static ChatList Build(IEnumerable<(Dialog Dialog, IPeerInfo? Info)> dialogs, IEnumerable<DialogFilterBase?> filters)
    {
        var known = new List<(Dialog D, IPeerInfo I, SavedChat C)>();
        foreach (var (d, info) in dialogs)
            if (Row(info) is { } c && known.All(k => k.C.Id != c.Id)) known.Add((d, info!, c));
        var list = new ChatList { Saved = DateTime.Now, Chats = [.. known.Select(k => k.C)] };
        // «Все чаты» библиотека отдаёт как null: это не папка
        foreach (var f in filters.OfType<DialogFilterBase>().Where(f => f.Title != null))
        {
            var pinned = (f.PinnedPeers ?? []).Select(Chat.FullId).ToList();
            var include = (f.IncludePeers ?? []).Select(Chat.FullId).ToHashSet();
            var exclude = ((f as DialogFilter)?.exclude_peers ?? []).Select(Chat.FullId).ToHashSet();
            var ids = known.Where(k => pinned.Contains(k.C.Id) || include.Contains(k.C.Id)   // «всегда показывать» сильнее исключений
                                       || !exclude.Contains(k.C.Id) && f is DialogFilter df && Matches(df, k.D, k.I))
                .Select(k => k.C.Id).OrderBy(id => pinned.IndexOf(id) is >= 0 and var i ? i : int.MaxValue).ToList();
            list.Folders.Add(new(string.IsNullOrEmpty(f.Emoticon) ? f.Title.text : $"{f.Emoticon} {f.Title.text}", ids));
        }
        return list;
    }

    private static SavedChat? Row(IPeerInfo? info) => info switch
    {
        Channel c => new(Chat.FullId(ChatKind.Channel, c.id), c.title, c.flags.HasFlag(Channel.Flags.broadcast) ? "канал" : "группа", c.id, c.access_hash),
        TL.Chat c when !c.flags.HasFlag(TL.Chat.Flags.deactivated) => new(-c.id, c.title, "группа", c.id, null),
        User { IsBot: true } u => new(u.id, Chat.UserName(u) + (u.MainUsername is { } n ? $" (@{n})" : ""), "бот", u.id, u.access_hash),
        _ => null,
    };

    /// <summary>Входит ли чат в папку по её общим правилам — так же, как решает сам Telegram.</summary>
    private static bool Matches(DialogFilter f, Dialog d, IPeerInfo info)
    {
        var kind = info is Channel c && c.flags.HasFlag(Channel.Flags.broadcast) ? DialogFilter.Flags.broadcasts
            : info is User ? DialogFilter.Flags.bots : DialogFilter.Flags.groups;
        if (!f.flags.HasFlag(kind)) return false;
        if (f.flags.HasFlag(DialogFilter.Flags.exclude_archived) && d.folder_id == 1) return false;
        if (f.flags.HasFlag(DialogFilter.Flags.exclude_read) && d.unread_count == 0 && !d.flags.HasFlag(Dialog.Flags.unread_mark)) return false;
        return !(f.flags.HasFlag(DialogFilter.Flags.exclude_muted) && d.notify_settings?.mute_until > DateTime.UtcNow);
    }
}
