using System.Runtime.InteropServices;
using System.Text;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Wlan;

namespace WifiWizard.Windows;

/// <summary>
/// Native Wifi API через P/Invoke. Структуры читаются по смещениям из wlanapi.h / windot11.h (x64 и x86 совпадают,
/// поля фиксированного размера). Чтение безопасно; SetProfile и Connect меняют систему.
/// </summary>
public sealed class WlanApi : IWlanApi, IDisposable
{
    private readonly IntPtr _handle;

    public WlanApi()
    {
        Check("WlanOpenHandle", Native.WlanOpenHandle(2, IntPtr.Zero, out _, out _handle));
    }

    public void Dispose() => Native.WlanCloseHandle(_handle, IntPtr.Zero);

    public IReadOnlyList<WlanInterfaceInfo> GetInterfaces()
    {
        Check("WlanEnumInterfaces", Native.WlanEnumInterfaces(_handle, IntPtr.Zero, out var list));
        try
        {
            var n = Marshal.ReadInt32(list);
            var result = new List<WlanInterfaceInfo>(n);
            for (var i = 0; i < n; i++)
            {
                var item = list + 8 + i * InterfaceInfoSize;
                var guid = Marshal.PtrToStructure<Guid>(item);
                var desc = Marshal.PtrToStringUni(item + 16) ?? "";
                var state = (WlanInterfaceState)Marshal.ReadInt32(item + 16 + 512);
                result.Add(new(guid, desc, Enum.IsDefined(state) ? state : WlanInterfaceState.Unknown));
            }
            return result;
        }
        finally { Native.WlanFreeMemory(list); }
    }

    public WlanConnectionInfo? GetCurrentConnection(Guid interfaceId)
    {
        var rc = Native.WlanQueryInterface(_handle, ref interfaceId, OpcodeCurrentConnection, IntPtr.Zero,
            out _, out var data, IntPtr.Zero);
        // ERROR_INVALID_STATE: интерфейс не подключён.
        if (rc == ErrorInvalidState) return null;
        Check("WlanQueryInterface", rc);
        try
        {
            var state = (WlanInterfaceState)Marshal.ReadInt32(data);
            var profile = Marshal.PtrToStringUni(data + 8);
            var assoc = data + 8 + 512;
            var ssid = ReadSsid(assoc);
            var signal = Marshal.ReadInt32(assoc + 56);
            return new(ssid, string.IsNullOrEmpty(profile) ? null : profile, signal,
                Enum.IsDefined(state) ? state : WlanInterfaceState.Unknown);
        }
        finally { Native.WlanFreeMemory(data); }
    }

    public IReadOnlyList<WlanNetworkInfo> GetVisibleNetworks(Guid interfaceId)
    {
        Check("WlanGetAvailableNetworkList", Native.WlanGetAvailableNetworkList(_handle, ref interfaceId, 0, IntPtr.Zero, out var list));
        try
        {
            var n = Marshal.ReadInt32(list);
            var result = new List<WlanNetworkInfo>(n);
            for (var i = 0; i < n; i++)
            {
                var item = list + 8 + i * AvailableNetworkSize;
                var profile = Marshal.PtrToStringUni(item);
                var ssid = ReadSsid(item + 512);
                var signal = Marshal.ReadInt32(item + 604);
                var flags = Marshal.ReadInt32(item + 620);
                result.Add(new(ssid, signal, string.IsNullOrEmpty(profile) ? null : profile, (flags & 1) != 0));
            }
            return result;
        }
        finally { Native.WlanFreeMemory(list); }
    }

    public string? GetProfileXml(Guid interfaceId, string profileName) => GetProfile(interfaceId, profileName)?.Xml;

    public InstalledProfile? GetProfile(Guid interfaceId, string profileName)
    {
        uint flags = 0;
        var rc = Native.WlanGetProfile(_handle, ref interfaceId, profileName, IntPtr.Zero, out var xml, ref flags, out _);
        if (rc == WlanException.NotFound) return null;
        Check("WlanGetProfile", rc);
        try
        {
            return new(Marshal.PtrToStringUni(xml)!, ScopeFromFlags(flags));
        }
        finally { Native.WlanFreeMemory(xml); }
    }

