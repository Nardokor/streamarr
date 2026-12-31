using Streamarr.Core.Content;

namespace Streamarr.Core.Notifications
{
    public class ContentDownloadedMessage
    {
        public string ContentTitle { get; set; }
        public string CreatorName { get; set; }
        public string ChannelName { get; set; }
        public ContentType ContentType { get; set; }
        public long FileSize { get; set; }
        public string FolderPath { get; set; }
    }
}
