using System;
using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Creators;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Import;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class RefreshCreatorKnownContentFixture : CoreTest<RefreshCreatorCommandExecutor>
    {
        private static readonly DateTime Created = new DateTime(2026, 12, 29, 13, 4, 18, DateTimeKind.Utc);
        private static readonly DateTime Started = new DateTime(2026, 12, 30, 20, 8, 21, DateTimeKind.Utc);

        private Channel _channel;
        private ContentEntity _known;
        private ContentMetadataResult _item;
        private Mock<IMetadataSource> _source;

        [SetUp]
        public void SetUp()
        {
            _channel = new Channel { Id = 10, CreatorId = 1, Title = "Channel", Platform = PlatformType.YouTube, Monitored = true };
            _known = new ContentEntity
            {
                Id = 5,
                ChannelId = 10,
                PlatformContentId = "FQY4D73pgW8",
                Title = "Old title",
                ContentType = ContentType.Vod,
                Status = ContentStatus.Unwanted,
                Duration = TimeSpan.Zero,
                AirDateUtc = Created
            };
            _item = new ContentMetadataResult { PlatformContentId = "FQY4D73pgW8", Title = "Old title", ContentType = ContentType.Vod, AirDateUtc = Created };

            _source = new Mock<IMetadataSource>();
            _source.Setup(s => s.GetChannelMetadata(It.IsAny<string>())).Returns(new ChannelMetadataResult());
            _source.Setup(s => s.GetNewContent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<bool>(), It.IsAny<DateTime?>()))
                   .Returns(() => new[] { _item });

            Mocker.GetMock<IMetadataSourceFactory>().Setup(f => f.GetByPlatform(PlatformType.YouTube)).Returns(_source.Object);
            Mocker.GetMock<ICreatorService>().Setup(s => s.GetCreator(1)).Returns(new Creator { Id = 1, Title = "C" });
            Mocker.GetMock<IChannelService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<Channel> { _channel });
            Mocker.GetMock<IUnmatchedFileService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<UnmatchedFile>());
            Mocker.GetMock<IContentService>().Setup(s => s.GetByChannelId(10)).Returns(new List<ContentEntity> { _known });
            Mocker.GetMock<IContentService>().Setup(s => s.FindByPlatformContentId(10, "FQY4D73pgW8")).Returns(_known);
        }

        private void Refresh() => Subject.Execute(new RefreshCreatorCommand { CreatorId = 1 });

        private void VerifySaved(Times times) => Mocker.GetMock<IContentService>().Verify(s => s.UpdateContent(_known), times);

        [Test]
        public void should_notice_that_a_supposed_vod_went_live()
        {
            _item.ContentType = ContentType.Live;
            _item.Title = "New title";
            _item.AirDateUtc = Started;

            var typeAtLiveCheck = ContentType.Vod;
            Mocker.GetMock<ILivestreamStatusService>()
                  .Setup(s => s.RefreshLivestreamStatuses(_channel))
                  .Callback(() => typeAtLiveCheck = _known.ContentType);

            Refresh();

            _known.ContentType.Should().Be(ContentType.Live);
            _known.Title.Should().Be("New title");
            _known.AirDateUtc.Should().Be(Started);
            typeAtLiveCheck.Should().Be(ContentType.Live);
            VerifySaved(Times.Once());
        }

        [Test]
        public void should_not_save_when_nothing_changed()
        {
            Refresh();

            VerifySaved(Times.Never());
        }

        [TestCase(ContentStatus.Downloaded, 7)]
        [TestCase(ContentStatus.Downloading, 0)]
        public void should_not_turn_a_video_we_have_or_are_fetching_back_into_a_stream(ContentStatus status, int fileId)
        {
            _known.Status = status;
            _known.ContentFileId = fileId;
            _item.ContentType = ContentType.Live;

            Refresh();

            _known.ContentType.Should().Be(ContentType.Vod);
        }

        [TestCase(ContentType.Live, ContentType.Vod, ContentType.Vod)]
        [TestCase(ContentType.Upcoming, ContentType.Live, ContentType.Live)]
        [TestCase(ContentType.Vod, ContentType.Video, ContentType.Vod)]
        [TestCase(ContentType.Live, ContentType.Video, ContentType.Live)]
        public void should_only_accept_plausible_type_changes(ContentType from, ContentType to, ContentType expected)
        {
            _known.ContentType = from;
            _item.ContentType = to;

            Refresh();

            _known.ContentType.Should().Be(expected);
        }

        // The channel's own source calls every stream finished; YouTube knows better.
        private Mock<IMetadataSource> GivenDelegate(params ContentMetadataResult[] details)
        {
            _channel.Platform = PlatformType.Patreon;
            _source.SetupGet(s => s.Platform).Returns(PlatformType.Patreon);
            _source.SetupGet(s => s.LivestreamDelegatePlatform).Returns(PlatformType.YouTube);

            var youTube = new Mock<IMetadataSource>();
            youTube.Setup(s => s.GetContentMetadataBatch(new[] { "FQY4D73pgW8" })).Returns(details);

            Mocker.GetMock<IMetadataSourceFactory>().Setup(f => f.GetByPlatform(PlatformType.Patreon)).Returns(_source.Object);
            Mocker.GetMock<IMetadataSourceFactory>().Setup(f => f.GetByPlatform(PlatformType.YouTube)).Returns(youTube.Object);

            return youTube;
        }

        [TestCase(ContentType.Vod, ContentType.Upcoming)]
        [TestCase(ContentType.Upcoming, ContentType.Live)]
        [TestCase(ContentType.Live, ContentType.Vod)]
        public void should_take_the_state_of_a_stream_from_the_delegate(ContentType known, ContentType reported)
        {
            _known.ContentType = known;
            GivenDelegate(new ContentMetadataResult { PlatformContentId = "FQY4D73pgW8", ContentType = reported, AirDateUtc = Started });

            Refresh();

            _known.ContentType.Should().Be(reported);
            _known.AirDateUtc.Should().Be(Started);
        }

        [TestCase(ContentType.Live)]
        [TestCase(ContentType.Upcoming)]
        public void should_not_end_a_stream_when_the_delegate_has_no_answer(ContentType known)
        {
            _known.ContentType = known;
            _known.AirDateUtc = Started;
            _known.Status = ContentStatus.Recording;
            GivenDelegate();

            Refresh();

            _known.ContentType.Should().Be(known);
            _known.AirDateUtc.Should().Be(Started);
            VerifySaved(Times.Never());
        }

        [Test]
        public void should_not_ask_the_delegate_about_posts_it_does_not_host()
        {
            var youTube = GivenDelegate();
            _source.Setup(s => s.GetNewContent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<bool>(), It.IsAny<DateTime?>()))
                   .Returns(new[] { new ContentMetadataResult { PlatformContentId = "179883790", Title = "Post" } });

            Refresh();

            youTube.Verify(s => s.GetContentMetadataBatch(It.IsAny<IEnumerable<string>>()), Times.Never);
            Mocker.GetMock<IContentService>().Verify(s => s.AddContents(It.Is<List<ContentEntity>>(l => l.Count == 1)), Times.Once);
        }

        [TestCase(0, 0, 90)]
        [TestCase(0, 100, 90)]
        [TestCase(7, 0, 90)]
        [TestCase(7, 100, 100)]
        public void should_keep_the_length_a_downloaded_file_had(int fileId, int known, int expected)
        {
            _known.ContentFileId = fileId;
            _known.Duration = TimeSpan.FromMinutes(known);
            _item.Duration = TimeSpan.FromMinutes(90);

            Refresh();

            _known.Duration.Should().Be(TimeSpan.FromMinutes(expected));
        }

        [Test]
        public void should_only_warn_about_a_channel_that_no_longer_exists()
        {
            _source.Setup(s => s.GetNewContent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<bool>(), It.IsAny<DateTime?>()))
                   .Throws(new ChannelUnavailableException("gone"));

            Refresh();

            ExceptionVerification.ExpectedWarns(1);
            _channel.LastInfoSync.Should().BeNull();

            // Otherwise it takes up one of the few membership checks on every run.
            _channel.LastMembershipCheck.Should().NotBeNull();

            // Streams it had may still be marked as live.
            Mocker.GetMock<ILivestreamStatusService>().Verify(s => s.RefreshLivestreamStatuses(_channel), Times.Once);
        }
    }
}
