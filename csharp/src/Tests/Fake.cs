using Forwarder.Core;
using TL;
using Chat = Forwarder.Core.Chat;

namespace Forwarder.Tests;

/// <summary>Одна отправка: вид запроса, id пересланных, тексты.</summary>
public sealed record Sent(string Kind, long To, int[] Ids, string[] Texts, long[] RandomIds, bool DropAuthor = false, int? ReplyTo = null, MessageEntity[]? Entities = null);

/// <summary>Поддельный Telegram: история в памяти, запись отправок. Как настоящий, помнит random_id и не принимает их дважды.</summary>
public sealed class FakeTelegram : ITelegram
{
    public Dictionary<long, List<MessageBase>> Histories = [];
    public Dictionary<long, Chat> Known = [];
    public List<Sent> Sends = [];
    public HashSet<int> FailIds = [];
    /// <summary>Вызывается перед каждой отправкой; может бросить ошибку (номер отправки с 1).</summary>
    public Action<int, Sent>? BeforeSend;
    /// <summary>После приёма, но до ответа: «запрос дошёл, а ответ потерялся».</summary>
    public Action<int>? AfterSend;
    public Action<int>? OnHistory;
    public int Attempts, Reconnects, Opens, HistoryCalls, ReconnectFails;
    public List<int> Read = [];
    private readonly HashSet<long> _randomIds = [];
    private int _nextId = 1000;

    public static RpcException Error(string message, int code = 400, int x = -1) => new(code, message, x);

    public Task Reconnect()
    {
        Reconnects++;
        return ReconnectFails-- > 0 ? throw new IOException("нет сети") : Task.CompletedTask;
    }

    private List<MessageBase> Of(InputPeer p) => Histories.GetValueOrDefault(p.ID) ?? [];

    public Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit)
    {
        OnHistory?.Invoke(++HistoryCalls);
        // Как в Telegram: список от новых к старым, место — первый с id меньше offsetId (или раньше даты), затем сдвиг
        var desc = Of(peer).OrderByDescending(m => m.ID).ToList();
        var at = offsetId > 0 ? desc.FindIndex(m => m.ID < offsetId) : offsetDate != default ? desc.FindIndex(m => m.Date < offsetDate) : 0;
        if (at < 0) at = desc.Count;
        var from = at + addOffset;
        var n = limit;
        if (from < 0) { n += from; from = 0; }
        return Task.FromResult(desc.Skip(from).Take(Math.Max(0, n)).ToArray());
    }

    public Task<int> Count(InputPeer peer) => Task.FromResult(Of(peer).Count);
    public Task<MessageBase[]> ById(InputPeer peer, int[] ids) =>
        Task.FromResult(ids.Select(i => Of(peer).FirstOrDefault(m => m.ID == i) ?? new MessageEmpty { id = i }).ToArray());

    private Task<UpdatesBase> Accept(Sent s)
    {
        Attempts++;
        BeforeSend?.Invoke(Attempts, s);
        if (s.Ids.Any(FailIds.Contains)) throw Error("MESSAGE_ID_INVALID");
        if (s.RandomIds.Any(r => !_randomIds.Add(r))) throw Error("RANDOM_ID_DUPLICATE", 500);
        Sends.Add(s);
        AfterSend?.Invoke(Attempts);
        return Task.FromResult<UpdatesBase>(new Updates
        {
            updates = [.. s.RandomIds.Select(r => new UpdateMessageID { id = ++_nextId, random_id = r })], users = [], chats = [],
        });
    }

    public Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo) =>
        Accept(new("forward", to.ID, ids, [], randomIds, dropAuthor, replyTo));
    public Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Accept(new("text", to.ID, [], [text], [randomId], ReplyTo: replyTo, Entities: entities));
    public Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Accept(new("media", to.ID, [], [text], [randomId], ReplyTo: replyTo, Entities: entities));
    public Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo) =>
        Accept(new("album", to.ID, [], [.. items.Select(i => i.message)], [.. items.Select(i => i.random_id)], ReplyTo: replyTo));

    public Task MarkRead(InputPeer peer, int maxId) { Read.Add(maxId); return Task.CompletedTask; }
    public Task<Chat?> Open(InputPeer peer) { Opens++; return Task.FromResult(Known.GetValueOrDefault(peer.ID)); }
    public Task<Chat?> Resolve(string username) => Task.FromResult<Chat?>(null);
    public Task<Dictionary<long, int>> TopMessages(InputPeer[] peers) =>
        Task.FromResult(peers.ToDictionary(Chat.FullId, p => Of(p).Select(m => m.ID).DefaultIfEmpty().Max()));
    public ChatList List = new();
    public Task<ChatList> LoadChats() => Task.FromResult(List);
    public Task<long> SelfId() => Task.FromResult(777L);

    public IEnumerable<int[]> Forwarded(Chat? to = null) => Sends.Where(s => s.Kind == "forward" && (to == null || s.To == to.RawId)).Select(s => s.Ids);
}

