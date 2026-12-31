using Streamarr.Core.Channels;
using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Creators.Commands
{
    public class RefreshCreatorCommand : Command
    {
        public int? CreatorId { get; set; }

        // Limits the refresh to one of the creator's channels.
        public int? ChannelId { get; set; }

        // Limits the refresh to channels on one platform.
        public PlatformType? Platform { get; set; }

        public override bool SendUpdatesToClient => true;

        // Webhooks and manual syncs refresh one creator at a time. They must not postpone
        // the scheduled refresh of all creators, or it never runs.
        public override bool UpdateScheduledTask => !CreatorId.HasValue && !ChannelId.HasValue && !Platform.HasValue;

        public override string CompletionMessage => "Completed";
    }
}
