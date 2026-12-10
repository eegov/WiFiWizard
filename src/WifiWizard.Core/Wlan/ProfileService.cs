using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Wlan;

public enum ProfileState { Absent, UpToDate, Different }

public sealed record ProfileStatus(ProfileState State, ProfileVerification? Verification, string? Version)
{
    public bool IsUpToDate => State == ProfileState.UpToDate;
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
    /// <summary>Профиль в системе изменён этой операцией.</summary>
    public bool ProfileWasWritten => Outcome is ApplyOutcome.AppliedAndVerified or ApplyOutcome.AppliedButRejected;
}

/// <summary>Менеджер профиля (компонентная диаграмма ЛР 2).</summary>
public interface IProfileService
{
    /// <summary>Только чтение: есть ли профиль и совпадает ли он с целевыми значениями.</summary>
    ProfileStatus Inspect(Guid interfaceId, ProfileTarget target);

    /// <summary>Записать профиль, если он отсутствует или отличается, затем перечитать и сверить.</summary>
    ProfileApplyResult Apply(Guid interfaceId, ProfileTarget target);
}

public sealed class ProfileService(IWlanApi wlan) : IProfileService
{
    public ProfileStatus Inspect(Guid interfaceId, ProfileTarget target)
    {
        var xml = wlan.GetProfileXml(interfaceId, target.ProfileName);
        if (xml is null) return new(ProfileState.Absent, null, null);
        ProfileVerification v;
        try { v = ProfileVerifier.Verify(xml, target); }
        catch (InvalidDataException ex) { v = new([new ProfileMismatch("XML профиля", "профиль WLAN", ex.Message)]); }
        return new(v.IsValid ? ProfileState.UpToDate : ProfileState.Different, v, Version(xml));
    }

    public ProfileApplyResult Apply(Guid interfaceId, ProfileTarget target)
    {
        ProfileStatus before;
        try { before = Inspect(interfaceId, target); }
        catch (WlanException ex) { return new(ApplyOutcome.NotApplied, new(ProfileState.Absent, null, null), ex.Message); }
        if (before.IsUpToDate) return new(ApplyOutcome.AlreadyUpToDate, before, null);

        if (!target.AutoConnect) return WriteAndVerify(interfaceId, target, before);

        // Windows может начать вход сразу после записи auto. Сначала сверяем
        // полный профиль с выключенным автоподключением.
        var manual = target with { AutoConnect = false };
        var prepared = Apply(interfaceId, manual);
        if (prepared.Outcome is ApplyOutcome.NotApplied or ApplyOutcome.AppliedButRejected) return prepared;

        var automatic = WriteAndVerify(interfaceId, target, prepared.Status);
        if (automatic.Outcome == ApplyOutcome.NotApplied)
            return prepared.ProfileWasWritten
                ? new(ApplyOutcome.AppliedButRejected, new(ProfileState.Different, null, prepared.Status.Version),
                    automatic.Error + " Проверенный ручной режим остался в профиле.")
                : automatic;
        if (automatic.Outcome != ApplyOutcome.AppliedButRejected) return automatic;

        var rollback = WriteAndVerify(interfaceId, manual, automatic.Status);
        return rollback.Outcome == ApplyOutcome.AppliedAndVerified
            ? new(ApplyOutcome.AppliedButRejected, new(ProfileState.Different, null, rollback.Status.Version),
                "Автоматический режим не прошёл сверку. Восстановлен проверенный ручной режим.")
            : automatic with { Error = automatic.Error + " Не удалось восстановить проверенный ручной режим. " + rollback.Error };
    }

    private ProfileApplyResult WriteAndVerify(Guid interfaceId, ProfileTarget target, ProfileStatus before)
    {
        try { wlan.SetProfile(interfaceId, ProfileXmlBuilder.Build(target)); }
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
