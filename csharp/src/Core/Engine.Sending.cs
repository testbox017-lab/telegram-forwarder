using TL;

namespace Forwarder.Core;

/// <summary>Пост: одно сообщение или целый альбом. Альбом всегда уходит одним запросом и поэтому остаётся альбомом.</summary>
/// <param name="Edited">новый текст каждого сообщения при копировании с правкой; null — отправить как есть</param>
/// <param name="ReplyTo">id в источнике, ответом на которое был пост</param>
public sealed record Post(Message[] Msgs, (string Text, MessageEntity[] Entities)[]? Edited = null, List<string>? Keys = null, int? ReplyTo = null)
{
    public int[] Ids { get; } = [.. Msgs.Select(m => m.id)];
    public int LastId => Ids[^1];
}

/// <summary>Итог порции. LastOk — последний ушедший id; Stop — почему дальше нельзя (null — порция пройдена вся).</summary>
public sealed class SendResult
{
    public int? LastOk;
    public readonly List<int> Failed = [];
    public Exception? Stop;
}

public sealed partial class Engine
{
    private const int MaxFailsInRow = 5;

    private static long[] NewRandomIds(int n) => [.. Enumerable.Range(0, n).Select(_ => WTelegram.Helpers.RandomLong())];

    /// <summary>Из ответа Telegram: id в источнике → id нового сообщения в получателе.</summary>
    private static void AddNewIds(UpdatesBase? answer, long[] randomIds, int[] ids, Dictionary<int, int> map)
    {
        foreach (var u in answer?.UpdateList.OfType<UpdateMessageID>() ?? [])
            if (Array.IndexOf(randomIds, u.random_id) is >= 0 and var i) map[ids[i]] = u.id;
    }

    /// <summary>Пересылка списка id одним запросом. dropAuthor — без пометки «Переслано из…».</summary>
    private async Task ForwardIds(Chat src, Chat dst, int[] ids, bool dropAuthor, int? replyTo, Dictionary<int, int> map, CancellationToken ct)
    {
        var rids = NewRandomIds(ids.Length);
        var answer = await Send(() => _tg.Forward(src.Peer, ids, rids, dst.Peer, dropAuthor, replyTo), $"#{ids[0]}..#{ids[^1]}", ct);
        AddNewIds(answer, rids, ids, map);
    }

    /// <summary>Тот же файл для новой отправки (без скачивания). null — такое заново не отправить (игры, кубики, истории…).</summary>
    private static InputMedia? Reusable(MessageMedia media) => media switch
    {
        MessageMediaPhoto { photo: Photo, ttl_seconds: 0 } or MessageMediaDocument { document: Document, ttl_seconds: 0 }
            or MessageMediaGeo or MessageMediaVenue or MessageMediaContact => media.ToInputMedia(),
        _ => null,
    };

    public static bool HasMedia(Message m) => m.media is not (null or MessageMediaWebPage or MessageMediaUnsupported);

    /// <summary>Отправляет пост заново (копия) с изменённым текстом.</summary>
    private async Task CopyPost(Chat src, Chat dst, Post post, int? replyTo, Dictionary<int, int> map, CancellationToken ct, bool retry = true)
    {
        var medias = post.Msgs.Select(m => HasMedia(m) ? Reusable(m.media) : null).ToArray();
        var asIs = post.Msgs.Where((m, i) => medias[i] == null && (HasMedia(m) || post.Msgs.Length > 1)).Any();
        if (asIs)
        {
            _log($"#{post.Ids[0]}: этот тип нельзя отправить заново, копирую без правки текста");
            await ForwardIds(src, dst, post.Ids, true, replyTo, map, ct);
            return;
        }
        var rids = NewRandomIds(post.Msgs.Length);
        // Упоминание человека без @имени обратно не принимается: оставляем просто текст
        var texts = post.Edited!.Select(e => (e.Text, Entities: e.Entities.Where(x => x is not MessageEntityMentionName).ToArray())).ToArray();
        var invert = post.Msgs[0].flags.HasFlag(Message.Flags.invert_media);
        try
        {
            var answer = await Send(() =>
                post.Msgs.Length > 1 ? _tg.SendAlbum(dst.Peer, [.. medias.Select((m, i) => new InputSingleMedia
                    {
                        media = m, message = texts[i].Text, random_id = rids[i], entities = texts[i].Entities,
                        flags = texts[i].Entities.Length > 0 ? InputSingleMedia.Flags.has_entities : 0,
                    })], replyTo)
                : medias[0] is { } media ? _tg.SendMedia(dst.Peer, media, texts[0].Text, texts[0].Entities, rids[0], replyTo, invert)
                : _tg.SendText(dst.Peer, texts[0].Text, texts[0].Entities, rids[0], replyTo, invert), $"#{post.Ids[0]}", ct);
            AddNewIds(answer, rids, post.Ids, map);
        }
        catch (RpcException e) when (retry && Errors.IsStaleFile(e))
        {
            // Ссылка на файл устарела (сообщение прочитано давно): перечитываем и повторяем
            var fresh = (await Call(() => _tg.ById(src.Peer, post.Ids), ct)).OfType<Message>().OrderBy(m => m.id).ToArray();
            if (fresh.Length != post.Msgs.Length) throw;
            await CopyPost(src, dst, post with { Msgs = fresh }, replyTo, map, ct, retry: false);
        }
    }

