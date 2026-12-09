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
    void Check();
    void Profile();
    void StartConnect();
    void CancelConnect();
    void Diagnose();
    void Journal(int selected = 0);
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

    public static WizardScreen Welcome(INavigator nav) => new(
        Stack(12,
            Instr("Подключение к сети УлГТУ USTU_CORP"),
            P("Мастер проверит адаптер и сертификат сервера, при необходимости создаст профиль EAP-TTLS/PAP и запустит подключение."),
            BigCommand(Icons.Network(), "Подключиться",
                "Логин и пароль вы введёте в окне Windows. Если подключиться не получится, мастер подскажет, что проверить в первую очередь.",
                nav.Check, hot: true),
            BigCommand(Icons.Network(bolt: true), "Связь есть, но рвётся: найти причину",
                "Мастер прочитает журнал Windows за последние 10 минут и оценит сигнал.", nav.Diagnose),
            BigCommand(Icons.Log(), "Журнал попыток",
                "Прошлые подключения, их исход и рекомендации. Хранится только на этом компьютере.", () => nav.Journal())),
        [new("Отмена", nav.Close)], Back: null, Stage: -1, Help: nav.Help);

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
        if (!r.CanConnect) next = new("Далее", null, true, false);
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
        FrameworkElement body;
        if (p.State == ProfileState.Absent || p.Verification is null)
        {
            body = Stack(12,
                Instr("Профиль USTU_CORP будет создан"),
                P("В Windows нет профиля USTU_CORP. Мастер создаст его с такими параметрами:", Grey),
                Table(["Параметр", "Будет"], [
                    ["Метод", "EAP-TTLS / PAP"],
                    ["Имя сервера", target.ServerName],
                    ["Отпечаток сервера", Short(Thumbprint.ToProfileFormat(target.ServerThumbprint))],
                    ["Запрос подтверждения", "запрещён"],
                    ["Сохранение пароля", "нет"]], widths: [190, 0]),
                Note(OrbKind.Info, "Профиль запишется для текущего пользователя, затем мастер перечитает его и сверит."));
        }
        else
        {
            var m = p.Verification.Mismatches;
            body = Stack(12,
                Instr("Профиль USTU_CORP нужно обновить"),
                P($"Установленный профиль отличается от правильного: {Plural(m.Count, "параметр", "параметра", "параметров")}.", Grey),
                Table(["Параметр", "Сейчас", "Будет"],
                    m.Select(x => new[] { x.Parameter.Split(" (")[0], "!" + Value(x.Actual), Value(x.Expected) }).ToList(),
                    widths: [230, 0, 0], maxHeight: 190),
                Note(OrbKind.Info, "Профиль запишется для текущего пользователя, затем мастер перечитает его и сверит."));
        }
        return new(body, [new("Записать и подключиться", nav.StartConnect, true), new("Отмена", nav.Main)], nav.Check, 1);
    }

    private static string Value(string? v) => v switch
    {
        null => "нет",
        "true" => "да",
        "false" => "нет",
        _ => Short(v),
    };

    private static string Short(string v) => v.Length > 26 ? v[..18].TrimEnd() + " …" : v;

    private static string Plural(int n, string one, string few, string many)
    {
        var w = (n % 100) is >= 11 and <= 14 ? many : (n % 10) switch { 1 => one, >= 2 and <= 4 => few, _ => many };
        return $"{n} {w}";
    }

    // ---------- подключение ----------

    public static WizardScreen Connecting(ConnectView v, INavigator nav, bool animate = true)
    {
        var rows = new List<Row>
        {
            v.ProfileVersion is null
                ? new(OrbKind.Unknown, "Профиль", "запись и сверка")
                : new(OrbKind.Ok, v.ProfileWritten ? "Профиль записан и сверен" : "Профиль актуален", "версия " + v.ProfileVersion[..Math.Min(8, v.ProfileVersion.Length)]),
            v.StartedAt is { } t ? new(OrbKind.Ok, "Подключение запущено", t.ToString("HH:mm:ss", Ru)) : new(OrbKind.Unknown, "Подключение", ""),
            v.SignedIn ? new(OrbKind.Ok, "Вход в сеть", "выполнен")
                : v.StartedAt is null ? new(OrbKind.Unknown, "Вход в сеть", "")
                : new(OrbKind.Info, "Вход в сеть", "ждём ввода в окне Windows"),
            v.SignedIn ? new(OrbKind.Info, "Получение IP-адреса", "ждём адрес") : new(OrbKind.Unknown, "Получение IP-адреса", ""),
        };
        return new(
            Stack(12,
                Instr("Подключение к USTU_CORP"),
                Marquee(animate),
                Items(rows),
                Note(OrbKind.Info, "Введите логин и пароль УлГТУ в окне Windows, которое откроется поверх мастера. Мастер не видит, что вы вводите.")),
            [new("Далее", null, IsEnabled: false), new("Отмена", nav.CancelConnect)], null, 2);
    }

    public static WizardScreen Reading(INavigator nav, bool animate = true) => new(
        Stack(12,
            Instr("Чтение журнала Windows"),
            P("Мастер читает журнал WLAN-AutoConfig за последние 10 минут и качество сигнала. В систему ничего не записывается.", Grey),
            Marquee(animate)),
        [new("Далее", null, IsEnabled: false), new("Отмена", nav.Main)], null, 3);

    // ---------- результат ----------

    public static WizardScreen Outcome(WizardOutcome o, bool unstable, ProfileTarget target, RuleBase rules, INavigator nav) => o.Kind switch
    {
        WizardOutcomeKind.Connected => Connected(o, nav),
        WizardOutcomeKind.ProfileRejected => Failure(nav, "Профиль не записан", o.Error ?? "Профиль не прошёл сверку.",
            "Подключение не запускалось: Windows не получила неправильный профиль.", o.Notes),
        WizardOutcomeKind.ConnectError => Failure(nav, "Windows не начала подключение", o.Error ?? "Ошибка WlanConnect.",
            "Профиль записан и сверен. Повторите попытку; если ошибка повторяется, перезапустите Wi-Fi.", null),
        WizardOutcomeKind.CertificateRejected => CertificateRejected(o, target, nav),
        WizardOutcomeKind.Ranked => Diagnosis(o, unstable, rules, nav),
        WizardOutcomeKind.NeedMoreData => NeedData(o, nav),
        _ => NoRecommendation(o, nav),
    };

    private static WizardButton[] ResultButtons(INavigator nav, WizardButton? middle = null) =>
        middle is null
            ? [new("Журнал", () => nav.Journal()), new("Готово", nav.Main, true)]
            : [new("Журнал", () => nav.Journal()), middle, new("Готово", nav.Main, true)];

    private static WizardScreen Connected(WizardOutcome o, INavigator nav) => new(
        Stack(12,
            Head(OrbKind.Ok, "Подключено к USTU_CORP", "Сертификат сервера проверен, IP-адрес получен."),
            P("Профиль USTU_CORP настроен. В следующий раз выберите USTU_CORP в списке сетей Windows: мастер для этого не нужен."),
            Note(OrbKind.Info, "Если связь начнёт рваться, запустите мастер и выберите «Связь есть, но рвётся: найти причину».")),
        ResultButtons(nav), nav.Main, 3);

    private static WizardScreen Failure(INavigator nav, string title, string sub, string text, IReadOnlyList<string>? details) => new(
        Stack(12, [
            Head(OrbKind.Bad, title, sub),
            P(text),
            .. (details ?? []).Take(4).Select(d => (UIElement)Note(OrbKind.Warn, d)),
        ]),
        ResultButtons(nav), nav.Main, 3);

    private static WizardScreen CertificateRejected(WizardOutcome o, ProfileTarget target, INavigator nav)
    {
        var code = o.Failure?.Code ?? "код неизвестен";
        return new(
            Stack(12,
                Head(OrbKind.Bad, "Подключение остановлено", $"Сертификат сервера не прошёл проверку ({code})."),
                P("Windows прервала подключение до ввода пароля, поэтому пароль не ушёл на чужой сервер. Не вводите его повторно."),
                Items([
                    new(OrbKind.Ok, "Ожидаемый сервер", target.ServerName),
                    new(OrbKind.Ok, "Ожидаемый отпечаток", Short(Thumbprint.ToProfileFormat(target.ServerThumbprint))),
                    new(OrbKind.Bad, "Ответ Windows", "EAP " + code)]),
                P("Убедитесь, что вы в кампусе УлГТУ и подключаетесь к USTU_CORP. Если отказ повторяется, сверьте сертификат с инструкцией УлГТУ."),
                Note(OrbKind.Info, "При отказе сертификата нечёткая диагностика не выполняется. Попытка записана в журнал.")),
            ResultButtons(nav), nav.Main, 3);
    }

    private static WizardScreen Diagnosis(WizardOutcome o, bool unstable, RuleBase rules, INavigator nav)
    {
        var obs = o.Observations!;
        var title = unstable ? "Связь с USTU_CORP нестабильна" : "Подключиться не удалось";
        var sub = o.Failure is { } f ? "Windows: " + Lower(f.Description) : "Мастер прочитал журнал Windows за последние 10 минут.";
        var chips = new WrapPanel { Margin = new(44, -4, 0, 0) };
        foreach (var c in Chips(obs)) chips.Children.Add(c);

        var recs = o.Diagnosis!.Recommendations.Take(3).Select((r, i) => (UIElement)Kit.Recommendation(i + 1, Advice(r.Check), r.Score));
        var why = Expander("Почему так", RuleExplainer.Explain(rules, o.Diagnosis, obs));
        var retry = unstable ? new WizardButton("Проверить снова", nav.Diagnose) : new WizardButton("Повторить", nav.Check);
        return new(
            Stack(12, [
                Head(OrbKind.Warn, title, sub),
                chips,
                Subhead("Что проверить в первую очередь"),
                .. recs,
                why,
                Note(OrbKind.Info, "Обрывы взяты из журнала Windows WLAN-AutoConfig: Windows ведёт его сама, держать мастер открытым не нужно."),
            ]),
            ResultButtons(nav, retry), nav.Main, 3);
    }

    private static WizardScreen NeedData(WizardOutcome o, INavigator nav)
    {
        var sub = o.Failure is { } f ? Lower(f.Description).TrimEnd('.') + ", но рекомендацию пока дать нельзя." : "Рекомендацию пока дать нельзя.";
        sub = char.ToUpper(sub[0], Ru) + sub[1..];
        return new(
            Stack(12, [
                Head(OrbKind.Warn, "Не хватает наблюдений", sub),
                Items(ObservationRows(o.Observations!)),
                P("Подойдите в зону покрытия USTU_CORP и соберите наблюдения снова. Если Windows не даёт прочитать сигнал, включите определение местоположения в параметрах."),
                .. (o.Notes ?? []).Take(2).Select(n => (UIElement)Note(OrbKind.Info, n)),
                Note(OrbKind.Info, "Отсутствие события не считается доказательством: неизвестный признак остаётся неизвестным."),
            ]),
            ResultButtons(nav, new("Собрать снова", nav.Diagnose)), nav.Main, 3);
    }

    private static WizardScreen NoRecommendation(WizardOutcome o, INavigator nav) => new(
        Stack(12,
            Head(OrbKind.Info, "Рекомендации нет", "Наблюдения собраны, но ни одно правило не сработало."),
            Items(ObservationRows(o.Observations!)),
            P("Повторите подключение позже. Если отказ повторяется, обратитесь в техподдержку УлГТУ и покажите запись из журнала.")),
        ResultButtons(nav, new("Повторить", nav.Check)), nav.Main, 3);

    private static string Lower(string s) => s.Length == 0 ? s : char.ToLower(s[0], Ru) + s[1..];

    public static string Advice(DiagnosticCheck c) => c switch
    {
        DiagnosticCheck.Radio => "Радиосвязь: подойдите ближе к точке доступа",
        DiagnosticCheck.Account => "Учётная запись: проверьте логин и пароль",
        DiagnosticCheck.EapProfile => "Профиль EAP-TTLS: запустите мастер, он восстановит профиль",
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

    private static IEnumerable<FrameworkElement> Chips(ObservationSet o)
    {
        yield return o.SignalQuality is { } s ? ObservationChip(s <= 45 ? OrbKind.Warn : OrbKind.Ok, $"Сигнал {s} %") : ObservationChip(OrbKind.Unknown, "Сигнал: неизвестно");
        yield return o.DropCount is { } d ? ObservationChip(d >= 2 ? OrbKind.Warn : OrbKind.Ok, $"Обрывов за 10 мин: {d}") : ObservationChip(OrbKind.Unknown, "Обрывы: неизвестно");
        yield return o.Stage is { } st ? ObservationChip(OrbKind.Bad, "Этап: " + StageShort(st)) : ObservationChip(OrbKind.Unknown, "Этап: не определён");
        yield return o.HasIpConfig switch
        {
            true => ObservationChip(OrbKind.Ok, "IP-адрес: есть"),
            false => ObservationChip(OrbKind.Bad, "IP-адрес: нет"),
            null => ObservationChip(OrbKind.Unknown, "IP-адрес: неизвестно"),
        };
        if (o.ProfileChanged) yield return ObservationChip(OrbKind.Warn, "Профиль изменён");
    }

    private static IEnumerable<Row> ObservationRows(ObservationSet o)
    {
        yield return o.SignalQuality is { } s
            ? new(s <= 45 ? OrbKind.Warn : OrbKind.Ok, "Качество сигнала", $"{s} %, {(s <= 45 ? "слабый" : "достаточный")}")
            : new(OrbKind.Unknown, "Качество сигнала", "неизвестно");
        yield return o.DropCount is { } d ? new(d >= 2 ? OrbKind.Warn : OrbKind.Ok, "Обрывы за 10 минут", d.ToString())
            : new(OrbKind.Unknown, "Обрывы за 10 минут", "неизвестно");
        yield return new(o.ProfileChanged ? OrbKind.Warn : OrbKind.Ok, "Профиль", o.ProfileChanged ? "изменён после сверки" : "не менялся после сверки");
        yield return o.Stage is { } st ? new(OrbKind.Ok, "Этап отказа", RuleExplainer.StageName(st)) : new(OrbKind.Unknown, "Этап отказа", "не определён");
    }

    // ---------- журнал ----------

    public static WizardScreen Journal(IReadOnlyList<LoggedAttempt> items, int selected, string? path, INavigator nav)
    {
        var children = new List<UIElement>
        {
            Instr("Журнал попыток"),
            P("Хранится только на этом компьютере. Логины и пароли не записываются.", Grey),
        };
        if (items.Count == 0) children.Add(P("Записей пока нет."));
        else
        {
            selected = Math.Clamp(selected, 0, items.Count - 1);
            children.Add(Table(["Время", "Результат", "Код", "Рекомендация"],
                items.Select(a => new[] { a.StartedAt.ToLocalTime().ToString("dd.MM HH:mm", Ru), ResultName(a.Result), a.FailureCode ?? "", RecText(a) }).ToList(),
                selected, i => nav.Journal(i), widths: [92, 150, 100, 0], maxHeight: 178));
            children.Add(Details(items[selected]));
        }
        if (path is not null) children.Add(P("Файл журнала: " + path, Grey));
        return new(Stack(12, [.. children]), [new("Закрыть", nav.Main, true)], nav.Main, -1);
    }

    private static string ResultName(AttemptResult r) => r switch
    {
        AttemptResult.ProfileApplied => "Профиль записан",
        AttemptResult.ProfileRejected => "Профиль отклонён",
        AttemptResult.Connected => "Подключено",
        AttemptResult.Failed => "Отказ",
        AttemptResult.CertificateRejected => "Отказ сертификата",
        AttemptResult.Unstable => "Нестабильная связь",
        _ => r.ToString(),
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
        var what = a.FailureDescription is { } fd ? System.Text.RegularExpressions.Regex.Replace(fd, @"\s*\(0x[0-9A-Fa-f]+\)", "").TrimEnd('.') : ResultName(a.Result);
        var head = $"{a.StartedAt.ToLocalTime():dd.MM HH:mm}, {Lower(what)}";
        var parts = new List<string>();
        string Obs(string code) => a.Observations.FirstOrDefault(x => x.FeatureCode == code) is { IsKnown: true, Value: { } v } ? v : "неизвестно";
        if (a.Observations.Count > 0)
        {
            var stage = Obs(Features.Stage);
            if (Enum.TryParse<FailureStage>(stage, out var st)) stage = StageShort(st);
            var ip = Obs(Features.Ip) switch { "true" or "True" => "есть", "false" or "False" => "нет", var x => x };
            parts.Add($"Сигнал {Obs(Features.Signal)} %, обрывов {Obs(Features.Drops)}, этап {stage}, IP {ip}.");
        }
        var acts = a.Activations.Where(x => x.Degree > 0).OrderBy(x => x.RuleNumber).ToList();
        if (acts.Count > 0)
            parts.Add((acts.Count == 1 ? "Правило " : "Правила ") + string.Join(", ", acts.Select(x => $"{x.RuleNumber} ({x.Degree.ToString("0.00", Ru)})")) + ".");
        if (a.ProfileVersion is { } v) parts.Add($"Профиль {v[..8]}{(a.ProfileChanged ? " изменён после сверки" : " прошёл сверку")}.");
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
            P("Сертификат сервера wifi.ulstu.ru мастер проверяет по встроенному корню УлГТУ у себя внутри. В профиль USTU_CORP записывается только отпечаток сервера. Windows сверяет его при каждом входе в сеть и при несовпадении прерывает подключение до ввода пароля."),
            Subhead("Если сертификат уже установлен"),
            P("Его можно удалить в оснастке certmgr.msc: «Доверенные корневые центры сертификации», затем «Сертификаты». Мастеру он не нужен.")),
        [new("Закрыть", nav.Main, true)], nav.Main, -1);

    public static WizardScreen Error(string title, string text, INavigator nav) => new(
        Stack(12, Head(OrbKind.Bad, title, text)),
        [new("Готово", nav.Main, true)], nav.Main, -1);
}
