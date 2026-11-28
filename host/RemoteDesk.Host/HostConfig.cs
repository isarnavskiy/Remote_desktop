using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteDesk.Host;

/// <summary>Настройки хоста. Хранятся в %LOCALAPPDATA%\RemoteDesk\config.json.</summary>
public sealed class HostConfig
{
    public const int DefaultIterations = 210_000;

    /// <summary>TCP-порт, на котором хост ждёт клиента.</summary>
    public int Port { get; set; } = 47800;

    /// <summary>Соль PBKDF2 (base64). Сам пароль нигде не хранится.</summary>
    public string? PasswordSalt { get; set; }

    /// <summary>Ключ PBKDF2-HMAC-SHA256(пароль, соль) (base64).</summary>
    public string? PasswordKey { get; set; }

    public int Iterations { get; set; } = DefaultIterations;

    /// <summary>Путь к ffmpeg.exe. Пусто = рядом с RemoteDeskHost.exe или из PATH.</summary>
    public string? FfmpegPath { get; set; }

    /// <summary>Порядок перебора кодеров. Первый успешно запустившийся запоминается.</summary>
    public List<string> EncoderPreference { get; set; } = new() { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };

    /// <summary>Принудительно использовать этот кодер (например "libx264").</summary>
    public string? ForcedEncoder { get; set; }

    /// <summary>
    /// Полностью свои аргументы ffmpeg (для отладки). Подстановки:
    /// {ADAPTER} {OUTPUT} {FPS} {BITRATE} {BUFSIZE} {GOP} {WIDTH} {HEIGHT}.
    /// Вывод обязательно "-f flv pipe:1".
    /// </summary>
    public string? CustomFfmpegArgs { get; set; }

    /// <summary>После стольких неудачных попыток входа включается блокировка.</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    public bool AllowClipboard { get; set; } = true;

    /// <summary>Показывать уведомление Windows при подключении.</summary>
    public bool NotifyOnConnect { get; set; } = true;

    public bool IsConfigured => !string.IsNullOrEmpty(PasswordSalt) && !string.IsNullOrEmpty(PasswordKey);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static HostConfig Load()
    {
        try
        {
            if (File.Exists(Paths.ConfigFile))
                return JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(Paths.ConfigFile), JsonOptions) ?? new HostConfig();
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось прочитать config.json, используются настройки по умолчанию", ex);
        }
        return new HostConfig();
    }

    public void Save()
    {
        Directory.CreateDirectory(Paths.DataDir);
        File.WriteAllText(Paths.ConfigFile, JsonSerializer.Serialize(this, JsonOptions), Encoding.UTF8);
    }

    public void SetPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        Iterations = DefaultIterations;
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        PasswordSalt = Convert.ToBase64String(salt);
        PasswordKey = Convert.ToBase64String(key);
    }
}
