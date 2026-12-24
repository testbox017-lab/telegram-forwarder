using TL;

namespace Forwarder.Core;

/// <summary>Запросы к Telegram, которые нужны программе. В тестах вместо него — поддельный Telegram.
/// random_id даёт вызывающий: при повторе после обрыва он тот же, поэтому дублей не бывает.</summary>
public interface ITelegram
{
    /// <summary>Подключиться заново (после обрыва). Не удалось — исключение.</summary>
    Task Reconnect();
    Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit);
    Task<int> Count(InputPeer peer);
    Task<MessageBase[]> ById(InputPeer peer, int[] ids);
    Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo);
    Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia);
    Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia);
    Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo);
    Task MarkRead(InputPeer peer, int maxId);
    /// <summary>Свежие данные чата; null — не найден.</summary>
    Task<Chat?> Open(InputPeer peer);
    Task<Chat?> Resolve(string username);
    /// <summary>Последнее сообщение в каждом чате: полный id → id сообщения. Не больше 100 чатов.</summary>
    Task<Dictionary<long, int>> TopMessages(InputPeer[] peers);
    Task<ChatList> LoadChats();
    Task<long> SelfId();
}

/// <summary>Пользователь закрыл окно входа.</summary>
public sealed class LoginCancelledException() : Exception("Вход отменён.");

/// <summary>Нужен вход в аккаунт, а спросить некого (запуск по расписанию).</summary>
public sealed class LoginRequiredException() : Exception("Вход в Telegram не выполнен.");

/// <summary>Вопрос при входе: phone_number, verification_code или password. Ответ null — отмена.
/// attempt больше 1 — прошлый ответ не подошёл.</summary>
public delegate string? LoginPrompt(string what, int attempt);

/// <summary>Настоящий Telegram через WTelegramClient.</summary>
public sealed class TelegramConnection(int apiId, string apiHash, string sessionPath) : ITelegram, IAsyncDisposable
{
    private WTelegram.Client? _client, _connecting;
    private WTelegram.Client Client => _client ?? throw new IOException("нет подключения");

    public User? Me { get; private set; }

    public static void LogTo(Action<string> log) =>
        WTelegram.Helpers.Log = (level, text) => { if (level >= 4) log("WTelegram: " + text); };

    /// <summary>Подключение и вход. ask == null — не спрашивать: если входа ещё нет, LoginRequiredException.</summary>
    public async Task<User> Login(LoginPrompt? ask)
    {
        await Drop();
        CheckSession();
        var tries = new Dictionary<string, int>();
        var client = new WTelegram.Client(what =>
        {
            switch (what)
            {
                case "api_id": return $"{apiId}";
                case "api_hash": return apiHash;
                case "session_pathname": return sessionPath;
                case "user_id": return "-1";   // подойдёт тот аккаунт, в который уже вошли
                case "device_model": return "ПК";
                case "app_version": return typeof(TelegramConnection).Assembly.GetName().Version?.ToString(3);
                case "system_lang_code" or "lang_code": return "ru";
                case "phone_number" or "verification_code" or "password":
                    if (ask == null) throw new LoginRequiredException();
                    tries[what] = tries.GetValueOrDefault(what) + 1;
                    return ask(what, tries[what]) ?? throw new LoginCancelledException();
                case "first_name" or "last_name": throw new LoginCancelledException();   // новый аккаунт не заводим
                default: return null;
            }
        })
        {
            FloodRetryThreshold = 0,    // FLOOD_WAIT обрабатываем сами, с понятным сообщением
            MaxAutoReconnects = 1,      // обрыв — тоже: ждём сеть сколько угодно и подключаемся заново
            MaxCodePwdAttempts = 5,
        };
        _connecting = client;
        try
        {
            // false: сбой при проверке входа не должен выйти из аккаунта
            Me = await client.LoginUserIfNeeded(reloginOnFailedResume: false);
            if (_connecting != client) throw new IOException("подключение уже заменено новым");
            (_client, _connecting) = (client, null);
            return Me;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>Файл сессии зашифрован api_hash: с другим ключом он не читается. Это не обрыв сети, ждать бесполезно.</summary>
    private void CheckSession()
    {
        if (!File.Exists(sessionPath)) return;
        try { using var c = new WTelegram.Client(w => w switch { "api_id" => $"{apiId}", "api_hash" => apiHash, "session_pathname" => sessionPath, _ => null }); }
        catch (WTelegram.WTException e) { throw new BrokenFileException($"Файл входа {Path.GetFileName(sessionPath)} не подходит к этим api_id и api_hash: {e.Message}"); }
    }

    public async Task Reconnect() => await Login(null);

    private async Task Drop()
    {
        // Вместе с работающим закрываем и подключение, которое зависло на полпути: оно держит файл входа
        WTelegram.Client?[] old = [_client, _connecting];
        (_client, _connecting) = (null, null);
        foreach (var c in old)
        {
            try { if (c != null) await c.DisposeAsync(); }
            catch (Exception) { }   // соединение уже оборвано
        }
    }

    public async ValueTask DisposeAsync() => await Drop();

    public async Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit) =>
        (await Client.Messages_GetHistory(peer, offsetId, offsetDate, addOffset, limit)).Messages;

    public async Task<int> Count(InputPeer peer) => (await Client.Messages_GetHistory(peer, limit: 1)).Count;

    public async Task<MessageBase[]> ById(InputPeer peer, int[] ids) =>
        (await Client.GetMessages(peer, [.. ids.Select(i => new InputMessageID { id = i })])).Messages;

    private static InputReplyTo? Reply(int? id) => id is { } i ? new InputReplyToMessage { reply_to_msg_id = i } : null;

    public Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo) =>
        Client.Messages_ForwardMessages(from, ids, randomIds, to, drop_author: dropAuthor, reply_to: Reply(replyTo));

