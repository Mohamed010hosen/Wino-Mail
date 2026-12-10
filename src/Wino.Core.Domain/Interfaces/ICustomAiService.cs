#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Wino.Mail.Contracts.Content;

namespace Wino.Core.Domain.Interfaces;

/// <summary>
/// Translation and summaries through the user's own AI provider (a ChatGPT account or an OpenAI-compatible
/// endpoint) instead of the Wino Intelligence subscription.
/// </summary>
public interface ICustomAiService
{
    /// <summary>A custom provider is selected and can authenticate (a saved key or a ChatGPT sign-in).</summary>
    bool IsActive { get; }

    bool HasApiKey { get; }

    void SetApiKey(string? apiKey);

    bool IsChatGptSignedIn { get; }

    /// <summary>The signed-in ChatGPT account's email, when known.</summary>
    string? ChatGptAccountName { get; }

    /// <summary>Opens the browser for Sign in with ChatGPT and waits for the local callback.</summary>
    Task SignInWithChatGptAsync(CancellationToken cancellationToken = default);

    void SignOutChatGpt();

    /// <summary>The model requests use for the selected provider.</summary>
    string GetEffectiveModel();

    /// <summary>Model ids the selected provider offers to this key or account.</summary>
    Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken = default);

    Task<string> SummarizeAsync(IReadOnlyList<MailContentSegment> segments, string language, CancellationToken cancellationToken = default);

    Task<MailTranslationResult> TranslateAsync(IReadOnlyList<MailContentSegment> segments, string? sourceLanguage, string targetLanguage, CancellationToken cancellationToken = default);

    /// <summary>Sends a tiny request and returns the model's reply, throwing with the provider's error on failure.</summary>
    Task<string> TestAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// One instruction/answer exchange whose reply must be JSON. Used where the app needs structured
    /// output from the user's own provider rather than prose, such as mail classification.
    /// </summary>
    Task<string> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default);
}
