using Forwarder.Core;
using TL;
using static Forwarder.Tests.Make;
using Chat = Forwarder.Core.Chat;

namespace Forwarder.Tests;

public class ForwardTests : EngineTest
{
    [Fact]
    public async Task Order_and_albums_are_kept()
    {
        History(Src, [.. Enumerable.Range(1, 8).Select(i => Msg(i, $"t{i}")), .. Album(9, 4, 1), Msg(13, "x")]);
        var r = await Run();
        Assert.Equal("1,2,3,4,5,6,7,8 | 9,10,11,12,13", Show(Tg.Forwarded()));
        Assert.Equal((13, 13), (r.Sent, Last()));
        Tg.Sends.Clear();
        Assert.Equal(0, (await Run()).Sent);
        Assert.Empty(Tg.Sends);
    }

    [Fact]
    public async Task Long_history_is_read_page_by_page_without_gaps()
    {
        // дырки от удалённых сообщений и альбом на границе страниц
        History(Src, Enumerable.Range(1, 1037).Where(i => i % 7 != 0).Select(i => Msg(i, "x", i is > 98 and < 107 ? Photo(i) : null, i is > 98 and < 107 ? 5 : 0)));
        Cfg.BatchSize = 100;
        var r = await Run();
        Assert.Equal(Tg.Histories[1].Select(m => m.ID), Tg.Forwarded().SelectMany(i => i));
        Assert.Equal(Tg.Histories[1].Count, r.Sent);
        Assert.Contains(Tg.Forwarded(), b => new[] { 99, 100, 101, 102, 103, 104, 106 }.All(b.Contains));
    }

    [Fact]
    public async Task Service_messages_and_limit()
    {
        History(Src, [Msg(1, "a"), Service(2), .. Album(3, 3, 2), Msg(6, "b")]);
        await Run(limit: 2);   // альбом из 3 не влезает в лимит
        Assert.Equal("1", Show(Tg.Forwarded()));
        Assert.Equal(1, Last());
        await Run();
        Assert.Equal("1 | 3,4,5,6", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Filters_by_date_words_and_type()
    {
        DateTime D(int day) => new(2024, 3, day, 12, 0, 0, DateTimeKind.Utc);
        History(Src, Msg(1, "скидка старая", date: D(1)), Msg(2, "Скидка", date: D(10)), Msg(3, "просто", date: D(11)),
            Msg(4, "скидка фото", Photo(5), date: D(12)), Msg(5, "скидка поздно", date: D(25)));
        (Cfg.DateFrom, Cfg.DateTo, Cfg.Include, Cfg.Types) = (new(2024, 3, 5), new(2024, 3, 20), ["скидка"], ["text"]);
        var e = New();
        await Run(e);
        Assert.Equal("2", Show(Tg.Forwarded()));
        Assert.Equal([4], e.State.Resendable("1->10")["photo"]);
        Assert.Equal(4, Last());
    }

    [Fact]
    public async Task Dry_run_sends_and_saves_nothing()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        Assert.Equal(2, (await Run(dry: true)).Sent);
        Assert.Empty(Tg.Sends);
        Assert.Equal(0, Last());
    }

    [Fact]
    public async Task Plain_copy_drops_author()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        Cfg.Copy = true;
        await Run();
        Assert.True(Assert.Single(Tg.Sends).DropAuthor);
    }

    [Fact]
    public async Task Copy_with_edits()
    {
        History(Src, [Msg(1, "без ссылок"), Msg(2, "тут https://x.y ссылка", entities: [new MessageEntityUrl { offset = 4, length = 11 }]),
            Msg(3, "фото http://a.b", Photo(9)), .. Album(4, 2, 3, "альбом t.me/chan")]);
        (Cfg.Copy, Cfg.Rules) = (true, new() { RemoveLinks = true });
        var r = await Run();
        Assert.Equal(["forward", "text", "media", "album"], Tg.Sends.Select(s => s.Kind));
        Assert.Equal(["тут ссылка"], Tg.Sends[1].Texts);
        Assert.Empty(Tg.Sends[1].Entities!);
        Assert.Equal(["фото"], Tg.Sends[2].Texts);
        Assert.Equal(["альбом", ""], Tg.Sends[3].Texts);
        Assert.Equal((5, 5), (r.Sent, Last()));
    }

