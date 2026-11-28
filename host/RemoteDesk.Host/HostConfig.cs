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

    /// <summary>
    /// Доступ по мобильной сети: хост сам открывает порт на роутере (UPnP) и сообщает телефону внешний адрес.
    /// Из интернета пускаются только телефоны, привязанные по QR-коду.
    /// </summary>
    public bool InternetAccess { get; set; } = true;

    /// <summary>Показывать уведомление Windows при подключении.</summary>
    public bool NotifyOnConnect { get; set; } = true;

    /// <summary>Телефоны, привязанные по QR-коду. У каждого свой случайный ключ — пароль им не нужен.</summary>
    public List<PairedDevice> Devices { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public object Sync { get; } = new();

    public bool HasPassword => !string.IsNullOrEmpty(PasswordSalt) && !string.IsNullOrEmpty(PasswordKey);

    public bool HasPairedDevices
    {
        get { lock (Sync) return Devices.Any(d => !d.Pending); }
    }

    /// <summary>Новое устройство «в ожидании»: его ключ показывается в QR-коде, пока открыто окно привязки.</summary>
    public PairedDevice CreatePendingDevice()
    {
        var d = new PairedDevice
        {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
            Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            Name = "Новое устройство",
            Pending = true,
            CreatedUtc = DateTime.UtcNow,
        };
        lock (Sync)
        {
            Devices.RemoveAll(x => x.Pending && DateTime.UtcNow - x.CreatedUtc > TimeSpan.FromHours(1));
            Devices.Add(d);
            Save();
        }
        return d;
    }

    public PairedDevice? FindDevice(string id)
    {
        lock (Sync) return Devices.FirstOrDefault(d => d.Id == id);
    }

    public void RemoveDevice(string id)
    {
        lock (Sync)
        {
            Devices.RemoveAll(d => d.Id == id);
            Save();
        }
    }

    public void MarkDeviceSeen(string id, string name)
    {
        lock (Sync)
        {
            var d = Devices.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            d.Pending = false;
            d.Name = name;
            d.LastSeenUtc = DateTime.UtcNow;
            Save();
        }
    }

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
        lock (Sync) SaveUnlocked();
    }

    private void SaveUnlocked()
    {
        Directory.CreateDirectory(Paths.DataDir);
        var tmp = Paths.ConfigFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions), Encoding.UTF8);
        File.Move(tmp, Paths.ConfigFile, overwrite: true);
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

public sealed class PairedDevice
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Pending { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
}
