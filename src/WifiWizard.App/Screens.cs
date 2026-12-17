using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using WifiWizard.App.Ui;
using WifiWizard.Core.Diagnosis;
using WifiWizard.Core.Journal;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;
using WifiWizard.Core.Wizard;
using WifiWizard.Core.Wlan;
using static WifiWizard.App.Ui.Kit;

namespace WifiWizard.App;

/// <summary>Переходы, которые экраны вызывают по кнопкам.</summary>
public interface INavigator
{
    void Main();
    void SetAutoConnect(bool enabled);
    void Check();
    void Profile();
    void StartConnect();
    void OpenWifiSettings();
    void CancelConnect();
    void StartCertificateImport();
    void OpenCertificateSupport();
    void ChooseServerCertificate();
    void Diagnose();
    void Journal(int page = 0, long? throughId = null);
    void Help();
    void Close();
}

/// <summary>Состояние экрана «Подключение» по ходу ConnectAsync.</summary>
public sealed record ConnectView(bool ProfileWritten, string? ProfileVersion = null, DateTimeOffset? StartedAt = null, bool SignedIn = false);

/// <summary>Экраны мастера. Каждый экран строится только из данных и переходов, поэтому его можно снять без системы.</summary>
public static class Screens
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    public const string HelpTitle = "Чем опасен корень УлГТУ в Windows";

    // ---------- приветствие ----------

    public static WizardScreen Welcome(INavigator nav, bool? autoConnect = false, string? modeMessage = null,
        bool modeWarning = false, bool resetMode = false)
    {
        var option = new CheckBox
        {
            Content = "Автоподключение для всех пользователей компьютера",
            IsChecked = autoConnect ?? false,
            IsEnabled = autoConnect.HasValue,
            MinHeight = 24,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(48, 0, 0, 0),
        };
        option.Click += (_, _) => nav.SetAutoConnect(option.IsChecked is true);

        return new(
            Stack(12,
                Instr("Подключение к сети УлГТУ USTU_CORP"),
                P("Мастер проверит адаптер и сертификат сервера, затем настроит EAP-TTLS/PAP."),
                Stack(2,
                    BigCommand(Icons.Network(), "Подключиться",
                        "Каждый вводит свои данные УлГТУ в окне Windows. Мастер пароль не получает.",
                        nav.Check, hot: true),
                    option,
                    modeMessage is null ? null : Note(modeWarning ? OrbKind.Warn : OrbKind.Info, modeMessage),
                    resetMode ? HelpLink("Сбросить на ручное подключение", () => nav.SetAutoConnect(false)) : null),
                BigCommand(Icons.Network(bolt: true), "Связь есть, но рвётся: найти причину",
                    "Мастер прочитает журнал Windows за последние 10 минут и оценит сигнал.", nav.Diagnose),
                BigCommand(Icons.Log(), "Журнал попыток",
                    "Прошлые подключения, их исход и рекомендации. Хранится только на этом компьютере.", () => nav.Journal())),
            [new("Импорт сертификата", nav.StartCertificateImport), new("Отмена", nav.Close)], Help: nav.Help);
    }

    public static WizardScreen SavingConnectionMode() => new(
        Stack(12, Instr("Режим подключения"), P("Сохраняю выбранный режим…"), Marquee(true)), []);

    // ---------- проверка ----------

    public static WizardScreen Checking(INavigator nav, bool animate = true) => new(
        Stack(12,
            Instr("Проверка компьютера"),
            P("В систему на этом шаге ничего не записывается.", Grey),
            P("Проверяю адаптер, сеть, сертификат и профиль…"),
            Marquee(animate)),
        [new("Далее", null, IsDefault: true, IsEnabled: false), new("Отмена", nav.Main)], nav.Main, 0, nav.Help);

    public static WizardScreen Check(SystemCheckResult r, INavigator nav)
    {
        var rows = r.Items.Select(i => new Row(Kind(i.State), i.Label, i.Value));
        var notes = new List<UIElement>();
        if (r.BlockReason is { } block) notes.Add(Note(OrbKind.Warn, block));
        foreach (var n in r.Notes.Distinct().Take(3)) notes.Add(Note(OrbKind.Info, n));

        WizardButton next;
        if (r.Target is null) next = new("Импорт сертификата", nav.StartCertificateImport, true);
        else if (!r.CanConnect) next = new("Далее", null, true, false);
        else if (r.Profile is { IsUpToDate: true }) next = new("Подключиться", nav.StartConnect, true);
        else next = new("Далее", nav.Profile, true);

        return new(
            Stack(12, [Instr("Проверка компьютера"), P("В систему на этом шаге ничего не записывается.", Grey), Items(rows), .. notes]),
            [next, new("Отмена", nav.Main)], nav.Main, 0, nav.Help);
    }

    private static OrbKind Kind(CheckState s) => s switch
    {
        CheckState.Ok => OrbKind.Ok,
        CheckState.Warning => OrbKind.Warn,
        CheckState.Failed => OrbKind.Bad,
        _ => OrbKind.Unknown,
    };

    // ---------- профиль ----------

    public static WizardScreen Profile(ProfileStatus p, ProfileTarget target, INavigator nav)
    {
        var scope = target.AutoConnect
            ? Note(OrbKind.Warn, "Настройки автоподключения действуют для всех пользователей компьютера. Каждый входит в сеть со своими данными через Windows.")
            : Note(OrbKind.Info, "Мастер запишет и проверит ваш личный профиль для ручного подключения.");
        FrameworkElement body;
        if (p.State == ProfileState.Absent || p.Verification is null)
        {
            body = Stack(12,
                Instr($"Создание профиля {target.ProfileName}"),
                P($"Параметры подключения к сети {target.Ssid}", Grey),
                Table(["Параметр", "Будет"], [
                    ["Метод", "EAP-TTLS / PAP"],
                    ["Имя сервера", target.ServerName],
                    ["Отпечаток сервера", Short(Thumbprint.ToProfileFormat(target.ServerThumbprint))],
                    ["Режим подключения", target.AutoConnect ? "автоматически" : "вручную"],
                    ["Недоверенный сертификат", "Windows прервёт вход"],
                    ["Кэширование данных входа", "разрешено в Windows"]], widths: [190, 0]),
                scope);
        }
        else
        {
            var m = p.Verification.Mismatches;
            body = Stack(12,
                Instr($"Обновление профиля {target.ProfileName}"),
                P($"Мастер изменит {Plural(m.Count, "параметр", "параметра", "параметров")} для сети {target.Ssid}.", Grey),
                Table(["Параметр", "Сейчас", "Будет"],
                    m.Select(x => new[] { x.Parameter.Split(" (")[0], "!" + Value(x.Actual), Value(x.Expected) }).ToList(),
                    widths: [230, 0, 0], maxHeight: 190),
                scope);
        }
        return new(body, [new("Записать и подключиться", nav.StartConnect, true), new("Отмена", nav.Main)], nav.Check, 1);
    }

    private static string Value(string? v) => v switch
    {
        null => "нет",
        "true" => "да",
        "false" => "нет",
        "auto" => "автоматически",
        "manual" => "вручную",
        _ => Short(v),
    };

    private static string Short(string v) => v.Length > 26 ? v[..18].TrimEnd() + " …" : v;

    private static string Plural(int n, string one, string few, string many)
    {
        var w = (n % 100) is >= 11 and <= 14 ? many : (n % 10) switch { 1 => one, >= 2 and <= 4 => few, _ => many };
        return $"{n} {w}";
    }

    // ---------- импорт сертификата ----------

    public static WizardScreen CertificateImport(INavigator nav) => new(
        Stack(12,
            Instr("Импорт сертификата сервера"),
            P("Выберите сертификат сервера EAP-TTLS wifi.ulstu.ru в формате .cer. Его можно запросить в отделе телекоммуникаций УлГТУ (ctc@ulstu.ru)."),
            HelpLink("Контакты отдела телекоммуникаций УлГТУ", nav.OpenCertificateSupport),
            P("На сайте УлГТУ опубликован корневой сертификат. Для импорта он не подходит."),
            P("Мастер проверит имя сервера, срок действия и цепочку до встроенного УЦ. Сертификат, выпущенный раньше действующего, мастер не примет. После проверки он сохранит файл и применит отпечаток сейчас или при следующем подключении."),
            Note(OrbKind.Info, $"Мастер обновит уже созданные профили {ProfileTarget.UstuSsid} и {ProfileTarget.AutoProfileName} и сохранит их режим. "
                + $"Общий профиль {ProfileTarget.AutoProfileName} действует для всех пользователей компьютера.")),
        [new("Выбрать файл…", nav.ChooseServerCertificate, true), new("Отмена", nav.Main)], nav.Main, -1);

    public static WizardScreen ImportingCertificate(bool animate = true) => new(
        Stack(12,
            Instr("Импорт сертификата сервера"),
            P("Проверяю сертификат и профиль сети USTU_CORP…"),
            Marquee(animate)),
        [], null, -1);

    public static WizardScreen CertificateImportOutcome(CertificateImportResult r, INavigator nav)
    {
        var (kind, title) = r.Status switch
        {
            CertificateImportStatus.ProfileUpdated => (OrbKind.Ok, "Импорт завершён"),
            CertificateImportStatus.ProfileCurrent => (OrbKind.Ok, "Импорт завершён"),
            CertificateImportStatus.NoProfile => (OrbKind.Ok, "Импорт завершён"),
            CertificateImportStatus.ProfilePending => (OrbKind.Warn, "Обновлены не все профили Windows"),
            _ => (OrbKind.Bad, "Сертификат не импортирован"),
        };
        var body = Stack(12, [
            Head(kind, title, r.Message),
            .. (r.Notes ?? []).Where(n => n != r.Message).Distinct().Select(n => (UIElement)Note(kind, n)),
        ]);
        if (r.Status != CertificateImportStatus.Rejected && r.Certificate is { } cert)
        {
            var details = Stack(10,
                Items([
                    new(OrbKind.Ok, "Сервер", ProfileTarget.UstuServerName),
                    .. (cert.NotBefore is { } issued ? [new Row(OrbKind.Ok, "Выпущен", issued.ToString("dd.MM.yyyy", Ru))] : Array.Empty<Row>()),
                    new(OrbKind.Ok, "Действителен до", cert.NotAfter.ToString("dd.MM.yyyy", Ru)),
                ]),
                Subhead("Отпечаток SHA-1"),
                P(Thumbprint.ToProfileFormat(cert.Thumbprint)));
            details.Margin = new(0, 12, 0, 0);
            body.Children.Add(details);
        }
        return new(body, [new("Выбрать другой файл…", nav.ChooseServerCertificate), new("Готово", nav.Main, true)], nav.Main, -1);
    }

    // ---------- подключение ----------

    public static WizardScreen Connecting(ConnectView v, INavigator nav, bool animate = true)
    {
        var canOpenWifi = v.StartedAt is not null && !v.SignedIn;
        var rows = new List<Row>
        {
            v.ProfileVersion is null
                ? new(OrbKind.Unknown, "Профиль", "проверка")
                : new(OrbKind.Ok, v.ProfileWritten ? "Профиль записан и сверен" : "Профиль актуален", "версия " + v.ProfileVersion[..Math.Min(8, v.ProfileVersion.Length)]),
            v.StartedAt is { } t ? new(OrbKind.Ok, "Подключение запущено", t.ToString("HH:mm:ss", Ru)) : new(OrbKind.Unknown, "Подключение", ""),
            v.SignedIn ? new(OrbKind.Ok, "Вход в сеть", "выполнен")
                : v.StartedAt is null ? new(OrbKind.Unknown, "Вход в сеть", "")
                : new(OrbKind.Info, "Вход в сеть", "Windows выполняет вход"),
            v.SignedIn ? new(OrbKind.Info, "Получение IPv4-адреса", "ждём адрес") : new(OrbKind.Unknown, "Получение IPv4-адреса", ""),
        };
        var body = Stack(12, Instr("Подключение к USTU_CORP"), Marquee(animate), Items(rows));
        if (canOpenWifi)
            body.Children.Add(Note(OrbKind.Info, "Дождитесь ответа Windows. Если появится уведомление о входе в USTU_CORP, откройте его. Вводите логин и пароль только в окне Windows."));

        WizardButton cancel = new("Отмена", nav.CancelConnect);
        return new(
            body,
            canOpenWifi ? [new("Открыть Wi-Fi Windows", nav.OpenWifiSettings), cancel] : [cancel],
            null, 2);
    }

    public static WizardScreen Reading(INavigator nav, bool animate = true) => new(
        Stack(12,
            Instr("Чтение журнала Windows"),
            P("Мастер читает журнал WLAN-AutoConfig за последние 10 минут и качество сигнала. В систему ничего не записывается.", Grey),
            Marquee(animate)),
        [new("Далее", null, IsEnabled: false), new("Отмена", nav.Main)], null, -1);

    // ---------- результат ----------

    public static WizardScreen Outcome(WizardOutcome o, bool unstable, RuleBase rules, INavigator nav) => o.Kind switch
    {
        WizardOutcomeKind.Connected => Connected(o, nav),
        WizardOutcomeKind.AlreadyConnected => AlreadyConnected(o.Connection!, nav),
        WizardOutcomeKind.ProfileRejected => Failure(nav, "Подключение не запущено", o.Error ?? "Профиль не прошёл сверку.",
            null, o.Notes, o.JournalWarning),
        WizardOutcomeKind.ConnectError => Failure(nav, "Подключение не запущено", o.Error ?? "Windows сообщила об ошибке.",
            o.ProfileVersion is null ? null : "Профиль прошёл сверку.", o.Notes, o.JournalWarning),
        WizardOutcomeKind.CertificateRejected => CertificateRejected(o, unstable, nav),
        WizardOutcomeKind.Ranked => Diagnosis(o, unstable, rules, nav),
        WizardOutcomeKind.NeedMoreData => NeedData(o, unstable, nav),
        _ => NoRecommendation(o, unstable, nav),
    };

    private static UIElement? JournalNote(WizardOutcome o) =>
        o.JournalWarning is { } warning ? Note(OrbKind.Warn, warning) : null;

    private static bool IsCoveredByJournalWarning(string note, string? journalWarning) =>
        journalWarning is not null && journalWarning.Contains(note, StringComparison.Ordinal);

    private static WizardButton[] ResultButtons(INavigator nav, WizardButton? middle = null) =>
        middle is null
            ? [new("Журнал", () => nav.Journal()), new("Готово", nav.Main, true)]
            : [new("Журнал", () => nav.Journal()), middle, new("Готово", nav.Main, true)];

    private static WizardScreen Connected(WizardOutcome o, INavigator nav) => new(
        Stack(12, [
            Head(OrbKind.Ok, "Подключено к USTU_CORP", "Сертификат сервера проверен, IP-адрес получен."),
            P(o.Target is { AutoConnect: true } target
                ? $"Автоподключение включено в общем профиле {target.ProfileName}. Каждый пользователь входит в сеть со своими данными."
                : "Для ручного подключения выберите USTU_CORP в списке сетей Windows."),
            Note(OrbKind.Info, "Если связь начнёт рваться, запустите мастер и выберите «Связь есть, но рвётся: найти причину»."),
            JournalNote(o),
            .. (o.Notes ?? []).Where(n => !IsCoveredByJournalWarning(n, o.JournalWarning)).Distinct().Take(2).Select(n => (UIElement)Note(OrbKind.Warn, n)),
        ]),
        ResultButtons(nav), nav.Main, 3);

    public static WizardScreen AlreadyConnected(ExistingConnection current, INavigator nav) => new(
        Stack(12,
            Head(OrbKind.Ok, "Вы уже подключены к USTU_CORP", "Мастер оставил текущее подключение активным."),
            Items([
                SignalRow(current.SignalQuality),
                IpRow(current.HasWorkingIpv4),
            ])),
        ResultButtons(nav, new("Диагностика связи", nav.Diagnose)), nav.Main, -1);

    private static WizardScreen Failure(INavigator nav, string title, string sub, string? text,
        IReadOnlyList<string>? details, string? journalWarning = null) => new(
        Stack(12, [
            Head(OrbKind.Bad, title, sub),
            .. (text is null ? Array.Empty<UIElement>() : [P(text)]),
            .. (details ?? []).Where(d => !IsCoveredByJournalWarning(d, journalWarning)).Distinct().Take(4).Select(d => (UIElement)Note(OrbKind.Warn, d)),
            journalWarning is { } warning ? Note(OrbKind.Warn, warning) : null,
        ]),
        ResultButtons(nav), nav.Main, 3);

    private static WizardScreen CertificateRejected(WizardOutcome o, bool unstable, INavigator nav)
    {
        var code = o.Failure?.Code ?? "код неизвестен";
        return new(
            Stack(12,
                Head(OrbKind.Bad, "Подключение остановлено", $"Сертификат сервера не прошёл проверку ({code})."),
                P("Windows прервала вход на этапе проверки сертификата, до передачи пароля серверу."),
                Items([
                    new(OrbKind.Info, "Ожидаемый сервер", ProfileTarget.UstuServerName),
                    o.Target is { } target
                        ? new(OrbKind.Info, "Отпечаток в настройках мастера", Short(Thumbprint.ToProfileFormat(target.ServerThumbprint)))
                        : new(OrbKind.Unknown, "Отпечаток в настройках мастера", "недоступен"),
                    new(OrbKind.Bad, "Ответ Windows", "EAP " + code)]),
                P("Убедитесь, что вы в кампусе УлГТУ и подключаетесь к USTU_CORP. Если УлГТУ заменил сертификат сервера, импортируйте новый файл .cer."),
                Note(OrbKind.Info, "При отказе сертификата нечёткая диагностика не выполняется."),
                JournalNote(o)),
            ResultButtons(nav, new("Импорт сертификата", nav.StartCertificateImport)), nav.Main, unstable ? -1 : 3);
    }

    private static WizardScreen Diagnosis(WizardOutcome o, bool unstable, RuleBase rules, INavigator nav)
    {
        var obs = o.Observations!;
        var title = unstable ? "Результат диагностики связи" : "Подключиться не удалось";
        var sub = o.Failure is { } f ? f.Description : "";
        var chips = new WrapPanel { Margin = new(44, 0, 0, 0) };
        foreach (var c in Chips(obs, unstable)) chips.Children.Add(c);

        var recs = o.Diagnosis!.Recommendations.Take(3).Select((r, i) => (UIElement)Kit.Recommendation(i + 1, Advice(r.Check), r.Score));
        var why = Expander("Почему так", RuleExplainer.Explain(rules, o.Diagnosis, obs));
        return new(
            Stack(12, [
                Head(OrbKind.Warn, title, sub),
                chips,
                Subhead("Что проверить в первую очередь"),
                .. recs,
                why,
                JournalNote(o),
            ]),
            ResultButtons(nav, Retry(nav, unstable)), nav.Main, unstable ? -1 : 3);
    }

    private static WizardScreen NeedData(WizardOutcome o, bool unstable, INavigator nav)
    {
        var missing = o.Diagnosis!.MissingFeatures.Select(f => f switch
        {
            Features.Signal => "качество сигнала",
            Features.Drops => "число обрывов",
            Features.Stage => "этап отказа",
            Features.Ip => "наличие рабочего IPv4-адреса",
            _ => f,
        });
        return new(
            Stack(12, [
                Head(OrbKind.Warn, "Данных для рекомендации пока мало", o.Failure?.Description ?? ""),
                P($"Не удалось определить следующие признаки: {string.Join(", ", missing)}."),
                Items(ObservationRows(o.Observations!)),
                .. (o.Notes ?? []).Where(n => !IsCoveredByJournalWarning(n, o.JournalWarning)).Distinct().Take(2).Select(n => (UIElement)Note(OrbKind.Info, n)),
                JournalNote(o),
            ]),
            ResultButtons(nav, Retry(nav, unstable)), nav.Main, unstable ? -1 : 3);
    }

    private static WizardScreen NoRecommendation(WizardOutcome o, bool unstable, INavigator nav) => new(
        Stack(12,
            Head(OrbKind.Info, unstable ? "Результат диагностики связи" : "Подключиться не удалось",
                o.Failure?.Description ?? ""),
            Items(ObservationRows(o.Observations!)),
            P("По этим наблюдениям правила не предлагают дополнительных проверок."),
            JournalNote(o)),
        ResultButtons(nav, Retry(nav, unstable)), nav.Main, unstable ? -1 : 3);

    private static WizardButton Retry(INavigator nav, bool unstable) =>
        unstable ? new("Проверить снова", nav.Diagnose) : new("Повторить", nav.Check);

    private static string Lower(string s) => s.Length == 0 ? s : char.ToLower(s[0], Ru) + s[1..];

    public static string Advice(DiagnosticCheck c) => c switch
    {
        DiagnosticCheck.Radio => "Радиосвязь: подойдите ближе к точке доступа",
        DiagnosticCheck.Account => "Учётная запись: проверьте логин и пароль",
        DiagnosticCheck.EapProfile => "Профиль EAP-TTLS: проверьте настройки перед следующим подключением",
        DiagnosticCheck.IpConfig => "IP-адрес: переподключитесь, затем обратитесь в техподдержку",
        _ => c.ToString(),
    };

    private static string StageShort(FailureStage s) => s switch
    {
        FailureStage.Radio => "радиосвязь",
        FailureStage.Certificate => "сертификат",
        FailureStage.EapUnspecified => "EAP",
        FailureStage.IpConfig => "IP-адрес",
        _ => s.ToString(),
    };

    private static IEnumerable<FrameworkElement> Chips(ObservationSet o, bool unstable)
    {
        yield return o.SignalQuality is { } s ? ObservationChip(s <= 45 ? OrbKind.Warn : OrbKind.Ok, $"Сигнал {s} %") : ObservationChip(OrbKind.Unknown, "Сигнал: неизвестно");
        yield return o.DropCount is { } d ? ObservationChip(d >= 2 ? OrbKind.Warn : OrbKind.Ok, $"Обрывов за 10 мин: {d}") : ObservationChip(OrbKind.Unknown, "Обрывы: неизвестно");
        if (o.Stage is { } st) yield return ObservationChip(OrbKind.Bad, "Этап: " + StageShort(st));
        else if (!unstable || !o.FailureStageNotApplicable) yield return ObservationChip(OrbKind.Unknown, "Этап: не определён");
        yield return o.HasIpConfig switch
        {
            true => ObservationChip(OrbKind.Ok, "IP-адрес: есть"),
            false => ObservationChip(OrbKind.Bad, "IP-адрес: нет"),
            null => ObservationChip(OrbKind.Unknown, "IP-адрес: неизвестно"),
        };
        if (ProfileStatus(o.ProfileComparison, o.ProfileChanged) is { } p) yield return ObservationChip(p.Kind, p.Chip);
    }

    /// <summary>
    /// Итог сверки профиля для экрана и журнала. Совпадение не показывается. Отсутствие эталона и ошибка чтения
    /// показываются отдельно от подтверждённого изменения и не дают совета по профилю.
    /// </summary>
    public static (OrbKind Kind, string Chip, string Row)? ProfileStatus(ProfileComparison? comparison, bool changed) => comparison switch
    {
        ProfileComparison.Changed => (OrbKind.Warn, "Профиль изменён", "отличается от последней проверенной версии"),
        ProfileComparison.Missing => (OrbKind.Warn, "Профиль удалён", "удалён после последней сверки"),
        ProfileComparison.NoReference => (OrbKind.Unknown, "Профиль: нет эталона", "нет проверенной версии для сравнения"),
        ProfileComparison.ProfileUnreadable => (OrbKind.Unknown, "Профиль: не прочитан", "не удалось прочитать, сверка не выполнена"),
        ProfileComparison.ReferenceUnreadable => (OrbKind.Unknown, "Профиль: журнал недоступен", "журнал мастера не прочитан, сверка не выполнена"),
        ProfileComparison.ActiveUnknown => (OrbKind.Unknown, "Профиль: не определён", "не удалось определить активный профиль"),
        null when changed => (OrbKind.Warn, "Профиль изменён", "отличается от последней проверенной версии"),
        _ => null,
    };

    private static IEnumerable<Row> ObservationRows(ObservationSet o)
    {
        yield return SignalRow(o.SignalQuality);
        yield return o.DropCount is { } d ? new(d >= 2 ? OrbKind.Warn : OrbKind.Ok, "Обрывы за 10 минут", d.ToString())
            : new(OrbKind.Unknown, "Обрывы за 10 минут", "неизвестно");
        if (ProfileStatus(o.ProfileComparison, o.ProfileChanged) is { } p) yield return new(p.Kind, "Профиль", p.Row);
        if (!o.FailureStageNotApplicable)
            yield return o.Stage is { } st ? new(OrbKind.Warn, "Этап отказа", RuleExplainer.StageName(st)) : new(OrbKind.Unknown, "Этап отказа", "не определён");
        if (o.HasIpConfig is not null) yield return IpRow(o.HasIpConfig);
    }

    private static Row SignalRow(int? signal) => signal is { } s
        ? new(s <= 45 ? OrbKind.Warn : OrbKind.Info, "Сигнал Wi-Fi", s <= 45 ? $"{s} %, слабый" : $"{s} %")
        : new(OrbKind.Unknown, "Сигнал Wi-Fi", "неизвестно");

    private static Row IpRow(bool? hasIp) => hasIp switch
    {
        true => new(OrbKind.Ok, "Рабочий IPv4-адрес", "получен"),
        false => new(OrbKind.Warn, "Рабочий IPv4-адрес", "отсутствует"),
        null => new(OrbKind.Unknown, "Рабочий IPv4-адрес", "не удалось определить"),
    };

    // ---------- журнал ----------

    public static WizardScreen Journal(IReadOnlyList<LoggedAttempt> items, int selected, string? path, INavigator nav,
        int page = 0, bool hasOlder = false, long? throughId = null)
    {
        var children = new List<UIElement>
        {
            Instr("Журнал попыток"),
            P("Подключения и проверки из мастера. Системные события Wi-Fi хранятся в журнале Windows.", Grey),
        };
        if (path is null) children.Add(Note(OrbKind.Warn, "Хранилище журнала недоступно. Записи в этой сессии не сохраняются."));
        else if (items.Count == 0) children.Add(P("Записей пока нет."));
        else
        {
            selected = Math.Clamp(selected, 0, items.Count - 1);
            if (page > 0 || hasOlder) children.Add(P($"Страница {page + 1}", Grey));
            var details = new ContentControl { Content = Details(items[selected]), Focusable = false };
            children.Add(Table(["Время", "Результат", "Код", "Рекомендация"],
                items.Select(a => new[] { a.StartedAt.ToLocalTime().ToString("dd.MM HH:mm", Ru), ResultName(a), a.FailureCode ?? "", RecText(a) }).ToList(),
                selected, i => details.Content = Details(items[i]), widths: [92, 150, 100, 0], maxHeight: 230));
            children.Add(details);
        }
        if (path is not null) children.Add(P("Файл журнала: " + path, Grey));
        var buttons = new List<WizardButton>();
        if (page > 0 || hasOlder)
        {
            buttons.Add(new("Более новые", () => nav.Journal(page: page - 1, throughId: throughId), IsEnabled: page > 0));
            buttons.Add(new("Более ранние", () => nav.Journal(page: page + 1, throughId: throughId), IsEnabled: hasOlder));
        }
        buttons.Add(new("Закрыть", nav.Main, true));
        return new(Stack(12, [.. children]), [.. buttons], nav.Main, -1);
    }

    private static string ResultName(LoggedAttempt attempt) => attempt.Result switch
    {
        AttemptResult.ProfileApplied => "Профиль записан",
        AttemptResult.ProfileRejected => "Профиль отклонён",
        AttemptResult.ProfileWrittenButRejected => "Записан, отклонён",
        AttemptResult.Connected => "Подключено",
        AttemptResult.Failed when attempt.FailureDescription == ConnectionWizard.Cancelled => "Ожидание отменено",
        AttemptResult.Failed => "Отказ",
        AttemptResult.CertificateRejected => "Отказ сертификата",
        AttemptResult.Unstable => "Диагностика связи",
        _ => attempt.Result.ToString(),
    };

    private static string RecText(LoggedAttempt a)
    {
        if (a.Result == AttemptResult.CertificateRejected) return "не выполнялась";
        var first = a.Recommendations.OrderBy(r => r.Rank).FirstOrDefault();
        if (first is null) return a.Result is AttemptResult.Failed or AttemptResult.Unstable ? "нет" : "";
        var name = FuzzyInferenceEngine.Name(first.Check);
        return char.ToLower(name[0], Ru) + name[1..] + " " + first.Score.ToString("0.00", Ru);
    }

    private static FrameworkElement Details(LoggedAttempt a)
    {
        var what = a.FailureDescription is { } fd ? System.Text.RegularExpressions.Regex.Replace(fd, @"\s*\(0x[0-9A-Fa-f]+\)", "").TrimEnd('.') : ResultName(a);
        var head = $"{a.StartedAt.ToLocalTime():dd.MM HH:mm:ss}, {Lower(what)}";
        var parts = new List<string>();
        string Obs(string code) => a.Observations.FirstOrDefault(x => x.FeatureCode == code) is { IsKnown: true, Value: { } v } ? v : "неизвестно";
        if (a.Observations.Count > 0)
        {
            var stage = Obs(Features.Stage);
            if (stage == LoggedObservation.StageNotApplicable) stage = "неприменим";
            if (Enum.TryParse<FailureStage>(stage, out var st)) stage = StageShort(st);
            var ip = Obs(Features.Ip) switch { "true" or "True" => "есть", "false" or "False" => "нет", var x => x };
            parts.Add($"Сигнал {Obs(Features.Signal)} %, обрывов {Obs(Features.Drops)}, этап {stage}, IP {ip}.");
        }
        var acts = a.Activations.Where(x => x.Degree > 0).OrderBy(x => x.RuleNumber).ToList();
        if (acts.Count > 0)
            parts.Add((acts.Count == 1 ? "Правило " : "Правила ") + string.Join(", ", acts.Select(x => $"{x.RuleNumber} ({x.Degree.ToString("0.00", Ru)})")) + ".");
        if (a.ProfileVersion is { } v) parts.Add($"Профиль {v[..8]}{(a.ProfileChanged ? " изменён после сверки" : " прошёл сверку")}.");
        else if (ProfileStatus(a.ProfileComparison, a.ProfileChanged) is { } p)
            parts.Add($"Профиль{(a.ProfileName is { } pn ? " " + pn : "")}: {p.Row}.");
        var s = new StackPanel();
        s.Children.Add(Subhead(head));
        if (parts.Count > 0) s.Children.Add(P(string.Join(" ", parts), DarkGrey));
        return s;
    }

    // ---------- справка ----------

    public static WizardScreen Help(INavigator nav) => new(
        Stack(12,
            Instr("Чем опасен корневой сертификат УлГТУ в Windows"),
            P("Сертификат из хранилища «Доверенные корневые центры сертификации» Windows считает надёжным для всего, что им подписано: сайтов, программ, почты. Если закрытый ключ этого центра попадёт к посторонним, они смогут выпустить сертификат для любого сайта, и браузер не покажет предупреждения."),
            Subhead("Как мастер обходится без установки"),
            P("Сертификат сервера wifi.ulstu.ru мастер проверяет по встроенному корню УлГТУ. В профиль сети USTU_CORP записывается отпечаток сервера. Windows сверяет его при полном входе в сеть. При несовпадении Windows прерывает подключение до передачи пароля серверу."),
            Subhead("Если сертификат уже установлен"),
            P("Его можно удалить в оснастке certmgr.msc: «Доверенные корневые центры сертификации», затем «Сертификаты». Мастеру он не нужен.")),
        [new("Закрыть", nav.Main, true)], nav.Main, -1);

    public static WizardScreen Error(string title, string text, INavigator nav) => new(
        Stack(12, Head(OrbKind.Bad, title, text)),
        [new("Готово", nav.Main, true)], nav.Main, -1);
}
