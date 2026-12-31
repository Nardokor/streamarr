using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NLog;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.ContentFiles;
using Streamarr.Core.Import;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.MetadataSource;

namespace Streamarr.Core.Creators.Commands
{
    public class RefreshCreatorCommandExecutor : IExecute<RefreshCreatorCommand>
    {
        // Limit membership probes for None/Unknown channels to this many per scheduled run.
        // Active channels are always probed (they have accessible content to monitor).
        private const int MaxMembershipChecksPerRun = 5;

        // Videos to try with cookies before concluding there is no membership.
        private const int MembershipSampleSize = 5;

        private static readonly Regex YouTubeIdRegex = new Regex(@"^[\w\-]{11}$", RegexOptions.Compiled);

        private readonly ICreatorService _creatorService;
        private readonly IChannelService _channelService;
        private readonly IContentService _contentService;
        private readonly IContentFileService _contentFileService;
        private readonly IContentFilterService _contentFilterService;
        private readonly IMetadataSourceFactory _metadataSourceFactory;
        private readonly ICreatorAvatarService _creatorAvatarService;
        private readonly ILivestreamStatusService _livestreamStatusService;
        private readonly IUnmatchedFileService _unmatchedFileService;
        private readonly Logger _logger;

        public RefreshCreatorCommandExecutor(
            ICreatorService creatorService,
            IChannelService channelService,
            IContentService contentService,
            IContentFileService contentFileService,
            IContentFilterService contentFilterService,
            IMetadataSourceFactory metadataSourceFactory,
            ICreatorAvatarService creatorAvatarService,
            ILivestreamStatusService livestreamStatusService,
            IUnmatchedFileService unmatchedFileService,
            Logger logger)
        {
            _creatorService = creatorService;
            _channelService = channelService;
            _contentService = contentService;
            _contentFileService = contentFileService;
            _contentFilterService = contentFilterService;
            _metadataSourceFactory = metadataSourceFactory;
            _creatorAvatarService = creatorAvatarService;
            _livestreamStatusService = livestreamStatusService;
            _unmatchedFileService = unmatchedFileService;
            _logger = logger;
        }

