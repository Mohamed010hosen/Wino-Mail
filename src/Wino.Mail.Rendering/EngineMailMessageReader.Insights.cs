using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Serilog;
using Wino.AI;
using Wino.Core.Domain;
using Wino.Core.Domain.Models.Reader;
using Wino.Tuval;
using Wino.Tuval.Extraction;
using Wino.Tuval.Primitives;

namespace Wino.Mail.Rendering;

public sealed partial class EngineMailMessageReader
{
    private const string FallbackDateLanguage = "en-US";
    private const int MaximumDateTimeGap = 5;

    private readonly LocalDateTextAnalyzer _dateAnalyzer = new();
    private MailReaderSession? _watchedReader;
    private MailInsights? _reportedInsights;
    private Func<DateTimeOffset?, AnalysisContext>? _analysisContextFactory;
    private DateTime _analysisReferenceLocal = DateTime.Now;
    private bool _showDates;

    /// <summary>
    /// Raised on the UI thread when the reader has analysed the shown message: its structured data and the dates in
    /// its text. Raised with <see cref="MailReaderInsights.Empty"/> when a message without analysis is shown.
    /// </summary>
    public event EventHandler<MailReaderInsights>? InsightsChanged;

    /// <summary>
    /// The device's regional format, then English: dates are written the way the user's region writes them, and English
    /// covers mail from services that only write English.
    /// </summary>
    private static IReadOnlyList<string> DateLanguages { get; } = CreateDateLanguages();

    private static string[] CreateDateLanguages()
    {
        var regional = DisplayCulture.Regional.Name;

        return string.IsNullOrEmpty(regional) || string.Equals(regional, FallbackDateLanguage, StringComparison.OrdinalIgnoreCase)
            ? [FallbackDateLanguage]
            : [regional, FallbackDateLanguage];
    }

    private InsightKinds ToInsightKinds(MailRenderingOptions? options)
    {
        var kinds = InsightKinds.None;

        if (options?.FindStructuredData == true)
            kinds |= InsightKinds.StructuredData;

        if (_showDates && _presentation.TextAnalyzer is not null)
            kinds |= InsightKinds.Dates;

        return kinds;
    }

    private void PrepareDateAnalysis(MailRenderingOptions? options)
    {
        _showDates = options?.FindDates == true;
        if (!_showDates)
        {
            _presentation.TextAnalyzer = null;
            _presentation.AnalysisContextFactory = null;
            return;
        }

        _analysisContextFactory ??= sent =>
        {
            // Dates without a year and times without a date use the message date as their day.
            var reference = sent?.LocalDateTime ?? DateTime.Now;
            _analysisReferenceLocal = reference;
            return CreateAnalysisContext(reference);
        };

        _presentation.AnalysisContextFactory = _analysisContextFactory;
        _presentation.TextAnalyzer = _dateAnalyzer;
    }

    private static AnalysisContext CreateAnalysisContext(DateTime reference)
    {
        var format = CultureInfo.CurrentCulture.DateTimeFormat;
        var uses24HourClock = format.ShortTimePattern.Contains('H');

        return new AnalysisContext(reference, TimeZoneInfo.Local.Id, uses24HourClock, format.FirstDayOfWeek, DateLanguages);
    }

    private void WatchInsights()
    {
        var reader = _view.Reader;
        if (ReferenceEquals(reader, _watchedReader))
            return;

        StopWatchingInsights();
        _watchedReader = reader;

        if (reader is null)
            return;

        reader.InsightsChanged += Reader_InsightsChanged;
        reader.TrackersChanged += Reader_TrackersChanged;

        // The pass may have finished before the session was watched.
        if (reader.Insights is not null)
            Reader_InsightsChanged(reader, EventArgs.Empty);
    }

    private void StopWatchingInsights()
    {
        _watchedReader?.InsightsChanged -= Reader_InsightsChanged;
        _watchedReader?.TrackersChanged -= Reader_TrackersChanged;
        _watchedReader = null;
    }

    private void Reader_InsightsChanged(object? sender, EventArgs e)
    {
        if (sender is not MailReaderSession reader || !ReferenceEquals(reader, _watchedReader))
            return;

        var insights = reader.Insights;
        if (ReferenceEquals(insights, _reportedInsights))
            return;

        _reportedInsights = insights;

        if (insights is null)
            return;

        Log.Debug("Reader insights: {StructuredCount} structured items, {DateCount} dates, limits {Limits}",
            insights.StructuredData.Count, insights.Dates.Count, string.Join(",", insights.LimitsHit));

        MailDetectedDate[] dates = _showDates ? ToDomainDates(insights.Dates) : [];
        if (dates.Length > 0)
            reader.HighlightRanges(dates.Select(date => insights.Dates[date.Index].Range).ToArray(), HighlightStyle.Underline);

        InsightsChanged?.Invoke(this, new MailReaderInsights(
            insights.StructuredData.Select(ToDomainItem).ToArray(),
            dates));
    }

