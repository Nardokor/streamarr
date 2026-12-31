using System;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Content;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Content
{
    [TestFixture]
    public class ContentRepositoryFixture : DbTest<ContentRepository, ContentEntity>
    {
        private void GivenContent(string id, ContentType type, DateTime? airDate)
        {
            Db.Insert(new ContentEntity
            {
                PlatformContentId = id,
                Title = id,
                ContentType = type,
                AirDateUtc = airDate,
                DateAdded = DateTime.UtcNow
            });
        }

        [Test]
        public void should_only_return_upcoming_content_inside_the_window()
        {
            var now = DateTime.UtcNow;
            GivenContent("due", ContentType.Upcoming, now.AddMinutes(-5));
            GivenContent("old", ContentType.Upcoming, now.AddDays(-5));
            GivenContent("later", ContentType.Upcoming, now.AddDays(5));
            GivenContent("undated", ContentType.Upcoming, null);
            GivenContent("ended", ContentType.Vod, now.AddMinutes(-5));

            Subject.GetUpcomingBetween(now.AddHours(-6), now.AddMinutes(15))
                   .Select(c => c.PlatformContentId)
                   .Should().Equal("due");
        }
    }
}
