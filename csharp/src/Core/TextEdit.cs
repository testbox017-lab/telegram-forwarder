using System.Text;
using System.Text.RegularExpressions;
using TL;

namespace Forwarder.Core;

/// <summary>Правка текста при копировании.</summary>
public sealed class TextRules
{
    public bool RemoveText { get; set; }
    public bool RemoveLinks { get; set; }
    public bool RemoveMentions { get; set; }
    public List<ReplaceRule> Replace { get; set; } = [];
    public string Append { get; set; } = "";

    public bool Active() => RemoveText || RemoveLinks || RemoveMentions || Replace.Count > 0 || Append != "";
}

public sealed record ReplaceRule(string Old, string New)
{
    /// <summary>«старое => новое; ещё =>» (или по одной замене в строке).</summary>
    public static List<ReplaceRule> Parse(string? value) =>
        [.. (value ?? "").Split([';', '\n']).Select(p => p.Split("=>", 2)).Where(p => p.Length == 2 && p[0].Trim() != "")
            .Select(p => new ReplaceRule(p[0].Trim(), p[1].Trim()))];
}

/// <summary>Telegram хранит оформление (жирный, ссылки) отдельно от текста: «с позиции N, длиной L» в единицах UTF-16,
/// как и строки C#. Поэтому текст правим вместе с этими отрезками: сдвинувшееся сдвигаем, удалённое убираем.</summary>
public static partial class TextEdit
{
    public const int CaptionMax = 1024;   // предел подписи к медиа (без Telegram Premium)
    public const int TextMax = 4096;
    private const string TrailingPunct = ".,;:!?)]}»";

    [GeneratedRegex(@"(?:https?://|www\.|(?<![\w.@])(?:t|telegram)\.me/)[^\s<>«»""']+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();
    [GeneratedRegex(@"(?<![\w@])@[A-Za-z][A-Za-z0-9_]{3,}")]
    private static partial Regex Mention();
    [GeneratedRegex(@"[ \t]{2,}")] private static partial Regex Spaces();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex EmptyLines();
    [GeneratedRegex(@"[ \t]+(?=\n)")] private static partial Regex LineEnd();

    private readonly record struct Edit(int Start, int End, string Text);

    /// <param name="last">последний (или единственный) кусок поста: подпись добавляется только к нему</param>
    public static (string Text, MessageEntity[] Entities, bool Changed) Transform(string? text, MessageEntity[]? entities, TextRules rules, bool last = true)
    {
        text ??= "";
        entities ??= [];
        if (!rules.Active()) return (text, entities, false);
        var (s, ents) = (text, entities.ToList());
        if (rules.RemoveText) (s, ents) = ("", []);
        else
        {
            var edits = new List<Edit>();
            if (rules.RemoveLinks)
            {
                foreach (Match m in Url().Matches(s))
                {
                    var end = m.Index + m.Length;
                    while (end > m.Index && TrailingPunct.Contains(s[end - 1])) end--;
                    edits.Add(new(m.Index, end, ""));
                }
                // Ссылки, которые нашёл сам Telegram, в том числе без http: site.ru/page
                edits.AddRange(ents.OfType<MessageEntityUrl>().Select(e => new Edit(e.offset, e.offset + e.length, "")));
                // Скрытая ссылка в слове: слово оставляем, ссылку убираем
                ents.RemoveAll(e => e is MessageEntityTextUrl or MessageEntityUrl);
            }
            if (rules.RemoveMentions)
            {
                edits.AddRange(Mention().Matches(s).Select(m => new Edit(m.Index, m.Index + m.Length, "")));
                ents.RemoveAll(e => e is MessageEntityMention or MessageEntityMentionName);
            }
            if (edits.Count > 0) (s, ents) = Apply(s, ents, edits);
            foreach (var r in rules.Replace)
            {
                var found = Regex.Matches(s, Regex.Escape(r.Old), RegexOptions.IgnoreCase).Select(m => new Edit(m.Index, m.Index + m.Length, r.New)).ToList();
                if (found.Count > 0) (s, ents) = Apply(s, ents, found);
            }
            if (edits.Count > 0 || rules.Replace.Count > 0) (s, ents) = Tidy(s, ents);
        }
        if (rules.Append != "" && last) s = s == "" ? rules.Append : s + "\n\n" + rules.Append;
        var changed = s != text || !Shape(ents).SequenceEqual(Shape(entities));
        return (s, [.. ents], changed);
    }

    private static IEnumerable<(Type, int, int)> Shape(IEnumerable<MessageEntity> ents) => ents.Select(e => (e.GetType(), e.offset, e.length));

    private static (string, List<MessageEntity>) Apply(string text, List<MessageEntity> entities, List<Edit> edits)
    {
        var merged = new List<Edit>();
        foreach (var e in edits.OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (merged.Count > 0 && e.Start < merged[^1].End)
            {
                var p = merged[^1];
                if (e.Text == "" && p.Text == "") merged[^1] = p with { End = Math.Max(p.End, e.End) };   // два удаления внахлёст
                continue;
            }
            merged.Add(e);
        }

        int NewPos(int p, bool isEnd)
        {
            var shift = 0;
            foreach (var e in merged)
            {
                if (e.End <= p) shift += e.Text.Length - (e.End - e.Start);
                else if (e.Start < p) return e.Start + shift + (isEnd ? 0 : e.Text.Length);   // позиция внутри заменённого куска
                else break;
            }
            return p + shift;
        }

        var sb = new StringBuilder();
        var pos = 0;
        foreach (var e in merged)
        {
            sb.Append(text, pos, e.Start - pos).Append(e.Text);
            pos = e.End;
        }
        sb.Append(text, pos, text.Length - pos);

        var moved = new List<MessageEntity>();
        foreach (var ent in entities)
        {
            int start = NewPos(ent.offset, false), end = NewPos(ent.offset + ent.length, true);
            if (end > start) moved.Add(Moved(ent, start, end - start));
        }
        return (sb.ToString(), moved);
    }

    private static readonly System.Reflection.MethodInfo Clone =
        typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    /// <summary>Копия отрезка на новом месте: исходное сообщение не портим, оно ещё может понадобиться другому получателю.</summary>
    private static MessageEntity Moved(MessageEntity e, int offset, int length)
    {
        var c = (MessageEntity)Clone.Invoke(e, null)!;
        (c.offset, c.length) = (offset, length);
        return c;
    }

    /// <summary>Лишние пробелы и пустые строки, оставшиеся после удаления.</summary>
    private static (string, List<MessageEntity>) Tidy(string text, List<MessageEntity> ents)
    {
        var edits = Spaces().Matches(text).Select(m => new Edit(m.Index + 1, m.Index + m.Length, ""))
            .Concat(EmptyLines().Matches(text).Select(m => new Edit(m.Index + 2, m.Index + m.Length, "")))
            .Concat(LineEnd().Matches(text).Select(m => new Edit(m.Index, m.Index + m.Length, ""))).ToList();
        (text, ents) = Apply(text, ents, edits);
        var lead = text.Length - text.TrimStart().Length;
        if (lead > 0) (text, ents) = Apply(text, ents, [new(0, lead, "")]);
        var keep = text.TrimEnd().Length;
        if (keep < text.Length) (text, ents) = Apply(text, ents, [new(keep, text.Length, "")]);
        ents.RemoveAll(e => e.offset + e.length > text.Length);
        return (text, ents);
    }
}