    /// <summary>Посты без правки и без ответа — одним запросом, остальные — по одному.</summary>
    private static List<List<Post>> Groups(List<Post> posts)
    {
        static bool Plain(Post p) => p.Edited == null && p.ReplyTo == null;
        var o = new List<List<Post>>();
        foreach (var p in posts)
            if (Plain(p) && o.Count > 0 && Plain(o[^1][0])) o[^1].Add(p);
            else o.Add([p]);
        return o;
    }

    /// <summary>Отправляет порцию по порядку. Не прошла целиком — по одному посту, чтобы пропустить только проблемные.</summary>
    private async Task<SendResult> SendPosts(string key, Chat src, Chat dst, List<Post> posts, Dictionary<int, int> map, CancellationToken ct)
    {
        var res = new SendResult();
        var inRow = 0;

        async Task Once(List<Post> group)
        {
            int? reply = group[0].ReplyTo is { } r ? map.TryGetValue(r, out var d) ? d : Replies.Find(key, r) : null;
            if (group is [{ Edited: not null } one]) await CopyPost(src, dst, one, reply, map, ct);
            else await ForwardIds(src, dst, [.. group.SelectMany(p => p.Ids)], Cfg.Copy, reply, map, ct);
            (inRow, res.LastOk) = (0, group[^1].LastId);
        }

        // true — можно продолжать со следующего поста
        bool Fail(Post p, RpcException e)
        {
            res.Failed.AddRange(p.Ids);
            Say($"Не удалось отправить #{p.Ids[0]}: {Errors.Text(e)} (можно дослать позже).");
            if (++inRow < MaxFailsInRow) return true;
            res.Stop = new StopForwardingException($"{MaxFailsInRow} постов подряд не отправляются ({Errors.Text(e)})", false);
            return false;
        }

        try
        {
            var groups = Groups(posts);
            for (var i = 0; i < groups.Count; i++)
            {
                if (i > 0) await Wait(1, ct);   // между отдельными запросами внутри порции
                var g = groups[i];
                try { await Once(g); continue; }
                catch (RpcException e) when (Errors.AsStop(e) == null && !Errors.IsProtected(e))
                {
                    if (g.Count == 1) { if (Fail(g[0], e)) continue; return res; }
                    _log($"Порция #{g[0].Ids[0]}..#{g[^1].LastId} не прошла ({e.Message}), отправляю по одному посту");
                }
                foreach (var p in g)
                {
                    try { await Once([p]); }
                    catch (RpcException e) when (Errors.AsStop(e) == null && !Errors.IsProtected(e)) { if (!Fail(p, e)) return res; }
                    await Wait(1, ct);
                }
            }
        }
        catch (RpcException e) { res.Stop = Errors.IsProtected(e) ? new ProtectedSourceException() : Errors.AsStop(e)!; }
        // «Стоп» посреди порции или сбой: запоминаем, что успело уйти, а потом отдаём исключение дальше
        catch (Exception e) { res.Stop = e; }
        return res;
    }
}
