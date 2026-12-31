using System;
using System.Collections.Generic;
using System.Linq;
using Wino.Core.Domain;
using Wino.Core.Domain.Interfaces;

namespace Wino.Services;

public sealed class LinkSanitizer : ILinkSanitizer
{
    private const string FacebookEmailRefPrefix = "email_regi";
    private static readonly HashSet<string> TrackingParameters = new(Constants.LinkTrackingParameters, StringComparer.OrdinalIgnoreCase);

    public Uri Clean(Uri uri, out int removedCount)
    {
        ArgumentNullException.ThrowIfNull(uri);

        removedCount = 0;

        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Query)
            || uri.Query == "?")
        {
            return uri;
        }

        // Work on the raw query so the kept parameters stay byte for byte as the sender encoded them.
        var parts = uri.Query[1..].Split('&');
        var allowFacebookEmailRef = IsFacebookEmailCheckLink(uri) && HasOnlyRefAndTrackingParameters(parts);
        var kept = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            if (IsTrackingParameter(part) || (allowFacebookEmailRef && IsFacebookEmailReferral(part)))
                removedCount++;
            else
                kept.Add(part);
        }

        if (removedCount == 0)
            return uri;

        var builder = new UriBuilder(uri)
        {
            Query = string.Join('&', kept.Where(a => a.Length > 0))
        };

        return builder.Uri;
    }

    private static bool IsFacebookEmailCheckLink(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps
           && uri.IsDefaultPort
           && string.IsNullOrEmpty(uri.UserInfo)
           && (string.Equals(uri.Host, "www.facebook.com", StringComparison.OrdinalIgnoreCase)
               || string.Equals(uri.Host, "facebook.com", StringComparison.OrdinalIgnoreCase))
           && string.Equals(uri.AbsolutePath, "/help/check-email", StringComparison.Ordinal);

    private static bool HasOnlyRefAndTrackingParameters(string[] parts)
    {
        foreach (var part in parts)
        {
            if (part.Length == 0)
                continue;

            if (!IsTrackingParameter(part) && !IsRefParameter(part))
                return false;
        }

        return true;
    }

    private static bool IsFacebookEmailReferral(string part)
    {
        var separator = part.IndexOf('=');
        if (separator < 0)
            return false;

        return string.Equals(Decode(part[..separator]), "ref", StringComparison.OrdinalIgnoreCase)
               && Decode(part[(separator + 1)..]).StartsWith(FacebookEmailRefPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRefParameter(string part)
    {
        var separator = part.IndexOf('=');
        var encodedKey = separator >= 0 ? part[..separator] : part;

        return string.Equals(Decode(encodedKey), "ref", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTrackingParameter(string part)
    {
        if (part.Length == 0)
            return false;

        var separator = part.IndexOf('=');
        var encodedKey = separator >= 0 ? part[..separator] : part;
        var key = Decode(encodedKey);

        return key.StartsWith(Constants.LinkTrackingParameterPrefix, StringComparison.OrdinalIgnoreCase)
               || TrackingParameters.Contains(key);
    }

    private static string Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
