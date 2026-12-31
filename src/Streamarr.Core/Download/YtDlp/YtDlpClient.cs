using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using NLog;
using Streamarr.Common.Disk;
using Streamarr.Common.Processes;
using Streamarr.Core.Configuration;

namespace Streamarr.Core.Download.YtDlp
{
    public interface IYtDlpClient
    {
        YtDlpDownloadResult Download(int contentId, string url, string outputPath, bool isLive = false, string cookiesFilePath = null, Action<YtDlpProgress> onProgress = null, Action onStarted = null, string outputFilename = null, string metadataTitle = null);

        /// <summary>
        /// Runs a single yt-dlp attempt WITHOUT acquiring a concurrency slot — the caller must
        /// is responsible for any concurrency limiting (live recordings are not slot-limited). When <paramref name="keepPartialsOnFailure"/>
        /// is true, partial fragment files are NOT deleted on failure, so a subsequent attempt with
        /// the same output path can resume from them (-k --live-from-start).
        /// </summary>
        YtDlpDownloadResult DownloadHeld(int contentId, string url, string outputPath, bool isLive = false, string cookiesFilePath = null, Action<YtDlpProgress> onProgress = null, Action onStarted = null, string outputFilename = null, string metadataTitle = null, bool keepPartialsOnFailure = false, bool keepFragments = true);

        /// <summary>Returns true while a yt-dlp process for the given content id is running.</summary>
        bool IsDownloadActive(int contentId);

        /// <summary>
        /// Returns the current state of the bounded concurrent-download slot pool: configured vs
        /// effective max (the semaphore is sized once at startup, so these can drift if the setting
        /// changes without a restart), available slots, and the content ids with an active yt-dlp
        /// process right now.
        /// </summary>
        DownloadSlotStatus GetSlotStatus();

        void CancelDownload(int contentId);
        YtDlpChannelInfo GetChannelInfo(string channelUrl);
        List<YtDlpVideoInfo> GetChannelVideos(string channelUrl, int? limit = null, string dateAfter = null, string cookiesFilePath = null);

        /// <summary>
        /// Fetches full video metadata (not flat) from a channel's videos tab.
        /// Without --flat-playlist yt-dlp visits each video page individually, which populates
        /// the availability field correctly — essential for detecting members-only videos.
        /// Use only for membership detection; it is slower than flat-playlist.
        /// </summary>
        List<YtDlpVideoInfo> GetChannelVideosFull(string channelUrl, int? limit = null, string dateAfter = null, string cookiesFilePath = null);
        YtDlpVideoInfo GetVideoInfo(string videoUrl);

        /// <summary>
        /// Lightweight accessibility check using --print (no format resolution, no deno).
        /// Returns a ContentAccessibilityResult that distinguishes:
        ///   Accessible   — video plays with current cookies
        ///   NotMember    — "Join this channel" error (no membership at all)
        ///   TierRequired — member but wrong tier ("available on level: X")
        ///   Inaccessible — deleted / private / unrecognised error
        /// </summary>
        Streamarr.Core.MetadataSource.ContentAccessibilityResult ProbeVideoAccessibility(string videoId, bool withCookies = true, string cookiesFilePath = null);

        bool IsDenoAvailable();

        string GetVersion();
        bool IsAvailable();
        string SelfUpdate();
    }

    public class DownloadSlotStatus
    {
        public int ConfiguredMax { get; set; }
        public int EffectiveMax { get; set; }
        public int AvailableSlots { get; set; }
        public List<ActiveDownloadInfo> ActiveDownloads { get; set; } = new();
    }

    public class ActiveDownloadInfo
    {
        public int ContentId { get; set; }
        public DateTime? StartedAt { get; set; }
    }

    public class YtDlpClient : IYtDlpClient
    {
        private static readonly Regex ProgressRegex = new Regex(
            @"\[download\]\s+(?<percent>[\d.]+)%\s+of\s+~?\s*(?<total>[\d.]+\w+)\s+at\s+(?<speed>[\d.]+\w+/s)\s+ETA\s+(?<eta>\S+)",
            RegexOptions.Compiled);

        // [download] Destination: /path/to/file.ext
        private static readonly Regex DownloadDestinationRegex = new Regex(
            @"\[download\]\s+Destination:\s+(.+\.(?:mp4|mkv|webm|mov|avi|flv|m4a|mp3|opus|ogg|wav|webp|jpg|jpeg|png))",
            RegexOptions.Compiled);

        // [Merger] Merging formats into "/path/to/file.ext"
        private static readonly Regex MergerDestinationRegex = new Regex(
            @"\[Merger\]\s+Merging formats into\s+""(.+\.(?:mp4|mkv|webm|mov|avi|flv|m4a|mp3|opus|ogg|wav))""",
            RegexOptions.Compiled);