public static class Make
{
    public static readonly DateTime T0 = new(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public static MessageMedia Photo(long id) => new MessageMediaPhoto { flags = MessageMediaPhoto.Flags.has_photo, photo = new Photo { id = id, file_reference = [1], sizes = [] } };
    public static MessageMedia Video(long id, long size = 10_000_000) => new MessageMediaDocument
    {
        flags = MessageMediaDocument.Flags.has_document,
        document = new Document { id = id, file_reference = [1], mime_type = "video/mp4", size = size, attributes = [new DocumentAttributeVideo { w = 10, h = 10 }] },
    };

    public static Message Msg(int id, string text = "", MessageMedia? media = null, long album = 0, DateTime? date = null, MessageEntity[]? entities = null, int reply = 0) => new()
    {
        id = id, message = text, media = media, grouped_id = album, date = date ?? T0.AddMinutes(id), entities = entities, peer_id = new PeerChat { chat_id = 1 },
        reply_to = reply == 0 ? null : new MessageReplyHeader { reply_to_msg_id = reply, flags = MessageReplyHeader.Flags.has_reply_to_msg_id },
    };

    public static MessageService Service(int id) => new() { id = id, date = T0.AddMinutes(id), action = new MessageActionPinMessage() };
    public static IEnumerable<Message> Album(int start, int n, long gid, string text = "") =>
        Enumerable.Range(0, n).Select(i => Msg(start + i, i == 0 ? text : "", Photo(1000 * gid + i), gid));
}

public sealed class Output : IOutput
{
    public List<string> Lines = [];
    public void Say(string text) { lock (Lines) Lines.Add(text); }
    public void Progress(double fraction, string note) { Assert.InRange(fraction, 0, 1); }
    public List<string> Statuses = [];
    public void Status(string text) { lock (Statuses) Statuses.Add(text); }
    public void EndProgress() { }
    public string All => string.Join("\n", Lines);
}

/// <summary>Файлы — во временной папке, паузы — мгновенные (но записаны).</summary>
public abstract class EngineTest : IDisposable
{
    protected static readonly Chat Src = new(1, ChatKind.Group, "Источник"), Src2 = new(2, ChatKind.Group, "Второй"),
        Dst = new(10, ChatKind.Group, "Получатель"), Dst2 = new(11, ChatKind.Group, "Видео");
    protected readonly string Dir = Directory.CreateTempSubdirectory("fwd").FullName;
    protected readonly FakeTelegram Tg = new();
    protected readonly Output Out = new();
    protected readonly List<double> Pauses = [];
    protected Settings Cfg = new() { BatchSize = 10, BatchPause = 0, ChatPause = 0 };
    protected static readonly CancellationToken None = CancellationToken.None;

    protected EngineTest()
    {
        foreach (var c in (Chat[])[Src, Src2, Dst, Dst2]) Tg.Known[c.RawId] = c;
    }

    protected Engine New() => new(Tg, Cfg, Dir, Out, _ => { }, () => { })
    {
        Delay = (t, ct) => { ct.ThrowIfCancellationRequested(); Pauses.Add(t.TotalSeconds); return Task.CompletedTask; },
    };

    protected Task<ForwardResult> Run(Engine? e = null, Chat? src = null, int? limit = null, bool live = false, bool quiet = false, bool dry = false, CancellationToken ct = default) =>
        (e ?? New()).Forward(src ?? Src, Dst, Cfg.MainFilter(), ct, limit, dry, quiet, live);

    protected void History(Chat c, params IEnumerable<MessageBase> msgs) => Tg.Histories[c.RawId] = [.. msgs];
    protected int Last(Chat? src = null, Chat? dst = null) => new State(Path.Combine(Dir, "state.json")).LastId(State.Key(src ?? Src, dst ?? Dst));
    protected static string Show(IEnumerable<int[]> sent) => string.Join(" | ", sent.Select(s => string.Join(",", s)));
    public void Dispose() => Directory.Delete(Dir, true);
}
