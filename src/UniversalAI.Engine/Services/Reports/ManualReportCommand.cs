using System.Globalization;
using System.Text.RegularExpressions;

namespace UniversalAI.Services.Reports;

public enum ManualReportAction { Collect, ShowSaved }

public sealed record PendingManualReportCommand(ManualReportAction Action, string OriginalCommand);

internal sealed record ManualReportCommand(ManualReportAction Action, string OriginalCommand,
    DateOnly? FirstDay, DateOnly? LastDay, string? Error)
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Months = "января|февраля|марта|апреля|мая|июня|июля|августа|сентября|октября|ноября|декабря";
    private const string Month = "(?:" + Months + ")";
    private const string NamedDate = @"\d{1,2}\s+" + Month + @"(?:\s+\d{4})?";
    private const string Date = @"(?:\d{4}-\d{1,2}-\d{1,2}|\d{1,2}[./]\d{1,2}(?:[./]\d{4})?|" + NamedDate + ")";
    private const string DateEnd = @"(?!\d|[./]\d)";
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Regex ReportNoun = new(@"\b(?:сводк|отч[её]т)\w*\b", IgnoreCase);
    private static readonly Regex Collect = new(@"\b(?:собери(?:те)?|собрать|сохрани(?:те|ть)?|сформируй(?:те)?|сформировать|подготовь(?:те)?|создай(?:те)?|сделай(?:те)?)\b", IgnoreCase);
    private static readonly Regex Show = new(@"\b(?:покажи(?:те)?|открой(?:те)?|найди(?:те)?|выведи(?:те)?|дай(?:те)?|пришли(?:те)?)\b", IgnoreCase);
    private static readonly Regex Saved = new(@"\b(?:сохран[её]н\w*|последн\w*|готов\w*)\b", IgnoreCase);
    private static readonly Regex NoAction = new(@"^(?:как|зачем|почему|можно ли|могу ли я)\b|\bне\s+(?:(?:нужно|надо)\s+)?(?:собери|собрать|сохрани|сохранить|покажи|показать|открывай|собирай|собирать|сохраняй|сохранять|показывай)\b", IgnoreCase);
    private static readonly Regex RelativeDay = new(@"\b(позавчера|вчера|сегодня)\b", IgnoreCase);
    private static readonly Regex SharedMonthRange = new(@"(?<![\d.])(?:с\s+)?(?<first>\d{1,2})\s*(?:по|до|–|—|-)\s*(?<last>\d{1,2})\s+(?<month>" + Months + @")(?:\s+(?<year>\d{4}))?(?!\d)", IgnoreCase);
    private static readonly Regex Range = new(@"(?<![\d.])(?:с\s+)?(?<first>" + Date + @")\s*(?:по|до|–|—|-)\s*(?<last>" + Date + ")" + DateEnd, IgnoreCase);
    private static readonly Regex StandaloneDate = new(@"(?<![\d.])" + Date + DateEnd, IgnoreCase);
    private static readonly Regex OtherPeriod = new(@"\b(?:с|по|до)\s+\d|\b(?:за\s+(?:последн\w+\s+)?\d+|(?:прошл\w+|текущ\w+)\s+недел\w*)", IgnoreCase);
    private static readonly Regex PeriodOnlyPrefix = new(@"^(?:(?:за|с|период|да|давай|давайте|пожалуйста)\b[\s,]*)+", IgnoreCase);
    private static readonly Regex PeriodOnlySuffix = new(@"^[\s.,!?]*(?:(?:год[ау]?|г|пожалуйста|включительно)\b[\s.,!?]*)*$", IgnoreCase);

    internal static ManualReportCommand? Resolve(string content, PendingManualReportCommand? pending, DateOnly today)
    {
        string text = content.Trim();
        if (NoAction.IsMatch(text))
            return null;

        bool report = ReportNoun.IsMatch(text);
        ManualReportAction? action = report && Show.IsMatch(text) && Saved.IsMatch(text)
            ? ManualReportAction.ShowSaved
            : report && Collect.IsMatch(text) ? ManualReportAction.Collect : null;

        var period = ReadPeriod(text, today);
        if (action is { } requested)
            return new(requested, content, period.First, period.Last, period.Error);

        if (pending is not null && period.Found && IsPeriodOnly(text, period))
            return new(pending.Action, pending.OriginalCommand, period.First, period.Last, period.Error);
        return null;
    }

    private static bool IsPeriodOnly(string text, DateMatch period)
    {
        string prefix = text[..period.Index].Trim();
        return PeriodOnlyPrefix.Replace(prefix, "").Length == 0 &&
            PeriodOnlySuffix.IsMatch(text[period.End..]);
    }

    private static DateMatch ReadPeriod(string text, DateOnly today)
    {
        var match = SharedMonthRange.Match(text);
        if (match.Success)
        {
            string suffix = " " + match.Groups["month"].Value;
            if (match.Groups["year"].Success)
                suffix += " " + match.Groups["year"].Value;
            return MakePeriod(match, ParseDate(match.Groups["first"].Value + suffix, today.Year),
                ParseDate(match.Groups["last"].Value + suffix, today.Year));
        }

        match = Range.Match(text);
        if (match.Success)
            return MakePeriod(match, ParseDate(match.Groups["first"].Value, today.Year),
                ParseDate(match.Groups["last"].Value, today.Year));

        var singles = StandaloneDate.Matches(text);
        if (singles.Count == 1 && !OtherPeriod.IsMatch(text[..singles[0].Index]))
        {
            match = singles[0];
            var date = ParseDate(match.Value, today.Year);
            if (!RejectIncompleteRange(text, match))
                return MakePeriod(match, date, date);
        }

        var relative = RelativeDay.Matches(text);
        if (relative.Count == 1 && singles.Count == 0 && !OtherPeriod.IsMatch(text))
        {
            match = relative[0];
            int offset = match.Value.ToLowerInvariant() switch { "позавчера" => -2, "вчера" => -1, _ => 0 };
            var date = today.AddDays(offset);
            return MakePeriod(match, date, date);
        }

        if (singles.Count > 0 || relative.Count > 0 || OtherPeriod.IsMatch(text))
        {
            int index = singles.Count > 0 ? singles[0].Index : relative.Count > 0 ? relative[0].Index : OtherPeriod.Match(text).Index;
            return new(null, null, "Не удалось определить период. Укажите одну дату или полный диапазон.", index, text.Length);
        }
        return new(null, null, null, -1, -1);
    }

    private static bool RejectIncompleteRange(string text, Match match) =>
        Regex.IsMatch(text[..match.Index], @"\bс\s*$", IgnoreCase) ||
        Regex.IsMatch(text[(match.Index + match.Length)..], @"^\s*(?:по|до)\s+\d", IgnoreCase);

    private static DateOnly? ParseDate(string text, int year)
    {
        text = Regex.Replace(text.Trim(), @"\s+", " ");
        string[] numeric = ["yyyy-M-d", "d.M.yyyy", "d/M/yyyy"];
        if (DateOnly.TryParseExact(text, numeric, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        if (DateOnly.TryParseExact(text, "d MMMM yyyy", Russian, DateTimeStyles.None, out date))
            return date;
        if (DateOnly.TryParseExact($"{text}.{year:D4}", "d.M.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ||
            DateOnly.TryParseExact($"{text}/{year:D4}", "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ||
            DateOnly.TryParseExact($"{text} {year:D4}", "d MMMM yyyy", Russian, DateTimeStyles.None, out date))
            return date;
        return null;
    }

    private static DateMatch MakePeriod(Match match, DateOnly? first, DateOnly? last)
    {
        int end = match.Index + match.Length;
        if (first is null || last is null || first == DateOnly.MinValue || last == DateOnly.MaxValue)
            return new(null, null, "Некорректная дата или диапазон. Укажите даты ещё раз.", match.Index, end);
        if (first > last)
            return new(null, null, "Начальная дата позже конечной. Укажите период ещё раз.", match.Index, end);
        return new(first, last, null, match.Index, end);
    }

    private readonly record struct DateMatch(DateOnly? First, DateOnly? Last, string? Error, int Index, int End)
    {
        internal bool Found => Index >= 0;
    }
}
