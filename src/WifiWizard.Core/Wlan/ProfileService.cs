using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Wlan;

public enum ProfileState { Absent, UpToDate, Different }

public sealed record ProfileStatus(ProfileState State, ProfileVerification? Verification, string? Version,
    string? Conflict = null, bool IsManual = false)
{
    public bool IsUpToDate => State == ProfileState.UpToDate;

    /// <summary>Отпечатки из TrustedRootCAHash установленного профиля (нормализованные, если разобраны).</summary>
    public IReadOnlyList<string> InstalledPins { get; init; } = [];
}

/// <summary>Режим установленного профиля без сверки остальных полей.</summary>
public sealed record InstalledMode(ProfileScope Scope, string? Ssid, bool Automatic);

public enum ModeChangeOutcome
{
    /// <summary>Профиля нет.</summary>
    Absent,
    /// <summary>Профиль уже в ручном режиме, запись не выполнялась.</summary>
    AlreadyManual,
    /// <summary>Изменён только connectionMode, перечитанный профиль в ручном режиме.</summary>
    Changed,
    /// <summary>Запись выполнена, но перечитанный профиль не в ручном режиме.</summary>
    ChangedButRejected,
    /// <summary>Запись не выполнена.</summary>
    NotApplied,
    /// <summary>Профиль с этим именем не управляется мастером (другая область, групповая политика, другая сеть).</summary>
    NotManaged,
}

public sealed record ModeChangeResult(ModeChangeOutcome Outcome, string ProfileName, ProfileScope? Scope, string? Error = null)
{
    /// <summary>Версия профиля до записи (если запись выполнялась).</summary>
    public string? PreviousVersion { get; init; }
    /// <summary>Версия перечитанного профиля после успешной записи (Changed).</summary>
    public string? Version { get; init; }

    /// <summary>
    /// Для NotManaged: подключается ли этот чужой профиль сети USTU_CORP автоматически. false — ручной режим
    /// или другая сеть; null — режим определить не удалось, и считать профиль ручным нельзя.
    /// Режим берётся из того же чтения, по которому профиль признан чужим, без второго обращения к Windows.
    /// </summary>
    public bool? StillAutomatic { get; init; }

    public bool ProfileWasWritten => Outcome is ModeChangeOutcome.Changed or ModeChangeOutcome.ChangedButRejected;
    public bool IsManualNow => Outcome is ModeChangeOutcome.Changed or ModeChangeOutcome.AlreadyManual or ModeChangeOutcome.Absent;
}

public enum ApplyOutcome
{
    /// <summary>Профиль уже актуален, запись не выполнялась (повторный запуск без копии).</summary>
    AlreadyUpToDate,
    /// <summary>Профиль записан, перечитан и прошёл сверку.</summary>
    AppliedAndVerified,
    /// <summary>Запись выполнена, но перечитанный профиль не прошёл сверку: подключение запрещено.</summary>
    AppliedButRejected,
    /// <summary>Запись не выполнена, профиль в системе не изменён.</summary>
    NotApplied,
}

public sealed record ProfileApplyResult(ApplyOutcome Outcome, ProfileStatus Status, string? Error)
{
    /// <summary>
    /// Версия профиля, который остался в Windows и прошёл сверку, когда целевой режим записать не удалось
    /// (проверенный ручной режим). Для AppliedAndVerified это Status.Version.
    /// </summary>
    public string? VerifiedVersion { get; init; }

    /// <summary>Профиль в системе изменён этой операцией.</summary>
    public bool ProfileWasWritten => Outcome is ApplyOutcome.AppliedAndVerified or ApplyOutcome.AppliedButRejected;
}

/// <summary>Менеджер профиля (компонентная диаграмма ЛР 2).</summary>
public interface IProfileService
{
    /// <summary>Только чтение: есть ли профиль и совпадает ли он с целевыми значениями.</summary>
    ProfileStatus Inspect(Guid interfaceId, ProfileTarget target);