    [Fact]
    public async Task Stale_file_reference_is_read_again()
    {
        History(Src, Msg(1, "http://a.b фото", Photo(9)));
        (Cfg.Copy, Cfg.Rules) = (true, new() { RemoveLinks = true });
        Tg.BeforeSend = (n, _) => { if (n == 1) throw FakeTelegram.Error("FILE_REFERENCE_EXPIRED"); };
        Assert.Equal(1, (await Run()).Sent);
        Assert.Equal(2, Tg.Attempts);
    }

    [Fact]
    public async Task Text_removed_skips_plain_text()
    {
        History(Src, Msg(1, "текст"), Msg(2, "подпись", Photo(1)));
        (Cfg.Copy, Cfg.Rules) = (true, new() { RemoveText = true });
        await Run();
        Assert.Equal("", Assert.Single(Assert.Single(Tg.Sends).Texts));
    }

    [Fact]
    public async Task Duplicates_across_sources()
    {
        History(Src, Msg(1, "", Photo(7)), Msg(2, "", Video(8)));
        History(Src2, Msg(1, "", Photo(7)), Msg(2, "новое", Photo(9)), Msg(3, "", Photo(9)));
        Cfg.SkipDuplicates = true;
        await Run();
        await Run(src: Src2);   // новый Engine: список читается из файла
        Assert.Equal("1,2 | 2", Show(Tg.Forwarded()));
        Assert.Equal(3, Last(Src2));
    }

    [Fact]
    public async Task Failed_batch_goes_post_by_post_and_can_be_resent()
    {
        History(Src, [Msg(1, "a"), .. Album(2, 3, 4), Msg(5, "b")]);
        Tg.FailIds = [5];
        var e = New();
        var r = await Run(e);
        Assert.Equal("1 | 2,3,4", Show(Tg.Forwarded()));
        Assert.Equal((4, 1, 5), (r.Sent, r.Failed, Last()));
        Assert.Equal([5], e.State.Resendable("1->10")[State.FailedKind]);
        Tg.FailIds = [];
        Tg.Sends.Clear();
        await e.Resend(Src, Dst, [State.FailedKind], None);
        Assert.Equal("5", Show(Tg.Forwarded()));
        Assert.Equal(0, new State(Path.Combine(Dir, "state.json")).FailedCount("1->10"));
    }

    [Fact]
    public async Task Resend_skipped_types_keeps_albums_and_forgets_deleted()
    {
        History(Src, [Msg(1, "текст"), .. Album(2, 3, 4), Msg(5, "", Photo(77))]);
        Cfg.Types = ["text"];
        var e = New();
        await Run(e);
        Tg.Histories[1].RemoveAll(m => m.ID == 5);
        Tg.Sends.Clear();
        await e.Resend(Src, Dst, ["photo"], None);
        Assert.Equal("2,3,4", Show(Tg.Forwarded()));
        Assert.Empty(e.State.Resendable("1->10"));
    }

    [Fact]
    public async Task Five_failures_in_a_row_stop()
    {
        History(Src, Enumerable.Range(1, 9).Select(i => Msg(i, "x")));
        Tg.FailIds = [.. Enumerable.Range(3, 7)];
        var r = await Run();
        Assert.NotNull(r.Stopped);
        Assert.Equal(2, Last());
    }

    [Fact]
    public async Task Fatal_error_stops_and_keeps_progress()
    {
        History(Src, Enumerable.Range(1, 15).Select(i => Msg(i, "x")));
        Tg.BeforeSend = (n, _) => { if (n == 2) throw FakeTelegram.Error("CHAT_WRITE_FORBIDDEN", 403); };
        var r = await Run();
        Assert.Contains("запрещено писать", r.Stopped);
        Assert.False(r.Account);
        Assert.Equal(10, Last());
        Tg.BeforeSend = (_, _) => throw FakeTelegram.Error("PEER_FLOOD");
        Assert.True((await Run()).Account);
    }

