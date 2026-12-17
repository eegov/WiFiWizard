using System.Xml;
using System.Xml.Linq;

namespace WifiWizard.Core.Profile;

/// <summary>Пространства имён профиля WLAN и конфигурации EAP-TTLS.</summary>
internal static class Ns
{
    public static readonly XNamespace Wlan = "http://www.microsoft.com/networking/WLAN/profile/v1";
    public static readonly XNamespace OneX = "http://www.microsoft.com/networking/OneX/v1";
    public static readonly XNamespace EapHost = "http://www.microsoft.com/provisioning/EapHostConfig";
    public static readonly XNamespace EapCommon = "http://www.microsoft.com/provisioning/EapCommon";
    public static readonly XNamespace Ttls = "http://www.microsoft.com/provisioning/EapTtlsConnectionPropertiesV1";
}

/// <summary>Генерация XML профиля USTU_CORP.</summary>
public static class ProfileXmlBuilder
{
    public const int EapTypeTtls = 21;
    public const int EapAuthorMicrosoft = 311;
    public const string AnonymousIdentity = "anonymous";

    public static XDocument BuildDocument(ProfileTarget t)
    {
        XNamespace w = Ns.Wlan, o = Ns.OneX, h = Ns.EapHost, e = Ns.EapCommon, s = Ns.Ttls;
        var phase1 = new XElement(s + "Phase1Identity",
            new XElement(s + "IdentityPrivacy", "true"),
            new XElement(s + "AnonymousIdentity", AnonymousIdentity));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XElement(w + "WLANProfile",
                new XElement(w + "name", t.ProfileName),
                new XElement(w + "SSIDConfig", new XElement(w + "SSID", new XElement(w + "name", t.Ssid))),
                new XElement(w + "connectionType", "ESS"),
                new XElement(w + "connectionMode", t.ConnectionMode),
                new XElement(w + "autoSwitch", "false"),
                new XElement(w + "MSM",
                    new XElement(w + "security",
                        new XElement(w + "authEncryption",
                            new XElement(w + "authentication", "WPA2"),
                            new XElement(w + "encryption", "AES"),
                            new XElement(w + "useOneX", "true")),
                        new XElement(w + "PMKCacheMode", "disabled"),
                        new XElement(o + "OneX",
                            new XAttribute("xmlns", o.NamespaceName),
                            new XElement(o + "cacheUserData", "true"),
                            new XElement(o + "authMode", "user"),
                            new XElement(o + "EAPConfig",
                                new XElement(h + "EapHostConfig",
                                    new XAttribute("xmlns", h.NamespaceName),
                                    new XAttribute(XNamespace.Xmlns + "eap", e.NamespaceName),
                                    new XElement(h + "EapMethod",
                                        new XElement(e + "Type", EapTypeTtls),
                                        new XElement(e + "VendorId", 0),
                                        new XElement(e + "VendorType", 0),
                                        new XElement(e + "AuthorId", EapAuthorMicrosoft)),
                                    new XElement(h + "Config",
                                        new XElement(s + "EapTtls",
                                            new XAttribute("xmlns", s.NamespaceName),
                                            new XElement(s + "ServerValidation",
                                                new XElement(s + "ServerNames", t.ServerName),
                                                new XElement(s + "TrustedRootCAHash", Thumbprint.ToProfileFormat(t.ServerThumbprint)),
                                                new XElement(s + "DisablePrompt", "true")),
                                            new XElement(s + "Phase2Authentication", new XElement(s + "PAPAuthentication")),
                                            phase1)))))))));
    }

    /// <summary>XML профиля в виде строки для WlanSetProfile.</summary>
    public static string Build(ProfileTarget t)
    {
        var doc = BuildDocument(t);
        return doc.Declaration + Environment.NewLine + doc.Root!.ToString();
    }
}

/// <summary>Точечная правка установленного профиля: меняется только connectionMode, остальное сохраняется.</summary>
public static class ProfileXmlEditor
{
    public static string WithConnectionMode(string xml, bool automatic)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (XmlException ex) { throw new InvalidDataException("XML профиля повреждён: " + ex.Message, ex); }
        var root = doc.Root;
        if (root is null || root.Name != Ns.Wlan + "WLANProfile")
            throw new InvalidDataException("Это не профиль WLAN: корневой элемент должен быть WLANProfile.");

        XNamespace w = Ns.Wlan;
        var value = automatic ? "auto" : "manual";
        if (root.Element(w + "connectionMode") is { } mode) mode.Value = value;
        else
        {
            // По схеме WLANProfile элемент идёт сразу после connectionType.
            var anchor = root.Element(w + "connectionType") ?? root.Element(w + "SSIDConfig")
                ?? throw new InvalidDataException("В профиле нет SSIDConfig.");
            anchor.AddAfterSelf(new XElement(w + "connectionMode", value));
        }
        return doc.Declaration is { } declaration
            ? declaration + Environment.NewLine + root.ToString()
            : root.ToString();
    }
}