    /// <summary>Записать профиль, если он отсутствует или отличается, затем перечитать и сверить.</summary>
    /// <param name="replaceablePins">Если задано: отпечатки, которые разрешено заменить. Профиль с другим
    /// отпечатком не перезаписывается (защита от возврата старого сертификата в общем профиле).</param>
    ProfileApplyResult Apply(Guid interfaceId, ProfileTarget target, IReadOnlyCollection<string>? replaceablePins = null);

    /// <summary>Только чтение режима и области профиля; null, если профиля нет.</summary>
    InstalledMode? ReadMode(Guid interfaceId, string profileName);

    /// <summary>
    /// Перевести профиль мастера в ручной режим, не меняя остальные поля и отпечаток. Пишет только
    /// в ожидаемую область и только профиль сети USTU_CORP.
    /// </summary>
    ModeChangeResult MakeManual(Guid interfaceId, string profileName, ProfileScope scope);
}

public sealed class ProfileService(IWlanApi wlan) : IProfileService
{
    public ProfileStatus Inspect(Guid interfaceId, ProfileTarget target)
    {
        var installed = wlan.GetProfile(interfaceId, target.ProfileName);
        if (installed is null) return new(ProfileState.Absent, null, null);
        var xml = installed.Xml;
        if (installed.Scope != target.Scope)
            return new(ProfileState.Different, null, Version(xml), ScopeConflict(target.ProfileName, installed.Scope));
        ProfileVerification v;
        bool isManual = false;
        IReadOnlyList<string> pins = [];
        try
        {
            var snapshot = ProfileXmlReader.Parse(xml);
            isManual = snapshot.ConnectionMode == "manual";
            pins = snapshot.TrustedRootCAHashes.Select(p => Thumbprint.TryNormalize(p) ?? p.ToUpperInvariant()).ToList();
            // Профиль с тем же именем, но другой сети не перезаписывается ни в какой области.
            if (snapshot.Ssid != target.Ssid)
                return new(ProfileState.Different, null, Version(xml), target.Scope == ProfileScope.AllUsers
                    ? "Общее имя профиля занято другой сетью."
                    : $"Профиль {target.ProfileName} в Windows относится к другой сети ({snapshot.Ssid ?? "имя сети не указано"}). Мастер его не меняет. "
                    + "Чтобы мастер создал свой профиль, удалите эту сеть в «Параметры → Сеть и Интернет → Wi-Fi → Управление известными сетями».");
            v = ProfileVerifier.Verify(snapshot, target);
        }
        catch (InvalidDataException ex) { v = new([new ProfileMismatch("XML профиля", "профиль WLAN", ex.Message)]); }
        return new(v.IsValid ? ProfileState.UpToDate : ProfileState.Different, v, Version(xml), IsManual: isManual)
        {
            InstalledPins = pins,
        };
    }

    /// <summary>Сообщение, когда имя профиля занято в другой области Windows.</summary>
    public static string ScopeConflict(string profileName, ProfileScope installedScope) => installedScope switch
    {
        ProfileScope.GroupPolicy =>
            $"Профиль {profileName} задан групповой политикой организации. Мастер его не меняет.",
        ProfileScope.AllUsers when profileName == ProfileTarget.UstuSsid =>
            $"Профиль {profileName} уже есть в Windows для всех пользователей, например после входа через список сетей. "
            + "Мастер не меняет его, чтобы не затронуть других пользователей. Чтобы мастер создал личный профиль, "
            + "удалите эту сеть в «Параметры → Сеть и Интернет → Wi-Fi → Управление известными сетями». "
            + "Если Windows не даёт её удалить, обратитесь к администратору компьютера.",
        _ => $"Профиль {profileName} уже существует в другой области Windows. Его настройки сохранены.",
    };

    /// <summary>Отпечатки профиля, которые нельзя заменить: не целевой и не из разрешённых.</summary>
    public static IReadOnlyList<string> UnknownPins(ProfileStatus status, ProfileTarget target, IReadOnlyCollection<string> replaceablePins) =>
        status.State == ProfileState.Different
            ? status.InstalledPins.Where(p => p != target.ServerThumbprint && !replaceablePins.Contains(p)).Distinct().ToList()
            : [];