    [Fact]
    public async Task Lost_answer_does_not_duplicate()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        Tg.AfterSend = n => { if (n == 1) throw new IOException("обрыв"); };   // дошло, но ответа нет
        Tg.ReconnectFails = 3;
        var r = await Run();
        Assert.Equal("1,2", Show(Tg.Forwarded()));
        Assert.Equal((2, 4), (Tg.Attempts, Tg.Reconnects));
        Assert.Equal((2, 2), (r.Sent, Last()));
        Assert.Contains("Связь восстановлена", Out.All);
    }

    [Fact]
    public async Task Flood_and_server_trouble_are_waited_out()
    {
        History(Src, Msg(1, "a"));
        Tg.BeforeSend = (n, _) =>
        {
            if (n == 1) throw FakeTelegram.Error("FLOOD_WAIT_X", 420, 40);
            if (n == 2) throw FakeTelegram.Error("SLOWMODE_WAIT_X", 420, 10);
            if (n is 3 or 4) throw FakeTelegram.Error("WORKER_BUSY_TOO_LONG_RETRY", 500);
        };
        Assert.Equal(1, (await Run()).Sent);
        Assert.Equal([45, 15, 30, 60], Pauses);
        Assert.Single(Tg.Sends);
    }

    [Fact]
    public async Task Network_loss_while_reading()
    {
        History(Src, Enumerable.Range(1, 250).Select(i => Msg(i, "x")));
        Tg.OnHistory = n => { if (n == 3) throw new WTelegram.WTException("Could not read payload length : Connection shut down"); };
        await Run();
        Assert.Equal(Enumerable.Range(1, 250), Tg.Forwarded().SelectMany(i => i));
    }

    [Fact]
    public async Task Stop_during_send_keeps_what_was_sent()
    {
        History(Src, Enumerable.Range(1, 30).Select(i => Msg(i, "x")));
        using var stop = new CancellationTokenSource();
        Tg.AfterSend = n => { if (n == 2) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Assert.Equal(20, Last());
        Tg.AfterSend = null;
        await Run();
        Assert.Equal(Enumerable.Range(1, 30), Tg.Forwarded().SelectMany(i => i));
    }

    [Fact]
    public async Task Live_holds_fresh_album()
    {
        var now = DateTime.UtcNow;
        History(Src, Msg(1, "a", date: now.AddMinutes(-5)), Msg(2, "", Photo(1), 9, now));
        await Run(live: true, quiet: true);
        Assert.Equal("1", Show(Tg.Forwarded()));
        Assert.Equal(1, Last());
        Tg.Histories[1].Add(Msg(3, "", Photo(2), 9, now));
        await Run();
        Assert.Equal("1 | 2,3", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Messages_that_arrive_during_run_wait_for_next()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        Tg.OnHistory = n => { if (n == 2) Tg.Histories[1].Add(Msg(3, "новое")); };
        await Run();
        Assert.Equal("1,2", Show(Tg.Forwarded()));
        Assert.Equal(2, Last());
    }

    [Fact]
    public async Task Replies_point_to_copies()
    {
        Cfg.KeepReplies = true;
        History(Src, Msg(1, "вопрос"), Msg(2, "ещё"), Msg(3, "ответ", reply: 1));
        await Run();
        Assert.Equal("1,2 | 3", Show(Tg.Forwarded()));
        Assert.Equal(1001, Tg.Sends[1].ReplyTo);
        Tg.Histories[1].Add(Msg(4, "поздний ответ", reply: 2));
        await Run();   // новый Engine: соответствие из файла
        Assert.Equal(1002, Tg.Sends[2].ReplyTo);
    }

    [Fact]
    public async Task Protection_turned_on_mid_batch_keeps_sent_part()
    {
        History(Src, Msg(1, "a"), Msg(2, "реклама"), Msg(3, "c"));
        (Cfg.Copy, Cfg.Rules) = (true, new() { Replace = [new("реклама", "текст")] });
        Tg.BeforeSend = (_, s) => { if (s.Kind == "text") throw FakeTelegram.Error("CHAT_FORWARDS_RESTRICTED"); };
        await Assert.ThrowsAsync<ProtectedSourceException>(() => Run());
        Assert.Equal(1, Last());
    }

    [Fact]
    public async Task Mark_read()
    {
        History(Src, Msg(1, "a"), Service(2));
        Cfg.MarkRead = true;
        await Run();
        Assert.Equal([1, 2], Tg.Read);
    }

    [Fact]
    public async Task Route_gets_only_its_types()
    {
        History(Src, Msg(1, "текст"), Msg(2, "", Video(5)), Msg(3, "", Photo(6)));
        Tg.List = new() { Chats = [new(-11, "Видео", "группа", 11, null)] };
        Cfg.Routes = [new() { Chat = -11, Title = "Видео", Types = ["video"] }];
        Assert.True(await New().ForwardSource(Src, Dst, None));
        Assert.Equal("1,2,3", Show(Tg.Forwarded(Dst)));
        Assert.Equal("2", Show(Tg.Forwarded(Dst2)));
        Assert.Equal(3, Last(dst: Dst2));
    }

    [Fact]
    public async Task Group_became_supergroup()
    {
        var super = new Chat(500, ChatKind.Supergroup, "Получатель", 9);
        Tg.Known[10] = Dst with { MovedTo = new InputPeerChannel(500, 9) };
        Tg.Known[500] = super;
        History(Src, Msg(1, "a"), Msg(2, "b"));
        var e = New();
        e.State.Last["1->10"] = 1;
        Cfg.Target = Dst.Id;
        await e.ForwardSource(Src, Dst, None);
        Assert.Equal("2", Show(Tg.Forwarded(super)));
        Assert.Equal(super.Id, Cfg.Target);
    }
}

public class BatchTests : EngineTest
{
    private static readonly List<SavedChat> Queue = [new(-1, "A", "группа", 1, null), new(-2, "B", "группа", 2, null)];

    [Fact]
    public async Task Chats_in_order_with_own_pause()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        History(Src2, Msg(1, "c"));
        Cfg.ChatPause = 77;
        var r = await New().Batch("Папка", Queue, Dst, None);
        Assert.Equal((3, null), (r.Sent, r.Stopped));
        Assert.Contains(77, Pauses);
        Assert.Equal((2, 1), (Last(), Last(Src2)));
    }

    [Fact]
    public async Task Quiet_pass_opens_only_chats_with_news()
    {
        History(Src, Msg(1, "a"));
        History(Src2, Msg(1, "b"));
        var e = New();
        await e.Batch("Папка", Queue, Dst, None);
        Tg.Histories[2].Add(Msg(2, "новое"));
        Tg.Opens = 0;
        Assert.Equal(1, (await e.Batch("Папка", Queue, Dst, None, quiet: true, live: true)).Sent);
        Assert.Equal(1, Tg.Opens);
    }

    [Fact]
    public async Task Bad_source_is_skipped_but_bad_target_stops()
    {
        History(Src, Msg(1, "a"));
        History(Src2, Msg(1, "b"));
        Tg.Known[1] = Src with { Protected = true };
        var r = await New().Batch("Папка", Queue, Dst, None);
        Assert.Equal(1, r.Sent);
        Tg.Known[10] = Dst with { NoPost = "вам запрещено" };
        Assert.Equal("вам запрещено", (await New().Batch("Папка", Queue, Dst, None)).Stopped);
    }

    [Fact]
    public async Task Pause_between_chats_counts_down()
    {
        History(Src, Msg(1, "a"));
        History(Src2, Msg(1, "b"));
        Cfg.ChatPause = 3;
        await new Engine(Tg, Cfg, Dir, Out, _ => { }, () => { }).Batch("Папка", Queue, Dst, None);
        Assert.Equal(["Пауза между чатами: 3 с", "Пауза между чатами: 2 с", "Пауза между чатами: 1 с"], Out.Statuses);
    }

    [Fact]
    public async Task Live_sends_new_until_stopped()
    {
        History(Src, Msg(1, "a"));
        using var stop = new CancellationTokenSource();
        var passes = 0;
        Engine e = null!;
        Tg.BeforeSend = (_, _) => Assert.False(e.Resting);
        e = new Engine(Tg, Cfg, Dir, Out, _ => { }, () => { })
        {
            Delay = (t, ct) =>
            {
                if (t.TotalSeconds == 60) Assert.True(e.Resting && e.BetweenChecks);
                if (t.TotalSeconds == 60 && ++passes == 1) Tg.Histories[1].Add(Msg(2, "новое"));
                if (passes == 3) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.Live(Dst, stop.Token, Src));
        Assert.False(e.Resting);
        Assert.Equal("1 | 2", Show(Tg.Forwarded()));
    }
}
