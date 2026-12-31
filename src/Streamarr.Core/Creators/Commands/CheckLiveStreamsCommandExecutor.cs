using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Creators.Commands
{
    public class CheckLiveStreamsCommandExecutor : IExecute<CheckLiveStreamsCommand>
    {
        // YouTube notifies us when a stream starts, but its API can still say "upcoming" at that
        // moment, and nothing is sent when a stream ends. So the scheduled check looks at streams
        // that are live or due to start. Old "upcoming" entries are mostly free chat rooms and
        // schedules that never start; the daily refresh covers those.
        private static readonly TimeSpan BeforeStart = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan AfterStart = TimeSpan.FromHours(6);

        private readonly ICreatorService _creatorService;
        private readonly IChannelService _channelService;
        private readonly IContentService _contentService;
        private readonly ILivestreamStatusService _livestreamStatusService;
        private readonly Logger _logger;

        public CheckLiveStreamsCommandExecutor(
            ICreatorService creatorService,
            IChannelService channelService,
            IContentService contentService,
            ILivestreamStatusService livestreamStatusService,
            Logger logger)
        {
            _creatorService = creatorService;
            _channelService = channelService;
            _contentService = contentService;
            _livestreamStatusService = livestreamStatusService;
            _logger = logger;
        }

        public void Execute(CheckLiveStreamsCommand message)
        {
            var creators = message.CreatorId.HasValue
                ? new List<Creator> { _creatorService.GetCreator(message.CreatorId.Value) }
                : _creatorService.GetMonitoredCreators();

            // Null when the user asked for one creator: check everything tracked for it.
            var dueChannelIds = message.CreatorId.HasValue ? null : GetChannelIdsWithDueStreams();

            if (dueChannelIds?.Count == 0)
            {
                return;
            }

            foreach (var creator in creators)
            {
                var channels = _channelService.GetByCreatorId(creator.Id);

                foreach (var channel in channels)
                {
                    if (!channel.Monitored || dueChannelIds?.Contains(channel.Id) == false)
                    {
                        continue;
                    }

                    try
                    {
                        _livestreamStatusService.RefreshLivestreamStatuses(channel);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn(ex, "Failed to check live streams for channel '{0}'", channel.Title);
                    }
                }
            }
        }

        private HashSet<int> GetChannelIdsWithDueStreams()
        {
            var now = DateTime.UtcNow;

            return _contentService.GetAllLiveNow()
                .Concat(_contentService.GetUpcomingBetween(now - AfterStart, now + BeforeStart))
                .Select(c => c.ChannelId)
                .ToHashSet();
        }
    }
}
