using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Wino.Tuval.Policy;
using Wino.Tuval.Resources;

namespace Wino.Mail.Rendering;

internal sealed class PrivateImageFetcher : IResourceFetcher, IRedirectCheckingFetcher, IDisposable
{
    private const int MaxConcurrentRequests = 4;
    private const long MaxResponseBytes = 5L * 1024 * 1024;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(15);
    private static readonly string[] ReservedTlds =
    [
        "localhost",
        "local",
        "localdomain",
        "internal",
        "intranet",
        "lan",
        "home",
        "corp",
        "private",
        "test",
        "invalid",
        "example",
        "arpa",
        "onion"
    ];

    private readonly HttpClient[] _clients;
    private readonly Func<string> _readEndpoints;
    private readonly string? _startupImageProxyEndpoints;
    private readonly SemaphoreSlim _slots = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;
    private int _preferenceChanged;

    internal PrivateImageFetcher(WebProxy[]? proxies, Func<string> readEndpoints, string? startupImageProxyEndpoints)
    {
        ArgumentNullException.ThrowIfNull(readEndpoints);

        _readEndpoints = readEndpoints;
        _startupImageProxyEndpoints = startupImageProxyEndpoints;
        _clients = CreateClients(proxies);
    }

    public Task<FetchedResource?> FetchAsync(Uri uri, ResourceKind kind, long maxBytes, CancellationToken cancellationToken)
        => FetchAsync(uri, kind, maxBytes, static _ => false, cancellationToken);

    public async Task<FetchedResource?> FetchAsync(Uri uri, ResourceKind kind, long maxBytes, Func<Uri, bool>? allowRedirect, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (kind != ResourceKind.Image || _clients.Length == 0 || !IsPreferenceUnchanged())
            return null;

        if (maxBytes <= 0 || !IsAllowedImageUri(uri))
            return null;

        var limit = Math.Min(maxBytes, MaxResponseBytes);
        if (limit <= 0)
            return null;

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        overallCts.CancelAfter(TotalTimeout);
        var entered = false;

        try
        {
            await _slots.WaitAsync(overallCts.Token).ConfigureAwait(false);
            entered = true;

            for (var index = 0; index < _clients.Length; index++)
            {
                if (!IsPreferenceUnchanged())
                    return null;

                cancellationToken.ThrowIfCancellationRequested();

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
                attemptCts.CancelAfter(AttemptTimeout);

                var (resource, retry) = await TryFetchAsync(
                    _clients[index],
                    uri,
                    limit,
                    attemptCts.Token,
                    overallCts.Token,
                    cancellationToken).ConfigureAwait(false);

                if (resource is not null)
                    return resource;

                if (!retry)
                    return null;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (IsNetworkFailure(ex))
        {
            return null;
        }
        finally
        {
            if (entered)
                _slots.Release();
        }
    }

    private async Task<(FetchedResource? Resource, bool Retry)> TryFetchAsync(
        HttpClient client,
        Uri uri,
        long limit,
        CancellationToken attemptToken,
        CancellationToken overallToken,
        CancellationToken callerToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Referrer = null;

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            if (status == 429 || status is >= 500 and <= 599)
                return (null, true);

            if (response.StatusCode != HttpStatusCode.OK)
                return (null, false);

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is null || !IsAllowedMediaType(mediaType))
                return (null, false);

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is not null && contentLength.Value > limit)
                return (null, false);

            await using var stream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, limit, attemptToken).ConfigureAwait(false);
            if (bytes is null || !HasMatchingMagic(mediaType, bytes))
                return (null, false);

