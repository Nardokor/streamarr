using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.MetadataSource.Patreon;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.MetadataSource
{
    [TestFixture]
    public class PatreonFixture : CoreTest<Patreon>
    {
        [SetUp]
        public void SetUp()
        {
            Subject.Definition = new MetadataSourceDefinition
            {
                Settings = new PatreonSettings
                {
                    CookiesFilePath = "/tmp/cookies.txt",
                }
            };
        }

        // ── GetNewContent ─────────────────────────────────────────────────────

        [Test]
        public void should_look_back_beyond_the_last_sync()
        {
            var lastSync = new DateTime(2026, 12, 30, 20, 10, 0, DateTimeKind.Utc);

            Mocker.GetMock<IPatreonApiClient>()
                  .Setup(c => c.GetCampaignPosts(It.IsAny<string>(), "42", lastSync.AddDays(-7)))
                  .Returns(new List<PatreonPostResource>
                  {
                      new PatreonPostResource
                      {
                          Id = "179883790",
                          Attributes = new PatreonPostAttributes { Title = "VOD", PostType = "video_external_file", PublishedAt = "2026-12-29T21:10:27.000+00:00" }
                      }
                  });

            Subject.GetNewContent("https://www.patreon.com/example", "42", lastSync)
                   .Should().ContainSingle(c => c.PlatformContentId == "179883790");
        }

        [TestCase(null, null)]
        [TestCase("https://www.youtube.com/live/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
        [TestCase("https://vimeo.com/123", "1")]
        public void should_only_add_embedded_videos_with_a_visible_link(string url, string expected)
        {
            Mocker.GetMock<IPatreonApiClient>()
                  .Setup(c => c.GetCampaignPosts(It.IsAny<string>(), "42", null))
                  .Returns(new List<PatreonPostResource>
                  {
                      new PatreonPostResource
                      {
                          Id = "1",
                          Attributes = new PatreonPostAttributes { PostType = "livestream_youtube", Embed = url == null ? null : new PatreonEmbed { Url = url } }
                      }
                  });

            Subject.GetNewContent("https://www.patreon.com/example", "42", null)
                   .Select(c => c.PlatformContentId)
                   .Should().Equal(expected == null ? Array.Empty<string>() : new[] { expected });

            ExceptionVerification.IgnoreWarns();
        }

        // ── GetDownloadUrl ────────────────────────────────────────────────────

        [Test]
        public void get_download_url_should_build_patreon_posts_url()
        {
            Subject.GetDownloadUrl("123456789")
                   .Should().Be("https://www.patreon.com/posts/123456789");
        }
    }
}
