namespace Wino.Core.Domain.Enums;

/// <summary>Which service runs message translation and summaries.</summary>
public enum AiProviderKind
{
    /// <summary>The Wino Intelligence subscription.</summary>
    Wino = 0,

    /// <summary>The user's ChatGPT account through OpenAI's Sign in with ChatGPT.</summary>
    ChatGpt = 1,

    /// <summary>Any OpenAI-compatible chat completions endpoint with the user's own API key.</summary>
    OpenAICompatible = 2,
}