/// <summary>Значения профиля, прочитанные из XML. null означает, что элемент отсутствует или не разобран.</summary>
public sealed record ProfileSnapshot(
    string? ProfileName,
    string? Ssid,
    string? ConnectionType,
    string? ConnectionMode,
    bool? AutoSwitch,
    string? Authentication,
    string? Encryption,
    bool? UseOneX,
    string? PmkCacheMode,
    bool? CacheUserData,
    string? AuthMode,
    int? EapType,
    int? EapVendorId,
    int? EapVendorType,
    int? EapAuthorId,
    IReadOnlyList<string> ServerNames,
    IReadOnlyList<string> TrustedRootCAHashes,
    bool? DisablePrompt,
    bool Phase2Pap,
    bool? IdentityPrivacy,
    bool HasExpectedAnonymousIdentity);

/// <summary>Обратное чтение профиля (из образца, из сгенерированного XML или из WlanGetProfile).</summary>
public static class ProfileXmlReader
{
    public static ProfileSnapshot Parse(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (XmlException ex) { throw new InvalidDataException("XML профиля повреждён: " + ex.Message, ex); }

        var root = doc.Root;
        if (root is null || root.Name != Ns.Wlan + "WLANProfile")
            throw new InvalidDataException("Это не профиль WLAN: корневой элемент должен быть WLANProfile.");

        XNamespace w = Ns.Wlan, o = Ns.OneX, h = Ns.EapHost, e = Ns.EapCommon, s = Ns.Ttls;
        var security = root.Element(w + "MSM")?.Element(w + "security");
        var auth = security?.Element(w + "authEncryption");
        var oneX = security?.Element(o + "OneX");
        var host = oneX?.Element(o + "EAPConfig")?.Element(h + "EapHostConfig");
        var method = host?.Element(h + "EapMethod");
        var ttls = host?.Element(h + "Config")?.Element(s + "EapTtls");
        var validation = ttls?.Element(s + "ServerValidation");
        var phase = ttls?.Element(s + "Phase1Identity");
        var ssid = root.Element(w + "SSIDConfig")?.Element(w + "SSID");

        return new ProfileSnapshot(
            ProfileName: Text(root.Element(w + "name")),
            // Windows игнорирует name при наличии hex. Пробелы в имени сети значимы.
            Ssid: ssid?.Element(w + "hex") is { } hex
                ? DecodeSsid(Text(hex))
                : ssid?.Element(w + "name")?.Value,
            ConnectionType: Text(root.Element(w + "connectionType")),
            ConnectionMode: Text(root.Element(w + "connectionMode")),
            AutoSwitch: Bool(root.Element(w + "autoSwitch")),
            Authentication: Text(auth?.Element(w + "authentication")),
            Encryption: Text(auth?.Element(w + "encryption")),
            UseOneX: Bool(auth?.Element(w + "useOneX")),
            PmkCacheMode: Text(security?.Element(w + "PMKCacheMode")),
            CacheUserData: oneX is not null && oneX.Element(o + "cacheUserData") is null
                ? true // Значение OneX по умолчанию.
                : Bool(oneX?.Element(o + "cacheUserData")),
            AuthMode: Text(oneX?.Element(o + "authMode")),
            EapType: Int(method?.Element(e + "Type")),
            EapVendorId: Int(method?.Element(e + "VendorId")),
            EapVendorType: Int(method?.Element(e + "VendorType")),
            EapAuthorId: Int(method?.Element(e + "AuthorId")),
            ServerNames: (validation?.Elements(s + "ServerNames") ?? [])
                .SelectMany(x => x.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList(),
            TrustedRootCAHashes: (validation?.Elements(s + "TrustedRootCAHash") ?? []).Select(x => x.Value.Trim()).ToList(),
            DisablePrompt: Bool(validation?.Element(s + "DisablePrompt")),
            Phase2Pap: ttls?.Element(s + "Phase2Authentication")?.Element(s + "PAPAuthentication") is not null,
            IdentityPrivacy: Bool(phase?.Element(s + "IdentityPrivacy")),
            // Чужое внешнее имя может содержать логин. Не переносим его в снимок и журнал.
            HasExpectedAnonymousIdentity: ttls?.Elements(s + "Phase1Identity").Count() == 1
                && phase?.Elements(s + "IdentityPrivacy").Count() == 1
                && phase.Elements(s + "AnonymousIdentity").Select(x => x.Value)
                    .SequenceEqual([ProfileXmlBuilder.AnonymousIdentity], StringComparer.Ordinal));
    }

    private static string? Text(XElement? x) => x is null ? null : x.Value.Trim();
    private static bool? Bool(XElement? x) => bool.TryParse(Text(x), out var b) ? b : null;
    private static int? Int(XElement? x) => int.TryParse(Text(x), out var i) ? i : null;

    private static string? DecodeSsid(string? hex)
    {
        if (hex is null || hex.Length % 2 != 0) return null;
        try { return System.Text.Encoding.UTF8.GetString(Convert.FromHexString(hex)); }
        catch (FormatException) { return null; }
    }
}
