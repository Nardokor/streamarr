using NUnit.Framework;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Test.Messaging.Commands
{
    [TestFixture]
    public class CommandEqualityComparerFixture
    {
        [TestCase(null, 1, null, 2, false)]
        [TestCase(null, 1, null, 1, true)]
        [TestCase(1, null, 2, null, false)]
        [TestCase(1, null, null, null, false)]
        [TestCase(null, null, null, null, true)]
        public void should_compare_every_property(int? creatorX, int? channelX, int? creatorY, int? channelY, bool expected)
        {
            var x = new DownloadMissingContentCommand { CreatorId = creatorX, ChannelId = channelX };
            var y = new DownloadMissingContentCommand { CreatorId = creatorY, ChannelId = channelY };

            Assert.That(CommandEqualityComparer.Instance.Equals(x, y), Is.EqualTo(expected));
        }
    }
}
