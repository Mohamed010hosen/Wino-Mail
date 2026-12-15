using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Wino.AI;

namespace Wino.Mail.Rendering;

/// <summary>
/// Marks only explicit dates and clock times in the text (month names, ISO and regional numeric dates, and times)
/// and never guesses a date from unrelated numbers.
/// </summary>
// Personal build: explicit date fallback for the reader when no on-device model is installed.
internal sealed partial class LocalDateTextAnalyzer : ITextAnalyzer
{
    private const float Confidence = 0.9f;
    private const int MaximumTextLength = 32_768;
    private const int MaximumCandidates = 128;

    public ValueTask<TextAnalysis> AnalyzeAsync(TextAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrEmpty(request.Text) || cancellationToken.IsCancellationRequested)
            return new ValueTask<TextAnalysis>(TextAnalysis.Empty);

        var text = request.Text;
        var scan = NormalizeDigits(text.Length <= MaximumTextLength ? text : text[..MaximumTextLength]);
        var context = request.Context;
        var languages = context.PreferredLanguages;
        var reference = context.ReferenceLocal;
        var candidates = new List<Candidate>();

        CollectMonthDates(scan, languages, reference, candidates);
        CollectNumberDates(scan, languages, candidates);
        CollectTimes(scan, candidates);

        if (candidates.Count == 0)
            return new ValueTask<TextAnalysis>(TextAnalysis.Empty);

        candidates.Sort(static (first, second) =>
        {
            var byStart = first.Start.CompareTo(second.Start);
            return byStart != 0 ? byStart : second.Length.CompareTo(first.Length);
        });

        var entities = new List<TextEntity>(candidates.Count);
        var lastEnd = -1;
        foreach (var candidate in candidates)
        {
            var end = candidate.Start + candidate.Length;
            if (candidate.Start < lastEnd || end > scan.Length)
                continue;

            var value = text[candidate.Start..end];
            entities.Add(new TextEntity(candidate.Start, end, candidate.Kind, value, candidate.Normalized, Confidence, candidate.Value));
            lastEnd = end;
        }

        if (entities.Count == 0)
            return new ValueTask<TextAnalysis>(TextAnalysis.Empty);