            return (new FetchedResource(bytes, mediaType), false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (overallToken.IsCancellationRequested)
        {
            return (null, false);
        }
        catch (OperationCanceledException)
        {
            return (null, true);
        }
        catch (ObjectDisposedException) when (overallToken.IsCancellationRequested)
        {
            return (null, false);
        }
        catch (Exception ex) when (IsNetworkFailure(ex))
        {
            callerToken.ThrowIfCancellationRequested();

            if (overallToken.IsCancellationRequested)
                return (null, false);

            return (null, true);
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, long limit, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream((int)Math.Min(limit, 64 * 1024));
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        long total = 0;

        try
        {
            while (true)
            {
                var maxRead = (int)Math.Min(buffer.Length, limit - total + 1);
                if (maxRead <= 0)
                    return null;

                var read = await stream.ReadAsync(buffer.AsMemory(0, maxRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    return memory.ToArray();

                total += read;
                if (total > limit)
                    return null;

                memory.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static HttpClient[] CreateClients(WebProxy[]? proxies)
    {
        if (proxies is null || proxies.Length is 0 or > 3)
            return Array.Empty<HttpClient>();

        var validatedProxies = new List<(WebProxy Proxy, Uri Address)>(proxies.Length);
        foreach (var proxy in proxies)
        {
            if (proxy is null || proxy.UseDefaultCredentials || proxy.Address is not { } address || !IsSupportedProxyAddress(address))
                return Array.Empty<HttpClient>();

            validatedProxies.Add((proxy, address));
        }

        var clients = new List<HttpClient>(validatedProxies.Count);

        try
        {
            foreach (var (proxy, address) in validatedProxies)
            {
                proxy.BypassProxyOnLocal = false;
                proxy.BypassList = Array.Empty<string>();

                var handler = new SocketsHttpHandler
                {
                    Proxy = proxy,
                    UseProxy = true,
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    Credentials = null,
                    PreAuthenticate = false,
                    ConnectCallback = (context, cancellationToken) => ConnectToProxyAsync(address, context, cancellationToken)
                };

                clients.Add(new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan });
            }

            return clients.ToArray();
        }
        catch
        {
            foreach (var client in clients)
                client.Dispose();

            return Array.Empty<HttpClient>();
        }
    }

    private static async ValueTask<Stream> ConnectToProxyAsync(Uri proxyAddress, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (!IsConfiguredProxyEndpoint(proxyAddress, context.DnsEndPoint))
            throw new HttpRequestException("Connection target is not the configured proxy.");

        cancellationToken.ThrowIfCancellationRequested();

        IPAddress[] addresses;
        if (IPAddress.TryParse(proxyAddress.IdnHost, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(proxyAddress.IdnHost, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                throw new HttpRequestException("Could not resolve the configured proxy.", ex);
            }
        }

        if (addresses.Length == 0)
            throw new HttpRequestException("The configured proxy has no addresses.");

        Exception? lastFailure = null;

        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, proxyAddress.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                socket.Dispose();
                lastFailure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Could not connect to the configured proxy.", lastFailure);
    }

    private static bool IsConfiguredProxyEndpoint(Uri proxyAddress, DnsEndPoint endpoint)
    {
        if (endpoint.Port != proxyAddress.Port)
            return false;

        if (string.Equals(endpoint.Host, proxyAddress.IdnHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Host, proxyAddress.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var endpointAddress)
               && IPAddress.TryParse(proxyAddress.IdnHost, out var proxyIpAddress)
               && endpointAddress.Equals(proxyIpAddress);
    }

    private bool IsPreferenceUnchanged()
    {
        if (Volatile.Read(ref _preferenceChanged) != 0)
            return false;

        try
        {
            if (string.Equals(_readEndpoints(), _startupImageProxyEndpoints, StringComparison.Ordinal))
                return true;
        }
        catch
        {
        }

        Volatile.Write(ref _preferenceChanged, 1);
        return false;
    }

    private static bool IsAllowedImageUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (uri.Port != 443 || HasUserInfo(uri))
            return false;

        if (uri.HostNameType != UriHostNameType.Dns || ContainsControlOrWhitespace(uri.OriginalString))
            return false;

        var host = uri.IdnHost;
        if (!IsValidDnsHost(host, requirePublic: true))
            return false;

        return !IsFacebookOpenPixel(host, uri);
    }

    private static bool IsSupportedProxyAddress(Uri address)
    {
        if (!address.IsAbsoluteUri)
            return false;

        if (address.Scheme is not ("http" or "https" or "socks5"))
            return false;

        if (address.Port is <= 0 or > 65535 || HasUserInfo(address) || ContainsControlOrWhitespace(address.OriginalString))
            return false;

        if (address.AbsolutePath != "/" || address.Query.Length != 0 || address.Fragment.Length != 0)
            return false;

        return address.HostNameType switch
        {
            UriHostNameType.Dns => IsValidDnsHost(address.IdnHost, requirePublic: false),
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => true,
            _ => false
        };
    }

    private static bool IsFacebookOpenPixel(string host, Uri uri)
    {
        var isFacebook = host.Equals("facebook.com", StringComparison.OrdinalIgnoreCase)
                         || host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)
                         || host.Equals("facebook.net", StringComparison.OrdinalIgnoreCase)
                         || host.EndsWith(".facebook.net", StringComparison.OrdinalIgnoreCase);
        if (!isFacebook)
            return false;

        var path = uri.AbsolutePath;
        return path.Contains("email_open_log_pic.php", StringComparison.OrdinalIgnoreCase)
               || Uri.UnescapeDataString(path).Contains("email_open_log_pic.php", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidDnsHost(string host, bool requirePublic)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253)
            return false;

        var labels = host.Split('.');
        if (requirePublic && labels.Length < 2)
            return false;

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;

            foreach (var character in label)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character != '-')
                    return false;
            }
        }

        if (!requirePublic)
            return true;

        var tld = labels[^1];
        if (tld.Length < 2 || IsAllAsciiDigits(tld))
            return false;

        foreach (var reserved in ReservedTlds)
        {
            if (string.Equals(tld, reserved, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool IsAllAsciiDigits(string value)
    {
        foreach (var character in value)
        {
            if (!char.IsAsciiDigit(character))
                return false;
        }

        return true;
    }

    private static bool HasUserInfo(Uri uri)
    {
        if (uri.UserInfo.Length != 0)
            return true;

        var original = uri.OriginalString;
        var schemeEnd = original.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;

        var authorityStart = schemeEnd + 3;
        var authorityEnd = authorityStart;
        while (authorityEnd < original.Length && original[authorityEnd] is not ('/' or '?' or '#'))
            authorityEnd++;

        return original.AsSpan(authorityStart, authorityEnd - authorityStart).Contains('@');
    }

    private static bool ContainsControlOrWhitespace(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
                return true;
        }

        return false;
    }

    private static bool IsAllowedMediaType(string mediaType)
        => mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase)
           || mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
           || mediaType.Equals("image/gif", StringComparison.OrdinalIgnoreCase)
           || mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase);

    private static bool HasMatchingMagic(string mediaType, ReadOnlySpan<byte> bytes)
    {
        if (mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            return bytes.StartsWith(PngMagic);

        if (mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase))
            return bytes.StartsWith(JpegMagic);

        if (mediaType.Equals("image/gif", StringComparison.OrdinalIgnoreCase))
            return bytes.StartsWith(Gif87aMagic) || bytes.StartsWith(Gif89aMagic);

        if (mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 12 && bytes.StartsWith(RiffMagic) && bytes.Slice(8, 4).SequenceEqual(WebpMagic);

        return false;
    }

    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> JpegMagic => [0xFF, 0xD8, 0xFF];

    private static ReadOnlySpan<byte> Gif87aMagic => "GIF87a"u8;

    private static ReadOnlySpan<byte> Gif89aMagic => "GIF89a"u8;

    private static ReadOnlySpan<byte> RiffMagic => "RIFF"u8;

    private static ReadOnlySpan<byte> WebpMagic => "WEBP"u8;

    private static bool IsNetworkFailure(Exception exception)
        => exception is HttpRequestException or IOException or SocketException or AuthenticationException;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();

        foreach (var client in _clients)
            client.Dispose();

        _disposeCts.Dispose();
    }
}
