using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Wlan;

public sealed record InstalledProfile(string Xml, ProfileScope Scope);

public enum WlanInterfaceState { NotReady, Connected, AdHocNetworkFormed, Disconnecting, Disconnected, Associating, Discovering, Authenticating, Unknown }

public sealed record WlanInterfaceInfo(Guid Id, string Description, WlanInterfaceState State);

/// <summary>Текущее подключение интерфейса.</summary>
public sealed record WlanConnectionInfo(string Ssid, string? ProfileName, int SignalQuality, WlanInterfaceState State);

/// <summary>Сеть из списка доступных.</summary>
public sealed record WlanNetworkInfo(string Ssid, int SignalQuality, string? ProfileName, bool IsConnected);

/// <summary>Ошибка Native Wifi API с кодом Win32.</summary>
public sealed class WlanException(string operation, int code) : Exception(Describe(operation, code))
{
    public const int AccessDenied = 5;
    public const int NotFound = 1168;
    public const int ServiceNotActive = 1062;
    public const int AlreadyExists = 183;

    public string Operation { get; } = operation;
    public int Code { get; } = code;

    public static string Describe(string operation, int code) => code switch
    {
        AccessDenied when operation == "WlanGetProfile" => "Нет доступа к чтению профиля Wi-Fi. Проверьте разрешения Windows на этот профиль.",
        AccessDenied when operation.StartsWith("WlanSetProfile", StringComparison.Ordinal) => "Нет доступа к записи профиля Wi-Fi. Проверьте права на изменение профилей сети.",
        AccessDenied => $"{operation}: нет доступа к сведениям Wi-Fi. В Windows 11 включите «Службы определения местоположения» (Параметры → Конфиденциальность и защита → Расположение) и разрешите их классическим приложениям.",
        ServiceNotActive => $"{operation}: служба автонастройки WLAN не запущена.",
        NotFound => $"{operation}: объект не найден.",
        AlreadyExists => $"{operation}: имя уже занято. Проверьте личные профили и профили для всех пользователей.",
        _ => $"{operation}: ошибка Windows {code}.",
    };
}

/// <summary>
/// Native Wifi API (wlanapi.dll). Чтение безопасно; SetProfile и Connect меняют систему
/// и вызываются мастером только после сверки профиля и согласия пользователя.
/// </summary>
public interface IWlanApi
{
    IReadOnlyList<WlanInterfaceInfo> GetInterfaces();

    /// <summary>Текущее подключение или null, если интерфейс не подключён.</summary>
    WlanConnectionInfo? GetCurrentConnection(Guid interfaceId);

    IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId);

    /// <summary>XML профиля или null, если профиля нет.</summary>
    InstalledProfile? GetProfile(Guid interfaceId, string profileName);

    /// <summary>Записать профиль (с заменой одноимённого). Меняет систему.</summary>
    void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite);

    /// <summary>Запустить подключение по профилю. Меняет систему.</summary>
    void Connect(Guid interfaceId, string profileName);
}

/// <summary>
/// Событие WLAN-AutoConfig. Содержит только поля, нужные диагностике (ТЗ п. 4.5):
/// логин (Identity), имя пользователя, домен и MAC-адреса не загружаются.
/// </summary>
public sealed record WlanEvent(
    int Id,
    DateTimeOffset Time,
    Guid? InterfaceId,
    string? Ssid,
    string? ConnectionId,
    long? ReasonCode,
    long? ErrorCode,
    long? EapReasonCode);

public interface IWlanEventSource
{
    /// <summary>События WLAN-AutoConfig не раньше since, по возрастанию времени.</summary>
    IReadOnlyList<WlanEvent> Read(DateTimeOffset since);

    /// <summary>Время самого старого события в журнале или null, если журнал пуст или недоступен.</summary>
    DateTimeOffset? OldestEventTime();
}

/// <summary>Наличие рабочей IPv4-конфигурации на интерфейсе (IP Helper).</summary>
public interface IIpConfigProbe
{
    /// <summary>true: есть IPv4 вне 169.254.0.0/16; false: нет; null: интерфейс не найден.</summary>
    bool? HasWorkingIpv4(Guid interfaceId);
}
