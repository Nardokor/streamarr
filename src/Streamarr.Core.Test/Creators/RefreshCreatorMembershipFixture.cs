using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.Creators;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Import;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class RefreshCreatorMembershipFixture : CoreTest<RefreshCreatorCommandExecutor>
    {
        private Channel _channel;
        private List<ContentEntity> _db;
        private List<ContentMetadataResult> _listed;
        private Mock<IMetadataSource> _source;

        [SetUp]
        public void SetUp()
        {
            _channel = new Channel
            {
                Id = 10,
                CreatorId = 1,
                Title = "Channel",
                Platform = PlatformType.YouTube,
                Monitored = true,
                MembershipStatus = MembershipStatus.None,
                LastMembershipCheck = DateTime.UtcNow.AddDays(-1)
            };
            _db = new List<ContentEntity>();
            _listed = new List<ContentMetadataResult>();

            _source = new Mock<IMetadataSource>();
            _source.Setup(s => s.GetChannelMetadata(It.IsAny<string>())).Returns(new ChannelMetadataResult());
            _source.Setup(s => s.GetNewContent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>(), true, It.IsAny<DateTime?>()))
                   .Returns(() => _listed);

            Mocker.GetMock<IMetadataSourceFactory>().Setup(f => f.GetByPlatform(PlatformType.YouTube)).Returns(_source.Object);
            Mocker.GetMock<ICreatorService>().Setup(s => s.GetCreator(1)).Returns(new Creator { Id = 1, Title = "C" });
            Mocker.GetMock<IChannelService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<Channel> { _channel });
            Mocker.GetMock<IUnmatchedFileService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<UnmatchedFile>());

            var content = Mocker.GetMock<IContentService>();
            content.Setup(s => s.GetByChannelId(10)).Returns(() => _db.ToList());
            content.Setup(s => s.FindByPlatformContentId(10, It.IsAny<string>()))
                   .Returns<int, string>((_, id) => _db.SingleOrDefault(c => c.PlatformContentId == id));
            content.Setup(s => s.AddContents(It.IsAny<List<ContentEntity>>())).Callback<List<ContentEntity>>(added =>
            {
                foreach (var item in added)
                {
                    item.Id = _db.Count + 1;
                    _db.Add(item);
                }
            });
        }

        private void GivenListed(int count, ContentType type = ContentType.Vod)
        {
            _listed.AddRange(Enumerable.Range(1, count).Select(i => new ContentMetadataResult
            {
                PlatformContentId = $"{type}{i}",
                Title = "Video",
                ContentType = type,
                AirDateUtc = DateTime.UtcNow.AddDays(-i),
                IsMembers = true
            }));
        }

        private void GivenProbe(ContentAccessibilityResult withCookies, ContentAccessibilityResult? without = null)
        {
            _source.Setup(s => s.ProbeContentAccessibility(It.IsAny<string>(), true)).Returns(withCookies);
            _source.Setup(s => s.ProbeContentAccessibility(It.IsAny<string>(), false)).Returns(without ?? ContentAccessibilityResult.TierRequired("Fans"));
        }

        private void VerifyProbes(Times withCookies) =>
            _source.Verify(s => s.ProbeContentAccessibility(It.IsAny<string>(), true), withCookies);

        private void Refresh(CommandTrigger trigger)
        {
            Subject.Execute(new RefreshCreatorCommand { CreatorId = 1, Trigger = trigger });
            ExceptionVerification.IgnoreWarns();
        }

        [Test]
        public void automatic_sync_should_list_members_videos_without_probing_a_recently_checked_channel()
        {
            GivenListed(30);

            Refresh(CommandTrigger.Unspecified);

            _db.Should().HaveCount(30).And.OnlyContain(c => c.IsMembers && !c.IsAccessible && c.Status == ContentStatus.Unwanted);
            VerifyProbes(Times.Never());
        }

        [Test]
        public void manual_refresh_should_find_a_membership_for_videos_listed_earlier()
        {
            GivenListed(30);
            GivenProbe(ContentAccessibilityResult.Accessible());

            Refresh(CommandTrigger.Unspecified);
            Refresh(CommandTrigger.Manual);

            _db.Should().OnlyContain(c => c.IsAccessible && c.MembershipTier == "Fans");
            _channel.MembershipStatus.Should().Be(MembershipStatus.Active);
            _channel.DownloadMembers.Should().BeTrue();

            // One to find the membership, one for the only level.
            VerifyProbes(Times.Exactly(2));
        }

        [Test]
        public void manual_refresh_should_give_up_quickly_without_a_membership()
        {
            GivenListed(30);
            GivenProbe(ContentAccessibilityResult.TierRequired("Fans"));

            Refresh(CommandTrigger.Manual);

            _db.Should().HaveCount(30).And.OnlyContain(c => !c.IsAccessible);
            _channel.MembershipStatus.Should().Be(MembershipStatus.None);
            _channel.DownloadMembers.Should().BeFalse();
            VerifyProbes(Times.Exactly(5));
        }

        [Test]
        public void should_flag_a_known_public_video_that_became_members_only()
        {
            _db.Add(new ContentEntity { Id = 1, ChannelId = 10, PlatformContentId = "Vod1", IsAccessible = true, Status = ContentStatus.Missing });
            GivenListed(1);

            Refresh(CommandTrigger.Unspecified);

            _db.Single().IsMembers.Should().BeTrue();
            _db.Single().IsAccessible.Should().BeFalse();
        }

        [Test]
        public void should_expect_access_to_an_upcoming_members_stream_of_a_channel_with_membership()
        {
            _channel.MembershipStatus = MembershipStatus.Active;
            GivenListed(1, ContentType.Upcoming);
            GivenProbe(ContentAccessibilityResult.Inaccessible(), ContentAccessibilityResult.Inaccessible());

            Refresh(CommandTrigger.Unspecified);

            _db.Single().IsAccessible.Should().BeTrue();
        }

        [Test]
        public void should_not_change_membership_when_rate_limited()
        {
            var lastCheck = _channel.LastMembershipCheck;
            GivenListed(3);
            GivenProbe(ContentAccessibilityResult.RateLimited());

            Refresh(CommandTrigger.Manual);

            _channel.LastMembershipCheck.Should().Be(lastCheck);
            VerifyProbes(Times.Once());
        }

        [Test]
        public void should_not_turn_members_downloads_back_on_for_an_active_membership()
        {
            _channel.MembershipStatus = MembershipStatus.Active;
            GivenListed(1);
            GivenProbe(ContentAccessibilityResult.Accessible());

            Refresh(CommandTrigger.Unspecified);

            _db.Single().IsAccessible.Should().BeTrue();
            _channel.DownloadMembers.Should().BeFalse();
        }
    }
}
