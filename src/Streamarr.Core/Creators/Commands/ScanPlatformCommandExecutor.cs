using System.Linq;
using NLog;
using Streamarr.Core.Channels;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.MetadataSource;

namespace Streamarr.Core.Creators.Commands
{
    // Fourthwall and Patreon don't tell us about new posts, and their streams are unlisted, so YouTube
    // doesn't either. Waiting for the daily refresh would miss streams posted shortly before they start.
    public class ScanPlatformCommandExecutor : IExecute<ScanFourthwallCommand>, IExecute<ScanPatreonCommand>
    {
        private readonly ICreatorService _creatorService;
        private readonly IChannelService _channelService;
        private readonly IMetadataSourceFactory _metadataSourceFactory;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly Logger _logger;

        public ScanPlatformCommandExecutor(ICreatorService creatorService,
                                           IChannelService channelService,
                                           IMetadataSourceFactory metadataSourceFactory,
                                           IManageCommandQueue commandQueueManager,
                                           Logger logger)
        {
            _creatorService = creatorService;
            _channelService = channelService;
            _metadataSourceFactory = metadataSourceFactory;
            _commandQueueManager = commandQueueManager;
            _logger = logger;
        }

        public void Execute(ScanFourthwallCommand message)
        {
            Scan(PlatformType.Fourthwall);
        }

        public void Execute(ScanPatreonCommand message)
        {
            Scan(PlatformType.Patreon);
        }

        private void Scan(PlatformType platform)
        {
            if (_metadataSourceFactory.GetByPlatform(platform) == null)
            {
                return;
            }

            var creatorIds = _creatorService.GetMonitoredCreators().Select(c => c.Id).ToHashSet();

            var dueIds = _channelService.GetAllChannels()
                .Where(c => c.Platform == platform && c.Monitored && creatorIds.Contains(c.CreatorId))
                .Select(c => c.CreatorId)
                .Distinct()
                .ToList();

            _logger.Debug("Scanning {0} for {1} creator(s)", platform, dueIds.Count);

            foreach (var creatorId in dueIds)
            {
                _commandQueueManager.Push(new RefreshCreatorCommand
                {
                    CreatorId = creatorId,
                    Platform = platform,
                    SuppressMessages = true
                });
            }
        }
    }
}