    public static string UnknownPinMessage(string profileName) =>
        $"Профиль {profileName} содержит отпечаток сертификата сервера, которого этот мастер не знает: "
        + "это не встроенный сертификат и не сертификат, который вы импортировали раньше. Возможно, профиль записал "
        + "другой пользователь компьютера. Мастер не перезаписывает такой профиль, импорт сертификата с другим отпечатком этого не изменит. "
        + "Подключиться можно через личный профиль: снимите флажок автоподключения (общий профиль перейдёт "
        + "в ручной режим для всех пользователей компьютера) и нажмите «Подключиться». Чтобы снова включить "
        + $"автоподключение, удалите сеть {profileName} в «Параметры → Сеть и Интернет → Wi-Fi → Управление известными сетями». "
        + "Если Windows не даёт её удалить, обратитесь к администратору компьютера.";

    public ProfileApplyResult Apply(Guid interfaceId, ProfileTarget target, IReadOnlyCollection<string>? replaceablePins = null)
    {
        ProfileStatus before;
        try { before = Inspect(interfaceId, target); }
        catch (WlanException ex) { return new(ApplyOutcome.NotApplied, new(ProfileState.Absent, null, null), ex.Message); }
        if (before.Conflict is not null) return new(ApplyOutcome.NotApplied, before, before.Conflict);
        if (before.IsUpToDate) return new(ApplyOutcome.AlreadyUpToDate, before, null);
        if (replaceablePins is not null && UnknownPins(before, target, replaceablePins).Count > 0)
            return new(ApplyOutcome.NotApplied, before, UnknownPinMessage(target.ProfileName));

        if (!target.AutoConnect) return WriteAndVerify(interfaceId, target, before);

        // Windows может начать вход сразу после записи auto. Сначала сверяем
        // полный профиль с выключенным автоподключением.
        var manual = target with { AutoConnect = false };
        var prepared = Apply(interfaceId, manual, replaceablePins);
        if (prepared.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected) return prepared;

        var automatic = WriteAndVerify(interfaceId, target, prepared.Status);
        if (automatic.Outcome == ApplyOutcome.NotApplied)
            return prepared.ProfileWasWritten
                ? new(ApplyOutcome.AppliedButRejected, new(ProfileState.Different, null, prepared.Status.Version),
                    automatic.Error + " Проверенный ручной режим остался в профиле.") { VerifiedVersion = prepared.Status.Version }
                : automatic;
        if (automatic.Outcome != ApplyOutcome.AppliedButRejected) return automatic;

        // Откат тоже запись. Если после записи auto профиль занят чужой областью или сетью либо в нём
        // появился отпечаток, который мастер не вправе заменить, его изменила другая программа: не перезаписываем.
        if (automatic.Status.Conflict is not null
            || replaceablePins is not null && UnknownPins(automatic.Status, target, replaceablePins).Count > 0)
            return automatic with
            {
                Error = automatic.Error + " Профиль изменила другая программа. Мастер его не перезаписывает и не восстанавливает ручной режим.",
            };

        // Решение выше принято по контрольному чтению. Перед самой записью профиль читается ещё раз:
        // если с тех пор его изменили, откат не пишется поверх чужого изменения (как в MakeManual).
        if (automatic.Status.State != ProfileState.Absent)
        {
            try
            {
                if (wlan.GetProfile(interfaceId, target.ProfileName) is not { } current || Version(current.Xml) != automatic.Status.Version)
                    return automatic with
                    {
                        Error = automatic.Error + " Профиль изменился во время операции. Мастер его не перезаписывает и не восстанавливает ручной режим.",
                    };
            }
            catch (WlanException ex)
            {
                return automatic with { Error = automatic.Error + " Перечитать профиль перед восстановлением ручного режима не удалось: " + ex.Message };
            }
        }

        var rollback = WriteAndVerify(interfaceId, manual, automatic.Status);
        return rollback.Outcome == ApplyOutcome.AppliedAndVerified
            ? new(ApplyOutcome.AppliedButRejected, new(ProfileState.Different, null, rollback.Status.Version),
                "Автоматический режим не прошёл сверку. Восстановлен проверенный ручной режим.") { VerifiedVersion = rollback.Status.Version }
            : automatic with { Error = automatic.Error + " Не удалось восстановить проверенный ручной режим. " + rollback.Error };
    }