        public void Execute(RefreshCreatorCommand message)
        {
            var creators = message.CreatorId.HasValue
                ? new List<Creator> { _creatorService.GetCreator(message.CreatorId.Value) }
                : _creatorService.GetMonitoredCreators();

            // Fetch channels once per creator to avoid redundant DB calls
            var creatorsWithChannels = creators
                .Select(c => (Creator: c, Channels: _channelService.GetByCreatorId(c.Id)
                    .Where(ch => (message.ChannelId == null || ch.Id == message.ChannelId) &&
                                 (message.Platform == null || ch.Platform == message.Platform))
                    .ToList()))
                .ToList();

            // Avatar refresh: order doesn't matter
            foreach (var (creator, channels) in creatorsWithChannels)
            {
                try
                {
                    _logger.Info("Refreshing creator '{0}'", creator.Title);

                    // The avatar comes from the creator's first channel, which may not be among these.
                    if (message.ChannelId == null && message.Platform == null)
                    {
                        RefreshAvatar(creator, channels);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Unhandled error refreshing creator '{0}' — skipping to next", creator.Title);
                }
            }

            // Channel sync: sorted globally by LastMembershipCheck ascending (null = never = highest priority)
            // so that when YouTube rate-limits and the run is interrupted, the channels checked
            // least recently were already processed and nothing is permanently starved.
            var sortedChannels = creatorsWithChannels
                .SelectMany(x => x.Channels.Where(ch => ch.Monitored))
                .OrderBy(ch => ch.LastMembershipCheck ?? DateTime.MinValue)
                .ToList();

            // Someone pressing refresh wants the current state, whatever was found last time.
            var isManual = message.CreatorId.HasValue && message.Trigger == CommandTrigger.Manual;

            var membershipChecksUsed = 0;
            var membershipRateLimited = false;

            foreach (var channel in sortedChannels)
            {
                try
                {
                    RefreshChannel(channel, isManual, ref membershipChecksUsed, ref membershipRateLimited);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Unhandled error syncing channel '{0}' — skipping to next", channel.Title);
                }
            }
        }

        private void RefreshAvatar(Creator creator, List<Channel> channels)
        {
            // User-set custom avatar always takes precedence over the platform thumbnail.
            if (!string.IsNullOrEmpty(creator.CustomThumbnailUrl))
            {
                return;
            }

            // Use the first channel for which we have a configured source
            foreach (var channel in channels)
            {
                var source = _metadataSourceFactory.GetByPlatform(channel.Platform);
                if (source == null)
                {
                    continue;
                }

                try
                {
                    var channelMeta = source.GetChannelMetadata(channel.PlatformUrl);
                    if (!string.IsNullOrEmpty(channelMeta.ThumbnailUrl))
                    {
                        creator.ThumbnailUrl = channelMeta.ThumbnailUrl;
                        _creatorAvatarService.DownloadAvatar(creator);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to refresh avatar for creator '{0}'", creator.Title);
                }

                break; // Only need one channel for avatar
            }
        }

        private void RefreshChannel(Channel channel, bool isManual, ref int membershipChecksUsed, ref bool membershipRateLimited)
        {
            _logger.Info("Syncing channel '{0}' ({1})", channel.Title, channel.Platform);

            var source = _metadataSourceFactory.GetByPlatform(channel.Platform);
            if (source == null)
            {
                _logger.Debug("Skipping unsupported platform: {0}", channel.Platform);
                return;
            }

            // Members-only videos are listed on every sync, which is cheap and needs no login. What is
            // decided here is whether to find out with cookies if we can watch them.
            // Active: always probe (new members content may exist).
            // Unknown/None: probe up to MaxMembershipChecksPerRun times per run to avoid
            //   all bulk-imported channels checking simultaneously after their first week.
            // None: additionally requires the 7-day recheck threshold to be exceeded.
            var rateLimitedThisChannel = false;

            var membershipRecheckThreshold = TimeSpan.FromDays(30);
            var listMembersContent = channel.Platform == PlatformType.YouTube;
            var shouldCheckMembership = !membershipRateLimited && listMembersContent &&
                (isManual || channel.MembershipStatus switch
                {
                    MembershipStatus.Active  => true,
                    MembershipStatus.Unknown => membershipChecksUsed < MaxMembershipChecksPerRun,
                    MembershipStatus.None    => membershipChecksUsed < MaxMembershipChecksPerRun &&
                                               (channel.LastMembershipCheck == null ||
                                                DateTime.UtcNow - channel.LastMembershipCheck.Value > membershipRecheckThreshold),
                    _                        => false
                });

            // Gate the expensive per-video inaccessible re-probe separately.
            // For Active channels shouldCheckMembership is always true, so without this
            // the re-probe would fire on every sync — potentially hundreds of yt-dlp calls.
            var inaccessibleReprobeThreshold = TimeSpan.FromDays(30);
            var shouldReprobeInaccessible = shouldCheckMembership &&
                (isManual ||
                 channel.MembershipStatus != MembershipStatus.Active ||
                 channel.LastMembershipCheck == null ||
                 DateTime.UtcNow - channel.LastMembershipCheck.Value > inaccessibleReprobeThreshold);

            if (shouldCheckMembership && channel.MembershipStatus != MembershipStatus.Active)
            {
                membershipChecksUsed++;
            }

            _logger.Info(
                "Membership check decision for '{0}': status={1}, lastCheck={2}, shouldCheck={3}, shouldReprobe={4}",
                channel.Title,
                channel.MembershipStatus,
                channel.LastMembershipCheck?.ToString("u") ?? "never",
                shouldCheckMembership,
                shouldReprobeInaccessible);

            try
            {
                // Refresh channel category from platform metadata
                try
                {
                    var channelMeta = source.GetChannelMetadata(channel.PlatformUrl);
                    if (!string.IsNullOrEmpty(channelMeta.Category) && channelMeta.Category != channel.Category)
                    {
                        channel.Category = channelMeta.Category;
                        _channelService.UpdateChannel(channel);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to refresh category for channel '{0}'", channel.Title);
                }

                // Pass null as since when the channel has no content yet so sources
                // do a full backfill rather than applying an incremental cutoff from
                // a previous sync that may have returned 0 items (e.g. due to a bug).
                var allChannelContentForSync = _contentService.GetByChannelId(channel.Id);
                var hasExistingContent = allChannelContentForSync.Any();
                var sinceCutoff = hasExistingContent ? channel.LastInfoSync : null;

                // Scope the members-only scan to recent content: find the most recent members
                // video already in the DB and subtract 2 days as a buffer. On a first scan
                // (no prior members content) membersSince is null so all history is scanned.
                DateTime? membersSince = null;
                if (listMembersContent)
                {
                    var lastMembersVideo = allChannelContentForSync
                        .Where(c => c.IsMembers && c.AirDateUtc.HasValue)
                        .OrderByDescending(c => c.AirDateUtc)
                        .FirstOrDefault();
                    if (lastMembersVideo?.AirDateUtc != null)
                    {
                        membersSince = lastMembersVideo.AirDateUtc.Value.AddDays(-2);
                    }
                }

                var newItems = source.GetNewContent(channel.PlatformUrl, channel.PlatformId, sinceCutoff, listMembersContent, membersSince)
                    .GroupBy(i => i.PlatformContentId)
                    .Select(g => g.FirstOrDefault(i => i.IsMembers) ?? g.First()) // A listing can repeat a video
                    .ToList();

                _logger.Info(
                    "GetNewContent returned {0} item(s) for '{1}' ({2} members item(s))",
                    newItems.Count,
                    channel.Title,
                    newItems.Count(i => i.IsMembers));

                var unconfirmedIds = ApplyDelegateDetails(channel, source, newItems);

                var added = new List<Content.Content>();
                var backfillItems = new List<Content.Content>();

                // First pass: DB lookups only — no probing yet
                foreach (var item in newItems)
                {
                    var existing = _contentService.FindByPlatformContentId(channel.Id, item.PlatformContentId);
                    if (existing != null)
                    {
                        // Backfill IsMembers for content that predates the members flag (e.g. migration 240).
                        if (item.IsMembers && !existing.IsMembers)
                        {
                            existing.IsMembers = true;
                            backfillItems.Add(existing);
                        }

                        // The source calls every stream finished. Without word from the delegate, that must
                        // not end one we know to be live or upcoming.
                        if (unconfirmedIds.Contains(item.PlatformContentId) &&
                            existing.ContentType is ContentType.Live or ContentType.Upcoming)
                        {
                            item.ContentType = existing.ContentType;
                            item.AirDateUtc = existing.AirDateUtc;
                        }

                        if (UpdateKnownContent(existing, item))
                        {
                            _contentService.UpdateContent(existing);
                        }

                        continue;
                    }

                    // IsAccessible defaults to true; resolved in parallel below for members content
                    var passes = _contentFilterService.PassesFilter(item.Title, item.ContentType, channel, item.IsMembers, item.IsAccessible);

                    added.Add(new Content.Content
                    {
                        ChannelId = channel.Id,
                        PlatformContentId = item.PlatformContentId,
                        ContentType = item.ContentType,
                        Title = item.Title,
                        Description = item.Description,
                        ThumbnailUrl = item.ThumbnailUrl,
                        Duration = item.Duration,
                        AirDateUtc = item.AirDateUtc,
                        DateAdded = DateTime.UtcNow,
                        Monitored = true,
                        IsMembers = item.IsMembers,
                        IsAccessible = item.IsAccessible,
                        Status = passes ? ContentStatus.Missing : ContentStatus.Unwanted
                    });
                }

                // Work out which members-only videos can be watched. backfillItems were already in the
                // database and have only now turned out to be members-only.
                var wasMember = channel.MembershipStatus == MembershipStatus.Active;
                var undecided = added.Where(c => c.IsMembers).Concat(backfillItems).ToList();

                if (!wasMember && shouldCheckMembership)
                {
                    // Earlier syncs may have listed videos without checking access to them.
                    var backfillIds = backfillItems.Select(c => c.Id).ToHashSet();
                    undecided.AddRange(allChannelContentForSync.Where(c => c.IsMembers && !backfillIds.Contains(c.Id)));
                }

                if (undecided.Any())
                {
                    // Most channels have no membership, and probing each of their videos would get the
                    // account rate-limited. So establish that there is one before looking any closer.
                    var isMember = wasMember ||
                                   (shouldCheckMembership && CanWatchAny(source, undecided, out rateLimitedThisChannel));

                    if (isMember)
                    {
                        rateLimitedThisChannel = !ResolveAccess(source, channel, undecided);
                    }
                    else if (!rateLimitedThisChannel)
                    {
                        undecided.ForEach(c => c.IsAccessible = false);
                    }
                    else
                    {
                        // Nothing learned about known videos; new ones stay locked until the next check.
                        undecided.Where(c => c.Id == 0 || backfillItems.Contains(c)).ToList().ForEach(c => c.IsAccessible = false);
                    }

                    membershipRateLimited |= rateLimitedThisChannel;

                    // Only when a membership is first found, so turning the setting off sticks.
                    if (!wasMember && !channel.DownloadMembers && undecided.Any(c => c.IsAccessible))
                    {
                        _logger.Info("Auto-enabling DownloadMembers for '{0}' — accessible members content confirmed", channel.Title);
                        channel.DownloadMembers = true;
                    }

                    foreach (var content in undecided)
                    {
                        // The filter pass below decides about everything that is accessible.
                        if (!content.IsAccessible && content.Status == ContentStatus.Missing)
                        {
                            content.Status = ContentStatus.Unwanted;
                        }

                        if (content.Id != 0)
                        {
                            _contentService.UpdateContent(content);
                        }
                    }

                    _logger.Info(
                        "Members content of '{0}': {1} video(s) looked at, {2} accessible",
                        channel.Title,
                        undecided.Count,
                        undecided.Count(c => c.IsAccessible));
                }

                // Re-probe existing inaccessible members items when checking membership.
                // Handles the case where a user gains membership after content was first synced.
                // Gated on shouldReprobeInaccessible rather than shouldCheckMembership so that
                // Active channels (always shouldCheck=true) don't burn yt-dlp on every sync.
                if (shouldReprobeInaccessible && wasMember)
                {
                    var allMembersContent = _contentService.GetByChannelId(channel.Id)
                        .Where(c => c.IsMembers)
                        .ToList();

                    if (allMembersContent.Any())
                    {
                        // Probe one video per unique tier across ALL members content (accessible and not).
                        // Covers both directions: gaining access (inaccessible → accessible) and
                        // losing access when membership lapses (accessible → inaccessible).
                        var tierGroups = allMembersContent
                            .GroupBy(c => c.MembershipTier ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        _logger.Info(
                            "Re-probing members content for '{0}': {1} video(s), {2} tier group(s)",
                            channel.Title,
                            allMembersContent.Count,
                            tierGroups.Count);

                        var tierResults = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                        var tierChangedIds = new System.Collections.Generic.HashSet<int>();

                        foreach (var group in tierGroups)
                        {
                            var storedTier = group.Key;
                            var tierLabel = string.IsNullOrEmpty(storedTier) ? "(base)" : storedTier;
                            var probe = source.ProbeContentAccessibility(group.First().PlatformContentId, withCookies: true);

                            if (probe.IsRateLimited)
                            {
                                _logger.Warn("Rate-limited by YouTube during re-probe for '{0}' — aborting membership check for this run", channel.Title);
                                rateLimitedThisChannel = true;
                                membershipRateLimited = true;
                                break;
                            }

                            tierResults[storedTier] = probe.IsAccessible;

                            if (!probe.IsAccessible && !string.IsNullOrEmpty(probe.RequiredTier) &&
                                !string.Equals(probe.RequiredTier, storedTier, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.Debug("Re-probe tier '{0}': changed to '{1}'", tierLabel, probe.RequiredTier);
                                foreach (var content in group)
                                {
                                    content.MembershipTier = probe.RequiredTier;
                                    tierChangedIds.Add(content.Id);
                                }
                            }
                            else
                            {
                                _logger.Debug("Re-probe tier '{0}': {1}", tierLabel, probe.IsAccessible ? "accessible" : "inaccessible");
                            }
                        }

                        foreach (var content in allMembersContent)
                        {
                            var tier = content.MembershipTier ?? string.Empty;
                            if (!tierResults.TryGetValue(tier, out var accessible))
                            {
                                continue;
                            }

                            var wasAccessible = content.IsAccessible;
                            content.IsAccessible = accessible;

                            if (accessible != wasAccessible || tierChangedIds.Contains(content.Id))
                            {
                                if (accessible)
                                {
                                    var passes = _contentFilterService.PassesFilter(content.Title, content.ContentType, channel, isMembers: true, isAccessible: true);
                                    content.Status = passes ? ContentStatus.Missing : ContentStatus.Unwanted;
                                }
                                else if (content.ContentFileId <= 0)
                                {
                                    // Only mark Unwanted when there's no local file to fall back on —
                                    // losing platform access shouldn't erase Downloaded/Mirrored status
                                    // for content already saved to disk.
                                    content.Status = ContentStatus.Unwanted;
                                }

                                _contentService.UpdateContent(content);
                            }
                        }

                        _logger.Info(
                            "Re-probe complete for '{0}': {1} probe(s), tiers: {2}",
                            channel.Title,
                            tierGroups.Count,
                            string.Join(", ", tierResults.Select(kv => $"{(string.IsNullOrEmpty(kv.Key) ? "(base)" : kv.Key)}={kv.Value}")));
                    }
                }

                if (added.Any())
                {
                    _logger.Info("Found {0} new item(s) for channel '{1}'", added.Count, channel.Title);
                    ResolveUnmatchedFiles(channel, _contentService.AddContents(added));
                }

                // Re-evaluate filter for existing Missing/Unwanted items in case channel settings changed
                _contentFilterService.ReapplyFilterForChannel(channel);

                // Update membership status if we probed this sync and were not interrupted by rate-limiting.
                if (shouldCheckMembership && !rateLimitedThisChannel)
                {
                    // Re-query: the probes above update other instances than the ones loaded at the
                    // start, and content from earlier syncs counts as well.
                    var allChannelContent = _contentService.GetByChannelId(channel.Id);
                    var hasAccessibleMembersContent = allChannelContent.Any(c => c.IsMembers && c.IsAccessible);
                    var newMembershipStatus = hasAccessibleMembersContent
                        ? MembershipStatus.Active
                        : MembershipStatus.None;

                    _logger.Info(
                        "Membership probe result for '{0}': accessible members content exists={1} → status {2} → {3}",
                        channel.Title,
                        hasAccessibleMembersContent,
                        channel.MembershipStatus,
                        newMembershipStatus);

                    channel.MembershipStatus = newMembershipStatus;

                    if (shouldReprobeInaccessible)
                    {
                        channel.LastMembershipCheck = DateTime.UtcNow;
                    }
                }
                else if (rateLimitedThisChannel)
                {
                    _logger.Info("Membership check for '{0}' aborted due to rate-limiting — LastMembershipCheck not updated", channel.Title);
                }

                channel.LastInfoSync = DateTime.UtcNow;
                _channelService.UpdateChannel(channel);
            }
            catch (Exception ex)
            {
                if (ex is ChannelUnavailableException)
                {
                    _logger.Warn("Could not sync channel '{0}': {1}", channel.Title, ex.Message);
                }
                else
                {
                    _logger.Error(ex, "Failed to sync channel '{0}'", channel.Title);
                }

                // Record the re-probe attempt even on failure so a persistent sync error
                // doesn't cause the inaccessible re-probe to hammer channels every run.
                if (shouldReprobeInaccessible)
                {
                    channel.LastMembershipCheck = DateTime.UtcNow;
                    _channelService.UpdateChannel(channel);
                }
            }

            // Live check runs independently so a playlist scan failure doesn't block it.
            try
            {
                _livestreamStatusService.RefreshLivestreamStatuses(channel);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Failed to check livestream status for channel '{0}'", channel.Title);
            }
        }

        // Some sources post links to unlisted YouTube videos (e.g. Fourthwall, Patreon) and can't tell
        // whether one is a stream that is live or still to come. Asks the platform that hosts them, so
        // they are stored with the right type. Returns the streams it had no answer for.
        private HashSet<string> ApplyDelegateDetails(Channel channel, IMetadataSource source, List<ContentMetadataResult> items)
        {
            var unconfirmedIds = new HashSet<string>();
            var delegatePlatform = source.LivestreamDelegatePlatform;

            if (delegatePlatform == source.Platform || !items.Any())
            {
                return unconfirmedIds;
            }

            var details = new Dictionary<string, ContentMetadataResult>();

            try
            {
                // Items hosted by the source itself have IDs the other platform doesn't know.
                var ids = items.Select(i => i.PlatformContentId)
                    .Where(id => delegatePlatform != PlatformType.YouTube || YouTubeIdRegex.IsMatch(id))
                    .ToList();

                var delegateSource = _metadataSourceFactory.GetByPlatform(delegatePlatform);
                if (delegateSource != null && ids.Any())
                {
                    details = delegateSource.GetContentMetadataBatch(ids).ToDictionary(m => m.PlatformContentId);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Failed to batch-check livestream types via {0} delegate for '{1}'", delegatePlatform, channel.Title);
            }

            foreach (var item in items)
            {
                if (!details.TryGetValue(item.PlatformContentId, out var detail))
                {
                    if (item.ContentType == ContentType.Vod)
                    {
                        unconfirmedIds.Add(item.PlatformContentId);
                    }

                    continue;
                }

                var isStream = detail.ContentType is ContentType.Live or ContentType.Upcoming;
                if (isStream)
                {
                    item.ContentType = detail.ContentType;
                }

                // The post can be days older than the stream.
                if ((isStream || (item.ContentType == ContentType.Vod && detail.ContentType == ContentType.Vod)) &&
                    detail.AirDateUtc.HasValue)
                {
                    item.AirDateUtc = detail.AirDateUtc;
                }
            }

            return unconfirmedIds;
        }

        // Brings a known item up to date with the platform. Titles change, and YouTube describes a
        // stream that was created without a start time like a finished one until it goes live.
        private bool UpdateKnownContent(Content.Content existing, ContentMetadataResult item)
        {
            var changed = false;

            if (!string.IsNullOrWhiteSpace(item.Title) && item.Title != existing.Title)
            {
                existing.Title = item.Title;
                changed = true;
            }

            // With a file, the length it had when downloaded is what retention compares against to
            // notice that a video was cut afterwards.
            if (item.Duration > TimeSpan.Zero &&
                item.Duration != existing.Duration &&
                (existing.ContentFileId == 0 || (existing.Duration ?? TimeSpan.Zero) == TimeSpan.Zero))
            {
                existing.Duration = item.Duration;
                changed = true;
            }

            var isStream = item.ContentType is ContentType.Live or ContentType.Upcoming;
            var wasStream = existing.ContentType is ContentType.Live or ContentType.Upcoming;
            var isBusy = existing.Status is ContentStatus.Queued or ContentStatus.Downloading or ContentStatus.Processing;

            // Archived streams become VODs. The other way round, leave alone what we already have or
            // are fetching. No other change of type is trustworthy: some sources only know "video".
            if (item.ContentType != existing.ContentType &&
                ((wasStream && item.ContentType == ContentType.Vod) ||
                 (isStream && existing.ContentFileId == 0 && !isBusy)))
            {
                _logger.Info("'{0}' changed from {1} to {2}", existing.Title, existing.ContentType, item.ContentType);
                existing.ContentType = item.ContentType;
                changed = true;
            }

            if (item.ContentType == existing.ContentType &&
                (isStream || item.ContentType == ContentType.Vod) &&
                item.AirDateUtc.HasValue &&
                item.AirDateUtc != existing.AirDateUtc)
            {
                existing.AirDateUtc = item.AirDateUtc;
                changed = true;
            }

            return changed;
        }

        private bool CanWatchAny(IMetadataSource source, List<Content.Content> membersContent, out bool rateLimited)
        {
            rateLimited = false;

            // A stream that hasn't started fails the probe for everyone.
            var sample = membersContent
                .Where(c => c.ContentType != ContentType.Upcoming)
                .OrderByDescending(c => c.AirDateUtc)
                .Take(MembershipSampleSize);

            foreach (var content in sample)
            {
                var probe = source.ProbeContentAccessibility(content.PlatformContentId, withCookies: true);

                if (probe.IsRateLimited)
                {
                    rateLimited = true;
                    return false;
                }

                if (probe.IsAccessible)
                {
                    return true;
                }
            }

            return false;
        }

        // Sets IsAccessible and MembershipTier for a channel we have a membership of. First asks for
        // each video without cookies, which makes YouTube name the required level, then tries one
        // video per level with cookies. Returns false when rate-limited part way through.
        private bool ResolveAccess(IMetadataSource source, Channel channel, List<Content.Content> membersContent)
        {
            // Content -> required level (empty = any member).
            var levels = new ConcurrentDictionary<Content.Content, string>();

            Parallel.ForEach(
                membersContent,
                new ParallelOptions { MaxDegreeOfParallelism = 4 },
                content =>
                {
                    var probe = source.ProbeContentAccessibility(content.PlatformContentId, withCookies: false);

                    if (!string.IsNullOrEmpty(probe.RequiredTier))
                    {
                        content.MembershipTier = probe.RequiredTier;
                        levels[content] = probe.RequiredTier;
                    }
                    else if (probe.IsNotMember)
                    {
                        levels[content] = string.Empty;
                    }
                });

            foreach (var content in membersContent.Where(c => !levels.ContainsKey(c)))
            {
                // YouTube doesn't name a level before a stream starts. Assume we can watch it: marking
                // it inaccessible would mean it is never recorded.
                content.IsAccessible = content.ContentType == ContentType.Upcoming;
            }

            var rateLimited = false;

            foreach (var level in levels.GroupBy(l => l.Value, l => l.Key, StringComparer.OrdinalIgnoreCase))
            {
                var accessible = false;

                if (!rateLimited)
                {
                    var probe = source.ProbeContentAccessibility(level.First().PlatformContentId, withCookies: true);
                    rateLimited = probe.IsRateLimited;
                    accessible = probe.IsAccessible;
                }

                if (rateLimited)
                {
                    _logger.Warn("Rate-limited by YouTube during membership probe for '{0}' — aborting membership check for this run", channel.Title);
                }

                foreach (var content in level)
                {
                    content.IsAccessible = accessible;
                }
            }

            return !rateLimited;
        }

        private void ResolveUnmatchedFiles(Channel channel, List<Content.Content> newContent)
        {
            var unmatched = _unmatchedFileService.GetByCreatorId(channel.CreatorId);
            if (!unmatched.Any())
            {
                return;
            }

            foreach (var content in newContent)
            {
                var idToken = $"[{content.PlatformContentId}]";
                var match = unmatched.FirstOrDefault(u =>
                    u.FileName.Contains(idToken, StringComparison.OrdinalIgnoreCase));

                if (match == null)
                {
                    continue;
                }

                var fileInfo = new FileInfo(match.FilePath);
                var contentFile = _contentFileService.AddContentFile(new ContentFile
                {
                    ContentId = content.Id,
                    RelativePath = match.FileName,
                    Size = match.FileSize,
                    DateAdded = DateTime.UtcNow,
                    OriginalFilePath = match.FilePath,
                });

                content.ContentFileId = contentFile.Id;
                content.Status = ContentStatus.Downloaded;
                _contentService.UpdateContent(content);

                _unmatchedFileService.Delete(match.Id);

                _logger.Info(
                    "Resolved unmatched file '{0}' → content '{1}'",
                    match.FileName,
                    content.Title);
            }
        }
    }
}