    /// <summary>The date whose text is at <paramref name="x"/>, <paramref name="y"/> in view coordinates, if any.</summary>
    public MailDetectedDate? GetDateAt(double x, double y)
    {
        if (!_showDates || _view.Reader is not { Insights: { } insights } reader)
            return null;

        if (reader.HitTest(new PxPoint((float)x, (float)y)).Date is not { } date)
            return null;

        var index = IndexOf(insights.Dates, date);
        return index < 0 ? null : ToDomainDate(insights.Dates, index);
    }

    /// <summary>The date a context menu target names by its index, while the analysis that found it is still current.</summary>
    public MailDetectedDate? GetDate(int index)
        => _showDates && _view.Reader is { Insights: { } insights } && index >= 0 && index < insights.Dates.Count
            ? ToDomainDate(insights.Dates, index)
            : null;

    private static int IndexOf(IReadOnlyList<DetectedDate> dates, DetectedDate date)
    {
        for (var i = 0; i < dates.Count; i++)
        {
            if (ReferenceEquals(dates[i], date) || dates[i] == date)
                return i;
        }

        return -1;
    }

    private MailDetectedDate[] ToDomainDates(IReadOnlyList<DetectedDate> dates)
    {
        var result = new List<MailDetectedDate>(dates.Count);
        for (var i = 0; i < dates.Count; i++)
        {
            if (ToDomainDate(dates, i) is { } date)
                result.Add(date);
        }

        return result.ToArray();
    }

    /// <summary>A date with the time written next to it, or a time with its date; null when the entry resolves nothing.</summary>
    private MailDetectedDate? ToDomainDate(IReadOnlyList<DetectedDate> dates, int index)
    {
        var detected = dates[index];
        if (detected.Confidence < 0.5f)
            return null;

        switch (detected.Value)
        {
            case DateValue value:
                return new MailDetectedDate(index, value.Date, NeighbourTime(dates, index), !value.YearInferred, detected.Text);
            case TimeValue { Time: { } time }:
                if (NeighbourDate(dates, index) is { } date)
                    return new MailDetectedDate(index, date.Date, time, !date.YearInferred, detected.Text);

                return new MailDetectedDate(index, DateOnly.FromDateTime(_analysisReferenceLocal), time, true, detected.Text);
            default:
                return null;
        }
    }

    private static TimeOnly? NeighbourTime(IReadOnlyList<DetectedDate> dates, int index)
    {
        var detected = dates[index];
        if (index + 1 < dates.Count
            && dates[index + 1].Value is TimeValue { Time: { } next }
            && AreAdjacent(detected.Range.End, dates[index + 1].Range.Start))
        {
            return next;
        }

        if (index > 0
            && dates[index - 1].Value is TimeValue { Time: { } previous }
            && AreAdjacent(dates[index - 1].Range.End, detected.Range.Start))
        {
            return previous;
        }

        return null;
    }

    private static DateValue? NeighbourDate(IReadOnlyList<DetectedDate> dates, int index)
    {
        var detected = dates[index];
        if (index + 1 < dates.Count
            && dates[index + 1].Value is DateValue next
            && AreAdjacent(detected.Range.End, dates[index + 1].Range.Start))
        {
            return next;
        }

        if (index > 0
            && dates[index - 1].Value is DateValue previous
            && AreAdjacent(dates[index - 1].Range.End, detected.Range.Start))
        {
            return previous;
        }

        return null;
    }

    private static bool AreAdjacent(int firstEnd, int secondStart)
        => secondStart >= firstEnd && secondStart - firstEnd <= MaximumDateTimeGap;

    private static MailStructuredItem ToDomainItem(StructuredItem item)
        => new(item.Type, item.Properties.Select(static property => new MailStructuredProperty(property.Name, ToDomainValue(property.Value))).ToArray());

    private static MailStructuredValue ToDomainValue(StructuredValue value) => value switch
    {
        StructuredValue.Text text => new MailStructuredText(text.Value),
        StructuredValue.Number number => new MailStructuredNumber(number.Value),
        StructuredValue.Boolean boolean => new MailStructuredBoolean(boolean.Value),
        StructuredValue.Item item => ToDomainItem(item.Value),
        StructuredValue.List list => new MailStructuredList(list.Values.Select(ToDomainValue).ToArray()),
        _ => new MailStructuredText(string.Empty)
    };

    private void ResetInsights()
    {
        _reportedInsights = null;
        InsightsChanged?.Invoke(this, MailReaderInsights.Empty);
    }
}
