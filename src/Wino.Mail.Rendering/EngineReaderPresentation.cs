using System;
using Wino.AI;
using Wino.Tuval;
using Wino.Tuval.Primitives;
using Wino.Tuval.Theme;

namespace Wino.Mail.Rendering;

/// <summary>
/// Theme, typography and viewport of one reader view. A load takes them through <see cref="CreateOptions"/>;
/// <see cref="ApplyTo"/> moves a view that already shows a message to the current values. The head reports the
/// system's high contrast state through <see cref="IsHighContrast"/>.
/// </summary>
public sealed class EngineReaderPresentation
{
    private const string DefaultFontFamily = "Segoe UI";
    private const float DefaultFontSizePx = 15;

    private bool _isHighContrast;

    public bool IsDark { get; set; }

    public DarkModeMethod Method { get; set; }

    public string FontFamily { get; private set; } = DefaultFontFamily;

    public float FontSizePx { get; private set; } = DefaultFontSizePx;

    /// <summary>The viewport a load starts with; a phone head sets its screen size here.</summary>
    public ViewportOptions Viewport { get; set; } = new() { Fit = FitMode.ReflowThenShrink };

    public bool IsHighContrast
    {
        get => _isHighContrast;
        set
        {
            if (_isHighContrast == value)
                return;

            _isHighContrast = value;
            HighContrastChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Raised on the UI thread when the system turns high contrast on or off.</summary>
    public event EventHandler? HighContrastChanged;

    public void SetTypography(string? fontFamily, double fontSize)
    {
        FontFamily = ResolveFontFamily(fontFamily);
        FontSizePx = fontSize is > 0 and < 200 ? (float)fontSize : DefaultFontSizePx;
    }

    private static string ResolveFontFamily(string? fontFamily)
    {
        var isWindows = OperatingSystem.IsWindows();
        string? fallback = null;

        foreach (var part in (fontFamily ?? string.Empty).Split(',', StringSplitOptions.TrimEntries))
        {
            var family = part.Trim().Trim('"', '\'').Trim();
            if (family.Length == 0)
                continue;

            var key = family.ToLowerInvariant();
            if (isWindows && key == "helvetica neue")
            {
                fallback ??= "Segoe UI";
                continue;
            }

            if (key is "serif" or "sans-serif" or "monospace" or "cursive" or "fantasy"
                or "system-ui" or "-apple-system" or "blinkmacsystemfont"
                or "ui-serif" or "ui-sans-serif" or "ui-monospace" or "ui-rounded"
                or "emoji" or "math" or "fangsong")
            {
                fallback ??= isWindows ? MapWindowsFont(key) : family;
                continue;
            }

            return family;
        }

        return fallback ?? DefaultFontFamily;
    }

    private static string MapWindowsFont(string family) => family switch
    {
        "serif" => "Georgia",
        "monospace" => "Consolas",
        _ => "Segoe UI"
    };

    // Found dates are marked like Outlook marks them: a dashed blue line, which reads as neither a link nor a spelling mark.
    private static readonly Rgba FoundItemLineLight = new(15, 108, 189, 255);
    private static readonly Rgba FoundItemLineDark = new(71, 158, 245, 255);

    public ThemeOptions CreateTheme() => new()
    {
        IsDark = IsDark,
        Method = Method,
        ForcedColors = IsHighContrast,
        Adaptive = IsDark && !IsHighContrast && Method == DarkModeMethod.Adaptive
            ? new AdaptiveColorOptions
            {
                MinimumContrast = 5.5f,
                ReplacedBackdropContrast = 6f,
                KeepImageBackdrop = true
            }
            : AdaptiveColorOptions.Default,
        HighlightUnderlineColor = IsDark ? FoundItemLineDark : FoundItemLineLight,
        HighlightUnderlineDashed = true
    };

    /// <summary>The system's font scale (Android, iOS Dynamic Type): the mail's text is zoomed by it. 1 on Windows.</summary>
    public float TextScale { get; set; } = 1;

    public TypographyOptions CreateTypography() => new(FontFamily, FontSizePx) { TextScale = TextScale };

    /// <summary>What the reader looks for after a message is drawn.</summary>
    public InsightKinds Insights { get; set; }

    /// <summary>The analyzer that finds dates in the text; null finds none. Keep one instance: another one analyses the message again.</summary>
    public ITextAnalyzer? TextAnalyzer { get; set; }

    /// <summary>"Now" for the analyzer from the message's Date header. Keep one instance, as for <see cref="TextAnalyzer"/>.</summary>
    public Func<DateTimeOffset?, AnalysisContext>? AnalysisContextFactory { get; set; }

    public ReaderOptions CreateOptions() => new()
    {
        Theme = CreateTheme(),
        Typography = CreateTypography(),
        Viewport = Viewport,
        BackgroundUpdates = true,
        Insights = Insights,
        TextAnalyzer = TextAnalyzer,
        AnalysisContextFactory = AnalysisContextFactory
    };

    public void ApplyTo(IMailView view)
    {
        if (view.Reader is not { } reader)
            return;

        var theme = CreateTheme();
        if (reader.Theme != theme)
            reader.Theme = theme;

        var typography = CreateTypography();
        if (reader.Typography != typography)
            reader.Typography = typography;

        if (!ReferenceEquals(reader.AnalysisContextFactory, AnalysisContextFactory))
            reader.AnalysisContextFactory = AnalysisContextFactory;

        if (!ReferenceEquals(reader.TextAnalyzer, TextAnalyzer))
            reader.TextAnalyzer = TextAnalyzer;

        if (reader.InsightKinds != Insights)
            reader.InsightKinds = Insights;
    }
}
