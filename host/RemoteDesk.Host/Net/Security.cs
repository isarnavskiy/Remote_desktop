using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RemoteDesk.Host.Net;

public static class CertificateManager
{
    /// <summary>
    /// Самоподписанный сертификат ECDSA P-256. Пароль от PFX зашифрован DPAPI
    /// (расшифровать может только этот пользователь Windows).
    /// </summary>
    public static X509Certificate2 LoadOrCreate()
    {
        Directory.CreateDirectory(Paths.DataDir);
        if (File.Exists(Paths.CertFile) && File.Exists(Paths.CertPasswordFile))
        {
            try
            {
                return Load();
            }
            catch (Exception ex)
            {
                Log.Error("Сертификат повреждён, создаю новый (отпечаток изменится!)", ex);
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=RemoteDesk {Environment.MachineName}", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));

        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        File.WriteAllBytes(Paths.CertFile, cert.Export(X509ContentType.Pfx, password));
        File.WriteAllBytes(Paths.CertPasswordFile,
            ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
        Log.Info("Создан новый TLS-сертификат хоста");
        return Load();
    }

    public static void Delete()
    {
        File.Delete(Paths.CertFile);
        File.Delete(Paths.CertPasswordFile);
    }

    private static X509Certificate2 Load()
    {
        var password = Encoding.UTF8.GetString(
            ProtectedData.Unprotect(File.ReadAllBytes(Paths.CertPasswordFile), null, DataProtectionScope.CurrentUser));
        // Перезагрузка из PFX обязательна: SChannel не умеет работать с эфемерными ключами.
        return new X509Certificate2(Paths.CertFile, password, X509KeyStorageFlags.UserKeySet);
    }

    public static byte[] Sha256(X509Certificate2 cert) => SHA256.HashData(cert.RawData);

    /// <summary>Человекочитаемый отпечаток: первые 16 байт SHA-256 группами по 4 hex-символа.</summary>
    public static string FormatFingerprint(byte[] sha256)
    {
        var hex = Convert.ToHexString(sha256, 0, 16);
        var sb = new StringBuilder();
        for (int i = 0; i < hex.Length; i += 4)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(hex, i, 4);
        }
        return sb.ToString();
    }
}

public static class AuthProof
{
    private static readonly byte[] Context = Encoding.ASCII.GetBytes("remotedesk-auth-v1");

    /// <summary>
    /// proof = HMAC-SHA256(key, nonce || sha256(сертификат) || "remotedesk-auth-v1").
    /// Отпечаток сертификата внутри доказательства — это привязка к каналу:
    /// MITM со своим сертификатом не сможет переслать ответ настоящему хосту.
    /// </summary>
    public static byte[] Compute(byte[] key, byte[] nonce, byte[] certSha256)
    {
        var data = new byte[nonce.Length + certSha256.Length + Context.Length];
        nonce.CopyTo(data, 0);
        certSha256.CopyTo(data, nonce.Length);
        Context.CopyTo(data, nonce.Length + certSha256.Length);
        return HMACSHA256.HashData(key, data);
    }
}

/// <summary>Защита от перебора пароля: после N ошибок — растущая блокировка.</summary>
public sealed class AuthThrottle
{
    private readonly object _sync = new();
    private readonly int _maxFailures;
    private int _failures;
    private DateTime _lockedUntil = DateTime.MinValue;
    private DateTime _lastFailure = DateTime.MinValue;

    public AuthThrottle(int maxFailures) => _maxFailures = Math.Max(1, maxFailures);

    public TimeSpan RetryAfter()
    {
        lock (_sync)
        {
            var left = _lockedUntil - DateTime.UtcNow;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public void Fail()
    {
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (now - _lastFailure > TimeSpan.FromHours(1)) _failures = 0;
            _lastFailure = now;
            _failures++;
            if (_failures >= _maxFailures)
            {
                int step = Math.Min(7, _failures - _maxFailures); // 30 с, 1 мин, 2 мин ... ~1 ч
                _lockedUntil = now + TimeSpan.FromSeconds(30 * (1 << step));
            }
        }
    }

    public void Success()
    {
        lock (_sync)
        {
            _failures = 0;
            _lockedUntil = DateTime.MinValue;
        }
    }
}
