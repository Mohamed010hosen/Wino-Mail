using System.Runtime.CompilerServices;
using System.Text;
using Wino.Core.Domain;
using Wino.Mail.Rendering;
using Wino.Services;
using Wino.Tuval.Dom;
using Wino.Tuval.Html;
using Wino.Tuval.Policy;

namespace ReaderPrivacyChecks;

internal static class Program
{
    private const string SyntheticHtml = """
<!doctype html>
<html>
<head>
  <title>Reader privacy checks</title>
  <base href="https://attacker.example.invalid/">
  <link rel="preconnect" href="https://fonts.example.invalid">
  <link rel="dns-prefetch" href="//dns.example.invalid">
  <link rel="preload" href="https://cdn.example.invalid/app.js" as="script">
  <meta http-equiv="refresh" content="0;url=https://refresh.example.invalid/">
</head>
<body>
  <p id="visible">Hello reader | مرحبا بالعالم</p>
  <script>alert('script-marker')</script>
  <iframe src="https://frame.example.invalid/embed"></iframe>
  <object data="https://object.example.invalid/file.swf"></object>
  <embed src="https://embed.example.invalid/plugin">
  <div id="event-target" onclick="alert('event-marker')" onmouseover="alert('event-marker-2')">Event trap</div>
  <audio controls src="https://audio.example.invalid/tone.mp3"><p id="audio-fallback">Audio fallback <img id="audio-inline" src="cid:audio-logo" alt="Audio inline"></p></audio>
  <video controls src="https://video.example.invalid/movie.mp4"><p id="video-fallback">Video fallback <img id="video-inline" src="cid:video-logo" alt="Video inline"></p><track src="https://track.example.invalid/captions.vtt"></video>
  <portal src="https://portal.example.invalid/page"><p id="portal-fallback">Portal fallback</p></portal>
  <picture><source srcset="https://source.example.invalid/photo.webp"><img id="picture-logo" src="cid:picture-logo" alt="Picture"></picture>
  <img id="inline-logo" src="cid:logo" alt="Inline logo">
  <img id="remote-pixel" src="https://pixel.example.invalid/pixel.png" width="1" height="1" alt="">
</body>
</html>
""";

