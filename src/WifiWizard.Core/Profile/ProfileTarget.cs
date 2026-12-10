using System.Globalization;

namespace WifiWizard.Core.Profile;

/// <summary>Целевые значения профиля (ТЗ табл. 1 и п. 4.2).</summary>
public sealed record ProfileTarget(string ProfileName, string Ssid, string ServerName, string ServerThumbprint)
{
    public const string UstuSsid = "USTU_CORP";
    public const string UstuServerName = "wifi.ulstu.ru";

    public bool AutoConnect { get; init; }

    internal string ConnectionMode => AutoConnect ? "auto" : "manual";

    /// <summary>Профиль мастера: имя совпадает с SSID, чтобы повторный запуск обновлял тот же профиль.</summary>
    public static ProfileTarget UstuCorp(string serverThumbprint) =>
        new(UstuSsid, UstuSsid, UstuServerName, Thumbprint.Normalize(serverThumbprint));
}

/// <summary>SHA-1 отпечаток конечного сертификата сервера.</summary>
public static class Thumbprint
{
    /// <summary>40 шестнадцатеричных цифр в верхнем регистре без разделителей; иначе FormatException.</summary>
    public static string Normalize(string value)
    {
        var hex = new string(value.Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '-').ToArray())
            .ToUpperInvariant();
        if (hex.Length != 40 || !hex.All(Uri.IsHexDigit))
            throw new FormatException($"Отпечаток SHA-1 должен содержать 40 шестнадцатеричных цифр: «{value}».");
        return hex;
    }

    /// <summary>Нормализованный отпечаток или null, если строка не является отпечатком.</summary>
    public static string? TryNormalize(string? value)
    {
        if (value is null) return null;
        try { return Normalize(value); } catch (FormatException) { return null; }
    }

    /// <summary>Формат поля TrustedRootCAHash: байты через пробел, «73 D0 BD …».</summary>
    public static string ToProfileFormat(string thumbprint)
    {
        var hex = Normalize(thumbprint);
        return string.Join(' ', Enumerable.Range(0, 20).Select(i => hex.Substring(i * 2, 2)));
    }

    public static string Format(byte[] sha1) =>
        string.Concat(sha1.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
}
