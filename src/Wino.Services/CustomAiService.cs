#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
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
/// Translation and summaries through the user's own AI provider: an OpenAI-compatible chat completions endpoint
/// with an API key, or a ChatGPT account signed in the way the Codex CLI does (the "Codex (legacy)" login other
/// coding agents also offer), which calls the ChatGPT Codex backend.
/// </summary>
/// <remarks>
/// The Codex login is not an OpenAI-sanctioned integration for third-party apps; the owner chose it knowingly for a
/// single test account. It mirrors pi's implementation (badlogic/pi-mono, packages/ai/src/auth/oauth/openai-codex.ts).
/// </remarks>
public sealed class CustomAiService(
    IPreferencesService preferencesService,
    IApplicationConfiguration configuration,
    ISecretProtector protector,
    IExternalLauncher? externalLauncher = null,
    ISecureItemStore? secureItemStore = null) : ICustomAiService
{
    public const string OpenAIDefaultBaseUrl = "https://api.openai.com/v1/";
    public const string OpenAIDefaultModel = "gpt-4o-mini";
    public const string ChatGptDefaultModel = "gpt-6-luna";

    private const string CodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private const string CodexAuthorizeUrl = "https://auth.openai.com/oauth/authorize";
    private const string CodexTokenUrl = "https://auth.openai.com/oauth/token";
    private const int CodexCallbackPort = 1455;
    private const string CodexRedirectUri = "http://localhost:1455/auth/callback";
    private const string CodexScopes = "openid profile email offline_access";
    private const string CodexOriginator = "codex_cli_rs";
    private const string CodexBaseUrl = "https://chatgpt.com/backend-api/codex/";
    // The backend hides models whose minimal_client_version is newer than this, so keep it at a current Codex release.
    private const string CodexClientVersion = "0.175.0";

    private static readonly string[] CodexFallbackModels =
    [
        "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6-astra", "gpt-6.1-sol", "gpt-6.1-terra",
        "gpt-6-sol", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna", "gpt-5.5"
    ];
    private const string CodexAuthClaim = "https://api.openai.com/auth";

    private const string KeyScope = "custom-ai";
    private const string ChatGptTokenAccount = "CodexSession";
    private const int MaximumBatchCharacters = 6_000;
    private const int MaximumBatchSegments = 60;
    private const int MaximumParallelBatches = 3;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private ISecureItemStore? _store = secureItemStore;

    // Created on first use: the data folder path is only known after app startup configures it.
    private ISecureItemStore Store => _store ??= new ProtectedFileSecureItemStore(
        Path.Combine(configuration.ApplicationDataFolderPath, "credentials", "custom-ai"), protector);

    #region Keys and sessions

    public bool IsActive => preferencesService.AiProvider switch
    {
        AiProviderKind.ChatGpt => IsChatGptSignedIn,
        AiProviderKind.OpenAICompatible => HasApiKey,
        _ => false,
    };

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ReadText(AiProviderKind.OpenAICompatible.ToString()));

    public void SetApiKey(string? apiKey)
        => WriteText(AiProviderKind.OpenAICompatible.ToString(), string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim());

    public bool IsChatGptSignedIn => ReadSession() is { RefreshToken.Length: > 0, AccountId.Length: > 0 };

    public string? ChatGptAccountName => ReadSession()?.Email;

    public void SignOutChatGpt() => WriteText(ChatGptTokenAccount, null);

    private string? ReadText(string account)
    {
        try
        {
            var bytes = Store.Read(KeyScope, account);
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
            // Data protected for another user or machine cannot be read; the user signs in or enters it again.
            return null;
        }
    }

    private void WriteText(string account, string? value)
    {
        if (value is null)
        {
            Store.Delete(KeyScope, account);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            Store.Write(KeyScope, account, bytes);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private ChatGptSession? ReadSession()
    {
        var json = ReadText(ChatGptTokenAccount);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize(json, CustomAiJsonContext.Default.ChatGptSession);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void SaveSession(ChatGptSession session)
        => WriteText(ChatGptTokenAccount, JsonSerializer.Serialize(session, CustomAiJsonContext.Default.ChatGptSession));

    #endregion

    #region Sign in with ChatGPT (Codex login)

    public async Task SignInWithChatGptAsync(CancellationToken cancellationToken = default)
    {
        if (externalLauncher is null)
            throw new InvalidOperationException("This platform cannot open the browser for ChatGPT sign-in.");

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        // The Codex client only accepts localhost:1455, and a browser may resolve localhost to either loopback.
        // A raw socket needs no URL reservation, unlike HttpListener on Windows.
        var listeners = new List<TcpListener>();
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            try
            {
                var listener = new TcpListener(address, CodexCallbackPort);
                listener.Start();
                listeners.Add(listener);
            }
            catch (SocketException)
            {
            }
        }

        if (listeners.Count == 0)
            throw new InvalidOperationException($"Port {CodexCallbackPort} is in use (another Codex sign-in may be open). Close it and try again.");

        try
        {
            var query = new List<KeyValuePair<string, string>>
            {
                new("response_type", "code"),
                new("client_id", CodexClientId),
                new("redirect_uri", CodexRedirectUri),
                new("scope", CodexScopes),
                new("code_challenge", challenge),
                new("code_challenge_method", "S256"),
                new("state", state),
                new("id_token_add_organizations", "true"),
                new("codex_cli_simplified_flow", "true"),
                new("originator", CodexOriginator),
            };

            var authorizeUri = new Uri($"{CodexAuthorizeUrl}?{string.Join("&", query.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"))}");
            await externalLauncher.LaunchUriAsync(authorizeUri, cancellationToken).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var callback = await Task.WhenAny(listeners.Select(listener => WaitForCallbackAsync(listener, timeout.Token)))
                .Unwrap().ConfigureAwait(false);

            if (callback.TryGetValue("error", out var error))
            {
                callback.TryGetValue("error_description", out var description);
                throw new InvalidOperationException($"ChatGPT sign-in failed: {description ?? error}");
            }

            if (!callback.TryGetValue("state", out var returnedState) || returnedState != state)
                throw new InvalidOperationException("ChatGPT sign-in failed: the response did not match this sign-in.");

            if (!callback.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("ChatGPT sign-in failed: no authorization code was returned.");

            var tokens = await RequestTokensAsync(
            [
                new("grant_type", "authorization_code"),
                new("client_id", CodexClientId),
                new("code", code),
                new("code_verifier", verifier),
                new("redirect_uri", CodexRedirectUri),
            ], cancellationToken).ConfigureAwait(false);

            var accountId = ReadAccountId(tokens.AccessToken) ?? ReadAccountId(tokens.IdToken)
                            ?? throw new InvalidOperationException("ChatGPT sign-in failed: the account id is missing from the token.");

            SaveSession(new ChatGptSession
            {
                AccessToken = tokens.AccessToken ?? string.Empty,
                RefreshToken = tokens.RefreshToken ?? string.Empty,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn is > 0 ? tokens.ExpiresIn.Value : 3600),
                Email = ReadClaim(tokens.IdToken, "email"),
                AccountId = accountId,
            });
        }
        finally
        {
            foreach (var listener in listeners)
                listener.Stop();
        }
    }

    private static async Task<Dictionary<string, string>> WaitForCallbackAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

            var requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) ?? string.Empty;
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)))
            {
            }

            var target = requestLine.Split(' ') is { Length: >= 2 } parts ? parts[1] : string.Empty;
            var isCallback = target.StartsWith("/auth/callback", StringComparison.Ordinal);

            var html = isCallback
                ? "<html><body style=\"font-family:Segoe UI,sans-serif;padding:40px\"><h2>Wino Mail</h2><p>You can close this tab and return to Wino Mail.</p></body></html>"
                : "Not found";
            var body = Encoding.UTF8.GetBytes(html);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(isCallback ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);

            if (!isCallback)
                continue;

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var queryStart = target.IndexOf('?');
            if (queryStart >= 0)
            {
                foreach (var pair in target[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var separator = pair.IndexOf('=');
                    var key = Uri.UnescapeDataString((separator < 0 ? pair : pair[..separator]).Replace('+', ' '));
                    var value = separator < 0 ? string.Empty : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
                    result[key] = value;
                }
            }

            return result;
        }
    }

    private static async Task<TokenResponse> RequestTokensAsync(IEnumerable<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await Http.PostAsync(CodexTokenUrl, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        TokenResponse? tokens = null;
        try
        {
            tokens = JsonSerializer.Deserialize(body, CustomAiJsonContext.Default.TokenResponse);
        }
        catch (JsonException)
        {
        }

        if (!response.IsSuccessStatusCode || tokens is null || string.IsNullOrWhiteSpace(tokens.AccessToken))
        {
            var detail = tokens?.ErrorDescription ?? tokens?.Error ?? Trim(body);
            throw new ChatGptAuthException($"ChatGPT sign-in error {(int)response.StatusCode}: {detail}", tokens?.Error);
        }

        return tokens;
    }

    private async Task<ChatGptSession> GetChatGptSessionAsync(CancellationToken cancellationToken)
    {
        var session = ReadSession() ?? throw new InvalidOperationException("Sign in with ChatGPT in Settings → Wino Intelligence.");
        if (session.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2) && !string.IsNullOrWhiteSpace(session.AccessToken))
            return session;

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            session = ReadSession() ?? throw new InvalidOperationException("Sign in with ChatGPT in Settings → Wino Intelligence.");
            if (session.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2) && !string.IsNullOrWhiteSpace(session.AccessToken))
                return session;

            TokenResponse tokens;
            try
            {
                tokens = await RequestTokensAsync(
                [
                    new("grant_type", "refresh_token"),
                    new("refresh_token", session.RefreshToken),
                    new("client_id", CodexClientId),
                ], cancellationToken).ConfigureAwait(false);
            }
            catch (ChatGptAuthException exception) when (exception.Code is "invalid_grant" or "invalid_refresh_token" or "token_expired"
                                                             or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused")
            {
                SignOutChatGpt();
                throw new InvalidOperationException("The ChatGPT sign-in expired. Sign in again in Settings → Wino Intelligence.");
            }

            // The refresh token rotates, so every field is replaced together.
            session = new ChatGptSession
            {
                AccessToken = tokens.AccessToken ?? string.Empty,
                RefreshToken = string.IsNullOrWhiteSpace(tokens.RefreshToken) ? session.RefreshToken : tokens.RefreshToken,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn is > 0 ? tokens.ExpiresIn.Value : 3600),
                Email = ReadClaim(tokens.IdToken, "email") ?? session.Email,
                AccountId = ReadAccountId(tokens.AccessToken) ?? session.AccountId,
            };
            SaveSession(session);
            return session;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private static string? ReadAccountId(string? token)
    {
        using var payload = ReadJwtPayload(token);
        if (payload is null)
            return null;

        var root = payload.RootElement;
        if (root.TryGetProperty(CodexAuthClaim, out var auth) && auth.ValueKind == JsonValueKind.Object &&
            auth.TryGetProperty("chatgpt_account_id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString();

        return root.TryGetProperty("chatgpt_account_id", out var topLevel) && topLevel.ValueKind == JsonValueKind.String
            ? topLevel.GetString()
            : null;
    }

    private static string? ReadClaim(string? token, string name)
    {
        using var payload = ReadJwtPayload(token);
        return payload is not null && payload.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    // The tokens come straight from OpenAI's token endpoint over TLS; their claims are only read, never trusted for access.
    private static JsonDocument? ReadJwtPayload(string? token)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: >= 2 })
            return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return JsonDocument.Parse(Convert.FromBase64String(payload));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    #endregion

    #region Models

    public string GetEffectiveModel()
    {
        if (preferencesService.AiProvider == AiProviderKind.ChatGpt)
            return string.IsNullOrWhiteSpace(preferencesService.ChatGptModel) ? ChatGptDefaultModel : preferencesService.ChatGptModel;

        return string.IsNullOrWhiteSpace(preferencesService.CustomAiModel) ? OpenAIDefaultModel : preferencesService.CustomAiModel;
    }

    private string GetCompatibleBaseUrl()
    {
        var configured = preferencesService.CustomAiBaseUrl;
        return EnsureTrailingSlash(string.IsNullOrWhiteSpace(configured) ? OpenAIDefaultBaseUrl : configured);
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, (Uri?)null);
        if (preferencesService.AiProvider == AiProviderKind.ChatGpt)
        {
            var session = await GetChatGptSessionAsync(cancellationToken).ConfigureAwait(false);
            message.RequestUri = new Uri($"{CodexBaseUrl}models?client_version={CodexClientVersion}");
            AddCodexHeaders(message, session);
        }
        else
        {
            var apiKey = ReadText(AiProviderKind.OpenAICompatible.ToString())
                         ?? throw new InvalidOperationException("Add an API key first.");
            message.RequestUri = new Uri(new Uri(GetCompatibleBaseUrl()), "models");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await Http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Could not list models ({(int)response.StatusCode}): {ReadErrorMessage(body)}");

        ModelListResponse? list;
        try
        {
            list = JsonSerializer.Deserialize(body, CustomAiJsonContext.Default.ModelListResponse);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The provider returned a model list that could not be read.");
        }

        // OpenAI-compatible servers answer {"data":[{"id"}]}; Sign in with ChatGPT answers {"models":[{"slug"}]}.
        var ids = (list?.Data ?? []).Select(model => model.Id)
            .Concat((list?.Models ?? [])
                .Where(model => model.Visibility is null or "list")
                .Select(model => model.Slug))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ids.Count == 0 && preferencesService.AiProvider == AiProviderKind.ChatGpt)
            ids = [.. CodexFallbackModels];

        return ids;
    }

    #endregion

    #region Requests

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

    public Task<string> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        => CompleteAsync(systemPrompt, userPrompt, jsonResponse: true, cancellationToken);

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

    private Task<string> CompleteAsync(string system, string user, bool jsonResponse, CancellationToken cancellationToken)
        => preferencesService.AiProvider switch
        {
            AiProviderKind.ChatGpt => CompleteWithChatGptAsync(system, user, cancellationToken),
            AiProviderKind.OpenAICompatible => CompleteWithChatCompletionsAsync(system, user, jsonResponse, cancellationToken),
            _ => throw new InvalidOperationException("Choose an AI provider in Settings → Wino Intelligence."),
        };

    private async Task<string> CompleteWithChatGptAsync(string system, string user, CancellationToken cancellationToken)
    {
        var session = await GetChatGptSessionAsync(cancellationToken).ConfigureAwait(false);

        // As pi does, the prompt goes in a leading developer item rather than top-level instructions.
        var request = new ResponsesRequest
        {
            Model = GetEffectiveModel(),
            Input =
            [
                new ResponsesInputMessage { Role = "developer", Content = [new ResponsesInputText { Text = system }] },
                new ResponsesInputMessage { Role = "user", Content = [new ResponsesInputText { Text = user }] },
            ],
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, CodexBaseUrl + "responses")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(request, CustomAiJsonContext.Default.ResponsesRequest),
                Encoding.UTF8,
                "application/json"),
        };
        AddCodexHeaders(message, session);
        message.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var requestId = Guid.NewGuid().ToString();
        message.Headers.TryAddWithoutValidation("session-id", requestId);
        message.Headers.TryAddWithoutValidation("x-client-request-id", requestId);

        using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"ChatGPT error {(int)response.StatusCode}: {ReadErrorMessage(errorBody)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]")
                continue;

            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;

            switch (type)
            {
                case "response.output_text.delta":
                    if (root.TryGetProperty("delta", out var delta))
                        text.Append(delta.GetString());
                    break;
                case "response.completed":
                    return text.ToString();
                case "response.failed":
                case "response.incomplete":
                case "error":
                    throw new InvalidOperationException($"ChatGPT error: {ReadStreamError(root)}");
            }
        }

        if (text.Length == 0)
            throw new InvalidOperationException("ChatGPT returned an empty answer.");

        return text.ToString();
    }

    private async Task<string> CompleteWithChatCompletionsAsync(string system, string user, bool jsonResponse, CancellationToken cancellationToken)
    {
        var apiKey = ReadText(AiProviderKind.OpenAICompatible.ToString());
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Add an API key for the AI provider in Settings → Wino Intelligence.");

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

        var reply = await SendChatCompletionAsync(request, apiKey, cancellationToken).ConfigureAwait(false);

        // Some OpenAI-compatible servers reject response_format; retry once without it.
        if (reply.StatusCode == 400 && jsonResponse && reply.Error?.Contains("response_format", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.ResponseFormat = null;
            reply = await SendChatCompletionAsync(request, apiKey, cancellationToken).ConfigureAwait(false);
        }

        if (reply.Error is not null)
            throw new InvalidOperationException(reply.Error);

        return reply.Content ?? string.Empty;
    }

    private async Task<(int StatusCode, string? Content, string? Error)> SendChatCompletionAsync(ChatCompletionRequest request, string apiKey, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(new Uri(GetCompatibleBaseUrl()), "chat/completions");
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

        if (!response.IsSuccessStatusCode)
            return ((int)response.StatusCode, null, $"AI provider error {(int)response.StatusCode}: {ReadErrorMessage(body)}");

        ChatCompletionResponse? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize(body, CustomAiJsonContext.Default.ChatCompletionResponse);
        }
        catch (JsonException)
        {
        }

        var content = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
            return ((int)response.StatusCode, null, "The AI provider returned an empty answer.");

        return ((int)response.StatusCode, content, null);
    }

    private static string ReadErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String)
                        return error.GetString() ?? Trim(body);
                    if (error.ValueKind == JsonValueKind.Object)
                    {
                        var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String ? codeElement.GetString() : null;
                        var text = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
                        return string.Join(" — ", new[] { code, text }.Where(part => !string.IsNullOrWhiteSpace(part)));
                    }
                }

                if (root.TryGetProperty("detail", out var detail))
                    return detail.ValueKind == JsonValueKind.String ? detail.GetString() ?? Trim(body) : detail.GetRawText();
            }
        }
        catch (JsonException)
        {
        }

        return Trim(body);
    }

    private static string ReadStreamError(JsonElement root)
    {
        if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("error", out var responseError) && responseError.ValueKind == JsonValueKind.Object)
            return ReadErrorMessage($"{{\"error\":{responseError.GetRawText()}}}");

        if (root.TryGetProperty("response", out var incomplete) && incomplete.ValueKind == JsonValueKind.Object &&
            incomplete.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object)
            return details.GetRawText();

        return ReadErrorMessage(root.GetRawText());
    }

    private static void AddCodexHeaders(HttpRequestMessage message, ChatGptSession session)
    {
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        message.Headers.TryAddWithoutValidation("chatgpt-account-id", session.AccountId);
        message.Headers.TryAddWithoutValidation("originator", CodexOriginator);
    }

    private static string Trim(string text) => text.Length > 300 ? text[..300] : text;

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";

    #endregion
}

