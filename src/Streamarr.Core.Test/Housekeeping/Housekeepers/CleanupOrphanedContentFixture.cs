using System;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Housekeeping.Housekeepers;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Housekeeping.Housekeepers
{
    [TestFixture]
    public class CleanupOrphanedContentFixture : DbTest<CleanupOrphanedContent, ContentEntity>
    {
        [Test]
        public void should_only_delete_content_of_deleted_channels()
        {
            var channel = Db.Insert(new Channel { Title = "Channel", PlatformId = "UC1", PlatformUrl = "https://example.invalid" });

            Db.Insert(new ContentEntity { ChannelId = channel.Id, PlatformContentId = "kept", Title = "kept", DateAdded = DateTime.UtcNow });
            Db.Insert(new ContentEntity { ChannelId = channel.Id + 100, PlatformContentId = "orphan", Title = "orphan", DateAdded = DateTime.UtcNow });

            Subject.Clean();

            AllStoredModels.Select(c => c.PlatformContentId).Should().Equal("kept");
        }
    }
}
