#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using FluentValidation.Results;
using NLog;
using Streamarr.Common.Cache;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Validation;

namespace Streamarr.Core.MetadataSource.Fourthwall
{
    public class Fourthwall : MetadataSourceBase<FourthwallSettings>
    {
        // How far back to look for posts on every sync. Goes well beyond the last sync, so posts missed
        // while the login had expired are picked up afterwards.
        private const int LookbackDays = 90;

        // The listing holds 24 videos per page. Only a safeguard against paging forever.
        private const int MaxListingPages = 100;

        // Matches the href on each video card in the listing page, which ends in a name such as
        // "merry-gamesmas" or in the post's number. Without access to a video the card links to the
        // checkout page for its post instead.
        private static readonly Regex VideoHrefRegex = new Regex(
            @"^[^>]*\shref=""(?<path>/supporters/(?:(?<locked>payments/checkout/posts)|video_embeds|videos|posts)/[^/?""]+)(?:[/?][^""]*)?""",
            RegexOptions.Compiled);

        private static readonly Regex LoadMoreRegex = new Regex(
            @"href=""(/supporters/videos/all/index_load_more\?[^""]+)""",
            RegexOptions.Compiled);

        // Empty for visitors who are not logged in.
        private static readonly Regex SupporterIdRegex = new Regex(
            @"<meta name=""fw-supporter-id"" content=""([^""]*)""",
            RegexOptions.Compiled);

        private static readonly Regex VideoTitleRegex = new Regex(
            @"<div class=""video__title""[^>]*>\s*(.*?)\s*</div>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex VideoInfoRegex = new Regex(
            @"<div class=""video__info""[^>]*>\s*(.*?)\s*</div>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex VideoImageRegex = new Regex(
            @"<img class=""video__image""[^>]+src=""([^""]+)""",
            RegexOptions.Compiled);

        // The video shown on the page. Its description can link to other videos as well.
        private static readonly Regex YouTubePlayerRegex = new Regex(
            @"data-youtube-player-video-id-value=""([\w\-]{11})""",
            RegexOptions.Compiled);

