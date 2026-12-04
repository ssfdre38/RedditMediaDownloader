using System.Xml.Linq;

namespace RedditMediaDownloader.Core.Services;

public sealed record DashTracks(string? VideoUrl, string? AudioUrl, bool UsesSegmentedTemplates);

public static class DashManifestParser
{
    public static DashTracks Parse(string mpdXml, string manifestUrl)
    {
        if (string.IsNullOrWhiteSpace(mpdXml))
            return new DashTracks(null, null, false);

        var doc = XDocument.Parse(mpdXml);
        var baseUri = Uri.TryCreate(manifestUrl, UriKind.Absolute, out var parsed) ? parsed : null;

        string? bestVideoUrl = null;
        int bestVideoHeight = -1;
        long bestVideoBandwidth = -1;

        string? bestAudioUrl = null;
        long bestAudioBandwidth = -1;

        var usesSegments = false;

        foreach (var adaptationSet in doc.Descendants().Where(e => e.Name.LocalName == "AdaptationSet"))
        {
            var contentType = (string?)adaptationSet.Attribute("contentType") ?? string.Empty;
            var mimeType = (string?)adaptationSet.Attribute("mimeType") ?? string.Empty;

            foreach (var rep in adaptationSet.Elements().Where(e => e.Name.LocalName == "Representation"))
            {
                var repMime = (string?)rep.Attribute("mimeType") ?? mimeType;
                var isVideo = contentType.Equals("video", StringComparison.OrdinalIgnoreCase) ||
                              repMime.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
                var isAudio = contentType.Equals("audio", StringComparison.OrdinalIgnoreCase) ||
                              repMime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

                if (rep.Elements().Any(e => e.Name.LocalName == "SegmentTemplate") ||
                    adaptationSet.Elements().Any(e => e.Name.LocalName == "SegmentTemplate"))
                {
                    usesSegments = true;
                }

                var baseUrlElem = rep.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL");
                var relUrl = baseUrlElem?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(relUrl))
                    continue;

                var resolved = ResolveUrl(baseUri, relUrl);
                var bandwidth = long.TryParse((string?)rep.Attribute("bandwidth"), out var bw) ? bw : 0;

                if (isVideo)
                {
                    var height = int.TryParse((string?)rep.Attribute("height"), out var h) ? h : 0;
                    if (height > bestVideoHeight || (height == bestVideoHeight && bandwidth > bestVideoBandwidth))
                    {
                        bestVideoHeight = height;
                        bestVideoBandwidth = bandwidth;
                        bestVideoUrl = resolved;
                    }
                }
                else if (isAudio)
                {
                    if (bandwidth > bestAudioBandwidth)
                    {
                        bestAudioBandwidth = bandwidth;
                        bestAudioUrl = resolved;
                    }
                }
            }
        }

        return new DashTracks(bestVideoUrl, bestAudioUrl, usesSegments);
    }

    private static string ResolveUrl(Uri? manifestUri, string candidate)
    {
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var abs))
            return abs.ToString();

        if (manifestUri is not null && Uri.TryCreate(manifestUri, candidate, out var combined))
            return combined.ToString();

        return candidate;
    }
}
