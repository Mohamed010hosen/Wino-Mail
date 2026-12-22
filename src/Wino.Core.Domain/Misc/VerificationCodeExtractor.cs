#nullable enable
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Wino.Core.Domain.Misc;

/// <summary>
/// Pulls the one-time code out of a message body.
/// Classification reports that a message carries a code, but not the code itself, so the card
/// reads it here when the user asks for it rather than storing another copy of the
/// message content.
/// </summary>
public static partial class VerificationCodeExtractor
{
    /// <summary>How far from the keyword a candidate token may sit and still belong to it.</summary>
    private const int ContextWindow = 80;

    // Leave room for the whole token (including separators) and its boundary.
    // Only the nearest edge of the match has to be within ContextWindow.
    private const int ScanLength = ContextWindow + 32;

    // Personal build: match common Arabic and English sign-in phrases without scanning the whole body for numbers.
    [GeneratedRegex(@"\b(verification|verify|confirmation|security|one[- ]?time|access|login|log[- ]?in|sign[- ]?in|passcode|password|otp|pin|2fa|mfa|code|رمزك|رمز|الرمز|كودك|كود|الكود|التحقق|تحقق|الدخول|التأكيد|المصادقة|المرور المؤقتة|الأمان)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeywordRegex();

    // Recognize explicit grouping patterns so "123456 10 minutes" doesn't turn into an eight-digit code.
    private const string Gap = @"(?:[\p{Zs}\t\u200B\u200E\u200F]+|-)";

    [GeneratedRegex(@"(?<![A-Za-z\d])(?:\d{3}" + Gap + @"\d{3}|\d{4}" + Gap + @"\d{4}|\d{2}(?:" + Gap + @"\d{2}){1,3}|\d(?:" + Gap + @"\d){3,7}|\d{4,8}|[A-Z0-9]{5,8})(?![A-Za-z\d])",
        RegexOptions.CultureInvariant)]
    private static partial Regex CandidateRegex();

    // A service may put the keyword in the subject and just the digits in the first preview line.
    public static string? FromHeader(string? subject, string? preview)
        => TryExtract(subject) ?? TryExtract(preview) ??
           (!string.IsNullOrWhiteSpace(subject) && !string.IsNullOrWhiteSpace(preview) && KeywordRegex().IsMatch(subject)
                ? Candidate(preview, 0, last: false).Code
                : null);

    /// <summary>The code, or null when the body does not state one near a code keyword.</summary>
    public static string? TryExtract(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.Any(char.IsDigit))
            return null;

        foreach (Match keyword in KeywordRegex().Matches(body))
        {
            // A code usually follows its keyword ("your code is 123456"), but it can precede
            // it just as often ("123456 is your verification code"), so both sides are read.
            var afterStart = keyword.Index + keyword.Length;
            var left = Candidate(body, keyword.Index, last: true);
            var right = Candidate(body, afterStart, last: false);
            if (left.Code != null || right.Code != null)
                return left.Distance < right.Distance ? left.Code : right.Code;
        }

        return null;
    }

    private static (string? Code, int Distance) Candidate(string body, int anchor, bool last)
    {
        var start = last ? Math.Max(0, anchor - ScanLength) : anchor;
        var end = last ? anchor : anchor + Math.Min(ScanLength, body.Length - anchor);
        var text = body.AsSpan(start, end - start);
        (string? Code, int Distance) result = (null, int.MaxValue);
        foreach (var match in CandidateRegex().EnumerateMatches(text))
        {
            var distance = last ? text.Length - match.Index - match.Length : match.Index;
            if (distance >= ContextWindow)
                continue;

            if (match.Index >= 2 && text[match.Index - 1] == '-' && char.IsDigit(text[match.Index - 2]))
                continue;

            var code = NormalizeCode(text.Slice(match.Index, match.Length).ToString());
            if (code == null)
                continue;

            if (!last)
                return (code, match.Index);

            result = (code, distance);
        }

        return result;
    }

    private static string? NormalizeCode(string value)
    {
        if (value.Any(char.IsAsciiLetter))
            return value.Any(char.IsAsciiDigit) ? value : null;

        // Normalize spaced groups and both Arabic digit sets for pasting.
        Span<char> digits = stackalloc char[8];
        var length = 0;
        foreach (var c in value)
        {
            if (char.IsDigit(c))
                digits[length++] = (char)('0' + (int)char.GetNumericValue(c));
        }

        if (length == 4 && int.TryParse(digits[..length], out var number) && number is >= 1900 and <= 2200)
            return null;

        return new string(digits[..length]);
    }
}