        // Matches all common YouTube URL formats in links and embedded players
        private static readonly Regex YouTubeIdRegex = new Regex(
            @"(?:youtube(?:-nocookie)?\.com/(?:watch\?v=|live/|embed/)|youtu\.be/)([\w\-]{11})(?![\w\-])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Matches the absolute date on the individual post page (both video and post layouts)
        private static readonly Regex AbsoluteDateRegex = new Regex(
            @"<div class=""(?:video-page__meta|post__meta post__meta--static)""[^>]*>\s*([A-Za-z]+ \d{1,2}, \d{4})\s*</div>",
            RegexOptions.Compiled);

        private static readonly Regex OgImageRegex = new Regex(
            @"<meta[^>]+property=""og:image""[^>]+content=""([^""]+)""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex OgImageReverseRegex = new Regex(
            @"<meta[^>]+content=""([^""]+)""[^>]+property=""og:image""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex OgTitleRegex = new Regex(
            @"<meta[^>]+property=""og:title""[^>]+content=""([^""]+)""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex OgTitleReverseRegex = new Regex(
            @"<meta[^>]+content=""([^""]+)""[^>]+property=""og:title""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PageTitleRegex = new Regex(
            @"<title>([^<]+)</title>",
            RegexOptions.Compiled);

        private static readonly Regex RelativeDateRegex = new Regex(
            @"(\d+|an?)\s+(\w+)\s+ago",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly IFourthwallApiClient _client;
        private readonly ICached<Post> _postCache;
        private readonly Logger _logger;

        public Fourthwall(IFourthwallApiClient client, ICacheManager cacheManager, Logger logger)
        {
            _client = client;
            _postCache = cacheManager.GetCache<Post>(GetType(), "posts");
            _logger = logger;
        }

        public override string Name => "Fourthwall";
        public override PlatformType Platform => PlatformType.Fourthwall;

        // When UseYouTubeApi is enabled, delegate livestream status checks to the
        // YouTube source (Fourthwall content IDs are YouTube video IDs).
        public override PlatformType LivestreamDelegatePlatform =>
            Settings.UseYouTubeApi ? PlatformType.YouTube : PlatformType.Fourthwall;

        // ── Validation ─────────────────────────────────────────────────────────

        public override ValidationResult Test()
        {
            if (string.IsNullOrWhiteSpace(Settings.CookiesFilePath))
            {
                return new ValidationResult(new[]
                {
                    new StreamarrValidationFailure("CookiesFilePath", "Upload a cookies file to enable access to Fourthwall content.")
                    {
                        IsWarning = true
                    }
                });
            }

            if (!File.Exists(Settings.CookiesFilePath))
            {
                return new ValidationResult(new[]
                {
                    new ValidationFailure("CookiesFilePath", "Cookies file is missing — please upload a new one.")
                });
            }

            return new ValidationResult();
        }

        // ── Discovery ──────────────────────────────────────────────────────────

        public override CreatorMetadataResult SearchCreator(string query)
        {
            query = (query ?? string.Empty).Trim();

            if (!query.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !query.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Please enter the full URL of the Fourthwall site (e.g., https://namijifreesia.party/)");
            }

            var baseUrl = NormalizeBaseUrl(query);
            _logger.Info("Looking up Fourthwall site: {0}", baseUrl);

            var html = _client.FetchHtml(Settings.CookiesFilePath, baseUrl);
            var domain = new Uri(baseUrl).Host;
            var title = ExtractPageTitle(html);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = DomainToTitle(domain);
            }

            var thumbnailUrl = ExtractThumbnailUrl(html);

            var channel = new ChannelMetadataResult
            {
                Platform = PlatformType.Fourthwall,
                PlatformId = domain,
                PlatformUrl = baseUrl,
                Title = title,
                Description = string.Empty,
                ThumbnailUrl = thumbnailUrl
            };

            return new CreatorMetadataResult
            {
                Name = title,
                Description = string.Empty,
                ThumbnailUrl = thumbnailUrl,
                Channels = new List<ChannelMetadataResult> { channel }
            };
        }

        public override ChannelMetadataResult GetChannelMetadata(string platformUrl)
        {
            var html = _client.FetchHtml(Settings.CookiesFilePath, platformUrl);
            var domain = new Uri(platformUrl).Host;
            var title = ExtractPageTitle(html);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = DomainToTitle(domain);
            }

            var thumbnailUrl = ExtractThumbnailUrl(html);

            return new ChannelMetadataResult
            {
                Platform = PlatformType.Fourthwall,
                PlatformId = domain,
                PlatformUrl = platformUrl,
                Title = title,
                Description = string.Empty,
                ThumbnailUrl = thumbnailUrl
            };
        }

        // ── Content sync ───────────────────────────────────────────────────────

        public override IEnumerable<ContentMetadataResult> GetNewContent(
            string platformUrl,
            string platformId,
            DateTime? since,
            bool checkMembership = false,
            DateTime? membersSince = null)
        {
            var baseUrl = platformUrl.TrimEnd('/');
            var listingUrl = $"{baseUrl}/supporters/videos/all";

            _logger.Info("Fetching Fourthwall video listing: {0}", listingUrl);
            var listingHtml = _client.FetchHtml(Settings.CookiesFilePath, listingUrl);

            _logger.Debug("Listing page HTML (first 2000 chars): {0}",
                listingHtml.Length > 2000 ? listingHtml.Substring(0, 2000) : listingHtml);

            // Fail rather than report "nothing new": the sync would be recorded as successful.
            var supporterId = SupporterIdRegex.Match(listingHtml);
            if (supporterId.Success && string.IsNullOrWhiteSpace(supporterId.Groups[1].Value))
            {
                throw new InvalidOperationException(
                    $"Not logged in to {baseUrl}. The Fourthwall cookies have expired or are missing; upload a new cookies file.");
            }

            // On first sync (since=null) fetch all post pages.
            var cutoff = since?.AddDays(-LookbackDays);

            var cards = GetVideoCards(baseUrl, listingUrl, listingHtml, cutoff);
            _logger.Info("Found {0} video card(s) on {1}", cards.Count, listingUrl);

            var locked = cards.Count(c => c.Locked);
            if (locked > 0)
            {
                _logger.Warn("{0} of {1} Fourthwall video(s) are not included in the current membership", locked, cards.Count);
            }

            var results = new List<ContentMetadataResult>();

            foreach (var card in cards)
            {
                if (card.Locked)
                {
                    continue;
                }

                try
                {
                    var postUrl = baseUrl + card.Path;
                    var post = GetPost(postUrl, card.EstimatedDate);
                    if (post == null)
                    {
                        _logger.Warn("No YouTube URL found in Fourthwall post {0} ('{1}') — skipping", card.Path, card.Title);
                        continue;
                    }

                    results.Add(new ContentMetadataResult
                    {
                        PlatformContentId = post.YouTubeId,
                        PlatformChannelId = platformId,
                        PlatformChannelTitle = card.Title,
                        ContentType = ContentType.Video,
                        Title = card.Title,
                        Description = string.Empty,
                        ThumbnailUrl = card.ThumbnailUrl,
                        AirDateUtc = post.Date,
                        IsAccessible = true
                    });

                    _logger.Debug("Post {0}: YouTube ID={1}, Date={2}", card.Path, post.YouTubeId, post.Date?.ToString("u") ?? "unknown");
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to fetch post {0}", card.Path);
                }
            }

            _logger.Info("GetNewContent for Fourthwall {0}: {1} item(s)", platformUrl, results.Count);
            return results;
        }

        private List<VideoCard> GetVideoCards(string baseUrl, string listingUrl, string html, DateTime? cutoff)
        {
            var cards = new List<VideoCard>();
            var seen = new HashSet<string>();

            for (var page = 1; page <= MaxListingPages; page++)
            {
                var found = ParseVideoCards(html);

                if (page == 1 && found.Count == 0)
                {
                    _logger.Warn("No videos recognised on {0}; the page layout may have changed", listingUrl);
                }

                foreach (var card in found)
                {
                    // Listing is newest-first; first card past the cutoff means all remaining are older.
                    if (card.EstimatedDate < cutoff)
                    {
                        _logger.Debug("Post {0} ({1}) is older than cutoff {2:u} — stopping", card.Path, card.EstimatedDate, cutoff);
                        return cards;
                    }

                    if (seen.Add(card.Path))
                    {
                        cards.Add(card);
                    }
                }

                var loadMore = LoadMoreRegex.Match(html);
                if (!loadMore.Success || !seen.Add(loadMore.Groups[1].Value))
                {
                    return cards;
                }

                try
                {
                    html = _client.FetchTurboStream(Settings.CookiesFilePath, baseUrl + WebUtility.HtmlDecode(loadMore.Groups[1].Value));
                }
                catch (Exception ex)
                {
                    // The newest videos matter most, so carry on with the ones already found.
                    _logger.Warn(ex, "Failed to load older videos from {0}", listingUrl);
                    return cards;
                }
            }

            return cards;
        }

        // Posts hardly change once they are a few days old, so don't load them on every hourly scan.
        // Recent ones are always loaded: a link may be added or replaced before the stream starts.
        private Post? GetPost(string postUrl, DateTime? estimatedDate)
        {
            var isSettled = estimatedDate < DateTime.UtcNow.AddDays(-3);
            var cached = isSettled ? _postCache.Find(postUrl) : null;
            if (cached != null)
            {
                return cached;
            }

            var html = _client.FetchHtml(Settings.CookiesFilePath, postUrl);
            var youtubeId = ExtractYouTubeId(html);
            if (string.IsNullOrWhiteSpace(youtubeId))
            {
                return null;
            }

            var post = new Post(youtubeId, ParseAbsoluteDate(html));
            if (isSettled)
            {
                _postCache.Set(postUrl, post, TimeSpan.FromDays(1));
            }

            return post;
        }

        // ── Single / batch lookup ──────────────────────────────────────────────

        public override ContentMetadataResult? GetContentMetadata(string platformContentId)
        {
            // Fourthwall content is identified by YouTube video ID;
            // individual lookup is not supported at this layer.
            return null;
        }

        public override IEnumerable<ContentMetadataResult> GetContentMetadataBatch(
            IEnumerable<string> platformContentIds)
        {
            return Enumerable.Empty<ContentMetadataResult>();
        }

        // ── Livestream status ──────────────────────────────────────────────────

        public override IEnumerable<ContentStatusUpdate> GetLivestreamStatusUpdates(
            IEnumerable<string> platformContentIds)
        {
            // Fourthwall videos are unlisted YouTube videos; live status is not tracked here.
            return Enumerable.Empty<ContentStatusUpdate>();
        }

        // ── Parsing helpers ────────────────────────────────────────────────────

        private sealed class Post
        {
            public string YouTubeId { get; }
            public DateTime? Date { get; }

            public Post(string youTubeId, DateTime? date)
            {
                YouTubeId = youTubeId;
                Date = date;
            }
        }

        private sealed class VideoCard
        {
            public string Path { get; }
            public string Title { get; }
            public string ThumbnailUrl { get; }
            public DateTime? EstimatedDate { get; }
            public bool Locked { get; }

            public VideoCard(string path, string title, string thumbnailUrl, DateTime? estimatedDate, bool locked)
            {
                Locked = locked;
                Path = path;
                Title = title;
                ThumbnailUrl = thumbnailUrl;
                EstimatedDate = estimatedDate;
            }
        }

        private List<VideoCard> ParseVideoCards(string html)
        {
            var cards = new List<VideoCard>();

            // Split on the test ID attribute present on each video card anchor
            var segments = html.Split(
                new[] { "data-testid=\"VideoCatalog.Video\"" },
                StringSplitOptions.RemoveEmptyEntries);

            // First segment is content before the first card
            for (var i = 1; i < segments.Length; i++)
            {
                var seg = segments[i];

                var hrefMatch = VideoHrefRegex.Match(seg);
                if (!hrefMatch.Success)
                {
                    continue;
                }

                var path = hrefMatch.Groups["path"].Value;
                var title = WebUtility.HtmlDecode(VideoTitleRegex.Match(seg).Groups[1].Value.Trim());
                var relativeDate = VideoInfoRegex.Match(seg).Groups[1].Value.Trim();
                var thumbnailUrl = WebUtility.HtmlDecode(VideoImageRegex.Match(seg).Groups[1].Value);

                cards.Add(new VideoCard(path, title, thumbnailUrl, ParseRelativeDate(relativeDate), hrefMatch.Groups["locked"].Success));
            }

            if (cards.Count > 0 && cards.Count < segments.Length - 1)
            {
                _logger.Warn("{0} of {1} Fourthwall video(s) could not be read; the page layout may have changed", segments.Length - 1 - cards.Count, segments.Length - 1);
            }

            return cards;
        }

        private static string? ExtractYouTubeId(string html)
        {
            var match = YouTubePlayerRegex.Match(html);
            if (!match.Success)
            {
                match = YouTubeIdRegex.Match(html);
            }

            return match.Success ? match.Groups[1].Value : null;
        }

        private static DateTime? ParseAbsoluteDate(string html)
        {
            var match = AbsoluteDateRegex.Match(html);
            if (!match.Success)
            {
                return null;
            }

            if (DateTime.TryParseExact(
                match.Groups[1].Value.Trim(),
                new[] { "MMM d, yyyy", "MMMM d, yyyy" },
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var date))
            {
                return date.ToUniversalTime();
            }

            return null;
        }

        private static DateTime? ParseRelativeDate(string relativeDate)
        {
            if (string.IsNullOrWhiteSpace(relativeDate))
            {
                return null;
            }

            var text = relativeDate.Trim().ToLowerInvariant();
            var now = DateTime.UtcNow;

            if (text == "just now" || text == "moments ago")
            {
                return now;
            }

            if (text == "yesterday")
            {
                return now.AddDays(-1);
            }

            var match = RelativeDateRegex.Match(text);
            if (!match.Success)
            {
                return null;
            }

            var rawAmount = match.Groups[1].Value;
            var amount = rawAmount == "a" || rawAmount == "an" ? 1 : int.Parse(rawAmount);
            var unit = match.Groups[2].Value.TrimEnd('s'); // "days" → "day"

            return unit switch
            {
                "minute" => now.AddMinutes(-amount),
                "hour"   => now.AddHours(-amount),
                "day"    => now.AddDays(-amount),
                "week"   => now.AddDays(-amount * 7),
                "month"  => now.AddDays(-amount * 30),
                "year"   => now.AddDays(-amount * 365),
                _        => (DateTime?)null
            };
        }

        private static string NormalizeBaseUrl(string url)
        {
            var uri = new Uri(url);
            return $"{uri.Scheme}://{uri.Host}/";
        }

        private static string ExtractMetaProperty(string html, Regex forward, Regex reverse)
        {
            var m = forward.Match(html);
            if (m.Success)
            {
                return m.Groups[1].Value.Trim();
            }

            m = reverse.Match(html);
            return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
        }

        private static string ExtractPageTitle(string html)
        {
            var title = ExtractMetaProperty(html, OgTitleRegex, OgTitleReverseRegex);
            if (!string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            var pageTitle = PageTitleRegex.Match(html);
            return pageTitle.Success ? pageTitle.Groups[1].Value.Trim() : string.Empty;
        }

        private static string ExtractThumbnailUrl(string html)
            => ExtractMetaProperty(html, OgImageRegex, OgImageReverseRegex);

        private static string DomainToTitle(string domain)
        {
            if (domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                return domain.Substring(4);
            }

            return domain;
        }

        public override string GetDownloadUrl(string platformContentId) =>
            $"https://www.youtube.com/watch?v={platformContentId}";
    }
}