    public InstalledMode? ReadMode(Guid interfaceId, string profileName)
    {
        var installed = wlan.GetProfile(interfaceId, profileName);
        if (installed is null) return null;
        try
        {
            var snapshot = ProfileXmlReader.Parse(installed.Xml);
            // По схеме WLANProfile отсутствующий connectionMode означает auto.
            return new(installed.Scope, snapshot.Ssid, snapshot.ConnectionMode != "manual");
        }
        catch (InvalidDataException) { return new(installed.Scope, null, false); }
    }

    public ModeChangeResult MakeManual(Guid interfaceId, string profileName, ProfileScope scope)
    {
        InstalledProfile? installed;
        try { installed = wlan.GetProfile(interfaceId, profileName); }
        catch (WlanException ex) { return new(ModeChangeOutcome.NotApplied, profileName, null, ex.Message); }
        if (installed is null) return new(ModeChangeOutcome.Absent, profileName, null);
        if (installed.Scope != scope)
            return new(ModeChangeOutcome.NotManaged, profileName, installed.Scope, ScopeConflict(profileName, installed.Scope))
            {
                StillAutomatic = ForeignAutomatic(installed.Xml),
            };

        string xml;
        ProfileSnapshot original;
        try
        {
            original = ProfileXmlReader.Parse(installed.Xml);
            if (original.Ssid != ProfileTarget.UstuSsid)
                return new(ModeChangeOutcome.NotManaged, profileName, installed.Scope, $"Профиль {profileName} относится к другой сети.")
                {
                    StillAutomatic = false,
                };
            if (original.ConnectionMode == "manual") return new(ModeChangeOutcome.AlreadyManual, profileName, installed.Scope);
            xml = ProfileXmlEditor.WithConnectionMode(installed.Xml, automatic: false);
        }
        catch (InvalidDataException ex)
        {
            return new(ModeChangeOutcome.NotApplied, profileName, installed.Scope, $"XML профиля {profileName} не разобран: {ex.Message}");
        }
        var previous = Version(installed.Xml);

        // WLAN API не умеет «записать, только если не изменился». Перед записью профиль читается снова:
        // если его успела изменить другая программа, мастер не перезаписывает её изменение своей копией.
        try
        {
            if (wlan.GetProfile(interfaceId, profileName) is not { } current || current.Scope != scope || current.Xml != installed.Xml)
                return new(ModeChangeOutcome.NotApplied, profileName, installed.Scope,
                    $"Профиль {profileName} изменился во время операции. Мастер его не записал. Повторите действие.");
            wlan.SetProfile(interfaceId, xml, scope, overwrite: true);
        }
        catch (WlanException ex) { return new(ModeChangeOutcome.NotApplied, profileName, installed.Scope, ex.Message); }

        try
        {
            var after = wlan.GetProfile(interfaceId, profileName);
            ProfileSnapshot? reread = null;
            try { if (after is not null) reread = ProfileXmlReader.Parse(after.Xml); }
            catch (InvalidDataException) { }
            if (after is null || after.Scope != scope || reread is not { ConnectionMode: "manual", Ssid: ProfileTarget.UstuSsid })
                return new(ModeChangeOutcome.ChangedButRejected, profileName, scope,
                    $"Профиль {profileName} записан, но после перечитывания он не в ручном режиме.") { PreviousVersion = previous };
            // Перечитанный профиль должен отличаться только режимом: иначе его одновременно изменил кто-то ещё.
            if (!SameExceptMode(original, reread) || !SameOuterExceptMode(installed.Xml, after.Xml))
                return new(ModeChangeOutcome.ChangedButRejected, profileName, scope,
                    $"Профиль {profileName} записан, но после перечитывания отличается не только режимом подключения. "
                    + "Возможно, его одновременно изменила другая программа. Проверьте профиль в параметрах Wi-Fi.") { PreviousVersion = previous };
            return new(ModeChangeOutcome.Changed, profileName, scope) { PreviousVersion = previous, Version = Version(after.Xml) };
        }
        catch (WlanException ex)
        {
            return new(ModeChangeOutcome.ChangedButRejected, profileName, scope,
                $"Профиль {profileName} записан, но перечитать его не удалось: " + ex.Message) { PreviousVersion = previous };
        }
    }