internal sealed class ChatGptAuthException(string message, string? code) : Exception(message)
{
    public string? Code { get; } = code;
}

internal sealed class ChatGptSession
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = string.Empty;

    [JsonPropertyName("expires_at")]
    public DateTimeOffset ExpiresAtUtc { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("account_id")]
    public string AccountId { get; set; } = string.Empty;
}

internal sealed class TokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("id_token")]
    public string? IdToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int? ExpiresIn { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }
}

internal sealed class ModelListResponse
{
    [JsonPropertyName("data")]
    public List<ModelListItem>? Data { get; set; }

    [JsonPropertyName("models")]
    public List<ModelListItem>? Models { get; set; }
}

internal sealed class ModelListItem
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("slug")]
    public string? Slug { get; set; }

    [JsonPropertyName("visibility")]
    public string? Visibility { get; set; }
}

internal sealed class ResponsesRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("input")]
    public List<ResponsesInputMessage> Input { get; set; } = [];

    [JsonPropertyName("store")]
    public bool Store { get; set; }

    [JsonPropertyName("stream")]
    public bool Stream { get; set; } = true;

    [JsonPropertyName("text")]
    public ResponsesTextOptions Text { get; set; } = new();
}

internal sealed class ResponsesTextOptions
{
    [JsonPropertyName("verbosity")]
    public string Verbosity { get; set; } = "low";
}

internal sealed class ResponsesInputText
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "input_text";

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

internal sealed class ResponsesInputMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public List<ResponsesInputText> Content { get; set; } = [];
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
}

internal sealed class ChatChoice
{
    [JsonPropertyName("message")]
    public ChatMessage? Message { get; set; }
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
[JsonSerializable(typeof(ResponsesRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(ModelListResponse))]
[JsonSerializable(typeof(ChatGptSession))]
[JsonSerializable(typeof(List<TranslationSegment>))]
[JsonSerializable(typeof(TranslationBatchResponse))]
internal sealed partial class CustomAiJsonContext : JsonSerializerContext;
