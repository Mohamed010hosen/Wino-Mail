using System;
using System.Collections.Generic;
using Wino.Core.Domain;
using Wino.Tuval.Policy;

namespace Wino.Mail.Rendering;

// Personal build: wider tracker and link-cleaning rules for the native reader.
public static class MailPrivacyPolicy
{
    private static readonly string[] ExtraTrackerHosts =
    [
        "trackcmp.net",
        "open.beehiiv.com",
        "t.sailthru.com",
        "click.getresponse.com"
    ];

    private static readonly string[] TrackingPathExtensions = [".gif", ".png", ".jpg", ".jpeg", ".webp", ".php", ".aspx"];

    private static readonly string[] ExtraTrackingPathPrefixes =
    [
        "/pixel",
        "/beacon",
        "/track",
        "/trk",
        "/tracking",
        "/email/open",
        "/email_open_log_pic"
    ];

    private static readonly string[] BlockedElementTags =
    [
        "script",
        "iframe",
        "frame",
        "frameset",
        "object",
        "embed",
        "applet",
        "link",
        "base",
        "source",
        "track",
        "noscript"
    ];

    private static readonly string[] UnwrappedElementTags =
    [
        "audio",
        "video",
        "portal"
    ];

    public static MailPolicy Value { get; } = Create();

    public static MailPolicy Blocked { get; } = CreateBlocked();

    public static MailPolicy For(RemoteContentMode mode)
        => mode == RemoteContentMode.BlockAll ? Blocked : Value;

    private static MailPolicy Create()
    {
        var baseline = MailPolicy.Default;
        var trackers = baseline.Resources.Trackers;
        var hosts = new List<string>(trackers.Hosts);
        foreach (var host in ExtraTrackerHosts)
        {
            if (!hosts.Contains(host))
                hosts.Add(host);
        }

        var paths = new List<TrackingPathRule>(trackers.Paths);
        foreach (var prefix in ExtraTrackingPathPrefixes)
            paths.Add(new TrackingPathRule(prefix, TrackingPathExtensions));

        var resources = baseline.Resources with { Trackers = trackers with { Hosts = hosts, Paths = paths } };
        var links = baseline.Links with
        {
            TrackingParameters = new List<string>(Constants.LinkTrackingParameters),
            TrackingParameterPrefixes = new List<string> { Constants.LinkTrackingParameterPrefix }
        };

        return baseline with { Resources = resources, Links = links };
    }

    private static MailPolicy CreateBlocked()
    {
        var elements = new Dictionary<string, ElementRule>(Value.Sanitizer.Elements, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in BlockedElementTags)
            elements[tag] = new ElementRule("wino.block." + tag, ElementAction.Remove, new HashSet<string>());
        foreach (var tag in UnwrappedElementTags)
            elements[tag] = new ElementRule("wino.unwrap." + tag, ElementAction.Unwrap, new HashSet<string>());

        return Value with
        {
            Resources = Value.Resources with
            {
                Mode = RemoteContentMode.BlockAll,
                // shortcut: Tuval 1.1.1 treats empty RemoteKinds as unrestricted; replace the sentinel with an explicit deny-all option when Tuval exposes one.
                RemoteKinds = new HashSet<ResourceKind> { (ResourceKind)byte.MaxValue }
            },
            Css = Value.Css with { DropImports = true },
            Sanitizer = Value.Sanitizer with { Elements = elements }
        };
    }
}