    private static readonly HashSet<string> ForbiddenTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script",
        "iframe",
        "object",
        "embed",
        "link",
        "base",
        "audio",
        "video",
        "source",
        "track",
        "portal"
    };

    private static readonly string[] RemovedMarkers =
    [
        "script-marker",
        "frame.example.invalid",
        "object.example.invalid",
        "embed.example.invalid",
        "audio.example.invalid",
        "video.example.invalid",
        "track.example.invalid",
        "source.example.invalid",
        "portal.example.invalid",
        "fonts.example.invalid",
        "dns.example.invalid",
        "cdn.example.invalid",
        "attacker.example.invalid",
        "refresh.example.invalid",
        "event-marker"
    ];

    private static readonly (ResourceKind Kind, ResourceInitiator Initiator)[] RemoteCases =
    [
        (ResourceKind.Image, ResourceInitiator.ImgSrc),
        (ResourceKind.Image, ResourceInitiator.ImgSrcset),
        (ResourceKind.Image, ResourceInitiator.CssBackground),
        (ResourceKind.Font, ResourceInitiator.CssFontFace),
        (ResourceKind.StyleSheet, ResourceInitiator.CssImport),
        (ResourceKind.Image, ResourceInitiator.SvgReference)
    ];

    private static void Main()
    {
        CheckPolicy();
        CheckPolicyWiring();
        CheckSanitizing();
        CheckLinks();
        Console.WriteLine("Reader privacy checks passed.");
    }

    private static void CheckPolicy()
    {
        var policy = MailPrivacyPolicy.Blocked;

        Require(policy.Css.DropImports, "Blocked policy must drop CSS imports.");
        Require(policy.Resources.Mode == RemoteContentMode.BlockAll, "Blocked policy must block all remote content.");
        Require(policy.Resources.RemoteKinds.Count > 0, "Blocked policy must use a nonempty RemoteKinds set.");
        Require(
            !Enum.GetValues<ResourceKind>().Any(policy.Resources.RemoteKinds.Contains),
            "Blocked policy RemoteKinds must match no real ResourceKind.");

        var expectedActions = new (string Tag, ElementAction Action)[]
        {
            ("script", ElementAction.Remove),
            ("iframe", ElementAction.Remove),
            ("object", ElementAction.Remove),
            ("embed", ElementAction.Remove),
            ("link", ElementAction.Remove),
            ("base", ElementAction.Remove),
            ("audio", ElementAction.Unwrap),
            ("video", ElementAction.Unwrap),
            ("portal", ElementAction.Unwrap),
            ("source", ElementAction.Remove),
            ("track", ElementAction.Remove)
        };

        foreach (var (tag, action) in expectedActions)
        {
            Require(
                policy.Sanitizer.Elements.TryGetValue(tag, out var rule) && rule.Action == action,
                $"Blocked policy must apply {action} to <{tag}>.");
        }

        Require(
            ReferenceEquals(MailPrivacyPolicy.For(RemoteContentMode.BlockAll), MailPrivacyPolicy.Blocked),
            "BlockAll mode must select the strict blocked policy.");
        Require(
            ReferenceEquals(MailPrivacyPolicy.For(RemoteContentMode.BlockTrackers), MailPrivacyPolicy.Value),
            "BlockTrackers mode must select the tracker-only policy.");
        Require(
            ReferenceEquals(MailPrivacyPolicy.For(RemoteContentMode.LoadEverything), MailPrivacyPolicy.Value),
            "LoadEverything mode must still select the configurable policy, not bypass the tracker rules.");
    }

    private static void CheckPolicyWiring([CallerFilePath] string testSourcePath = "")
    {
        var renderingDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testSourcePath)!, "..", "..", "src", "Wino.Mail.Rendering"));
        var callsites = new (string File, string Guard)[]
        {
            ("EngineMailMessageReader.cs", "isEverythingBlocked"),
            ("EngineHtmlReaderSession.cs", "isBlocked"),
            ("EngineHtmlPrintSource.cs", "RemoteContentMode.BlockAll")
        };

        foreach (var (file, guard) in callsites)
        {
            var source = File.ReadAllText(Path.Combine(renderingDirectory, file));
            Require(
                source.Contains($"MailPrivacyPolicy.For({guard}", StringComparison.Ordinal),
                $"{file} must select its reader policy through MailPrivacyPolicy.For({guard}).");
        }

        var readerSource = File.ReadAllText(Path.Combine(renderingDirectory, "EngineMailMessageReader.cs"));
        Require(
            readerSource.Contains("_view.LoadAsync(variant, loadOptions with", StringComparison.Ordinal),
            "Translation variants must reuse the message's guarded load options.");
        Require(
            readerSource.Contains("_view.LoadAsync(content, loadOptions with", StringComparison.Ordinal),
            "Returning from a translation must reload the message with its guarded load options.");

        var privacySourcePath = Path.GetFullPath(Path.Combine(renderingDirectory, "..", "Wino.Mail.ViewModels", "MailRenderingPageViewModel.Privacy.cs"));
        var privacySource = File.ReadAllText(privacySourcePath);
        Require(
            privacySource.Contains("IsPrivacyCountVisible => BlockedTrackerCount > 0 &&", StringComparison.Ordinal)
            && privacySource.Contains("(PrivacyState == PrivacyButtonState.Count || PrivacyState == PrivacyButtonState.Blocked);", StringComparison.Ordinal),
            "Strict mode must keep the recognized blocked-tracker count visible.");
        Require(
            privacySource.Split("[NotifyPropertyChangedFor(nameof(IsPrivacyCountVisible))]", StringSplitOptions.None).Length - 1 >= 2,
            "Both tracker count and privacy state changes must notify IsPrivacyCountVisible.");
    }

    private static void CheckSanitizing()
    {
        var policy = MailPrivacyPolicy.Blocked;
        var document = HtmlParser.ParseDocument(SyntheticHtml.AsSpan());
        var body = document.Body ?? throw new InvalidOperationException("Synthetic HTML must have a body.");

        _ = Sanitizer.Sanitize(document, policy.Sanitizer, ContentContext.Reader);
        var sanitizedHtml = HtmlSerializer.Serialize(document);
        var sanitizedDocument = HtmlParser.ParseDocument(sanitizedHtml.AsSpan());
        var elements = Elements(sanitizedDocument).ToArray();

        foreach (var element in elements)
        {
            var tag = TagName(element);
            Require(!ForbiddenTags.Contains(tag), $"Dangerous tag <{tag}> survived sanitizing.");

            for (var index = 0; index < element.AttributeCount; index++)
            {
                var attribute = element.GetAttributeAt(index);
                var name = AttributeName(element, attribute);
                Require(!name.StartsWith("on", StringComparison.OrdinalIgnoreCase), $"Event handler '{name}' survived sanitizing.");

                if (tag.Equals("meta", StringComparison.OrdinalIgnoreCase)
                    && name.Equals("http-equiv", StringComparison.OrdinalIgnoreCase)
                    && attribute.Value.Equals("refresh", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Meta refresh survived sanitizing.");
            }
        }

        foreach (var marker in RemovedMarkers)
        {
            Require(
                !sanitizedHtml.Contains(marker, StringComparison.OrdinalIgnoreCase),
                $"Removed content marker '{marker}' survived sanitizing.");
        }

        var visibleText = TextContent(sanitizedDocument);
        Require(visibleText.Contains("Hello reader", StringComparison.Ordinal), "Visible English text was not retained.");
        Require(visibleText.Contains("مرحبا بالعالم", StringComparison.Ordinal), "Visible Arabic text was not retained.");

        foreach (var fallback in new[] { "Audio fallback", "Video fallback", "Portal fallback" })
            Require(visibleText.Contains(fallback, StringComparison.Ordinal), $"Safe fallback '{fallback}' was not retained.");

        var images = elements.Where(element => TagName(element).Equals("img", StringComparison.OrdinalIgnoreCase)).ToArray();
        Require(images.Length == 5, $"Expected all five synthetic images after sanitizing, got {images.Length}.");

        foreach (var inlineCid in new[] { "cid:logo", "cid:audio-logo", "cid:video-logo", "cid:picture-logo" })
            Require(images.Any(image => HasAttribute(image, "src", inlineCid)), $"Inline cid image '{inlineCid}' was not retained.");
        // Sanitizing keeps remote URLs; ResourceDecider is the remote-content enforcement point.
        Require(
            images.Any(image => HasAttribute(image, "src", "https://pixel.example.invalid/pixel.png")),
            "Remote pixel URL must remain after sanitizing for the resource decider to block it.");

        var strictUser = new UserPolicyAdjustments { RemoteContent = RemoteContentMode.BlockAll };
        var loadEverythingUser = new UserPolicyAdjustments { RemoteContent = RemoteContentMode.LoadEverything };
        var strictDecider = new ResourceDecider(policy.With(strictUser).Resources, strictUser);
        var independentDecider = new ResourceDecider(policy.With(loadEverythingUser).Resources, loadEverythingUser);

        foreach (var scheme in new[] { Uri.UriSchemeHttps, Uri.UriSchemeHttp })
        {
            var url = $"{scheme}://cdn.example.invalid/asset";

            foreach (var (kind, initiator) in RemoteCases)
            {
                var request = new ResourceRequest(url, kind, initiator, body, default);
                Require(
                    !strictDecider.Decide(request).Allowed,
                    $"Strict decider allowed remote resource {url} ({kind}/{initiator}).");
                Require(
                    !independentDecider.Decide(request).Allowed,
                    $"Blocked resource policy allowed remote resource {url} ({kind}/{initiator}) with LoadEverything.");
            }
        }

        foreach (var allowedUrl in new[] { "cid:logo", "data:image/png;base64,AAAA" })
        {
            var request = new ResourceRequest(allowedUrl, ResourceKind.Image, ResourceInitiator.ImgSrc, body, default);
            Require(strictDecider.Decide(request).Allowed, $"Strict decider blocked local image '{allowedUrl}'.");
        }
    }

    private static void CheckLinks()
    {
        var sanitizer = new LinkSanitizer();

        var cleanedCases = new (string Original, int Removed, string Query)[]
        {
            (
                "https://links.example.invalid/landing?%75tm%5Fsource=news&UTM_Medium=email&UtM_Campaign=spring&token=AbC%2B123&code=abc_123-XYZ#section-2",
                3,
                "?token=AbC%2B123&code=abc_123-XYZ"
            ),
            (
                "https://links.example.invalid/landing?li_fat_id=one&Li_Fat_Id=two&token=AbC%2B123&code=abc_123-XYZ#section-2",
                2,
                "?token=AbC%2B123&code=abc_123-XYZ"
            ),
            (
                "https://links.example.invalid/landing?mtm_campaign=launch&MTM_CAMPAIGN=retry&token=AbC%2B123&code=abc_123-XYZ#section-2",
                2,
                "?token=AbC%2B123&code=abc_123-XYZ"
            ),
            (
                "https://links.example.invalid/landing?_kx=one&_KX=two&token=AbC%2B123&code=abc_123-XYZ#section-2",
                2,
                "?token=AbC%2B123&code=abc_123-XYZ"
            )
        };

        foreach (var (originalText, expectedRemoved, expectedQuery) in cleanedCases)
        {
            var original = new Uri(originalText);
            var cleaned = sanitizer.Clean(original, out var removedCount);

            Require(removedCount == expectedRemoved, $"Expected {expectedRemoved} removed parameters from '{originalText}', got {removedCount}.");
            Require(cleaned.Scheme == "https", $"Scheme changed for '{originalText}'.");
            Require(cleaned.Host == "links.example.invalid", $"Host changed for '{originalText}'.");
            Require(cleaned.AbsolutePath == "/landing", $"Path changed for '{originalText}'.");
            Require(cleaned.Query == expectedQuery, $"Query changed unexpectedly for '{originalText}': {cleaned.Query}");
            Require(cleaned.Fragment == "#section-2", $"Fragment changed for '{originalText}': {cleaned.Fragment}");
        }

        CheckUntouchedLink(sanitizer, "https://links.example.invalid/landing?token=AbC%2B123&code=abc_123-XYZ#section-2");
        CheckUntouchedLink(sanitizer, "https://links.example.invalid/plain-page#top");

        var policyParameters = new HashSet<string>(MailPrivacyPolicy.Value.Links.TrackingParameters, StringComparer.OrdinalIgnoreCase);
        foreach (var key in Constants.LinkTrackingParameters)
        {
            Require(policyParameters.Contains(key), $"Reader policy is missing tracking parameter '{key}'.");

            var original = new Uri($"https://links.example.invalid/landing?{key}=tracked&token=keep#section-2");
            var cleaned = sanitizer.Clean(original, out var removedCount);
            Require(removedCount == 1, $"Expected '{key}' to be removed once, got {removedCount} removals.");
            Require(cleaned.Query == "?token=keep", $"Tracking parameter '{key}' changed the kept query to '{cleaned.Query}'.");
            Require(cleaned.Fragment == "#section-2", $"Tracking parameter '{key}' changed the link fragment.");
        }
    }

    private static void CheckUntouchedLink(LinkSanitizer sanitizer, string originalText)
    {
        var original = new Uri(originalText);
        var cleaned = sanitizer.Clean(original, out var removedCount);

        Require(removedCount == 0, $"Expected no removed parameters from '{originalText}', got {removedCount}.");
        Require(ReferenceEquals(cleaned, original), $"Untouched link was rebuilt: '{originalText}'.");
    }

    private static string TagName(Element element)
        => element.OwnerDocument.Atoms.GetString(element.LocalName);

    private static string AttributeName(Element element, AttributeEntry attribute)
        => element.OwnerDocument.Atoms.GetString(attribute.Name);

    private static bool HasAttribute(Element element, string name, string value)
    {
        for (var index = 0; index < element.AttributeCount; index++)
        {
            var attribute = element.GetAttributeAt(index);
            if (AttributeName(element, attribute).Equals(name, StringComparison.OrdinalIgnoreCase)
                && attribute.Value == value)
                return true;
        }

        return false;
    }

    private static IEnumerable<Element> Elements(Node node)
    {
        if (node is Element element)
            yield return element;

        for (var child = node.FirstChild; child is not null; child = child.NextSibling)
        {
            foreach (var descendant in Elements(child))
                yield return descendant;
        }
    }

    private static string TextContent(Node node)
    {
        var builder = new StringBuilder();
        AppendText(node, builder);
        return builder.ToString();
    }

    private static void AppendText(Node node, StringBuilder builder)
    {
        if (node is Text text)
            builder.Append(text.Data);

        for (var child = node.FirstChild; child is not null; child = child.NextSibling)
            AppendText(child, builder);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
