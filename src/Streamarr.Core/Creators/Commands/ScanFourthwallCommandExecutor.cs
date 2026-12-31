using System.Linq;
using NLog;
using Streamarr.Core.Channels;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.MetadataSource;

namespace Streamarr.Core.Creators.Commands
{
    // Fourthwall doesn't tell us about new posts, and its streams are unlisted, so YouTube doesn't
    // either. Waiting for the daily refresh would miss streams posted shortly before they start.
    public class ScanFourthwallCommandExecutor : IExecute<ScanFourthwallCommand>
    {
        private readonly ICreatorService _creatorService;
        private readonly IChannelService _channelService;
        private readonly IMetadataSourceFactory _metadataSourceFactory;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly Logger _logger;

        public ScanFourthwallCommandExecutor(ICreatorService creatorService,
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
            if (_metadataSourceFactory.GetByPlatform(PlatformType.Fourthwall) == null)
            {
                return;
            }

            var creatorIds = _creatorService.GetMonitoredCreators().Select(c => c.Id).ToHashSet();

            var dueIds = _channelService.GetAllChannels()
                .Where(c => c.Platform == PlatformType.Fourthwall && c.Monitored && creatorIds.Contains(c.CreatorId))
                .Select(c => c.CreatorId)
                .Distinct()
                .ToList();

            _logger.Debug("Scanning Fourthwall for {0} creator(s)", dueIds.Count);

            foreach (var creatorId in dueIds)
            {
                _commandQueueManager.Push(new RefreshCreatorCommand
                {
                    CreatorId = creatorId,
                    Platform = PlatformType.Fourthwall,
                    SuppressMessages = true
                });
            }
        }
    }
}
