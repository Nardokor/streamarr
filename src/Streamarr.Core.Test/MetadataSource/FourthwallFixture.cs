using System;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.MetadataSource.Fourthwall;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.MetadataSource
{
    [TestFixture]
    public class FourthwallFixture : CoreTest<Fourthwall>
    {
        [SetUp]
        public void SetUp()
        {
            Subject.Definition = new MetadataSourceDefinition
            {
                Settings = new FourthwallSettings
                {
                    CookiesFilePath = "/tmp/cookies.txt",
                }
            };
        }

        // ── GetNewContent ─────────────────────────────────────────────────────

        private const string Site = "https://example.party/";

        private static string Card(object id, string age, string path = "video_embeds", string title = "It&#39;s Tuesday") => $@"
            <a class=""video video--static"" access=""paid-members"" data-testid=""VideoCatalog.Video"" data-custom-css-selector=""Video.Root"" href=""/supporters/{path}/{id}"">
              <img class=""video__image"" alt=""Thumbnail"" width=""607"" loading=""lazy"" src=""https://img.example/{id}.webp"" />
              <div class=""video__title"" data-custom-css-selector=""Video.Title""> {title} </div>
              <div class=""video__info"" data-custom-css-selector=""Video.Info""> {age} </div>
            </a>";

        private void GivenListing(string supporterId, params string[] cards)
        {
            Mocker.GetMock<IFourthwallApiClient>()
                  .Setup(c => c.FetchHtml(It.IsAny<string>(), Site + "supporters/videos/all"))
                  .Returns($@"<meta name=""fw-supporter-id"" content=""{supporterId}"">" + string.Concat(cards));
        }

        private void GivenPost(object id, string body)
        {
            Mocker.GetMock<IFourthwallApiClient>()
                  .Setup(c => c.FetchHtml(It.IsAny<string>(), Site + "supporters/video_embeds/" + id))
                  .Returns(@"<div class=""video-page__meta"" data-custom-css-selector=""X""> Dec 29, 2026 </div>" + body);
        }

        private ContentMetadataResult[] GetNewContent(DateTime? since = null) => Subject.GetNewContent(Site, "example.party", since).ToArray();

        [TestCase(@"<a href=""https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=1"">")]
        [TestCase(@"<a href=""https://youtu.be/dQw4w9WgXcQ"">")]
        [TestCase(@"<iframe src=""https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0"">")]
        public void should_read_a_video_from_the_current_layout(string body)
        {
            GivenListing("123", Card(1, "about 23 hours ago"));
            GivenPost(1, @"<a href=""https://www.youtube.com/channel/UC2gPbOjo_NM2QeroArW8Yeg"">" + body);

            var item = GetNewContent().Should().ContainSingle().Subject;

            item.PlatformContentId.Should().Be("dQw4w9WgXcQ");
            item.Title.Should().Be("It's Tuesday");
            item.ThumbnailUrl.Should().Be("https://img.example/1.webp");
            item.AirDateUtc.Should().Be(new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc));
        }

        [Test]
        public void should_follow_links_that_end_in_a_name()
        {
            GivenListing("123", Card("did-you-know-it-s-tuesday", "1 day ago"));
            GivenPost("did-you-know-it-s-tuesday", "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent().Should().ContainSingle(c => c.PlatformContentId == "dQw4w9WgXcQ");
        }

        [Test]
        public void should_prefer_the_video_in_the_player_over_links()
        {
            GivenListing("123", Card(1, "1 day ago"));
            GivenPost(1, @"<a href=""https://youtu.be/aaaaaaaaaaa""><div data-controller=""youtube-player"" data-youtube-player-video-id-value=""dQw4w9WgXcQ"">");

            GetNewContent().Should().ContainSingle(c => c.PlatformContentId == "dQw4w9WgXcQ");
        }

        private const string LoadMore = @"<a data-turbo-stream=""true"" href=""/supporters/videos/all/index_load_more?last_id=1&amp;order=desc""></a>";

        private Moq.Language.Flow.ISetup<IFourthwallApiClient, string> GivenSecondPage()
        {
            return Mocker.GetMock<IFourthwallApiClient>()
                         .Setup(c => c.FetchTurboStream(It.IsAny<string>(), Site + "supporters/videos/all/index_load_more?last_id=1&order=desc"));
        }

        [Test]
        public void should_load_older_pages()
        {
            GivenListing("123", Card(1, "1 day ago"), LoadMore);
            GivenSecondPage().Returns(Card(2, "2 months ago") + LoadMore);
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");
            GivenPost(2, "https://youtu.be/aaaaaaaaaaa");

            GetNewContent(DateTime.UtcNow).Select(c => c.PlatformContentId).Should().Equal("dQw4w9WgXcQ", "aaaaaaaaaaa");
        }

        [Test]
        public void should_not_load_older_pages_when_the_first_reaches_far_enough_back()
        {
            GivenListing("123", Card(1, "1 day ago"), Card(2, "5 months ago"), LoadMore);
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent(DateTime.UtcNow).Should().ContainSingle();

            Mocker.GetMock<IFourthwallApiClient>().Verify(c => c.FetchTurboStream(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void should_keep_the_newest_videos_when_older_ones_fail_to_load()
        {
            GivenListing("123", Card(1, "1 day ago"), LoadMore);
            GivenSecondPage().Throws(new InvalidOperationException("415"));
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent().Should().ContainSingle();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_warn_when_some_videos_cannot_be_read()
        {
            GivenListing("123", Card(1, "1 day ago"), Card(2, "2 days ago", "something_new"));
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent().Should().ContainSingle();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_fail_when_not_logged_in()
        {
            GivenListing(string.Empty, Card(1, "7 days ago", "payments/checkout/posts"));

            Assert.Throws<InvalidOperationException>(() => GetNewContent()).Message.Should().Contain("cookies");
        }

        [Test]
        public void should_skip_videos_outside_the_membership()
        {
            GivenListing("123", Card(1, "7 days ago", "payments/checkout/posts"), Card(2, "8 days ago"));
            GivenPost(2, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent().Should().ContainSingle();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_pick_up_posts_missed_by_earlier_syncs()
        {
            GivenListing("123", Card(1, "about 2 months ago"), Card(2, "5 months ago"));
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent(DateTime.UtcNow).Should().ContainSingle();

            Mocker.GetMock<IFourthwallApiClient>()
                  .Verify(c => c.FetchHtml(It.IsAny<string>(), Site + "supporters/video_embeds/2"), Times.Never);
        }

        [TestCase("7 days ago", 1)]
        [TestCase("about 5 hours ago", 2)]
        public void should_only_reload_recent_posts(string age, int expectedLoads)
        {
            GivenListing("123", Card(1, age));
            GivenPost(1, "https://youtu.be/dQw4w9WgXcQ");

            GetNewContent().Should().ContainSingle();
            GetNewContent().Should().ContainSingle(c => c.PlatformContentId == "dQw4w9WgXcQ" && c.AirDateUtc.HasValue);

            Mocker.GetMock<IFourthwallApiClient>()
                  .Verify(c => c.FetchHtml(It.IsAny<string>(), Site + "supporters/video_embeds/1"), Times.Exactly(expectedLoads));
        }

        [Test]
        public void should_warn_when_no_video_is_recognised()
        {
            GivenListing("123");

            GetNewContent().Should().BeEmpty();
            ExceptionVerification.ExpectedWarns(1);
        }

        // ── GetDownloadUrl ────────────────────────────────────────────────────

        [Test]
        public void get_download_url_should_build_youtube_watch_url()
        {
            Subject.GetDownloadUrl("dQw4w9WgXcQ")
                   .Should().Be("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        }
    }
}
