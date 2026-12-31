using System.Collections.Generic;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Creators;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.Test.Framework;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class ScanPlatformCommandExecutorFixture : CoreTest<ScanPlatformCommandExecutor>
    {
        [SetUp]
        public void SetUp()
        {
            Mocker.GetMock<ICreatorService>()
                  .Setup(s => s.GetMonitoredCreators())
                  .Returns(new List<Creator> { new Creator { Id = 1 }, new Creator { Id = 2 }, new Creator { Id = 3 } });

            // Creator 4 is not monitored.
            Mocker.GetMock<IChannelService>()
                  .Setup(s => s.GetAllChannels())
                  .Returns(new List<Channel>
                  {
                      new Channel { CreatorId = 1, Platform = PlatformType.Fourthwall, Monitored = true },
                      new Channel { CreatorId = 1, Platform = PlatformType.YouTube, Monitored = true },
                      new Channel { CreatorId = 2, Platform = PlatformType.YouTube, Monitored = true },
                      new Channel { CreatorId = 2, Platform = PlatformType.Patreon, Monitored = true },
                      new Channel { CreatorId = 3, Platform = PlatformType.Fourthwall, Monitored = false },
                      new Channel { CreatorId = 4, Platform = PlatformType.Fourthwall, Monitored = true }
                  });
        }

        private void VerifyPushed(Times times) =>
            Mocker.GetMock<IManageCommandQueue>()
                  .Verify(s => s.Push(It.IsAny<RefreshCreatorCommand>(), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()), times);

        [Test]
        public void should_refresh_only_monitored_fourthwall_channels()
        {
            Mocker.GetMock<IMetadataSourceFactory>()
                  .Setup(f => f.GetByPlatform(PlatformType.Fourthwall))
                  .Returns(new Mock<IMetadataSource>().Object);

            Subject.Execute(new ScanFourthwallCommand());

            VerifyPushed(Times.Once());
            Mocker.GetMock<IManageCommandQueue>()
                  .Verify(s => s.Push(It.Is<RefreshCreatorCommand>(c => c.CreatorId == 1 && c.Platform == PlatformType.Fourthwall && !c.UpdateScheduledTask), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()), Times.Once);
        }

        [Test]
        public void should_refresh_only_monitored_patreon_channels()
        {
            Mocker.GetMock<IMetadataSourceFactory>()
                  .Setup(f => f.GetByPlatform(PlatformType.Patreon))
                  .Returns(new Mock<IMetadataSource>().Object);

            Subject.Execute(new ScanPatreonCommand());

            VerifyPushed(Times.Once());
            Mocker.GetMock<IManageCommandQueue>()
                  .Verify(s => s.Push(It.Is<RefreshCreatorCommand>(c => c.CreatorId == 2 && c.Platform == PlatformType.Patreon), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()), Times.Once);
        }

        [Test]
        public void should_do_nothing_when_fourthwall_is_not_set_up()
        {
            Subject.Execute(new ScanFourthwallCommand());

            VerifyPushed(Times.Never());
        }
    }
}
