using Streamarr.Common.Messaging;

namespace Streamarr.Core.Notifications
{
    // Files were linked in a creator's folder without being downloaded just now.
    public class CreatorFilesChangedEvent : IEvent
    {
        public string FolderPath { get; set; }
    }
}