        private static readonly Regex AlreadyDownloadedRegex = new Regex(
            @"\[download\]\s+(.+)\s+has already been downloaded",
            RegexOptions.Compiled);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        // Upper bounds for calls that would otherwise block a sync forever when yt-dlp hangs. They are
        // generous: --socket-timeout already handles slow connections.
        private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan LookupTimeout = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ListingTimeout = TimeSpan.FromMinutes(15);

        // Visits every video page individually.
        private static readonly TimeSpan FullListingTimeout = TimeSpan.FromMinutes(45);

        // How long a download may print nothing. Merging a long recording is silent, so this has to
        // cover rewriting tens of gigabytes on a slow disk.
        private static readonly TimeSpan DownloadStallLimit = TimeSpan.FromHours(1);

        private readonly ConcurrentDictionary<int, Process> _activeDownloads = new();
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _slotWaiters = new();
        private readonly DownloadSlotPool _slotPool;

        private readonly IProcessProvider _processProvider;
        private readonly IDiskProvider _diskProvider;
        private readonly IConfigService _configService;
        private readonly Logger _logger;

        private YtDlpSettings Settings => new YtDlpSettings
        {
            BinaryPath = _configService.YtDlpBinaryPath,
            TempDownloadFolder = _configService.YtDlpTempDownloadFolder,
            EmbedMetadata = _configService.YtDlpEmbedMetadata,
            EmbedThumbnail = _configService.YtDlpEmbedThumbnail,
            PreferredFormat = _configService.YtDlpPreferredFormat,
            MaxConcurrentDownloads = _configService.YtDlpMaxConcurrentDownloads,
            DenoBinaryPath = _configService.YtDlpDenoBinaryPath,
            LiveSocketTimeoutSeconds = _configService.YtDlpLiveSocketTimeoutSeconds,
        };

