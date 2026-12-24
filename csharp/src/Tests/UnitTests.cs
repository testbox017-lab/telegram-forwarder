using Forwarder.Core;
using TL;
using static Forwarder.Tests.Make;
using Chat = Forwarder.Core.Chat;

namespace Forwarder.Tests;

public class UnitTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fwd").FullName;
    private string F(string name) => Path.Combine(_dir, name);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Links_removed_bold_kept()
    {
        const string text = "Смотри https://example.com/x тут 😀 жирный";
        MessageEntity[] ents = [new MessageEntityUrl { offset = 7, length = 21 }, new MessageEntityBold { offset = text.IndexOf("жирный"), length = 6 }];
        var (s, e, changed) = TextEdit.Transform(text, ents, new() { RemoveLinks = true });
        Assert.True(changed);
        Assert.Equal("Смотри тут 😀 жирный", s);
        var b = Assert.Single(e);
        Assert.Equal("жирный", s.Substring(b.offset, b.length));
        Assert.Equal(text.IndexOf("жирный"), ents[1].offset);   // исходное сообщение не тронуто
    }

    [Fact]
    public void Hidden_and_bare_links()
    {
        var r = TextEdit.Transform("жми сюда", [new MessageEntityTextUrl { offset = 4, length = 4, url = "http://a" }], new() { RemoveLinks = true });
        Assert.Equal(("жми сюда", 0, true), (r.Text, r.Entities.Length, r.Changed));
        r = TextEdit.Transform("смотри site.ru/page тут", [new MessageEntityUrl { offset = 7, length = 12 }], new() { RemoveLinks = true });
        Assert.Equal("смотри тут", r.Text);
    }

    [Fact]
    public void Replace_and_signature()
    {
        var r = TextEdit.Transform("Подпишись на Канал Вася!", [new MessageEntityBold { offset = 13, length = 10 }],
            new() { Replace = [new("канал вася", "Мой канал")], Append = "— подпись" });
        Assert.Equal("Подпишись на Мой канал!\n\n— подпись", r.Text);
        Assert.Equal((13, 9), (r.Entities[0].offset, r.Entities[0].length));
    }

    [Fact]
    public void Mentions_and_whole_text()
    {
        Assert.Equal("от привет", TextEdit.Transform("от @some_channel привет", null, new() { RemoveMentions = true }).Text);
        Assert.Equal(("", true), TextEdit.Transform("всё", null, new() { RemoveText = true }) is var r ? (r.Text, r.Changed) : default);
        Assert.False(TextEdit.Transform("x https://a.b", null, new()).Changed);
        Assert.Equal([new("а", "б"), new("в", "")], ReplaceRule.Parse("а => б; в =>; мусор"));
    }

    [Fact]
    public void Signature_dropped_when_too_long()
    {
        var rules = new TextRules { Append = "подпись канала" };
        Assert.Null(Engine.MakePost([Msg(1, new string('я', 1020), Photo(1))], rules)!.Edited);
        Assert.EndsWith("подпись канала", Engine.MakePost([Msg(2, "коротко", Photo(2))], rules)!.Edited![0].Text);
    }

    [Fact]
    public void Link_only_post_disappears() =>
        Assert.Null(Engine.MakePost([Msg(1, "https://example.com/x", new MessageMediaWebPage { webpage = new WebPageEmpty() })], new() { RemoveLinks = true }));

    [Fact]
    public void Filter_words_and_dates()
    {
        var f = new Filter(MsgTypes.Full(), new(2024, 3, 1), new(2024, 3, 31), ["Скидка"], ["казино"]);
        Assert.True(f.TextOk("Большая СКИДКА сегодня"));
        Assert.False(f.TextOk("просто пост"));
        Assert.False(f.TextOk("скидка в казино"));
        Assert.True(f.TooOld(new(2024, 2, 1)));
        Assert.False(f.TooOld(new(2024, 3, 15)));
        Assert.True(f.TooNew(new(2024, 4, 10)));
        Assert.True(Filter.TryDate("01.03.2024", out var d) && d == new DateOnly(2024, 3, 1));
        Assert.False(Filter.TryDate("вчера", out _));
    }

    [Fact]
    public void Types_and_media_keys()
    {
        Assert.Equal(["photo", "video", "text", "other"], new[] { Msg(1, "п", Photo(1)), Msg(1, "", Video(1)), Msg(1, "hi"), Msg(1) }.Select(MsgTypes.Of));
        Assert.Equal(["p77"], SeenMedia.Keys(Msg(1, media: Photo(77))));
        Assert.Equal(["d5", "s2000000:video/mp4"], SeenMedia.Keys(Msg(1, media: Video(5, 2_000_000))));
    }

    [Fact]
    public void Settings_roundtrip_with_protected_keys()
    {
        static string Rev(string s) => new([.. s.Reverse()]);
        var store = new SettingsStore(F("settings.json"), Rev, Rev);
        var s = new Settings
        {
            ApiId = 5, ApiHash = "secret-hash", BotToken = "1:token", DateFrom = new(2024, 3, 1), Include = ["a"], Copy = true,
            Rules = new() { Replace = [new("Вася", "")], Append = "x\ny" }, Routes = [new() { Chat = -9, Types = ["video"] }], Types = ["text"],
        };
        store.Save(s);
        Assert.DoesNotContain("secret-hash", File.ReadAllText(F("settings.json")));
        var b = store.Load();
        Assert.Equal(("secret-hash", "1:token", s.DateFrom, "x\ny"), (b.ApiHash, b.BotToken, b.DateFrom, b.Rules.Append));
        Assert.Equal(["video"], b.Routes[0].Types);
        Assert.Equal(["text"], b.Types);
        Assert.Equal("secret-hash", s.Clone().ApiHash);
        File.WriteAllText(F("settings.json"), "{");
        Assert.Throws<BrokenFileException>(store.Load);
    }

    [Fact]
    public void State_backup_and_merge()
    {
        File.WriteAllText(F("state.json"), """{"1->10": 5, "2->10": 7, "_skipped": {"1->10": {"photo": [3, 4]}}, "_failed": {"2->10": [6]}}""");
        var s = new State(F("state.json"));
        Assert.Equal((5, 2, 1), (s.LastId("1->10"), s.SkippedCount("1->10"), s.FailedCount("2->10")));
        s.Save();
        File.WriteAllText(F("state.json"), "{битый");
        Assert.Equal(7, new State(F("state.json")).LastId("2->10"));

        var mine = new State(F("mine.json"));
        mine.Last["1->10"] = 9;
        Assert.Equal(1, mine.Merge(s));   // 1->10 у нас ушла дальше
        Assert.Equal((9, 7, 1), (mine.LastId("1->10"), mine.LastId("2->10"), mine.FailedCount("2->10")));
        File.WriteAllText(F("bad.json"), "{");
        Assert.Throws<BrokenFileException>(() => new State(F("bad.json")));
    }

    [Fact]
    public void Import_from_python()
    {
        File.WriteAllText(F("config.ini"), """
            ; комментарий
            [telegram]
            api_id = 123
            api_hash = abc
            [chats]
            source = -1001
            target = -1002
            source_filter = 50%
            source_folder = 📰 Новости
            batch_chats = -1003, -1004
            [forwarding]
            batch_size = 40
            batch_pause = 20
            mark_read = yes
            types = photo, video
            mode = copy
            [copy]
            replace = Вася => Петя; реклама =>
            append_text = a\nb
            [route 1]
            target = -1009
            title = Видео
            types = video
            exclude_words = спам
            """);
        var s = PythonImport.ReadSettings(_dir);
        Assert.Equal((123, "abc", -1001L, -1002L, "50%", "📰 Новости"), (s.ApiId, s.ApiHash, s.Source, s.Target, s.SourceSearch, s.Folder));
        Assert.Equal((40, 20.0, 20.0, true, true, "a\nb"), (s.BatchSize, s.BatchPause, s.ChatPause, s.MarkRead, s.Copy, s.Rules.Append));
        Assert.Equal([-1003, -1004], s.FolderChats);
        Assert.Equal(["photo", "video"], s.Types.Order());
        Assert.Equal(2, s.Rules.Replace.Count);
        Assert.Equal((-1009, "Видео"), (s.Routes[0].Chat, s.Routes[0].Title));
        Assert.Equal(["спам"], s.Routes[0].Exclude);
    }

    [Fact]
    public void Python_progress_is_taken_once_per_change()
    {
        var py = Directory.CreateDirectory(F("py")).FullName;
        File.WriteAllText(Path.Combine(py, "state.json"), """{"1->10": 5}""");
        var cfg = new Settings { PythonFolder = py };
        var state = new State(F("state.json"));
        var (hold, running) = PythonLink.Begin(cfg, state, _ => { }, () => { });
        hold!.Dispose();
        Assert.False(running);
        Assert.Equal(5, state.LastId("1->10"));
        state.Reset("1->10");   // «Начать заново» не отменяется следующим запуском
        PythonLink.Sync(cfg, state, _ => { }, () => { });
        Assert.Equal(0, state.LastId("1->10"));
        File.WriteAllText(Path.Combine(py, "state.json"), """{"1->10": 8}""");
        File.SetLastWriteTimeUtc(Path.Combine(py, "state.json"), DateTime.UtcNow.AddMinutes(1));
        PythonLink.Sync(cfg, state, _ => { }, () => { });
        Assert.Equal(8, state.LastId("1->10"));
        File.WriteAllText(Path.Combine(py, "state.json.bak"), "");
    }

    [Fact]
    public void Folders_with_default_one()
    {
        var chat = new Channel { id = 5, title = "Канал", flags = Channel.Flags.broadcast };
        var folder = new DialogFilter { title = new() { text = "Папка" }, pinned_peers = [], include_peers = [new InputPeerChannel(5, 1)], exclude_peers = [] };
        var list = ChatList.Build([(new Dialog { peer = new PeerChannel { channel_id = 5 } }, chat), (new Dialog { peer = new PeerUser { user_id = 9 } }, null)], [null, folder]);
        Assert.Equal(["Папка"], list.Folders.Select(f => f.Title));
        Assert.Single(list.InFolder("Папка"));
    }

    [Fact]
    public async Task All_dialogs_survive_deleted_messages_and_unknown_chats()
    {
        static Messages_DialogsSlice Page(params (int Id, int Kind)[] rows) => new()   // Kind: 0 обычный, 1 сообщение удалено, 2 нет сведений о чате
        {
            count = 100, users = [], chats = rows.Where(r => r.Kind != 2).ToDictionary(r => (long)r.Id, r => (ChatBase)new Channel { id = r.Id, title = $"{r.Id}", access_hash = 1 }),
            dialogs = [.. rows.Select(r => new Dialog { peer = new PeerChannel { channel_id = r.Id }, top_message = r.Id })],
            messages = [.. rows.Select(r => r.Kind == 1 ? (MessageBase)new MessageEmpty { id = r.Id } : new Message { id = r.Id, peer_id = new PeerChannel { channel_id = r.Id }, date = Make.T0.AddDays(-r.Id) })],
        };
        var asked = new List<int>();
        var all = await TelegramConnection.AllDialogs((_, id, _) =>
        {
            asked.Add(id);
            return Task.FromResult<Messages_DialogsBase>(asked.Count switch { 1 => Page((1, 0), (2, 0), (3, 1), (4, 2)), 2 => Page((3, 1), (4, 2), (5, 0)), _ => Page() });
        });
        Assert.Equal([0, 2, 5], asked);
        Assert.Equal(5, all.dialogs.Length);
    }

    [Fact]
    public async Task Update_is_checked_and_downloaded()
    {
        var port = 20000 + Random.Shared.Next(20000);
        using var http = new System.Net.HttpListener { Prefixes = { $"http://127.0.0.1:{port}/" } };
        http.Start();
        byte[] exe = [1, 2, 3];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(exe));
        var json = "";
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                var c = await http.GetContextAsync();
                await c.Response.OutputStream.WriteAsync(c.Request.RawUrl == "/update.json" ? System.Text.Encoding.UTF8.GetBytes(json) : exe);
                c.Response.Close();
            }
        });
        var u = new Updater($"http://127.0.0.1:{port}/", new(1, 0, 9));
        json = $$"""{"version":"1.0.10","file":"a.exe","sha256":"{{sha}}"}""";
        var found = await u.Check();
        await u.Download(found!, F("new.exe"));
        Assert.Equal(exe, File.ReadAllBytes(F("new.exe")));
        await Assert.ThrowsAsync<InvalidDataException>(() => u.Download(found! with { Sha256 = "00" }, F("bad.exe")));
        Assert.False(File.Exists(F("bad.exe")));
        json = json.Replace("1.0.10", "1.0.9");
        Assert.Null(await u.Check());
        json = """{"version":"2.0","file":"../a.exe","sha256":""}""";
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(u.Check);

        File.WriteAllText(F("app.exe"), "старая");
        Updater.Replace(F("new.exe"), F("app.exe"), F("old.exe"));
        Assert.Equal(exe, File.ReadAllBytes(F("app.exe")));
        Assert.Equal("старая", File.ReadAllText(F("old.exe")));
    }

    [Fact]
    public void Folder_rules()
    {
        Channel Ch(long id, bool broadcast) => new() { id = id, access_hash = 1, title = $"c{id}", flags = broadcast ? Channel.Flags.broadcast : Channel.Flags.megagroup };
        (Dialog, IPeerInfo?) D(IPeerInfo i, int unread = 1) => (new Dialog { unread_count = unread }, i);
        var dialogs = new[] { D(Ch(1, true)), D(Ch(2, true), 0), D(Ch(3, false)), D(new User { id = 4, first_name = "Бот", flags = User.Flags.bot }), D(new User { id = 5, first_name = "Человек" }) };
        var f = new DialogFilter
        {
            title = new() { text = "Каналы" }, flags = DialogFilter.Flags.broadcasts | DialogFilter.Flags.exclude_read,
            pinned_peers = [new InputPeerChannel(3, 1)], include_peers = [], exclude_peers = [],
        };
        var l = ChatList.Build(dialogs, [f]);
        Assert.Equal(4, l.Chats.Count);   // личные чаты с людьми не показываем
        Assert.Equal([-1000000000003, -1000000000001], l.Folders[0].Chats);
        l.Save(F("chats.json"));
        Assert.Equal("Каналы", ChatList.Load(F("chats.json"))!.Folders[0].Title);
        Assert.Equal([l.Chats[2], l.Chats[0]], ChatList.Order(l.Chats, [-1000000000003, 99, -1000000000001]));
    }

    [Fact]
    public void Posting_rights()
    {
        Chat Of(Channel.Flags f, ChatAdminRights? a = null, ChatBannedRights? d = null) => Chat.From(new Channel { id = 1, title = "t", flags = f, admin_rights = a, default_banned_rights = d })!;
        Assert.Null(Of(Channel.Flags.creator | Channel.Flags.broadcast).NoPost);
        Assert.NotNull(Of(Channel.Flags.broadcast).NoPost);
        Assert.Null(Of(Channel.Flags.broadcast, new() { flags = ChatAdminRights.Flags.post_messages }).NoPost);
        Assert.Null(Of(Channel.Flags.megagroup).NoPost);
        Assert.NotNull(Of(Channel.Flags.megagroup, d: new() { flags = ChatBannedRights.Flags.send_messages }).NoPost);
        Assert.NotNull(Of(Channel.Flags.megagroup | Channel.Flags.left).NoPost);
        Assert.True(Of(Channel.Flags.noforwards).Protected);
    }

    [Theory]
    [InlineData("@some_name", "some_name"), InlineData("https://t.me/some_name/123", "some_name"), InlineData("t.me/s/some_name", "some_name"), InlineData("https://t.me/+AbCd", null), InlineData("привет", null)]
    public void Links(string link, string? name) => Assert.Equal(name, Engine.LinkName(link));

    [Fact]
    public void Second_copy_is_noticed()
    {
        using var first = FolderLock.TryTake(_dir);
        Assert.NotNull(first);
        if (OperatingSystem.IsWindows()) Assert.Null(FolderLock.TryTake(_dir));   // в Linux свой процесс блокировку не видит
    }
}
