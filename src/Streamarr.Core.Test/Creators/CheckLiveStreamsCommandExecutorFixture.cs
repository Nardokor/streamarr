using System;
using System.Collections.Generic;
using System.Linq;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Creators;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class CheckLiveStreamsCommandExecutorFixture : CoreTest<CheckLiveStreamsCommandExecutor>
    {
        private Creator _creator;
        private Channel _youtubeChannel;
        private Channel _twitchChannel;

        [SetUp]
        public void SetUp()
        {
            _creator = new Creator { Id = 1, Title = "Test Creator" };

            _youtubeChannel = new Channel
            {
                Id = 10,
                CreatorId = 1,
                Title = "YouTube Channel",
                Platform = PlatformType.YouTube,
                Monitored = true
            };

            _twitchChannel = new Channel
            {
                Id = 11,
                CreatorId = 1,
                Title = "Twitch Channel",
                Platform = PlatformType.Twitch,
                Monitored = true
            };

            Mocker.GetMock<ICreatorService>()
                  .Setup(s => s.GetMonitoredCreators())
                  .Returns(new List<Creator> { _creator });

            Mocker.GetMock<IChannelService>()
                  .Setup(s => s.GetByCreatorId(_creator.Id))
                  .Returns(new List<Channel> { _youtubeChannel, _twitchChannel });

            GivenStreams(live: new[] { 10, 11 }, upcoming: Array.Empty<int>());
        }

        private void GivenStreams(int[] live, int[] upcoming)
        {
            Mocker.GetMock<IContentService>()
                  .Setup(s => s.GetAllLiveNow())
                  .Returns(live.Select(id => new ContentEntity { ChannelId = id }).ToList());

            Mocker.GetMock<IContentService>()
                  .Setup(s => s.GetUpcomingBetween(It.Is<DateTime>(d => d < DateTime.UtcNow), It.Is<DateTime>(d => d > DateTime.UtcNow)))
                  .Returns(upcoming.Select(id => new ContentEntity { ChannelId = id }).ToList());
        }

        private void Execute()
        {
            Subject.Execute(new CheckLiveStreamsCommand());
        }

        // ── Channel selection ─────────────────────────────────────────────────

        [Test]
        public void should_check_youtube_channels()
        {
            Execute();

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(_youtubeChannel), Times.Once);
        }

        [Test]
        public void should_check_twitch_channels()
        {
            Execute();

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(_twitchChannel), Times.Once);
        }

        [Test]
        public void should_skip_unmonitored_channels()
        {
            _youtubeChannel.Monitored = false;
            _twitchChannel.Monitored = false;

            Execute();

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(It.IsAny<Channel>()), Times.Never);
        }

        [Test]
        public void scheduled_check_should_only_look_at_channels_with_a_live_or_due_stream()
        {
            GivenStreams(live: Array.Empty<int>(), upcoming: new[] { 10 });

            Execute();

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(_youtubeChannel), Times.Once);
            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(_twitchChannel), Times.Never);
        }

        [Test]
        public void manual_check_should_look_at_every_channel_of_the_creator()
        {
            GivenStreams(live: Array.Empty<int>(), upcoming: Array.Empty<int>());
            Mocker.GetMock<ICreatorService>().Setup(s => s.GetCreator(1)).Returns(_creator);

            Subject.Execute(new CheckLiveStreamsCommand { CreatorId = 1 });

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(It.IsAny<Channel>()), Times.Exactly(2));
        }

        [TestCase(null, true)]
        [TestCase(1, false)]
        public void should_only_reset_schedule_when_checking_all_creators(int? creatorId, bool expected)
        {
            Assert.That(new CheckLiveStreamsCommand { CreatorId = creatorId }.UpdateScheduledTask, Is.EqualTo(expected));
        }

        // ── Resilience ────────────────────────────────────────────────────────

        [Test]
        public void should_continue_checking_remaining_channels_when_one_throws()
        {
            Mocker.GetMock<ILivestreamStatusService>()
                  .Setup(s => s.RefreshLivestreamStatuses(_youtubeChannel))
                  .Throws(new Exception("API error"));

            Execute();

            ExceptionVerification.IgnoreWarns();

            Mocker.GetMock<ILivestreamStatusService>()
                  .Verify(s => s.RefreshLivestreamStatuses(_twitchChannel), Times.Once);
        }
    }
}
