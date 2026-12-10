#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Mail.Contracts.Content;
using Wino.Services.Security;

namespace Wino.Services;

/// <summary>
/// Calls an OpenAI-compatible chat completions endpoint with the user's own key. Gemini is served through
/// Google's OpenAI-compatible endpoint, so both providers share this client.
/// </summary>
public sealed class CustomAiService(
    IPreferencesService preferencesService,
    IApplicationConfiguration configuration,
    ISecretProtector protector,
    ISecureItemStore? secureItemStore = null) : ICustomAiService
{
    public const string GeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai/";
    public const string GeminiDefaultModel = "gemini-3.8-flash";
    public const string OpenAIDefaultBaseUrl = "https://api.openai.com/v1/";
    public const string OpenAIDefaultModel = "gpt-4o-mini";

    private const string KeyScope = "custom-ai";
    private const int MaximumBatchCharacters = 6_000;
    private const int MaximumBatchSegments = 60;
    private const int MaximumParallelBatches = 3;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    private ISecureItemStore? _store = secureItemStore;

    // Created on first use: the data folder path is only known after app startup configures it.
    private ISecureItemStore Store => _store ??= new ProtectedFileSecureItemStore(
        Path.Combine(configuration.ApplicationDataFolderPath, "credentials", "custom-ai"), protector);

    private static string KeyAccount(AiProviderKind kind) => kind.ToString();

    public bool IsActive => preferencesService.AiProvider != AiProviderKind.Wino && HasApiKey;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ReadApiKey(preferencesService.AiProvider));

    public void SetApiKey(string? apiKey)
    {
        var kind = preferencesService.AiProvider;
        if (kind == AiProviderKind.Wino)
            return;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Store.Delete(KeyScope, KeyAccount(kind));
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(apiKey.Trim());
        try
        {
            Store.Write(KeyScope, KeyAccount(kind), bytes);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private string? ReadApiKey(AiProviderKind kind)
    {
        if (kind == AiProviderKind.Wino)
            return null;

        try
        {
            var bytes = Store.Read(KeyScope, KeyAccount(kind));
            if (bytes is null)
                return null;

            try
            {
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        catch (Exception)
        {
            // A key protected for another user or machine cannot be read; the user enters it again.
            return null;
        }
    }

    public string GetEffectiveBaseUrl()
    {
        if (preferencesService.AiProvider == AiProviderKind.Gemini)
            return GeminiBaseUrl;

        var configured = preferencesService.CustomAiBaseUrl;
        return string.IsNullOrWhiteSpace(configured) ? OpenAIDefaultBaseUrl : configured;
    }

    public string GetEffectiveModel()
    {
        var configured = preferencesService.CustomAiModel;
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        return preferencesService.AiProvider == AiProviderKind.Gemini ? GeminiDefaultModel : OpenAIDefaultModel;
    }

    public async Task<string> SummarizeAsync(IReadOnlyList<MailContentSegment> segments, string language, CancellationToken cancellationToken = default)
    {
        var body = string.Join("\n\n", segments.Select(segment => segment.Text));
        var system =
            "You summarize emails for a busy reader. " +
            $"Write the summary in the language whose BCP-47 code is \"{language}\", whatever language the email is in. " +
            "Give 2 to 5 short lines, each starting with \"• \", covering who wants what, key facts, dates, amounts and any action the reader must take. " +
            "Plain text only: no markdown, no headings, no preamble.";

        var reply = await CompleteAsync(system, body, jsonResponse: false, cancellationToken).ConfigureAwait(false);
        return reply.Trim();
    }

    public async Task<MailTranslationResult> TranslateAsync(
        IReadOnlyList<MailContentSegment> segments,
        string? sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        if (segments.Count == 0)
            throw new InvalidOperationException("The message has no text to translate.");

        var batches = CreateBatches(segments);
        var results = new TranslationBatchResponse?[batches.Count];

        using var gate = new SemaphoreSlim(MaximumParallelBatches);
        await Task.WhenAll(batches.Select(async (batch, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await TranslateBatchAsync(batch, sourceLanguage, targetLanguage, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in results.Where(result => result?.Translations is not null).SelectMany(result => result!.Translations!))
        {
            if (!string.IsNullOrEmpty(item.Id) && item.Text is not null)
                translated[item.Id] = item.Text;
        }

        // A segment the model skipped keeps its original text, so the message never loses content.
        var translations = segments
            .Select(segment => new MailTranslation(segment.Id, translated.TryGetValue(segment.Id, out var text) ? text : segment.Text))
            .ToList();

        var detected = results.Select(result => result?.DetectedSourceLanguage).FirstOrDefault(code => !string.IsNullOrWhiteSpace(code))
                       ?? sourceLanguage
                       ?? "auto";

        return new MailTranslationResult(detected, translations);
    }

    public Task<string> TestAsync(CancellationToken cancellationToken = default)
        => CompleteAsync("Reply with the single word OK.", "Test", jsonResponse: false, cancellationToken);

    private async Task<TranslationBatchResponse?> TranslateBatchAsync(
        IReadOnlyList<MailContentSegment> batch,
        string? sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        var system =
            "You translate email text segments. " +
            $"Translate every segment into the language whose BCP-47 code is \"{targetLanguage}\"" +
            (string.IsNullOrWhiteSpace(sourceLanguage) ? ", detecting the source language yourself. " : $" from \"{sourceLanguage}\". ") +
            "Segments contain markers like ⟦p1⟧, ⟦i2⟧ and ⟦/i2⟧: copy every marker unchanged and keep each ⟦iN⟧...⟦/iN⟧ pair around the translated words it wraps. " +
            "Keep names, email addresses, URLs, numbers and codes unchanged. A segment already in the target language is returned as is. " +
            "Answer with JSON only, exactly: {\"detected_source_language\":\"<BCP-47 code>\",\"translations\":[{\"id\":\"<segment id>\",\"text\":\"<translation>\"}]} " +
            "with one entry per input segment and the same ids.";

        var input = JsonSerializer.Serialize(
            batch.Select(segment => new TranslationSegment { Id = segment.Id, Text = segment.Text }).ToList(),
            CustomAiJsonContext.Default.ListTranslationSegment);

        var reply = await CompleteAsync(system, input, jsonResponse: true, cancellationToken).ConfigureAwait(false);
        var json = ExtractJsonObject(reply);

        try
        {
            return JsonSerializer.Deserialize(json, CustomAiJsonContext.Default.TranslationBatchResponse);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The AI provider returned a translation that could not be read. Try again or choose another model.");
        }
    }

    private static List<IReadOnlyList<MailContentSegment>> CreateBatches(IReadOnlyList<MailContentSegment> segments)
    {
        var batches = new List<IReadOnlyList<MailContentSegment>>();
        var current = new List<MailContentSegment>();
        var length = 0;

        foreach (var segment in segments)
        {
            if (current.Count > 0 && (length + segment.Text.Length > MaximumBatchCharacters || current.Count >= MaximumBatchSegments))
            {
                batches.Add(current);
                current = [];
                length = 0;
            }

            current.Add(segment);
            length += segment.Text.Length;
        }

        if (current.Count > 0)
            batches.Add(current);

        return batches;
    }

    private static string ExtractJsonObject(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        return start >= 0 && end > start ? reply[start..(end + 1)] : reply;
    }

    private async Task<string> CompleteAsync(string system, string user, bool jsonResponse, CancellationToken cancellationToken)
    {
        var kind = preferencesService.AiProvider;
        var apiKey = ReadApiKey(kind);
        if (kind == AiProviderKind.Wino || string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Add an API key for the selected AI provider in Settings → Wino Intelligence.");

        var request = new ChatCompletionRequest
        {
            Model = GetEffectiveModel(),
            Temperature = 0.2,
            Messages =
            [
                new ChatMessage { Role = "system", Content = system },
                new ChatMessage { Role = "user", Content = user },
            ],
            ResponseFormat = jsonResponse ? new ResponseFormat { Type = "json_object" } : null,
        };

        var reply = await SendAsync(request, apiKey, cancellationToken).ConfigureAwait(false);

        // Some OpenAI-compatible servers reject response_format; retry once without it.
        if (reply.StatusCode == 400 && jsonResponse && reply.Error?.Contains("response_format", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.ResponseFormat = null;
            reply = await SendAsync(request, apiKey, cancellationToken).ConfigureAwait(false);
        }

        if (reply.Error is not null)
            throw new InvalidOperationException(reply.Error);

        return reply.Content ?? string.Empty;
    }

    private async Task<(int StatusCode, string? Content, string? Error)> SendAsync(ChatCompletionRequest request, string apiKey, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(new Uri(EnsureTrailingSlash(GetEffectiveBaseUrl())), "chat/completions");
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(request, CustomAiJsonContext.Default.ChatCompletionRequest),
                Encoding.UTF8,
                "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await Http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        ChatCompletionResponse? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize(body, CustomAiJsonContext.Default.ChatCompletionResponse);
        }
        catch (JsonException)
        {
        }

        if (!response.IsSuccessStatusCode)
        {
            var detail = parsed?.Error?.Message;
            if (string.IsNullOrWhiteSpace(detail))
                detail = body.Length > 300 ? body[..300] : body;
            return ((int)response.StatusCode, null, $"AI provider error {(int)response.StatusCode}: {detail}");
        }

        var content = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
            return ((int)response.StatusCode, null, "The AI provider returned an empty answer.");

        return ((int)response.StatusCode, content, null);
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";
}

internal sealed class ChatCompletionRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<ChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; }

    [JsonPropertyName("response_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResponseFormat? ResponseFormat { get; set; }
}

internal sealed class ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string? Content { get; set; }
}

internal sealed class ResponseFormat
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;
}

internal sealed class ChatCompletionResponse
{
    [JsonPropertyName("choices")]
    public List<ChatChoice>? Choices { get; set; }

    [JsonPropertyName("error")]
    public ChatError? Error { get; set; }
}

internal sealed class ChatChoice
{
    [JsonPropertyName("message")]
    public ChatMessage? Message { get; set; }
}

internal sealed class ChatError
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal sealed class TranslationSegment
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string? Text { get; set; }
}

internal sealed class TranslationBatchResponse
{
    [JsonPropertyName("detected_source_language")]
    public string? DetectedSourceLanguage { get; set; }

    [JsonPropertyName("translations")]
    public List<TranslationSegment>? Translations { get; set; }
}

[JsonSerializable(typeof(ChatCompletionRequest))]
[JsonSerializable(typeof(ChatCompletionResponse))]
[JsonSerializable(typeof(List<TranslationSegment>))]
[JsonSerializable(typeof(TranslationBatchResponse))]
internal sealed partial class CustomAiJsonContext : JsonSerializerContext;
