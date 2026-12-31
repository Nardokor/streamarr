using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Creators.Commands
{
    public class CheckLiveStreamsCommand : Command
    {
        public int? CreatorId { get; set; }

        // The scheduled check runs every few minutes; only report on checks someone asked for.
        public override bool SendUpdatesToClient => CreatorId.HasValue;

        // A check of one creator must not postpone the scheduled check of all creators.
        public override bool UpdateScheduledTask => !CreatorId.HasValue;

        public override string CompletionMessage => "Live stream statuses updated";
    }
}
