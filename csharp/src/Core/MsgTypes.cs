using TL;

namespace Forwarder.Core;

/// <summary>Типы сообщений (текст, фото, видео…). Коды те же, что в версии на Python: они лежат в state.json.</summary>
public static class MsgTypes
{
    public static readonly (string Code, string Name)[] All =
    [
        ("text", "текст"), ("photo", "фото"), ("video", "видео"), ("gif", "GIF"), ("voice", "голосовое"),
        ("video_note", "кружок (видеосообщение)"), ("audio", "аудио/музыка"), ("document", "файл"), ("sticker", "стикер"),
        ("poll", "опрос"), ("location", "геопозиция"), ("contact", "контакт"), ("other", "другое"),
    ];

    public static HashSet<string> Full() => [.. All.Select(t => t.Code)];
    public static string Name(string code) => All.FirstOrDefault(t => t.Code == code).Name ?? code;

    public static string Of(Message m)
    {
        switch (m.media)
        {
            case MessageMediaPhoto { photo: Photo }: return "photo";
            case MessageMediaDocument { document: Document d }: return OfDocument(d);
            case MessageMediaPoll: return "poll";
            case MessageMediaGeo or MessageMediaGeoLive or MessageMediaVenue: return "location";
            case MessageMediaContact: return "contact";
        }
        return string.IsNullOrEmpty(m.message) ? "other" : "text";   // в том числе текст с превью ссылки
    }

    private static string OfDocument(Document d)
    {
        var a = d.attributes ?? [];
        if (a.Any(x => x is DocumentAttributeSticker)) return "sticker";
        if (a.Any(x => x is DocumentAttributeAnimated)) return "gif";
        if (a.OfType<DocumentAttributeVideo>().FirstOrDefault() is { } v)
            return v.flags.HasFlag(DocumentAttributeVideo.Flags.round_message) ? "video_note" : "video";
        if (a.OfType<DocumentAttributeAudio>().FirstOrDefault() is { } s)
            return s.flags.HasFlag(DocumentAttributeAudio.Flags.voice) ? "voice" : "audio";
        return "document";
    }

    public static string Label(ICollection<string> types)
    {
        var skipped = All.Where(t => !types.Contains(t.Code)).Select(t => t.Name).ToList();
        if (skipped.Count == 0) return "все";
        if (skipped.Count < All.Length / 2.0) return "все, кроме: " + string.Join(", ", skipped);
        var some = string.Join(", ", All.Where(t => types.Contains(t.Code)).Select(t => t.Name));
        return some == "" ? "ничего" : some;
    }

    public static string Counts(IEnumerable<KeyValuePair<string, int>> counts) =>
        string.Join(", ", counts.Where(c => c.Value > 0).OrderByDescending(c => c.Value).Select(c => $"{Name(c.Key)} {c.Value}"));
}
