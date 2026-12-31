using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Download
{
    public class DownloadContentCommand : Command
    {
        public const string DownloadGroup = "download";

        public int ContentId { get; set; }

        [IgnoreInEquality]
        public bool IsResume { get; set; }

        // Set for streams that are live right now. They can't wait: recordings don't count towards the
        // download limit.
        [IgnoreInEquality]
        public bool IsLive { get; set; }

        public override bool SendUpdatesToClient => true;
        public override bool IsLongRunning => true;
        public override string ConcurrencyGroup => IsLive ? null : DownloadGroup;
        public override string CompletionMessage => "Content downloaded";
    }
}