        /// <summary>
        /// Returns an environment dictionary that prepends the deno binary's directory to PATH
        /// so yt-dlp can discover it. Returns null when deno is expected to be in PATH already.
        /// </summary>
        private System.Collections.Specialized.StringDictionary BuildDenoEnvironment()
        {
            var denoPath = Settings.DenoBinaryPath;
            if (string.IsNullOrWhiteSpace(denoPath) ||
                string.Equals(denoPath, "deno", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var denoDir = Path.GetDirectoryName(denoPath);
            if (string.IsNullOrWhiteSpace(denoDir))
            {
                return null;
            }

            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var env = new System.Collections.Specialized.StringDictionary();
            env["PATH"] = $"{denoDir}{Path.PathSeparator}{currentPath}";
            return env;
        }

        public YtDlpClient(IProcessProvider processProvider,
                           IDiskProvider diskProvider,
                           IConfigService configService,
                           Logger logger)
        {
            _processProvider = processProvider;
            _diskProvider = diskProvider;
            _configService = configService;
            _logger = logger;

            _slotPool = new DownloadSlotPool(() => configService.YtDlpMaxConcurrentDownloads);
        }

        public bool IsAvailable()
        {
            try
            {
                var version = GetVersion();
                return !string.IsNullOrWhiteSpace(version);
            }
            catch
            {
                return false;
            }
        }

        public bool IsDenoAvailable()
        {
            try
            {
                var denoPath = !string.IsNullOrWhiteSpace(Settings.DenoBinaryPath)
                    ? Settings.DenoBinaryPath
                    : "deno";
                var output = _processProvider.StartAndCapture(denoPath, "--version", null, VersionTimeout);
                return output.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        public string GetVersion()
        {
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, "--version", null, VersionTimeout);

            if (output.ExitCode != 0)
            {
                throw new InvalidOperationException("yt-dlp not found or returned an error");
            }

            return output.Lines.Count > 0 ? output.Lines[0].Content.Trim() : string.Empty;
        }

        public string SelfUpdate()
        {
            // --update-to nightly pulls from the yt-dlp nightly release channel.
            // If the binary is not writable (e.g. running as non-root in Docker),
            // this will throw and the caller should handle gracefully.
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, "--update-to nightly", null, UpdateTimeout);
            var combined = string.Join('\n', System.Linq.Enumerable.Select(output.Lines, l => l.Content)).Trim();

            if (output.ExitCode != 0)
            {
                throw new InvalidOperationException($"yt-dlp --update-to nightly failed: {combined}");
            }

            return combined;
        }

        public YtDlpVideoInfo GetVideoInfo(string videoUrl)
        {
            _logger.Debug("Getting video info: {0}", videoUrl);

            var args = BuildMetadataArgs(videoUrl);
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, args, BuildDenoEnvironment(), LookupTimeout);

            if (output.ExitCode != 0)
            {
                var error = string.Join(Environment.NewLine, output.Error.Select(l => l.Content));
                throw new InvalidOperationException($"yt-dlp failed to get video info: {error}");
            }

            var json = string.Join(string.Empty, output.Standard.Select(l => l.Content));

            return JsonSerializer.Deserialize<YtDlpVideoInfo>(json, JsonOptions);
        }

        public Streamarr.Core.MetadataSource.ContentAccessibilityResult ProbeVideoAccessibility(string videoId, bool withCookies = true, string cookiesFilePath = null)
        {
            var url = $"https://www.youtube.com/watch?v={videoId}";

            // --print availability reads from video metadata — does not require format
            // resolution or trigger the n-challenge.
            // withCookies=false is used for tier discovery: without auth, YouTube always
            // returns the tier error so we learn the required level without needing access.
            var cookieArg = withCookies && !string.IsNullOrWhiteSpace(cookiesFilePath)
                ? $" --cookies {Quote(cookiesFilePath)}"
                : string.Empty;
            var args = $"--print availability --no-playlist --socket-timeout 15{cookieArg} {Quote(url)}";
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, args, BuildDenoEnvironment(), LookupTimeout);

            if (output.TimedOut)
            {
                // Says nothing about access, so report it as transient like a rate limit.
                _logger.Warn("ProbeVideoAccessibility({0}) — timed out, skipping", videoId);
                return Streamarr.Core.MetadataSource.ContentAccessibilityResult.RateLimited();
            }

            if (output.ExitCode != 0)
            {
                var error = string.Join(" ", output.Error.Select(l => l.Content));
                var lower = error.ToLowerInvariant();

                // "This video is available to this channel's members on level: X (or any higher level)."
                // — user has a membership but not the required tier. The tier name ends at the
                // optional "(or any higher level)" clause or a period; more text may follow.
                var tierMatch = Regex.Match(error, @"on level[:\s]+([^.(]+?)(?:\s*\(or any higher level\))?(?=[.\s]|$)", RegexOptions.IgnoreCase);
                if (tierMatch.Success)
                {
                    var tier = tierMatch.Groups[1].Value.Trim();
                    _logger.Debug("ProbeVideoAccessibility({0}) → tier required: {1}", videoId, tier);
                    return Streamarr.Core.MetadataSource.ContentAccessibilityResult.TierRequired(tier);
                }

                // "Join this channel to get access to members-only content…"
                // — user has no membership at all; all other videos on this channel are also inaccessible.
                if (lower.Contains("join this channel") || lower.Contains("requires subscription"))
                {
                    _logger.Debug("ProbeVideoAccessibility({0}) → not a member", videoId);
                    return Streamarr.Core.MetadataSource.ContentAccessibilityResult.NotMember();
                }

                // YouTube rate-limits the account — transient, do not treat as inaccessible.
                if (lower.Contains("rate-limited") || lower.Contains("rate_limited"))
                {
                    _logger.Warn("ProbeVideoAccessibility({0}) — rate-limited by YouTube, skipping", videoId);
                    return Streamarr.Core.MetadataSource.ContentAccessibilityResult.RateLimited();
                }

                var isAccessDenial = lower.Contains("members only") ||
                                     lower.Contains("members-only") ||
                                     lower.Contains("private video") ||
                                     lower.Contains("video unavailable");

                if (isAccessDenial)
                {
                    _logger.Debug("ProbeVideoAccessibility({0}) → inaccessible (exit {1}): {2}", videoId, output.ExitCode, error.Split('\n')[0].Trim());
                    return Streamarr.Core.MetadataSource.ContentAccessibilityResult.Inaccessible();
                }

                // Unrecognised non-zero exit — treat as inaccessible so a transient yt-dlp
                // error or an unknown membership error string doesn't produce a false positive.
                _logger.Warn("ProbeVideoAccessibility({0}) — unrecognised error (treating as inaccessible): {1}", videoId, error.Split('\n')[0].Trim());
                return Streamarr.Core.MetadataSource.ContentAccessibilityResult.Inaccessible();
            }

            // Exit 0 means yt-dlp successfully fetched the video metadata — the video is accessible.
            // The availability string describes the video type ("public", "members_only", etc.)
            // not whether the caller can access it; with valid cookies a "members_only" video
            // exits 0 and is fully accessible.
            var availability = output.Standard.FirstOrDefault()?.Content?.Trim() ?? string.Empty;
            _logger.Debug("ProbeVideoAccessibility({0}) → exit 0, availability={1}, accessible=True", videoId, availability);
            return Streamarr.Core.MetadataSource.ContentAccessibilityResult.Accessible();
        }

