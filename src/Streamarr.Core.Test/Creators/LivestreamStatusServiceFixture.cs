using System;
using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Creators;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class LivestreamStatusServiceFixture : CoreTest<LivestreamStatusService>
    {
        private Channel _channel;
        private ContentEntity _content;
        private Mock<IMetadataSource> _source;

        [SetUp]
        public void SetUp()
        {
            _channel = new Channel { Id = 1, Title = "Channel", Platform = PlatformType.YouTube, DownloadLive = true };
            _content = new ContentEntity
            {
                Id = 5,
                ChannelId = 1,
                PlatformContentId = "vid1",
                ContentType = ContentType.Live,
                Status = ContentStatus.Recording
            };

            _source = new Mock<IMetadataSource>();
            _source.SetupGet(s => s.LivestreamDelegatePlatform).Returns(PlatformType.YouTube);

            Mocker.GetMock<IMetadataSourceFactory>()
                  .Setup(f => f.GetByPlatform(It.IsAny<PlatformType>()))
                  .Returns(_source.Object);

            Mocker.GetMock<IContentService>()
                  .Setup(s => s.GetByChannelId(1))
                  .Returns(new List<ContentEntity> { _content });
        }

        private void GivenUpdates(params ContentStatusUpdate[] updates)
        {
            _source.Setup(s => s.GetLivestreamStatusUpdates(It.IsAny<IEnumerable<string>>())).Returns(updates);
        }

        private void VerifyUntouched()
        {
            _content.ContentType.Should().Be(ContentType.Live);
            _content.Status.Should().Be(ContentStatus.Recording);
            Mocker.GetMock<IContentService>().Verify(s => s.UpdateContent(It.IsAny<ContentEntity>()), Times.Never);
        }

        [Test]
        public void should_leave_content_alone_when_source_reports_nothing_about_it()
        {
            GivenUpdates();

            Subject.RefreshLivestreamStatuses(_channel);

            VerifyUntouched();
        }

        [Test]
        public void should_leave_content_alone_when_check_fails()
        {
            _source.Setup(s => s.GetLivestreamStatusUpdates(It.IsAny<IEnumerable<string>>()))
                   .Throws(new InvalidOperationException("API down"));

            Assert.Throws<InvalidOperationException>(() => Subject.RefreshLivestreamStatuses(_channel));

            VerifyUntouched();
        }

        [Test]
        public void should_mark_unwanted_when_source_reports_removal()
        {
            GivenUpdates(new ContentStatusUpdate { PlatformContentId = "vid1", NewContentType = ContentType.Vod, ExistsOnPlatform = false });

            Subject.RefreshLivestreamStatuses(_channel);

            _content.ContentType.Should().Be(ContentType.Vod);
            _content.Status.Should().Be(ContentStatus.Unwanted);
        }

        [Test]
        public void should_treat_missing_live_sentinel_as_ended()
        {
            _channel.DownloadVods = true;
            _content.PlatformContentId = "live:someone";
            GivenUpdates(new ContentStatusUpdate { PlatformContentId = "live:someone", NewContentType = ContentType.Vod, ExistsOnPlatform = false });

            Subject.RefreshLivestreamStatuses(_channel);

            _content.ContentType.Should().Be(ContentType.Vod);
            _content.Status.Should().Be(ContentStatus.Missing);
        }
    }
}
