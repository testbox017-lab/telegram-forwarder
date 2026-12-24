using TL;

namespace Forwarder.Core;

/// <summary>Пересылку нужно остановить: дело не в отдельном сообщении, а в чате или аккаунте.</summary>
public sealed class StopForwardingException(string reason, bool account) : Exception(reason)
{
    /// <summary>Ограничение аккаунта: касается всех получателей.</summary>
    public bool Account => account;
}

/// <summary>Источник запретил пересылку (защищённый контент).</summary>
public sealed class ProtectedSourceException() : Exception("Telegram запретил пересылку из этого чата (защищённый контент)");

public enum Trouble { None, Flood, Network, Telegram }

public static class Errors
{
    private static readonly Dictionary<string, string> Fatal = new()
    {
        ["PEER_ID_INVALID"] = "Telegram не принимает получателя. Чаще всего группу преобразовали в супергруппу, удалили, или вас из неё удалили",
        ["CHAT_ID_INVALID"] = "получатель больше не существует в прежнем виде (возможно, группа стала супергруппой)",
        ["CHANNEL_INVALID"] = "чат недоступен",
        ["CHANNEL_PRIVATE"] = "чат стал закрытым или вас из него удалили",
        ["CHAT_WRITE_FORBIDDEN"] = "вам запрещено писать в получателя",
        ["CHAT_ADMIN_REQUIRED"] = "для отправки нужны права администратора",
        ["USER_BANNED_IN_CHANNEL"] = "вам ограничили отправку сообщений",
        ["CHAT_RESTRICTED"] = "чат ограничен",
        ["CHAT_SEND_MEDIA_FORBIDDEN"] = "в получателе запрещено отправлять медиа",
        ["CHAT_SEND_PLAIN_FORBIDDEN"] = "в получателе запрещено отправлять текст",
        ["CHAT_GUEST_SEND_FORBIDDEN"] = "сначала нужно вступить в чат",
    };

    private static readonly Dictionary<string, string> Account = new()
    {
        ["PEER_FLOOD"] = "Telegram временно ограничил ваш аккаунт за слишком частые отправки (подождите несколько часов)",
        ["AUTH_KEY_UNREGISTERED"] = "вход в аккаунт сброшен, войдите заново",
        ["SESSION_REVOKED"] = "вход в аккаунт сброшен, войдите заново",
        ["SESSION_EXPIRED"] = "вход в аккаунт устарел, войдите заново",
        ["USER_DEACTIVATED"] = "аккаунт удалён или заблокирован",
        ["USER_DEACTIVATED_BAN"] = "аккаунт удалён или заблокирован",
    };

    // В получателе запрещён отдельный тип: это сообщение не уйдёт, но остальные — да. Его можно дослать, когда запрет снимут.
    private static readonly Dictionary<string, string> TypeForbidden = new()
    {
        ["CHAT_SEND_PHOTOS_FORBIDDEN"] = "фото", ["CHAT_SEND_VIDEOS_FORBIDDEN"] = "видео", ["CHAT_SEND_DOCS_FORBIDDEN"] = "файлы",
        ["CHAT_SEND_AUDIOS_FORBIDDEN"] = "аудио", ["CHAT_SEND_VOICES_FORBIDDEN"] = "голосовые", ["CHAT_SEND_ROUNDVIDEOS_FORBIDDEN"] = "кружки",
        ["CHAT_SEND_STICKERS_FORBIDDEN"] = "стикеры", ["CHAT_SEND_GIFS_FORBIDDEN"] = "GIF", ["CHAT_SEND_POLL_FORBIDDEN"] = "опросы",
        ["CHAT_SEND_INLINE_FORBIDDEN"] = "сообщения ботов",
    };

    public static StopForwardingException? AsStop(RpcException e) =>
        Fatal.TryGetValue(e.Message, out var t) ? new(t, false) : Account.TryGetValue(e.Message, out t) ? new(t, true) : null;

    public static bool NeedsLogin(Exception e) => e is LoginRequiredException
        || e is RpcException { Message: "AUTH_KEY_UNREGISTERED" or "SESSION_REVOKED" or "SESSION_EXPIRED" };

    public static bool IsProtected(Exception e) => e is RpcException { Message: "CHAT_FORWARDS_RESTRICTED" };
    public static bool IsDuplicate(Exception e) => e is RpcException { Message: "RANDOM_ID_DUPLICATE" };
    public static bool IsStaleFile(Exception e) => e is RpcException r && r.Message.StartsWith("FILE_REFERENCE_");

    public static string Text(RpcException e) =>
        TypeForbidden.TryGetValue(e.Message, out var what) ? $"в получателе запрещено отправлять {what}"
        : e.Message is "MEDIA_CAPTION_TOO_LONG" or "MESSAGE_TOO_LONG" ? "слишком длинный текст"
        : Fatal.GetValueOrDefault(e.Message) ?? Account.GetValueOrDefault(e.Message) ?? e.Message;

    /// <summary>Временная ли это ошибка: подождать и повторить тот же запрос.</summary>
    public static Trouble Kind(Exception e) => e switch
    {
        RpcException { Message: "RANDOM_ID_DUPLICATE" } => Trouble.None,
        // «Подождите N секунд»: FLOOD_WAIT, SLOWMODE_WAIT, FLOOD_PREMIUM_WAIT
        RpcException { Code: 420, X: >= 0 } => Trouble.Flood,
        // Отрицательный код — ответ транспорта, а не метода: помогает новое подключение
        RpcException { Code: -503 or >= 500 } => Trouble.Telegram,
        RpcException { Code: < 0 } => Trouble.Network,
        RpcException => Trouble.None,
        IOException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException
            or WTelegram.WTException or OperationCanceledException => Trouble.Network,
        _ => Trouble.None,
    };
}
