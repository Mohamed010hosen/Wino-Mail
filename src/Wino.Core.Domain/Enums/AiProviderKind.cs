namespace Wino.Core.Domain.Enums;

/// <summary>Which service runs message translation and summaries.</summary>
public enum AiProviderKind
{
    /// <summary>The Wino Intelligence subscription.</summary>
    Wino = 0,

    /// <summary>Google Gemini with the user's own API key.</summary>
    Gemini = 1,

    /// <summary>Any OpenAI-compatible chat completions endpoint with the user's own API key.</summary>
    OpenAICompatible = 2,
}
