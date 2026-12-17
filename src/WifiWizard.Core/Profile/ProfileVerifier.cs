namespace WifiWizard.Core.Profile;

/// <summary>Несовпадение одного обязательного параметра профиля.</summary>
public sealed record ProfileMismatch(string Parameter, string Expected, string? Actual)
{
    public override string ToString() => $"{Parameter}: ожидается «{Expected}», в профиле «{Actual ?? "нет"}»";
}

public sealed record ProfileVerification(IReadOnlyList<ProfileMismatch> Mismatches)
{
    /// <summary>Профиль совпадает со всеми обязательными значениями: подключение разрешено.</summary>
    public bool IsValid => Mismatches.Count == 0;
}

/// <summary>
/// Сверка прочитанного профиля со всеми обязательными значениями (ТЗ пп. 4.1, 4.2, 10.1).
/// Любое расхождение блокирует запуск подключения.
/// </summary>
public static class ProfileVerifier
{
    public static ProfileVerification Verify(string xml, ProfileTarget target) =>
        Verify(ProfileXmlReader.Parse(xml), target);

    public static ProfileVerification Verify(ProfileSnapshot p, ProfileTarget t)
    {
        var m = new List<ProfileMismatch>();

        void Eq(string name, string expected, string? actual, bool ignoreCase = false)
        {
            if (!string.Equals(expected, actual, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                m.Add(new(name, expected, actual));
        }
        void EqB(string name, bool expected, bool? actual)
        {
            if (actual != expected) m.Add(new(name, expected ? "true" : "false", actual?.ToString().ToLowerInvariant()));
        }
        void EqI(string name, int expected, int? actual)
        {
            if (actual != expected) m.Add(new(name, expected.ToString(), actual?.ToString()));
        }

        Eq("Имя профиля", t.ProfileName, p.ProfileName);
        Eq("SSID", t.Ssid, p.Ssid);
        Eq("Тип сети", "ESS", p.ConnectionType);
        // Если connectionMode не задан, для инфраструктурной сети применяется auto.
        var connectionMode = p.ConnectionMode ?? (p.ConnectionType == "ESS" ? "auto" : null);
        Eq("Режим подключения", t.ConnectionMode, connectionMode);
        // autoSwitch по схеме по умолчанию false: отсутствие элемента допустимо.
        EqB("Автопереключение", false, p.AutoSwitch ?? false);
        Eq("Тип безопасности", "WPA2", p.Authentication);
        Eq("Шифрование", "AES", p.Encryption);
        EqB("802.1X (useOneX)", true, p.UseOneX);
        Eq("Кэш PMK", "disabled", p.PmkCacheMode);
        EqB("Кэширование учётных данных", true, p.CacheUserData);
        Eq("Режим 802.1X", "user", p.AuthMode);
        EqI("Метод EAP (Type)", ProfileXmlBuilder.EapTypeTtls, p.EapType);
        EqI("Метод EAP (VendorId)", 0, p.EapVendorId);
        EqI("Метод EAP (VendorType)", 0, p.EapVendorType);
        EqI("Метод EAP (AuthorId)", ProfileXmlBuilder.EapAuthorMicrosoft, p.EapAuthorId);
        Eq("Имя сервера (ServerNames)", t.ServerName, p.ServerNames.Count == 1 ? p.ServerNames[0] : Join(p.ServerNames), ignoreCase: true);

        // Ровно один отпечаток, и это закреплённый отпечаток конечного сертификата (п. 4.2).
        var expectedHash = Thumbprint.ToProfileFormat(t.ServerThumbprint);
        if (p.TrustedRootCAHashes.Count != 1 || Thumbprint.TryNormalize(p.TrustedRootCAHashes[0]) != t.ServerThumbprint)
            m.Add(new("Отпечаток сертификата (TrustedRootCAHash)", expectedHash, Join(p.TrustedRootCAHashes)));

        EqB("Запрет диалога доверия (DisablePrompt)", true, p.DisablePrompt);
        if (!p.Phase2Pap) m.Add(new("Внутренний метод", "PAP", null));
        EqB("Конфиденциальность идентификации", true, p.IdentityPrivacy);
        if (!p.HasExpectedAnonymousIdentity)
            m.Add(new("Внешнее имя (AnonymousIdentity)", ProfileXmlBuilder.AnonymousIdentity, "отсутствует или отличается"));

        return new(m);
    }

    private static string? Join(IReadOnlyList<string> values) => values.Count == 0 ? null : string.Join("; ", values);
}
