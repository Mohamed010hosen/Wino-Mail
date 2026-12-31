using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wino.Core.Domain.Interfaces;

namespace Wino.Mail.Rendering;

public static class ImageProxySettings
{
    private const string PayloadPrefix = "v1:";
    private const string Purpose = "wino.mail.rendering.image-proxy-settings.v1";
    private const int MaxProxies = 3;

    public static bool TryEncode(string[] protocols, string[] entries, ISecretProtector protector, out string encrypted)
        => TryEncode(protocols, entries, protector, out encrypted, out _);

    public static bool TryEncode(string[] protocols, string[] entries, ISecretProtector protector, out string encrypted, out int invalidIndex)
    {
        encrypted = string.Empty;
        invalidIndex = -1;

        if (protocols is null || entries is null || protector is null)
            return false;
        if (protocols.Length != entries.Length || protocols.Length is < 1 or > MaxProxies)
            return false;

        byte[]? clearBytes = null;
        byte[]? protectedBytes = null;
        var purpose = Encoding.UTF8.GetBytes(Purpose);

        try
        {
            var lines = new List<string>(protocols.Length);
            var keys = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < protocols.Length; i++)
            {
                var protocol = protocols[i];
                var entry = entries[i];

                if ((protocol is not null && ContainsControl(protocol)) || (entry is not null && ContainsControl(entry)))
                {
                    invalidIndex = i;
                    return false;
                }

                if (string.IsNullOrWhiteSpace(protocol))
                {
                    if (string.IsNullOrWhiteSpace(entry))
                        continue;

                    invalidIndex = i;
                    return false;
                }

                if (string.IsNullOrWhiteSpace(entry))
                {
                    invalidIndex = i;
                    return false;
                }

                var proxy = ParseProxy(protocol, entry);
                if (proxy is null || !keys.Add(proxy.Line))
                {
                    invalidIndex = i;
                    return false;
                }

                lines.Add(proxy.Line);
            }

            if (lines.Count is < 1 or > MaxProxies)
                return false;

            clearBytes = Encoding.UTF8.GetBytes(string.Join('\n', lines));
            protectedBytes = protector.Protect(clearBytes, purpose);
            if (protectedBytes is null || protectedBytes.Length == 0)
                return false;

            encrypted = PayloadPrefix + Convert.ToBase64String(protectedBytes);
            return true;
        }
        catch (Exception)
        {
            encrypted = string.Empty;
            invalidIndex = -1;
            return false;
        }
        finally
        {
            if (clearBytes is not null)
                CryptographicOperations.ZeroMemory(clearBytes);
            if (protectedBytes is not null)
                CryptographicOperations.ZeroMemory(protectedBytes);
            CryptographicOperations.ZeroMemory(purpose);
        }
    }

    public static WebProxy[] Decode(string encrypted, ISecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(encrypted) || protector is null)
            return [];

        var payload = encrypted.StartsWith(PayloadPrefix, StringComparison.Ordinal)
            ? encrypted[PayloadPrefix.Length..]
            : encrypted.StartsWith("v1", StringComparison.Ordinal)
                ? encrypted[2..]
                : null;

        if (payload is null || !IsStrictBase64(payload))
            return [];

        byte[]? protectedBytes = null;
        byte[]? clearBytes = null;
        var purpose = Encoding.UTF8.GetBytes(Purpose);

        try
        {
            protectedBytes = Convert.FromBase64String(payload);
            clearBytes = protector.Unprotect(protectedBytes, purpose);
            if (clearBytes is null || clearBytes.Length == 0)
                return [];

            var plaintext = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(clearBytes);
            return ParseDecoded(plaintext);
        }
        catch (Exception)
        {
            return [];
        }
        finally
        {
            if (clearBytes is not null)
                CryptographicOperations.ZeroMemory(clearBytes);
            if (protectedBytes is not null)
                CryptographicOperations.ZeroMemory(protectedBytes);
            CryptographicOperations.ZeroMemory(purpose);
        }
    }

    private static WebProxy[] ParseDecoded(string plaintext)
    {
        var lines = plaintext.Split('\n');
        if (lines.Length is < 1 or > MaxProxies)
            return [];

        var proxies = new List<WebProxy>(lines.Length);
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            var separator = line.IndexOf(':');
            if (separator <= 0 || separator == line.Length - 1)
                return [];

            var protocol = line[..separator];
            var entry = line[(separator + 1)..];
            var proxy = ParseProxy(protocol, entry);
            if (proxy is null || !keys.Add(proxy.Line))
                return [];

            proxies.Add(proxy.Proxy);
        }

        if (proxies.Count is < 1 or > MaxProxies)
            return [];

        return proxies.ToArray();
    }

    private static ParsedProxy? ParseProxy(string protocol, string entry)
    {
        if (ContainsControl(protocol) || ContainsControl(entry))
            return null;

        var protocolText = protocol.Trim().ToUpperInvariant();
        var entryText = entry.Trim();
        if (protocolText.Length == 0 || entryText.Length == 0)
            return null;

        var scheme = protocolText switch
        {
            "HTTPS" => "https",
            "HTTP" => "http",
            "SOCKS5" => "socks5",
            _ => null
        };
        if (scheme is null)
            return null;

        var first = entryText.IndexOf(':');
        if (first <= 0)
            return null;

        var second = entryText.IndexOf(':', first + 1);
        string host;
        string portText;
        string? userName = null;
        string? password = null;

        if (second < 0)
        {
            host = entryText[..first];
            portText = entryText[(first + 1)..];
        }
        else
        {
            var third = entryText.IndexOf(':', second + 1);
            if (third <= second + 1 || third == entryText.Length - 1)
                return null;

            host = entryText[..first];
            portText = entryText[(first + 1)..second];
            userName = entryText[(second + 1)..third];
            password = entryText[(third + 1)..];
        }

        if (!IsValidHost(host))
            return null;
        if (portText.Length is < 1 or > 5 || !IsAsciiDigits(portText))
            return null;
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            return null;

        host = host.ToLowerInvariant();
        var portValue = port.ToString(CultureInfo.InvariantCulture);
        var normalizedEntry = userName is null
            ? $"{host}:{portValue}"
            : $"{host}:{portValue}:{userName}:{password}";
        var line = $"{protocolText}:{normalizedEntry}";
        var address = $"{scheme}://{host}:{portValue}";
        var proxy = new WebProxy(new Uri(address, UriKind.Absolute))
        {
            BypassProxyOnLocal = false,
            UseDefaultCredentials = false
        };

        if (userName is not null && password is not null)
            proxy.Credentials = new NetworkCredential(userName, password);

        return new ParsedProxy(proxy, line);
    }

    private static bool IsValidHost(string host)
    {
        if (host.Length is < 1 or > 253)
            return false;

        var numeric = true;
        foreach (var c in host)
        {
            if (c != '.' && !char.IsAsciiDigit(c))
            {
                numeric = false;
                break;
            }
        }

        if (numeric && host.Contains('.'))
            return IsValidIPv4(host);

        foreach (var label in host.Split('.'))
        {
            if (label.Length is < 1 or > 63)
                return false;
            if (label[0] == '-' || label[^1] == '-')
                return false;

            foreach (var c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                    return false;
            }
        }

        return true;
    }

    private static bool IsValidIPv4(string host)
    {
        var parts = host.Split('.');
        if (parts.Length != 4)
            return false;

        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 3 || !IsAsciiDigits(part))
                return false;
            if (part.Length > 1 && part[0] == '0')
                return false;

            var value = 0;
            foreach (var c in part)
                value = (value * 10) + (c - '0');

            if (value > 255)
                return false;
        }

        return true;
    }

    private static bool IsAsciiDigits(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return true;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
                return true;
        }

        return false;
    }

    private static bool IsStrictBase64(string value)
    {
        if (value.Length == 0 || value.Length % 4 != 0)
            return false;

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '='))
                return false;
        }

        return true;
    }

    private sealed class ParsedProxy(WebProxy proxy, string line)
    {
        public WebProxy Proxy { get; } = proxy;
        public string Line { get; } = line;
    }
}