        public YtDlpChannelInfo GetChannelInfo(string channelUrl)
        {
            _logger.Debug("Getting channel info: {0}", channelUrl);

            var args = $"--dump-single-json --flat-playlist --skip-download --playlist-end 1 --socket-timeout 30 --extractor-args \"youtubetab:skip=authcheck\" {Quote(channelUrl)}";
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, args, BuildDenoEnvironment(), LookupTimeout);

            if (output.ExitCode != 0)
            {
                var error = string.Join(Environment.NewLine, output.Error.Select(l => l.Content));
                throw new InvalidOperationException($"yt-dlp failed to get channel info: {error}");
            }

            var json = string.Join(string.Empty, output.Standard.Select(l => l.Content));

            return JsonSerializer.Deserialize<YtDlpChannelInfo>(json, JsonOptions);
        }

        public List<YtDlpVideoInfo> GetChannelVideos(string channelUrl, int? limit = null, string dateAfter = null, string cookiesFilePath = null)
        {
            _logger.Debug("Getting channel content: {0} (limit={1}, dateAfter={2})", channelUrl, limit, dateAfter);

            // Strip any existing tab suffix so we can append our own
            var baseUrl = channelUrl.TrimEnd('/');
            foreach (var knownTab in new[] { "/videos", "/shorts", "/streams", "/live" })
            {
                if (baseUrl.EndsWith(knownTab, StringComparison.OrdinalIgnoreCase))
                {
                    baseUrl = baseUrl[..^knownTab.Length];
                    break;
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allVideos = new List<YtDlpVideoInfo>();

            foreach (var tab in new[] { "videos", "shorts", "streams" })
            {
                var tabUrl = $"{baseUrl}/{tab}";
                var items = FetchFromTab(tabUrl, limit, dateAfter, cookiesFilePath);
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id) && seen.Add(item.Id))
                    {
                        allVideos.Add(item);
                    }
                }
            }

            _logger.Debug("Found {0} total content items for channel {1}", allVideos.Count, channelUrl);