    private static readonly string[] NoValues = [];

    /// <summary>Подключается ли профиль сети USTU_CORP автоматически; null, если XML не разобран.</summary>
    private static bool? ForeignAutomatic(string xml)
    {
        try
        {
            var snapshot = ProfileXmlReader.Parse(xml);
            return snapshot.Ssid == ProfileTarget.UstuSsid && snapshot.ConnectionMode != "manual";
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>Элементы профиля вне EAPConfig, которые определяют, к какой сети и как подключается профиль.</summary>
    private static readonly string[] SignificantOuterElements = ["name", "SSIDConfig", "connectionType", "autoSwitch", "MSM"];

    /// <summary>
    /// Совпадают ли значимые поля профиля вне EAPConfig: SSIDConfig (с nonBroadcast), тип подключения,
    /// autoSwitch и MSM (шифрование, кэш PMK, параметры 802.1X). Остальные элементы (например, MacRandomization,
    /// где Windows сама меняет randomizationSeed) не сравниваются. EAPConfig исключён: при смене режима Windows
    /// переписывает его иначе (префиксы пространств имён, форматирование, регистр отпечатка; наблюдалось
    /// при смене режима в параметрах Wi-Fi). Его поля сверяет SameExceptMode.
    /// </summary>
    private static bool SameOuterExceptMode(string a, string b)
    {
        static XElement? Outer(string xml)
        {
            try
            {
                var root = XElement.Parse(xml);
                foreach (var e in root.Elements().Where(e => e.Name.Namespace != Ns.Wlan || !SignificantOuterElements.Contains(e.Name.LocalName)).ToList())
                    e.Remove();
                foreach (var e in root.Descendants().Where(d => d.Name.LocalName == "EAPConfig").ToList()) e.Remove();
                return root;
            }
            catch (System.Xml.XmlException) { return null; }
        }
        return Outer(a) is { } x && Outer(b) is { } y && XNode.DeepEquals(x, y);
    }

    /// <summary>Совпадают ли профили во всём, кроме connectionMode (отпечатки сравниваются без учёта регистра и пробелов).</summary>
    private static bool SameExceptMode(ProfileSnapshot a, ProfileSnapshot b)
    {
        static IEnumerable<string> Pins(ProfileSnapshot s) =>
            s.TrustedRootCAHashes.Select(h => new string(h.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant());
        return a with { ConnectionMode = null, ServerNames = NoValues, TrustedRootCAHashes = NoValues }
                == b with { ConnectionMode = null, ServerNames = NoValues, TrustedRootCAHashes = NoValues }
            && a.ServerNames.SequenceEqual(b.ServerNames, StringComparer.OrdinalIgnoreCase)
            && Pins(a).SequenceEqual(Pins(b));
    }

    private ProfileApplyResult WriteAndVerify(Guid interfaceId, ProfileTarget target, ProfileStatus before)
    {
        try { wlan.SetProfile(interfaceId, ProfileXmlBuilder.Build(target), target.Scope, before.State != ProfileState.Absent); }
        catch (WlanException ex) { return new(ApplyOutcome.NotApplied, before, ex.Message); }

        ProfileStatus after;
        try { after = Inspect(interfaceId, target); }
        catch (WlanException ex)
        {
            return new(ApplyOutcome.AppliedButRejected, new(ProfileState.Absent, null, null),
                "Профиль записан, но перечитать его не удалось: " + ex.Message);
        }
        return after.IsUpToDate
            ? new(ApplyOutcome.AppliedAndVerified, after, null)
            : new(ApplyOutcome.AppliedButRejected, after, "Профиль записан, но после перечитывания не прошёл сверку.");
    }

    /// <summary>Версия профиля: SHA-256 от XML без форматирования (первые 16 hex-цифр).</summary>
    public static string Version(string xml)
    {
        string canonical;
        try { canonical = XDocument.Parse(xml).Root!.ToString(SaveOptions.DisableFormatting); }
        catch (System.Xml.XmlException) { canonical = xml; }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
    }
}
