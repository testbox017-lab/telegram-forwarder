using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forwarder.Core;

/// <summary>Описание последней версии: update.json рядом с .exe на GitHub.</summary>
public sealed record UpdateInfo([property: JsonPropertyName("version")] string Version, [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>Проверка и скачивание новой версии. Ничего не запускает.</summary>
public sealed class Updater(string source, Version current)
{
    private const int MaxSize = 200_000_000;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>null — новее ничего нет. Нет связи — исключение.</summary>
    public async Task<UpdateInfo?> Check()
    {
        var info = JsonSerializer.Deserialize<UpdateInfo>(await Http.GetStringAsync(new Uri(new Uri(source), "update.json")));
        if (info is not { Version: not null, File: not null, Sha256: not null } || !Version.TryParse(info.Version, out var v))
            throw new JsonException("непонятное описание версии");
        if (info.File.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))) throw new JsonException("недопустимое имя файла");
        return v > current ? info : null;
    }

    /// <summary>Скачивает .exe и сверяет контрольную сумму. Файл появляется под своим именем только целым.</summary>
    public async Task Download(UpdateInfo info, string path)
    {
        var bytes = await Http.GetByteArrayAsync(new Uri(new Uri(source), info.File));
        if (bytes.Length is 0 or > MaxSize || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("контрольная сумма обновления не совпала");
        await File.WriteAllBytesAsync(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, true);
    }

    /// <summary>Ставит скачанный файл на место программы; прежняя версия остаётся в old. Не вышло — прежняя возвращается.</summary>
    public static void Replace(string fresh, string exe, string old)
    {
        File.Copy(fresh, exe + ".tmp", true);
        File.Move(exe, old, true);
        try { File.Move(exe + ".tmp", exe); }
        catch { File.Move(old, exe, true); throw; }
    }
}
