using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Wino.Tuval.Dom;
using Wino.Tuval.Html;
using Wino.Tuval.Policy;
using Wino.Tuval.Primitives;

namespace Wino.Mail.Rendering;

public sealed partial class EngineMailMessageReader
{
    private const int PresentationMaxBytes = 512 * 1024;
    private const string CollapseStyle = "display:inline-block;width:0;height:0;overflow:hidden";

    private static readonly HashSet<string> GenericDecorativeAlts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Header",
        "Logo",
        "Banner",
        "Image",
        "Spacer"
    };

    private static readonly (string Original, string Replacement)[] HelveticaFallbacks =
    [
        ("\"Helvetica Neue\", Helvetica, sans-serif", "\"Helvetica Neue\", Helvetica, Arial, sans-serif"),
        ("'Helvetica Neue', Helvetica, sans-serif", "'Helvetica Neue', Helvetica, Arial, sans-serif"),
        ("Helvetica Neue, Helvetica, sans-serif", "Helvetica Neue, Helvetica, Arial, sans-serif"),
        ("\"Helvetica Neue\", sans-serif", "\"Helvetica Neue\", Arial, sans-serif"),
        ("'Helvetica Neue', sans-serif", "'Helvetica Neue', Arial, sans-serif"),
        ("Helvetica Neue, sans-serif", "Helvetica Neue, Arial, sans-serif"),
        ("\"Helvetica Neue\",Helvetica,sans-serif", "\"Helvetica Neue\",Helvetica,Arial,sans-serif"),
        ("'Helvetica Neue',Helvetica,sans-serif", "'Helvetica Neue',Helvetica,Arial,sans-serif"),
        ("Helvetica Neue,Helvetica,sans-serif", "Helvetica Neue,Helvetica,Arial,sans-serif"),
        ("\"Helvetica Neue\",sans-serif", "\"Helvetica Neue\",Arial,sans-serif"),
        ("'Helvetica Neue',sans-serif", "'Helvetica Neue',Arial,sans-serif"),
        ("Helvetica Neue,sans-serif", "Helvetica Neue,Arial,sans-serif")
    ];

    private IMailContent CreateDisplayContent(IMailContent original,
                                              bool stripTracking,
                                              bool blockAll,
                                              LinkPolicy linkPolicy,
                                              CancellationToken cancellationToken,
                                              out List<string> cleanedLinkHosts)
    {
        cleanedLinkHosts = [];
        var body = original.Body;

        if (body.Kind != MailBodyKind.Html || body.Bytes.IsEmpty)
            return original;

        var buildDisplayVariant = OperatingSystem.IsWindows() && body.Bytes.Length <= PresentationMaxBytes;

        if (!buildDisplayVariant)
            return original;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var html = DecodeBody(body).TrimStart('\uFEFF');

            if (!blockAll
                && !stripTracking
                && html.IndexOf("Helvetica Neue", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return original;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var document = HtmlParser.ParseDocument(html);
            cancellationToken.ThrowIfCancellationRequested();

            var changed = false;
            var hosts = new List<string>();
            ApplyDocumentChanges(document, buildDisplayVariant, blockAll, stripTracking, linkPolicy, hosts, ref changed, cancellationToken);
            cleanedLinkHosts = hosts;

            if (!changed)
                return original;

            cancellationToken.ThrowIfCancellationRequested();
            var serialized = HtmlSerializer.Serialize(document);
            cancellationToken.ThrowIfCancellationRequested();

            return new MessageHtmlVariantContent(HtmlMailContent.FromHtml(serialized), original);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cleanedLinkHosts = [];
            return original;
        }
    }

    private static void ApplyDocumentChanges(Document document,
                                             bool buildDisplayVariant,
                                             bool blockAll,
                                             bool stripTracking,
                                             LinkPolicy linkPolicy,
                                             List<string> cleanedLinkHosts,
                                             ref bool changed,
                                             CancellationToken cancellationToken)
    {
        var atoms = document.Atoms;
        var imgAtom = atoms.Intern("img");
        var anchorAtom = atoms.Intern("a");
        var spanAtom = atoms.Intern("span");
        var styleAtom = atoms.Intern("style");
        var srcAtom = atoms.Intern("src");
        var srcsetAtom = atoms.Intern("srcset");
        var altAtom = atoms.Intern("alt");
        var titleAtom = atoms.Intern("title");
        var hrefAtom = atoms.Intern("href");
        var widthAtom = atoms.Intern("width");
        var heightAtom = atoms.Intern("height");
        var hideRemoteImages = buildDisplayVariant && blockAll;
        var seenHrefs = stripTracking ? new HashSet<string>(StringComparer.Ordinal) : null;
        var sanitizer = stripTracking ? new Wino.Services.LinkSanitizer() : null;
        var node = document.FirstChild;
        var visited = 0;

        while (node is not null)
        {
            if ((visited++ & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            if (node is Element element)
            {
                if (buildDisplayVariant)
                {
                    var style = element.GetAttribute(styleAtom);
                    if (style is not null && TryAddArialFallback(style, out var updatedStyle))
                    {
                        element.SetAttribute(styleAtom, updatedStyle);
                        changed = true;
                    }

                    if (hideRemoteImages
                        && element.IsHtml(imgAtom)
                        && ShouldHideRemoteImage(element, srcAtom, srcsetAtom, altAtom, titleAtom, widthAtom, heightAtom, style)
                        && WrapCollapsedImage(document, element, spanAtom, styleAtom))
                    {
                        changed = true;
                    }
                }

                if (stripTracking
                    && seenHrefs is not null
                    && sanitizer is not null
                    && element.IsHtml(anchorAtom))
                {
                    CollectCleanedLinkHost(element.GetAttribute(hrefAtom), linkPolicy, sanitizer, seenHrefs, cleanedLinkHosts);
                }
            }

            var child = node.FirstChild;
            if (child is not null)
            {
                node = child;
                continue;
            }

            while (node is not null && node.NextSibling is null)
                node = node.Parent;

            node = node?.NextSibling;
        }
    }

    private static bool ShouldHideRemoteImage(Element image,
                                              Atom srcAtom,
                                              Atom srcsetAtom,
                                              Atom altAtom,
                                              Atom titleAtom,
                                              Atom widthAtom,
                                              Atom heightAtom,
                                              string? style)
    {
        var src = image.GetAttribute(srcAtom);
        if (!TryGetHttpUri(src, out var uri) || uri is null)
            return false;
        if (uri.AbsolutePath.Contains("email_open_log_pic.php", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(image.GetAttribute(srcsetAtom)))
            return false;
        if (!string.IsNullOrWhiteSpace(image.GetAttribute(titleAtom)))
            return false;

        var alt = image.GetAttribute(altAtom);
        if (!string.IsNullOrWhiteSpace(alt) && !GenericDecorativeAlts.Contains(alt.Trim()))
            return false;

        var width = ReadDimension(image.GetAttribute(widthAtom), style, "width");
        var height = ReadDimension(image.GetAttribute(heightAtom), style, "height");

        return width is null || height is null || (width.Value > 2f && height.Value > 2f);
    }

    private static bool WrapCollapsedImage(Document document, Element image, Atom spanAtom, Atom styleAtom)
    {
        if (image.Parent is not { } parent)
            return false;

        var wrapper = document.CreateElement(spanAtom, Namespace.Html);
        wrapper.SetAttribute(styleAtom, CollapseStyle);
        parent.InsertBefore(wrapper, image);
        wrapper.AppendChild(image);
        return true;
    }

    private static bool TryAddArialFallback(string style, out string updated)
    {
        updated = style;

        if (style.IndexOf("Helvetica Neue", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        var parts = style.Split(';');
        var changed = false;

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var colon = part.IndexOf(':');
            if (colon < 0)
                continue;
            if (!string.Equals(part[..colon].Trim(), "font-family", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = part[(colon + 1)..];
            if (value.IndexOf("Helvetica Neue", StringComparison.OrdinalIgnoreCase) < 0
                || value.IndexOf("Arial", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                continue;
            }

            var replaced = value;
            foreach (var (original, replacement) in HelveticaFallbacks)
                replaced = replaced.Replace(original, replacement, StringComparison.Ordinal);

            if (string.Equals(replaced, value, StringComparison.Ordinal))
                continue;

            parts[i] = part[..(colon + 1)] + replaced;
            changed = true;
        }

        if (!changed)
            return false;

        updated = string.Join(';', parts);
        return true;
    }

    private static void CollectCleanedLinkHost(string? href,
                                               LinkPolicy linkPolicy,
                                               Wino.Services.LinkSanitizer sanitizer,
                                               HashSet<string> seenHrefs,
                                               List<string> cleanedLinkHosts)
    {
        if (string.IsNullOrWhiteSpace(href))
            return;

        var trimmed = href.Trim();
        if (!TryGetHttpUri(trimmed, out _) || !seenHrefs.Add(trimmed))
            return;

        var resolved = LinkResolver.Resolve(trimmed, linkPolicy);
        if (resolved is null
            || !TryGetHttpUri(resolved.Effective, out var effectiveUri)
            || effectiveUri is null)
        {
            return;
        }

        _ = sanitizer.Clean(effectiveUri, out var removedBySanitizer);

        if (resolved.RemovedTrackingParameters > 0 || removedBySanitizer > 0)
            cleanedLinkHosts.Add(effectiveUri.IdnHost);
    }

    private static bool TryGetHttpUri(string? value, out Uri? uri)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            && (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    private static float? ReadDimension(string? attributeValue, string? style, string propertyName)
    {
        if (TryParsePixels(attributeValue, out var pixels))
            return pixels;

        if (string.IsNullOrEmpty(style))
            return null;

        foreach (var declaration in style.Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0)
                continue;
            if (!string.Equals(declaration[..colon].Trim(), propertyName, StringComparison.OrdinalIgnoreCase))
                continue;

            return TryParsePixels(declaration[(colon + 1)..], out pixels) ? pixels : null;
        }

        return null;
    }

    private static bool TryParsePixels(string? value, out float pixels)
    {
        pixels = 0;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim();
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            text = text[..^2].Trim();

        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out pixels) && pixels >= 0;
    }
}
