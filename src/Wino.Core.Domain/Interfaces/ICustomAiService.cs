#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Wino.Mail.Contracts.Content;

namespace Wino.Core.Domain.Interfaces;

/// <summary>
/// Translation and summaries through the user's own AI provider (Gemini or an OpenAI-compatible endpoint)
/// instead of the Wino Intelligence subscription.
/// </summary>
public interface ICustomAiService
{
    /// <summary>A custom provider is selected and has an API key.</summary>
    bool IsActive { get; }

    bool HasApiKey { get; }

    void SetApiKey(string? apiKey);

    /// <summary>The base URL requests go to for the selected provider.</summary>
    string GetEffectiveBaseUrl();

    /// <summary>The model requests use for the selected provider.</summary>
    string GetEffectiveModel();

    Task<string> SummarizeAsync(IReadOnlyList<MailContentSegment> segments, string language, CancellationToken cancellationToken = default);

    Task<MailTranslationResult> TranslateAsync(IReadOnlyList<MailContentSegment> segments, string? sourceLanguage, string targetLanguage, CancellationToken cancellationToken = default);

    /// <summary>Sends a tiny request and returns the model's reply, throwing with the provider's error on failure.</summary>
    Task<string> TestAsync(CancellationToken cancellationToken = default);
}
