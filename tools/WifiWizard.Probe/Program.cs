// Проверка на чтение: ничего не записывает в систему (нет вызовов SetProfile и Connect).
using WifiWizard.Core.Profile;
using WifiWizard.Core.Wlan;
using WifiWizard.Windows;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var profileName = args.Length > 0 ? args[0] : ProfileTarget.UstuSsid;

using var wlan = new WlanApi();
var interfaces = wlan.GetInterfaces();
Console.WriteLine($"Адаптеров WLAN: {interfaces.Count}");
foreach (var i in interfaces)
{
    Console.WriteLine($"- {i.Description} [{i.Id}] состояние {i.State}");
    Try("Текущее подключение", () =>
    {
        var c = wlan.GetCurrentConnection(i.Id);
        return c is null ? "нет" : $"{c.Ssid}, профиль {c.ProfileName}, сигнал {c.SignalQuality} %";
    });
    Try("USTU_CORP в эфире", () =>
    {
        var n = wlan.GetVisibleNetworks(i.Id).Where(x => x.Ssid == ProfileTarget.UstuSsid).ToList();
        return n.Count == 0 ? "не видна" : $"сигнал {n.Max(x => x.SignalQuality)} %";
    });
    Try($"Профиль {profileName}", () =>
    {
        var xml = wlan.GetProfileXml(i.Id, profileName);
        if (xml is null) return "нет";
        var v = ProfileVerifier.Verify(xml, ProfileTarget.UstuCorp(WifiWizard.Core.Trust.TrustAnchor.ConfirmedServerThumbprint) with { ProfileName = profileName });
        return v.IsValid ? $"есть, сверка пройдена, версия {ProfileService.Version(xml)}" : "есть, расхождения: " + string.Join("; ", v.Mismatches);
    });

    var collector = new ObservationCollector(wlan, new WlanEventLogSource(), new IpConfigProbe(), TimeProvider.System);
    var r = collector.Collect(i.Id, ProfileTarget.UstuSsid, new ProfileReference(profileName, null));
    Console.WriteLine($"  Наблюдения: {r.Observations}");
    Console.WriteLine($"  Отказ: {r.Failure?.Description ?? "нет"}");
    foreach (var note in r.Notes) Console.WriteLine($"  Примечание: {note}");
}

var src = new WlanEventLogSource();
var since = DateTimeOffset.Now.AddDays(-3);
var ev = src.Read(since);
Console.WriteLine($"Событий WLAN-AutoConfig за 3 дня: {ev.Count}, самое старое в журнале: {src.OldestEventTime()}");
var last = WlanEventInterpreter.LastFailure(ev, ProfileTarget.UstuSsid, interfaces.FirstOrDefault()?.Id ?? Guid.Empty, since);
Console.WriteLine($"Последняя попытка USTU_CORP за 3 дня: {last?.Description ?? "нет"} (этап {last?.Stage?.ToString() ?? "неизвестен"})");

using (var anchor = WifiWizard.Core.Trust.TrustAnchor.LoadUstuCa())
{
    var ca = await WifiWizard.Core.Trust.CaPublicationCheck.CheckAsync(new WifiWizard.Core.Trust.HttpCaPublicationSource(), anchor);
    Console.WriteLine($"УЦ на сайте ({WifiWizard.Core.Trust.HttpCaPublicationSource.Address}): {ca.Status}, {ca.Message} SHA-256 {ca.PublishedSha256 ?? "нет"}");
    Console.WriteLine($"Встроенный УЦ SHA-256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(anchor.RawData))}");
}

static void Try(string what, Func<string> f)
{
    try { Console.WriteLine($"  {what}: {f()}"); }
    catch (WlanException ex) { Console.WriteLine($"  {what}: {ex.Message}"); }
}