            return allVideos;
        }

        public List<YtDlpVideoInfo> GetChannelVideosFull(string channelUrl, int? limit = null, string dateAfter = null, string cookiesFilePath = null)
        {
            _logger.Debug("Getting channel content (full metadata): {0} (limit={1}, dateAfter={2})", channelUrl, limit, dateAfter);

            var baseUrl = channelUrl.TrimEnd('/');
            foreach (var knownTab in new[] { "/videos", "/shorts", "/streams", "/live" })
            {
                if (baseUrl.EndsWith(knownTab, StringComparison.OrdinalIgnoreCase))
                {
                    baseUrl = baseUrl[..^knownTab.Length];
                    break;
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allVideos = new List<YtDlpVideoInfo>();

            foreach (var tab in new[] { "videos", "shorts", "streams" })
            {
                var tabUrl = $"{baseUrl}/{tab}";
                var items = FetchFromTabFull(tabUrl, limit, dateAfter, cookiesFilePath);
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id) && seen.Add(item.Id))
                    {
                        allVideos.Add(item);
                    }
                }
            }

            _logger.Debug("Found {0} total item(s) from full-metadata fetch of {1}", allVideos.Count, channelUrl);
            return allVideos;
        }

        private List<YtDlpVideoInfo> FetchFromTabFull(string url, int? limit, string dateAfter, string cookiesFilePath)
        {
            var argParts = new List<string>
            {
                "--dump-json",
                "--skip-download",
                "--ignore-errors",
                "--socket-timeout 30"
            };

            if (limit.HasValue)
            {
                argParts.Add($"--playlist-end {limit.Value}");
            }

            if (!string.IsNullOrWhiteSpace(dateAfter))
            {
                argParts.Add($"--dateafter {dateAfter}");
            }

            if (!string.IsNullOrWhiteSpace(cookiesFilePath))
            {
                argParts.Add($"--cookies {Quote(cookiesFilePath)}");
            }

            argParts.Add(Quote(url));

            var args = string.Join(" ", argParts);
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, args, BuildDenoEnvironment(), FullListingTimeout);

            // Parse stdout first regardless of exit code — yt-dlp outputs JSON for each video
            // as it processes them; a non-zero exit means one or more videos errored, but the
            // videos output before the error are still valid and must not be discarded.
            var videos = new List<YtDlpVideoInfo>();
            foreach (var line in output.Standard)
            {
                var trimmed = line.Content?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                try
                {
                    var video = JsonSerializer.Deserialize<YtDlpVideoInfo>(trimmed, JsonOptions);
                    if (video != null)
                    {
                        videos.Add(video);
                    }
                }
                catch (JsonException ex)
                {
                    _logger.Warn(ex, "Failed to parse video JSON from full-metadata fetch of {0}", url);
                }
            }

            if (output.ExitCode != 0)
            {
                var error = string.Join(" | ", output.Error.Select(l => l.Content).Where(l => !string.IsNullOrWhiteSpace(l)).Take(3));
                _logger.Warn("yt-dlp exited {0} for full-metadata fetch of {1} ({2} video(s) collected before error): {3}", output.ExitCode, url, videos.Count, error);
            }

            _logger.Debug("Found {0} item(s) from full-metadata fetch of {1}", videos.Count, url);
            return videos;
        }

        private List<YtDlpVideoInfo> FetchFromTab(string url, int? limit, string dateAfter, string cookiesFilePath = null)
        {
            _logger.Debug("Fetching tab: {0}", url);

            var argParts = new List<string>
            {
                "--flat-playlist",
                "--dump-json",
                "--skip-download",
                "--socket-timeout 30"
            };

            if (limit.HasValue)
            {
                argParts.Add($"--playlist-end {limit.Value}");
            }

            if (!string.IsNullOrWhiteSpace(dateAfter))
            {
                argParts.Add($"--dateafter {dateAfter}");
            }

            if (!string.IsNullOrWhiteSpace(cookiesFilePath))
            {
                argParts.Add($"--cookies {Quote(cookiesFilePath)}");
            }

            argParts.Add(Quote(url));

            var args = string.Join(" ", argParts);
            var output = _processProvider.StartAndCapture(Settings.BinaryPath, args, BuildDenoEnvironment(), ListingTimeout);

            if (output.ExitCode != 0)
            {
                var error = string.Join(Environment.NewLine, output.Error.Select(l => l.Content));
                _logger.Warn("yt-dlp returned exit {0} for {1}: {2}", output.ExitCode, url, error);
                return new List<YtDlpVideoInfo>();
            }

            var videos = new List<YtDlpVideoInfo>();

            foreach (var line in output.Standard)
            {
                var trimmed = line.Content?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                try
                {
                    var video = JsonSerializer.Deserialize<YtDlpVideoInfo>(trimmed, JsonOptions);
                    if (video != null)
                    {
                        videos.Add(video);
                    }
                }
                catch (JsonException ex)
                {
                    _logger.Warn(ex, "Failed to parse video JSON line from {0}", url);
                }
            }

            _logger.Debug("Found {0} items from {1}", videos.Count, url);
            return videos;
        }

        public YtDlpDownloadResult Download(int contentId, string url, string outputPath, bool isLive = false, string cookiesFilePath = null, Action<YtDlpProgress> onProgress = null, Action onStarted = null, string outputFilename = null, string metadataTitle = null)
        {
            using (AcquireDownloadSlot(contentId))
            {
                return DownloadHeld(contentId, url, outputPath, isLive, cookiesFilePath, onProgress, onStarted, outputFilename, metadataTitle);
            }
        }

        // Waits for a free slot. CancelDownload(contentId) aborts the wait with an
        // OperationCanceledException so a download that hasn't started yet can be cancelled.
        private IDisposable AcquireDownloadSlot(int contentId)
        {
            _logger.Debug("Waiting for concurrent download slot ({0} of {1} in use)", _slotPool.InUse, _slotPool.MaxSlots);

            using var cts = new CancellationTokenSource();
            _slotWaiters[contentId] = cts;

            try
            {
                return _slotPool.Acquire(cts.Token);
            }
            finally
            {
                _slotWaiters.TryRemove(contentId, out _);
            }
        }

        public YtDlpDownloadResult DownloadHeld(int contentId, string url, string outputPath, bool isLive = false, string cookiesFilePath = null, Action<YtDlpProgress> onProgress = null, Action onStarted = null, string outputFilename = null, string metadataTitle = null, bool keepPartialsOnFailure = false, bool keepFragments = true)
        {
            onStarted?.Invoke();
            return DownloadInternal(contentId, url, outputPath, isLive, cookiesFilePath, onProgress, outputFilename, metadataTitle, keepPartialsOnFailure, keepFragments);
        }

        public bool IsDownloadActive(int contentId)
        {
            return _activeDownloads.ContainsKey(contentId);
        }

        public DownloadSlotStatus GetSlotStatus()
        {
            var active = new List<ActiveDownloadInfo>();

            foreach (var pair in _activeDownloads)
            {
                DateTime? startedAt = null;
                try
                {
                    startedAt = pair.Value.StartTime;
                }
                catch
                {
                    // Process may have already exited; StartTime throws in that case.
                }

                active.Add(new ActiveDownloadInfo { ContentId = pair.Key, StartedAt = startedAt });
            }

            // The pool re-reads the setting, so the effective limit always matches the configured one.
            var maxSlots = _slotPool.MaxSlots;

            return new DownloadSlotStatus
            {
                ConfiguredMax = maxSlots,
                EffectiveMax = maxSlots,
                AvailableSlots = Math.Max(0, maxSlots - _slotPool.InUse),
                ActiveDownloads = active
            };
        }

        private YtDlpDownloadResult DownloadInternal(int contentId, string url, string outputPath, bool isLive = false, string cookiesFilePath = null, Action<YtDlpProgress> onProgress = null, string outputFilename = null, string metadataTitle = null, bool keepPartialsOnFailure = false, bool keepFragments = true)
        {
            _diskProvider.EnsureFolder(outputPath);

            var args = BuildDownloadArgs(url, outputPath, isLive, cookiesFilePath, outputFilename, metadataTitle, keepFragments);
            var mergedFile = string.Empty;
            var fragmentFiles = new List<string>();
            var alreadyDownloadedFile = string.Empty;
            var errors = new List<string>();

            _logger.Info("Starting yt-dlp download: {0}", url);
            _logger.Debug("yt-dlp args: {0}", args);

            using var watchdog = new StallWatchdog(DownloadStallLimit, TimeSpan.FromMinutes(1), () =>
            {
                _logger.Warn("yt-dlp printed nothing for {0} while downloading content {1}; stopping it", DownloadStallLimit, contentId);
                KillActiveDownload(contentId);
            });

            var process = _processProvider.Start(
                Settings.BinaryPath,
                args,
                BuildDenoEnvironment(),
                line =>
                {
                    watchdog.Touch();

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        return;
                    }

                    _logger.Trace("yt-dlp: {0}", line);

                    var dlMatch = DownloadDestinationRegex.Match(line);
                    if (dlMatch.Success)
                    {
                        var dest = dlMatch.Groups[1].Value.Trim();
                        if (!fragmentFiles.Contains(dest))
                        {
                            fragmentFiles.Add(dest);
                        }
                    }

                    var mergeMatch = MergerDestinationRegex.Match(line);
                    if (mergeMatch.Success)
                    {
                        mergedFile = mergeMatch.Groups[1].Value.Trim();
                    }

                    var alreadyMatch = AlreadyDownloadedRegex.Match(line);
                    if (alreadyMatch.Success)
                    {
                        alreadyDownloadedFile = alreadyMatch.Groups[1].Value.Trim();
                    }

                    if (onProgress != null)
                    {
                        var progress = ParseProgress(line);
                        if (progress != null)
                        {
                            onProgress(progress);
                        }
                    }
                },
                line =>
                {
                    watchdog.Touch();

                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        _logger.Warn("yt-dlp stderr: {0}", line);
                        errors.Add(line);
                    }
                });

            _activeDownloads[contentId] = process;
            try
            {
                _processProvider.WaitForExit(process);
            }
            finally
            {
                _activeDownloads.TryRemove(contentId, out _);
            }

            // Determine the final output file: merged > already-downloaded > last fragment
            var outputFile = !string.IsNullOrEmpty(mergedFile) ? mergedFile
                           : !string.IsNullOrEmpty(alreadyDownloadedFile) ? alreadyDownloadedFile
                           : fragmentFiles.LastOrDefault() ?? string.Empty;

            var exitCode = process.ExitCode;
            var success = exitCode == 0 && !string.IsNullOrEmpty(outputFile);
            long fileSize = 0;

            if (watchdog.Stalled)
            {
                errors.Add($"Stopped after {DownloadStallLimit} without any output");
            }

            // yt-dlp exits non-zero for any error along the way, e.g. a thumbnail that could not be
            // embedded or a stream that went private right after it ended. The merged file only gets
            // its final name once merging is done, so if it is there the recording was captured.
            // Discarding it loses streams that are not archived.
            if (!success && isLive && IsCompleteCapture(mergedFile, fragmentFiles))
            {
                _logger.Warn("yt-dlp exited with {0} after merging {1}; keeping the merged file", exitCode, mergedFile);
                success = true;
            }

            if (success && _diskProvider.FileExists(outputFile))
            {
                fileSize = _diskProvider.GetFileSize(outputFile);
                _logger.Info("Download complete: {0} ({1} bytes)", outputFile, fileSize);

                // Only clean up fragments on the final pass (keepFragments=false). While the
                // supervisor is still relaunching it keeps the fragments so an interrupted live
                // recording can resume from them instead of re-downloading from scratch.
                if (isLive && !keepFragments && !string.IsNullOrEmpty(mergedFile) && fragmentFiles.Count > 0)
                {
                    CleanUpLiveFragments(mergedFile, fragmentFiles, fileSize);
                }
            }
            else if (exitCode == 0 && string.IsNullOrEmpty(outputFile))
            {
                _logger.Warn("yt-dlp exited successfully but no output file was detected");
                success = false;
            }

            // On failure the supervised live path keeps partial fragments so the next attempt can
            // resume from them (-k --live-from-start). Only delete partials when the caller is not
            // going to retry (VOD downloads, or the supervisor's terminal cleanup).
            if (!success && !keepPartialsOnFailure)
            {
                CleanUpPartialFiles(fragmentFiles);
            }

            return new YtDlpDownloadResult
            {
                Success = success,
                FilePath = outputFile,
                FileSize = fileSize,
                ExitCode = exitCode,
                IsMergedOutput = !string.IsNullOrEmpty(mergedFile),
                WasInterrupted = isLive && errors.Any(LooksLikeNetworkError),
                ErrorMessage = success ? string.Empty : string.Join(Environment.NewLine, errors)
            };
        }

        public void CancelDownload(int contentId)
        {
            if (_slotWaiters.TryGetValue(contentId, out var waiter))
            {
                _logger.Info("Cancelling download for content {0} while it waits for a slot", contentId);

                try
                {
                    waiter.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The wait finished and disposed the token; the process check below covers it.
                }
            }

            if (_activeDownloads.ContainsKey(contentId))
            {
                _logger.Info("Cancelling download for content {0}", contentId);
                KillActiveDownload(contentId);
            }
            else
            {
                _logger.Debug("No active download found for content {0}", contentId);
            }
        }

        private void KillActiveDownload(int contentId)
        {
            if (!_activeDownloads.TryGetValue(contentId, out var process))
            {
                return;
            }

            try
            {
                // Kill the entire process tree so child processes (e.g. ffmpeg spawned
                // during live recording) are also terminated. Without this, ffmpeg keeps
                // the stdout/stderr pipe open and WaitForExit() never returns.
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Failed to kill yt-dlp process for content {0}", contentId);
            }
        }

        private bool IsCompleteCapture(string mergedFile, List<string> fragmentFiles)
        {
            if (string.IsNullOrEmpty(mergedFile) || !_diskProvider.FileExists(mergedFile))
            {
                return false;
            }

            // Without -k the streams are gone after a merge, leaving nothing to compare with.
            var streamTotal = fragmentFiles
                .Where(f => f != mergedFile && _diskProvider.FileExists(f))
                .Sum(f => _diskProvider.GetFileSize(f));

            return _diskProvider.GetFileSize(mergedFile) >= streamTotal * YtDlpFileClassifier.CompleteCaptureRatio;
        }

        private void CleanUpLiveFragments(string mergedFile, List<string> fragmentFiles, long mergedSize)
        {
            var fragmentTotal = fragmentFiles
                .Where(f => _diskProvider.FileExists(f))
                .Sum(f => _diskProvider.GetFileSize(f));

            if (fragmentTotal == 0)
            {
                _logger.Debug("No fragment files found on disk; skipping cleanup");
                return;
            }

            var ratio = (double)mergedSize / fragmentTotal;
            _logger.Debug(
                "Live merge check — merged: {0} bytes, fragments total: {1} bytes, ratio: {2:P1}",
                mergedSize,
                fragmentTotal,
                ratio);

            if (ratio >= YtDlpFileClassifier.CompleteCaptureRatio)
            {
                foreach (var fragment in fragmentFiles)
                {
                    if (_diskProvider.FileExists(fragment))
                    {
                        _diskProvider.DeleteFile(fragment);
                        _logger.Debug("Deleted fragment: {0}", fragment);
                    }
                }

                _logger.Info("Cleaned up {0} fragment file(s) after live merge verification", fragmentFiles.Count);
            }
            else
            {
                _logger.Warn(
                    "Merged file is only {0:P0} of fragment total — possible failed merge; keeping fragments for manual inspection",
                    ratio);
            }
        }

        private void CleanUpPartialFiles(List<string> fragmentFiles)
        {
            foreach (var file in fragmentFiles)
            {
                foreach (var candidate in new[] { file, file + ".part" })
                {
                    if (_diskProvider.FileExists(candidate))
                    {
                        try
                        {
                            _diskProvider.DeleteFile(candidate);
                            _logger.Debug("Deleted partial file: {0}", candidate);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn(ex, "Failed to delete partial file: {0}", candidate);
                        }
                    }
                }
            }
        }

        private string BuildMetadataArgs(string url)
        {
            return $"--dump-json --skip-download --socket-timeout 15 {Quote(url)}";
        }

        private string BuildDownloadArgs(string url, string outputPath, bool isLive = false, string cookiesFilePath = null, string outputFilename = null, string metadataTitle = null, bool keepFragments = true)
        {
            var outputTemplate = outputFilename != null
                ? Path.Combine(outputPath, outputFilename + ".%(ext)s")
                : Path.Combine(outputPath, "%(title)s [%(id)s].%(ext)s");

            var args = new List<string>
            {
                "--newline",
                "--no-playlist",
                "-f", Quote(Settings.PreferredFormat),
                "-o", Quote(outputTemplate)
            };

            // Override the title yt-dlp would derive from a direct CDN URL with the
            // actual content title so --embed-metadata uses the correct value.
            if (!string.IsNullOrWhiteSpace(metadataTitle))
            {
                // --replace-in-metadata takes the title literally, apart from backslashes in the
                // replacement. --parse-metadata would treat ':', '%' and single words as syntax.
                args.Add("--replace-in-metadata title");
                args.Add(Quote("(?s)^.*$"));
                args.Add(Quote(metadataTitle.Replace("\\", "\\\\")));
            }

            if (isLive)
            {
                // Resume primitives only: --live-from-start re-enumerates from segment 0 (skipping
                // fragments already on disk), --hls-use-mpegts keeps fragments concatenatable.
                // Retry/skip behaviour is deliberately NOT delegated to yt-dlp here — the
                // LiveRecordingSupervisor relaunches this attempt on a blip and resumes from the
                // kept fragments, giving us control over backoff and when to give up.
                //
                // -k (keep fragments) is on for relaunchable attempts so an interrupted recording
                // can resume from the fragments. The supervisor's final pass omits it so yt-dlp
                // merges and then removes the fragments itself once the stream has truly ended.
                if (keepFragments)
                {
                    args.Add("-k");
                }

                args.Add("--live-from-start");
                args.Add("--hls-use-mpegts");
                args.Add($"--socket-timeout {Settings.LiveSocketTimeoutSeconds}");
            }

            if (Settings.EmbedMetadata)
            {
                args.Add("--embed-metadata");
            }

            if (Settings.EmbedThumbnail)
            {
                args.Add("--embed-thumbnail");
            }

            if (!string.IsNullOrWhiteSpace(cookiesFilePath))
            {
                args.Add("--cookies");
                args.Add(Quote(cookiesFilePath));
            }

            // Patreon CDN URLs (Mux streams and patreonusercontent.com) require a Patreon
            // Referer for token validation. Without it the request returns 403 Forbidden.
            if (url.Contains("stream.mux.com", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("patreonusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--add-header");
                args.Add(Quote("Referer:https://www.patreon.com"));
            }

            args.Add(Quote(url));

            return string.Join(" ", args);
        }

        private static YtDlpProgress ParseProgress(string line)
        {
            var match = ProgressRegex.Match(line);
            if (!match.Success)
            {
                return null;
            }

            double.TryParse(match.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent);

            return new YtDlpProgress
            {
                Status = "downloading",
                PercentComplete = percent,
                Speed = match.Groups["speed"].Value,
                Eta = match.Groups["eta"].Value
            };
        }

        // Quotes a value as exactly one argument. Backslashes are only special in front of a quote,
        // where they must be doubled; otherwise a crafted title could end the argument early and
        // add its own yt-dlp options (such as --exec).
        private static string Quote(string value)
        {
            var escaped = Regex.Replace(value ?? string.Empty, @"(\\*)""", @"$1$1\""");
            escaped = Regex.Replace(escaped, @"(\\+)\z", "$1$1");

            return $"\"{escaped}\"";
        }

        // yt-dlp stderr markers that indicate the CONNECTION — not the stream — went away mid-download.
        // Used to flag a "successful" live exit that is really a truncated capture. Kept deliberately
        // narrow: broad markers like "fragment" or "unable to download" also fire when a recording is
        // started late (early fragments unavailable), which is not a truncation, and "giving up after
        // N retries" is yt-dlp's normal signal that a live stream has ended.
        private static readonly string[] NetworkErrorMarkers =
        {
            "timed out",
            "timeout",
            "connection reset",
            "connection aborted",
            "connection refused",
            "network is unreachable",
            "temporary failure in name resolution",
            "incompleteread",
            "incomplete read",
            "urlopen error",
            "[errno",
            "http error 5",
            "read error"
        };

        private static bool LooksLikeNetworkError(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            var lower = line.ToLowerInvariant();
            foreach (var marker in NetworkErrorMarkers)
            {
                if (lower.Contains(marker))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