    /// <summary>Флаги WlanGetProfile: WLAN_PROFILE_GROUP_POLICY важнее WLAN_PROFILE_USER, без флагов профиль общий.</summary>
    internal static ProfileScope ScopeFromFlags(uint flags) =>
        (flags & ProfileGroupPolicy) != 0 ? ProfileScope.GroupPolicy
        : (flags & ProfileUser) != 0 ? ProfileScope.CurrentUser : ProfileScope.AllUsers;

    /// <summary>Флаги WlanSetProfile. Профиль групповой политики приложение не записывает.</summary>
    internal static uint FlagsForScope(ProfileScope scope) => scope switch
    {
        ProfileScope.CurrentUser => ProfileUser,
        ProfileScope.AllUsers => 0,
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };

    public void SetProfile(Guid interfaceId, string profileXml, ProfileScope scope, bool overwrite)
    {
        var flags = FlagsForScope(scope);
        var rc = Native.WlanSetProfile(_handle, ref interfaceId, flags, profileXml, null, overwrite, IntPtr.Zero, out var reason);
        if (rc != 0)
            throw new WlanException($"WlanSetProfile (код причины {reason})", rc);
    }

    public void Connect(Guid interfaceId, string profileName)
    {
        var profile = Marshal.StringToHGlobalUni(profileName);
        try
        {
            var p = new Native.ConnectionParameters
            {
                Mode = 0,          // wlan_connection_mode_profile
                Profile = profile,
                BssType = 1,       // dot11_BSS_type_infrastructure
            };
            Check("WlanConnect", Native.WlanConnect(_handle, ref interfaceId, ref p, IntPtr.Zero));
        }
        finally { Marshal.FreeHGlobal(profile); }
    }

    private static string ReadSsid(IntPtr dot11Ssid)
    {
        var len = Math.Clamp(Marshal.ReadInt32(dot11Ssid), 0, 32);
        var bytes = new byte[len];
        Marshal.Copy(dot11Ssid + 4, bytes, 0, len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static void Check(string op, int rc)
    {
        if (rc != 0) throw new WlanException(op, rc);
    }

    private const int InterfaceInfoSize = 16 + 512 + 4;   // WLAN_INTERFACE_INFO
    private const int AvailableNetworkSize = 628;          // WLAN_AVAILABLE_NETWORK
    private const int OpcodeCurrentConnection = 7;         // wlan_intf_opcode_current_connection
    private const int ErrorInvalidState = 5023;
    private const uint ProfileGroupPolicy = 1;             // WLAN_PROFILE_GROUP_POLICY
    private const uint ProfileUser = 2;                    // WLAN_PROFILE_USER: профиль текущего пользователя

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct ConnectionParameters
        {
            public int Mode;
            public IntPtr Profile;
            public IntPtr Ssid;
            public IntPtr DesiredBssidList;
            public int BssType;
            public uint Flags;
        }

        [DllImport("wlanapi.dll")]
        public static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);

        [DllImport("wlanapi.dll")]
        public static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        public static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll")]
        public static extern int WlanQueryInterface(IntPtr handle, ref Guid iface, int opcode, IntPtr reserved,
            out uint dataSize, out IntPtr data, IntPtr opcodeValueType);

        [DllImport("wlanapi.dll")]
        public static extern int WlanGetAvailableNetworkList(IntPtr handle, ref Guid iface, uint flags, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        public static extern int WlanGetProfile(IntPtr handle, ref Guid iface, string profileName, IntPtr reserved,
            out IntPtr profileXml, ref uint flags, out uint grantedAccess);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        public static extern int WlanSetProfile(IntPtr handle, ref Guid iface, uint flags, string profileXml,
            string? allUserProfileSecurity, [MarshalAs(UnmanagedType.Bool)] bool overwrite, IntPtr reserved, out uint reasonCode);

        [DllImport("wlanapi.dll")]
        public static extern int WlanConnect(IntPtr handle, ref Guid iface, ref ConnectionParameters parameters, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        public static extern void WlanFreeMemory(IntPtr memory);
    }
}
