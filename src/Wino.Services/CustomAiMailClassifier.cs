#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Intelligence;

namespace Wino.Services;

/// <summary>
/// Labels mail with the user's own AI provider when the Wino Intelligence add-on is not in play.
/// The reply is mapped to the same <see cref="ClassificationArtifact"/> the server route produces,
/// so labels, the daily briefing and smart actions read one kind of artifact whichever backend made it.
/// </summary>
internal sealed class CustomAiMailClassifier(ICustomAiService customAi)
{
    /// <summary>Labels the reading pane and the briefing understand; anything else is dropped.</summary>
    private static readonly HashSet<string> KnownLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "important", "action", "finance", "travel", "social", "newsletter", "receipt", "security", "shipping",
    };

    private static readonly HashSet<string> KnownPriorities = new(StringComparer.OrdinalIgnoreCase)
    {
        "normal", "high", "urgent",
    };

    private const int MessagesPerRequest = 8;
    private const int MaximumBodyCharacters = 1200;

    private const string SystemPrompt =
        "You label email for a mail client. Reply with JSON only, no prose and no code fences, in this shape:\n" +
        "{\"items\":[{\"id\":\"<id>\",\"labels\":[\"newsletter\"],\"priority\":\"normal\",\"briefing\":true,\"headline\":\"...\",\"summary\":\"...\"}]}\n" +
        "labels: zero or more of important, action, finance, travel, social, newsletter, receipt, security, shipping.\n" +
        "priority: urgent when the sender needs an answer or an action today, high for a deadline or a payment that matters, otherwise normal.\n" +
        "briefing: true when the message belongs in a short daily briefing: a person writing to the recipient, a bill, a booking or a delivery that needs attention. " +
        "False for newsletters, promotions, automated notifications and receipts that need nothing.\n" +
        "headline: one sentence, at most 120 characters, saying what the message is about.\n" +
        "summary: two or three sentences with the concrete facts a reader needs, such as dates, amounts, names and what is asked of them. " +
        "Both are empty when briefing is false.\n" +
        "Return exactly one item per message, in the order given, and copy each id unchanged.";

    public async Task<IReadOnlyList<ClassifiedMail>> ClassifyAsync(
        IReadOnlyList<MailIntelligenceUploadEnvelopeDto> messages,
        string language,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ClassifiedMail>(messages.Count);

        foreach (var chunk in messages.Chunk(MessagesPerRequest))
        {
            results.AddRange(await ClassifyChunkAsync(chunk, language, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<IReadOnlyList<ClassifiedMail>> ClassifyChunkAsync(
        MailIntelligenceUploadEnvelopeDto[] chunk,
        string language,
        CancellationToken cancellationToken)
    {
        var byId = new Dictionary<string, MailIntelligenceUploadEnvelopeDto>(StringComparer.Ordinal);
        foreach (var message in chunk)
        {
            byId.TryAdd(message.RemoteMessageId, message);
        }

        var reply = await customAi.CompleteJsonAsync(SystemPrompt, BuildUserPrompt(chunk, language), cancellationToken).ConfigureAwait(false);
        var completedUtc = DateTime.UtcNow;
        var classified = new Dictionary<string, ClassifiedMail>(StringComparer.Ordinal);

        foreach (var item in ReadItems(reply))
        {
            if (item.TryGetProperty("id", out var idElement) &&
                idElement.GetString() is { } id &&
                byId.TryGetValue(id, out var message))
            {
                var key = new MailArtifactKey(id, message.ContentHash);
                var includeInBriefing = ReadBriefing(item);
                classified[id] = new ClassifiedMail(
                    new ClassificationArtifact(key, ReadLabels(item), ReadPriority(item), [], includeInBriefing, completedUtc),
                    ReadEnrichment(item, key, includeInBriefing, completedUtc));
            }
        }

        // A message the model skipped still gets an artifact, so the same batch is not paid for again
        // on every run. Unlabelled and out of the briefing is what a skipped message means.
        return [.. chunk.Select(message => classified.TryGetValue(message.RemoteMessageId, out var result)
            ? result
            : new ClassifiedMail(
                new ClassificationArtifact(
                    new MailArtifactKey(message.RemoteMessageId, message.ContentHash),
                    [],
                    "normal",
                    [],
                    false,
                    completedUtc),
                null))];
    }

    private static string BuildUserPrompt(IReadOnlyList<MailIntelligenceUploadEnvelopeDto> messages, string language)
    {
        var prompt = new StringBuilder();
        prompt.Append("Write every headline and summary in ").Append(language).AppendLine(".");
        prompt.AppendLine("Messages:");
        foreach (var message in messages)
        {
            prompt.Append("id: ").AppendLine(message.RemoteMessageId);
            prompt.Append("from: ").AppendLine(message.Sender ?? string.Empty);
            prompt.Append("subject: ").AppendLine(message.Subject ?? string.Empty);
            prompt.Append("date: ").AppendLine(message.OccurredAtUtc.ToString("u"));

            var body = message.Body ?? string.Empty;
            if (body.Length > MaximumBodyCharacters)
            {
                body = body[..MaximumBodyCharacters];
            }

            prompt.Append("body: ").AppendLine(body.ReplaceLineEndings(" "));
            prompt.AppendLine();
        }

        return prompt.ToString();
    }

    private static IEnumerable<JsonElement> ReadItems(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(reply[start..(end + 1)]);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return [.. items.EnumerateArray().Select(static item => item.Clone())];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ReadLabels(JsonElement item)
    {
        if (!item.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var known = new List<string>();
        foreach (var label in labels.EnumerateArray())
        {
            if (label.GetString() is { } name && KnownLabels.Contains(name))
            {
                known.Add(name.ToLowerInvariant());
            }
        }

        return known.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The stored priority is the wire id the reading pane and the briefing compare against.</summary>
    private static string ReadPriority(JsonElement item)
        => item.TryGetProperty("priority", out var priority) &&
           priority.GetString() is { } value &&
           KnownPriorities.Contains(value)
            ? value.ToLowerInvariant()
            : "normal";

    private static bool ReadBriefing(JsonElement item)
        => item.TryGetProperty("briefing", out var briefing) && briefing.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The headline and summary the briefing card and the reader header show. Only a message
    /// chosen for the briefing gets one, so a newsletter stays a chip with no prose.
    /// </summary>
    private static EnrichmentArtifact? ReadEnrichment(JsonElement item, MailArtifactKey key, bool includeInBriefing, DateTime completedUtc)
    {
        if (!includeInBriefing)
        {
            return null;
        }

        var headline = ReadText(item, "headline");
        var summary = ReadText(item, "summary");
        if (headline.Length == 0 && summary.Length == 0)
        {
            return null;
        }

        return new EnrichmentArtifact(key, headline, summary, [], completedUtc);
    }

    private static string ReadText(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;
}

/// <summary>One message's classification, plus the briefing text when the message was chosen for it.</summary>
internal sealed record ClassifiedMail(ClassificationArtifact Classification, EnrichmentArtifact? Enrichment);