        var analysis = new TextAnalysis(entities, TextIntent.None, Array.Empty<TextSignal>(), string.Empty, string.Empty);
        return new ValueTask<TextAnalysis>(analysis);
    }

    // Keep offsets identical to the rendered mail, including when the user selects Arabic digits.
    private static string NormalizeDigits(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('٠', '٩') && !text.AsSpan().ContainsAnyInRange('۰', '۹'))
            return text;

        return string.Create(text.Length, text, static (output, input) =>
        {
            for (var i = 0; i < input.Length; i++)
            {
                output[i] = input[i] switch
                {
                    >= '٠' and <= '٩' => (char)('0' + input[i] - '٠'),
                    >= '۰' and <= '۹' => (char)('0' + input[i] - '۰'),
                    _ => input[i]
                };
            }
        });
    }

    private static void CollectMonthDates(string text, IReadOnlyList<string> languages, DateTime reference, List<Candidate> results)
    {
        var months = CreateMonthNames(languages).GetAlternateLookup<ReadOnlySpan<char>>();

        var index = 0;
        while (index < text.Length && results.Count < MaximumCandidates)
        {
            if (!char.IsLetter(text[index]))
            {
                index++;
                continue;
            }

            var wordStart = index;
            while (index < text.Length && char.IsLetter(text[index]))
                index++;

            var wordEnd = index;
            if (!months.TryGetValue(text.AsSpan(wordStart, wordEnd - wordStart), out var month))
                continue;

            if (TryReadMonthFirst(text, wordStart, wordEnd, out var first))
            {
                AddMonthDate(first, month, reference, results);
                continue;
            }

            if (TryReadDayFirst(text, wordStart, wordEnd, out var second))
                AddMonthDate(second, month, reference, results);
        }
    }

    private static void AddMonthDate(DateText match, int month, DateTime reference, List<Candidate> results)
    {
        if (!TryCreateDate(match.Year ?? reference.Year, month, match.Day, out var date))
            return;

        var hasYear = match.Year is not null;
        results.Add(new Candidate(
            match.Start,
            match.End - match.Start,
            EntityKind.Date,
            new DateValue(date, DateModifier.None, YearInferred: !hasYear, Ambiguous: false),
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }

    private static bool TryReadMonthFirst(string text, int monthStart, int monthEnd, out DateText match)
    {
        match = default;
        var pos = monthEnd;
        if (pos < text.Length && text[pos] == '.')
            pos++;

        if (!SkipSpaces(text, ref pos))
            return false;

        if (!TryReadDay(text, ref pos, out var day))
            return false;

        var end = pos;
        if (TryReadOptionalYear(text, pos, out var yearEnd, out var year))
            end = yearEnd;

        if (!HasBoundaryBefore(text, monthStart) || !HasBoundaryAfter(text, end))
            return false;

        match = new DateText(monthStart, end, day, year);
        return true;
    }

    private static bool TryReadDayFirst(string text, int monthStart, int monthEnd, out DateText match)
    {
        match = default;
        var pos = monthStart;
        if (pos == 0 || text[pos - 1] is not (' ' or '\t'))
            return false;

        pos--;
        while (pos > 0 && text[pos - 1] is (' ' or '\t'))
            pos--;

        if (pos >= 2 && IsOrdinal(text.AsSpan(pos - 2, 2)))
            pos -= 2;

        var digitEnd = pos;
        while (pos > 0 && text[pos - 1] is >= '0' and <= '9' && digitEnd - pos < 2)
            pos--;

        if (pos == digitEnd || (pos > 0 && text[pos - 1] is >= '0' and <= '9'))
            return false;

        if (!int.TryParse(text.AsSpan(pos, digitEnd - pos), NumberStyles.None, CultureInfo.InvariantCulture, out var day) || day is < 1 or > 31)
            return false;

        var dayStart = pos;
        if (!HasBoundaryBefore(text, dayStart))
            return false;

        var end = monthEnd;
        if (end < text.Length && text[end] == '.')
            end++;

        if (TryReadOptionalYear(text, end, out var yearEnd, out var year))
            end = yearEnd;

        if (!HasBoundaryAfter(text, end))
            return false;

        match = new DateText(dayStart, end, day, year);
        return true;
    }

    private static bool TryReadDay(string text, ref int pos, out int day)
    {
        day = 0;
        if (pos >= text.Length || text[pos] is < '0' or > '9')
            return false;

        var start = pos;
        while (pos < text.Length && text[pos] is >= '0' and <= '9' && pos - start < 2)
            pos++;

        if (pos < text.Length && text[pos] is >= '0' and <= '9')
            return false;

        if (!int.TryParse(text.AsSpan(start, pos - start), NumberStyles.None, CultureInfo.InvariantCulture, out day) || day is < 1 or > 31)
            return false;

        if (pos < text.Length && char.IsLetter(text[pos]))
        {
            if (pos + 1 < text.Length && IsOrdinal(text.AsSpan(pos, 2)))
                pos += 2;
            else
                return false;
        }

        return true;
    }

    private static bool TryReadOptionalYear(string text, int pos, out int end, out int? year)
    {
        end = pos;
        year = null;
        var start = pos;
        var skipped = SkipSpaces(text, ref pos);

        if (pos < text.Length && text[pos] is ',' or '،')
        {
            skipped = true;
            pos++;
            SkipSpaces(text, ref pos);
        }

        if (!skipped || pos + 4 > text.Length)
            return false;

        for (var i = 0; i < 4; i++)
        {
            if (text[pos + i] is < '0' or > '9')
                return false;
        }

        if (pos + 4 < text.Length && char.IsLetterOrDigit(text[pos + 4]))
            return false;

        if (!int.TryParse(text.AsSpan(pos, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 1 or > 9999)
            return false;

        year = value;
        end = pos + 4;
        return end > start;
    }

    private static bool SkipSpaces(string text, ref int pos)
    {
        var start = pos;
        while (pos < text.Length && text[pos] is ' ' or '\t')
            pos++;

        return pos > start;
    }

    private static bool HasBoundaryBefore(string text, int index) => index == 0 || !char.IsLetterOrDigit(text[index - 1]);

    private static bool HasBoundaryAfter(string text, int end) => end >= text.Length || !char.IsLetterOrDigit(text[end]);

    private static bool HasNumberDateBoundaryBefore(string text, int index)
    {
        if (index == 0)
            return true;

        var previous = text[index - 1];
        if (char.IsLetterOrDigit(previous) || previous == '_')
            return false;

        return previous is not ('-' or '/' or '.') || index < 2 || !char.IsLetterOrDigit(text[index - 2]);
    }

    private static bool HasNumberDateBoundaryAfter(string text, int end)
    {
        if (end >= text.Length)
            return true;

        var next = text[end];
        if (char.IsLetterOrDigit(next) || next == '_')
            return false;

        return next is not ('-' or '/' or '.') || end + 1 >= text.Length || !char.IsLetterOrDigit(text[end + 1]);
    }

    private static bool IsOrdinal(ReadOnlySpan<char> value)
        => value.Equals("st", StringComparison.OrdinalIgnoreCase)
           || value.Equals("nd", StringComparison.OrdinalIgnoreCase)
           || value.Equals("rd", StringComparison.OrdinalIgnoreCase)
           || value.Equals("th", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, int> CreateMonthNames(IReadOnlyList<string> languages)
    {
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages)
        {
            CultureInfo culture;
            try
            {
                culture = CultureInfo.GetCultureInfo(language);
            }
            catch (CultureNotFoundException)
            {
                continue;
            }

            var format = culture.DateTimeFormat;
            if (format.Calendar is not GregorianCalendar)
                continue;

            foreach (var labels in new[] { format.MonthNames, format.AbbreviatedMonthNames, format.MonthGenitiveNames, format.AbbreviatedMonthGenitiveNames })
            {
                for (var month = 1; month <= 12; month++)
                    AddMonthName(names, labels[month - 1], month);
            }
        }

        return names;
    }

    private static void AddMonthName(Dictionary<string, int> names, string? value, int month)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        var name = value.Trim().TrimEnd('.');
        if (name.Length > 0)
            names.TryAdd(name, month);
    }

    private static void CollectNumberDates(string text, IReadOnlyList<string> languages, List<Candidate> results)
    {
        foreach (Match match in IsoDate().Matches(text))
        {
            if (results.Count >= MaximumCandidates)
                return;

            if (!HasNumberDateBoundaryBefore(text, match.Index) || !IsIsoDateBoundaryAfter(text, match.Index + match.Length))
                continue;

            if (!TryReadNumber(match.Groups["y"].ValueSpan, out var year)
                || !TryReadNumber(match.Groups["m"].ValueSpan, out var month)
                || !TryReadNumber(match.Groups["d"].ValueSpan, out var day))
            {
                continue;
            }

            if (!TryCreateDate(year, month, day, out var date))
                continue;

            results.Add(new Candidate(
                match.Index,
                match.Length,
                EntityKind.Date,
                new DateValue(date, DateModifier.None, YearInferred: false, Ambiguous: false),
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        var orders = GetDateOrders(languages);
        foreach (Match match in NumericDate().Matches(text))
        {
            if (results.Count >= MaximumCandidates)
                return;

            if (!HasNumberDateBoundaryBefore(text, match.Index) || !HasNumberDateBoundaryAfter(text, match.Index + match.Length))
                continue;

            if (!TryReadNumber(match.Groups["a"].ValueSpan, out var first)
                || !TryReadNumber(match.Groups["b"].ValueSpan, out var second)
                || !TryReadNumber(match.Groups["y"].ValueSpan, out var year))
            {
                continue;
            }

            foreach (var monthFirst in orders)
            {
                var month = monthFirst ? first : second;
                var day = monthFirst ? second : first;
                if (!TryCreateDate(year, month, day, out var date))
                    continue;

                var ambiguous = first <= 12 && second <= 12;
                results.Add(new Candidate(
                    match.Index,
                    match.Length,
                    EntityKind.Date,
                    new DateValue(date, DateModifier.None, YearInferred: false, Ambiguous: ambiguous),
                    date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                break;
            }
        }
    }

    private static void CollectTimes(string text, List<Candidate> results)
    {
        foreach (Match match in ColonTime().Matches(text))
        {
            if (results.Count >= MaximumCandidates)
                return;

            if (!HasTimeStartBoundary(text, match.Index))
                continue;

            if (!TryReadNumber(match.Groups["h"].ValueSpan, out var hour)
                || !TryReadNumber(match.Groups["m"].ValueSpan, out var minute))
            {
                continue;
            }

            var second = 0;
            if (match.Groups["s"].Success && !TryReadNumber(match.Groups["s"].ValueSpan, out second))
                continue;

            if (match.Groups["ap"].Success)
            {
                if (hour is < 1 or > 12)
                    continue;

                var isPm = match.Groups["ap"].Value is "p" or "P" or "م";
                if (isPm && hour < 12)
                    hour += 12;
                else if (!isPm && hour == 12)
                    hour = 0;
            }
            else if (hour > 23)
            {
                continue;
            }

            if (minute > 59 || second > 59)
                continue;

            AddTime(match, hour, minute, second, results);
        }

        foreach (Match match in HourAmPm().Matches(text))
        {
            if (results.Count >= MaximumCandidates)
                return;

            if (!TryReadNumber(match.Groups["h"].ValueSpan, out var hour) || hour is < 1 or > 12)
                continue;

            var isPm = match.Groups["ap"].Value is "p" or "P" or "م";
            if (isPm && hour < 12)
                hour += 12;
            else if (!isPm && hour == 12)
                hour = 0;

            AddTime(match, hour, 0, 0, results);
        }
    }

    private static void AddTime(Match match, int hour, int minute, int second, List<Candidate> results)
    {
        var time = new TimeOnly(hour, minute, second);
        results.Add(new Candidate(
            match.Index,
            match.Length,
            EntityKind.Time,
            new TimeValue(time, Part: null, AmPmInferred: false),
            time.ToString("HH:mm", CultureInfo.InvariantCulture)));
    }

    private static bool HasTimeStartBoundary(string text, int index)
    {
        if (index == 0)
            return true;

        var previous = text[index - 1];
        if (char.IsDigit(previous) || previous is ':' or '+' or '-')
            return false;

        if (!char.IsLetter(previous))
            return true;

        return previous is 'T' or 't' && index >= 2 && char.IsAsciiDigit(text[index - 2]);
    }

    private static bool IsIsoDateBoundaryAfter(string text, int end)
    {
        if (end >= text.Length)
            return true;

        var next = text[end];
        if (!char.IsLetterOrDigit(next))
            return true;

        return next is 'T' or 't' && end + 1 < text.Length && char.IsAsciiDigit(text[end + 1]);
    }

    private static bool TryReadNumber(ReadOnlySpan<char> value, out int number)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static bool TryCreateDate(int year, int month, int day, out DateOnly date)
    {
        date = default;
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            return false;

        date = new DateOnly(year, month, day);
        return true;
    }

    private static bool[] GetDateOrders(IReadOnlyList<string> languages)
    {
        var orders = new List<bool>(2);
        foreach (var language in languages)
        {
            CultureInfo culture;
            try
            {
                culture = CultureInfo.GetCultureInfo(language);
            }
            catch (CultureNotFoundException)
            {
                continue;
            }

            var pattern = culture.DateTimeFormat.ShortDatePattern;
            var month = pattern.IndexOf('M', StringComparison.Ordinal);
            var day = pattern.IndexOf('d', StringComparison.Ordinal);
            if (month < 0 || day < 0)
                continue;

            var monthFirst = month < day;
            if (!orders.Contains(monthFirst))
                orders.Add(monthFirst);
        }

        if (orders.Count == 0)
            orders.Add(true);

        return orders.ToArray();
    }

    [GeneratedRegex(@"(?<![0-9\p{L}])(?<y>[0-9]{4})-(?<m>[0-9]{2})-(?<d>[0-9]{2})(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"(?<![0-9\p{L}])(?<a>[0-9]{1,2})(?<sep>[/.-])(?<b>[0-9]{1,2})\k<sep>(?<y>[0-9]{4})(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex NumericDate();

    [GeneratedRegex(@"(?<![0-9:])(?<h>[0-9]{1,2}):(?<m>[0-5][0-9])(?::(?<s>[0-5][0-9]))?(?:[ \t]*(?:(?<ap>[ap])\.?[ \t]*m\.?|(?<ap>[صم])))?(?:[zZ])?(?![\p{L}\p{N}:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColonTime();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<h>1[0-2]|0?[1-9])[ \t]*(?:(?<ap>[ap])\.?[ \t]*m\.?|(?<ap>[صم]))(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HourAmPm();

    private readonly record struct DateText(int Start, int End, int Day, int? Year);

    private readonly record struct Candidate(int Start, int Length, EntityKind Kind, EntityValue Value, string Normalized);
}
