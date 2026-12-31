using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Creators.Commands
{
    public class RefreshCreatorCommand : Command
    {
        public int? CreatorId { get; set; }

        public override bool SendUpdatesToClient => true;

        // Webhooks and manual syncs refresh one creator at a time. They must not postpone
        // the scheduled refresh of all creators, or it never runs.
        public override bool UpdateScheduledTask => !CreatorId.HasValue;

        public override string CompletionMessage => "Completed";
    }
}