    public Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Client.Messages_SendMessage(to, text, randomId, reply_to: Reply(replyTo), entities: Entities(entities), invert_media: invertMedia);

    public Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Client.Messages_SendMedia(to, media, text, randomId, reply_to: Reply(replyTo), entities: Entities(entities), invert_media: invertMedia);

    public Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo) =>
        Client.Messages_SendMultiMedia(to, items, reply_to: Reply(replyTo));

    private static MessageEntity[]? Entities(MessageEntity[] e) => e.Length == 0 ? null : e;

    public Task MarkRead(InputPeer peer, int maxId) => Client.ReadHistory(peer, maxId);

    public async Task<Chat?> Open(InputPeer peer)
    {
        IPeerInfo? info = peer switch
        {
            InputPeerChannel c => (await Client.Channels_GetChannels(new InputChannel(c.channel_id, c.access_hash))).chats.Values.FirstOrDefault(),
            InputPeerChat c => (await Client.Messages_GetChats(c.chat_id)).chats.Values.FirstOrDefault(),
            InputPeerUser u => (await Client.Users_GetUsers(new InputUser(u.user_id, u.access_hash))).FirstOrDefault() as User,
            _ => null,
        };
        return Chat.From(info);
    }

    public async Task<Chat?> Resolve(string username)
    {
        var r = await Client.Contacts_ResolveUsername(username);
        return Chat.From(r.UserOrChat);
    }

    public async Task<Dictionary<long, int>> TopMessages(InputPeer[] peers)
    {
        var r = await Client.Messages_GetPeerDialogs([.. peers.Select(p => new InputDialogPeer { peer = p })]);
        return r.dialogs.OfType<Dialog>().DistinctBy(d => Chat.FullId(d.peer)).ToDictionary(d => Chat.FullId(d.peer), d => d.top_message);
    }

    public async Task<ChatList> LoadChats()
    {
        var all = await AllDialogs((date, id, peer) => Client.Messages_GetDialogs(date, id, peer, int.MaxValue));
        var filters = await Client.Messages_GetDialogFilters();
        return ChatList.Build(all.dialogs.OfType<Dialog>().Select(d => (d, (IPeerInfo?)all.UserOrChat(d))), filters.filters);
    }

    /// <summary>Все диалоги по страницам. Готовый Messages_GetAllDialogs падает, если последнее сообщение чата удалено
    /// (у MessageEmpty нет чата) или о чате в странице нет сведений.</summary>
    public static async Task<Messages_Dialogs> AllDialogs(Func<DateTime, int, InputPeer?, Task<Messages_DialogsBase>> page)
    {
        var all = new Messages_Dialogs { chats = [], users = [], messages = [] };
        var dialogs = new Dictionary<long, DialogBase>();
        for (var (date, id, peer) = (default(DateTime), 0, (InputPeer?)null); ;)
        {
            var p = await page(date, id, peer);
            var (chats, users) = p switch { Messages_DialogsSlice s => (s.chats, s.users), Messages_Dialogs d => (d.chats, d.users), _ => ([], []) };
            foreach (var (k, v) in chats) all.chats[k] = v;
            foreach (var (k, v) in users) all.users[k] = v;
            var before = dialogs.Count;
            foreach (var d in p.Dialogs ?? []) dialogs.TryAdd(Chat.FullId(d.Peer), d);
            // Следующая страница — от последнего чата, у которого известны дата сообщения и адрес
            var next = p is not Messages_DialogsSlice || dialogs.Count == before ? null : p.Dialogs!.Reverse()
                .Select(d => (Dialog: d, Info: all.UserOrChat(d), At: p.Messages.FirstOrDefault(m => m?.Peer != null && m.ID == d.TopMessage && Chat.FullId(m.Peer) == Chat.FullId(d.Peer))?.Date))
                .FirstOrDefault(x => x.Info != null && x.At is { } at && at != default).Dialog;
            if (next == null) break;
            date = p.Messages.First(m => m?.Peer != null && m.ID == next.TopMessage && Chat.FullId(m.Peer) == Chat.FullId(next.Peer)).Date;
            (id, peer) = (next.TopMessage, all.UserOrChat(next).ToInputPeer());
        }
        all.dialogs = [.. dialogs.Values];
        return all;
    }

    public Task<long> SelfId() => Task.FromResult(Client.UserId);
}
