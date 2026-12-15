#nullable enable
using System;
using System.Collections.Generic;

namespace Wino.Core.Domain.Models.Ai;

/// <summary>Codes, dates and names found on demand in the active message through the user's AI provider.</summary>
public sealed record MailAiDetails(
    IReadOnlyList<string> Codes,
    IReadOnlyList<string> Dates,
    IReadOnlyList<string> Names)
{
    public static MailAiDetails Empty { get; } = new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    public bool IsEmpty => Codes.Count == 0 && Dates.Count == 0 && Names.Count == 0;
}
