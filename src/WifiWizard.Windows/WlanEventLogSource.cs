using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using WifiWizard.Core.Wlan;

namespace WifiWizard.Windows;

/// <summary>
/// Чтение журнала Microsoft-Windows-WLAN-AutoConfig/Operational. Загружаются только поля из
/// списка ниже (EventLogPropertySelector): Identity, User, Domain и MAC-адреса не читаются (ТЗ п. 4.5).
/// </summary>
public sealed class WlanEventLogSource : IWlanEventSource
{
    public const string LogName = "Microsoft-Windows-WLAN-AutoConfig/Operational";

    private static readonly int[] Ids =
    [
        WlanEventInterpreter.ConnectionStarted, WlanEventInterpreter.Connected, WlanEventInterpreter.ConnectionFailed,
        WlanEventInterpreter.Disconnected, WlanEventInterpreter.OneXStarted, WlanEventInterpreter.OneXSucceeded,
        WlanEventInterpreter.OneXFailed,
    ];

    // Порядок важен: индексы ниже.
    private static readonly string[] Fields =
        ["InterfaceGuid", "DeviceGuid", "SSID", "ConnectionId", "ReasonCode", "ErrorCode", "EAPReasonCode"];

    /// <summary>EventLogException не наследует IOException: переводим, чтобы сборщик не падал на отсутствующем канале.</summary>
    public IReadOnlyList<WlanEvent> Read(DateTimeOffset since)
    {
        try { return ReadCore(since); }
        catch (EventLogException ex) { throw new IOException(ex.Message, ex); }
    }

    private List<WlanEvent> ReadCore(DateTimeOffset since)
    {
        var idFilter = string.Join(" or ", Ids.Select(i => $"EventID={i}"));
        var time = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var query = new EventLogQuery(LogName, PathType.LogName,
            $"*[System[({idFilter}) and TimeCreated[@SystemTime>='{time}']]]");
        using var selector = new EventLogPropertySelector(Fields.Select(f => $"Event/EventData/Data[@Name='{f}']"));
        using var reader = new EventLogReader(query);

        var result = new List<WlanEvent>();
        for (var rec = reader.ReadEvent(); rec is not null; rec = reader.ReadEvent())
        {
            using (rec)
            {
                if (rec is not EventLogRecord r || r.TimeCreated is not { } created) continue;
                var v = r.GetPropertyValues(selector);
                result.Add(new WlanEvent(
                    r.Id,
                    new DateTimeOffset(created),
                    ToGuid(v[0]) ?? ToGuid(v[1]),
                    v[2] as string,
                    v[3]?.ToString(),
                    ToLong(v[4]),
                    ToLong(v[5]),
                    ToLong(v[6])));
            }
        }
        return result.OrderBy(e => e.Time).ToList();
    }

    public DateTimeOffset? OldestEventTime()
    {
        try { return OldestCore(); }
        catch (EventLogException ex) { throw new IOException(ex.Message, ex); }
    }

    private static DateTimeOffset? OldestCore()
    {
        using var reader = new EventLogReader(new EventLogQuery(LogName, PathType.LogName, "*"));
        using var first = reader.ReadEvent();
        return first?.TimeCreated is { } t ? new DateTimeOffset(t) : null;
    }

    internal static Guid? ToGuid(object? v) => v switch
    {
        Guid g => g,
        string s when Guid.TryParse(s, out var g) => g,
        _ => null,
    };

    internal static long? ToLong(object? v) => v switch
    {
        null => null,
        int i => (uint)i, // коды HRESULT приходят как Int32: переводим в беззнаковое значение
        byte or sbyte or short or ushort or uint or long => Convert.ToInt64(v, CultureInfo.InvariantCulture),
        ulong u => (long)u,
        string s when s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) => h,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };
}

/// <summary>Наличие рабочего IPv4 через IP Helper (System.Net.NetworkInformation).</summary>
public sealed class IpConfigProbe : IIpConfigProbe
{
    public bool? HasWorkingIpv4(Guid interfaceId)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => Guid.TryParse(n.Id, out var g) && g == interfaceId);
        if (nic is null) return null;
        if (nic.OperationalStatus != OperationalStatus.Up) return false;
        return nic.GetIPProperties().UnicastAddresses
            .Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(a.Address.GetAddressBytes()));
    }

    /// <summary>169.254.0.0/16: самоназначенный адрес, не подтверждает получение конфигурации (ТЗ п. 4.3).</summary>
    public static bool IsLinkLocal(byte[] ipv4) => ipv4.Length == 4 && ipv4[0] == 169 && ipv4[1] == 254;
}
