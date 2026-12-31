using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Content;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Content
{
    [TestFixture]
    public class ContentServiceDatastoreFixture : DbTest<ContentService, ContentEntity>
    {
        [SetUp]
        public void SetUp()
        {
            Mocker.SetConstant<IContentRepository>(Mocker.Resolve<ContentRepository>());
        }

        private static ContentEntity Video(string id, int channelId = 1)
        {
            return new ContentEntity { ChannelId = channelId, PlatformContentId = id, Title = id, DateAdded = DateTime.UtcNow };
        }

        [Test]
        public void should_add_a_repeated_video_once()
        {
            var added = Subject.AddContents(new List<ContentEntity> { Video("a"), Video("a"), Video("b"), Video("a", 2) });

            added.Should().HaveCount(3).And.OnlyContain(c => c.Id > 0);
            AllStoredModels.Should().HaveCount(3);
        }

        [Test]
        public void should_only_return_videos_that_were_added()
        {
            Subject.AddContents(new List<ContentEntity> { Video("a") });

            Subject.AddContents(new List<ContentEntity> { Video("a"), Video("b") })
                   .Select(c => c.PlatformContentId).Should().Equal("b");
        }

        [Test]
        public void should_return_the_existing_video_when_adding_it_again()
        {
            var first = Subject.AddContent(Video("a"));

            Subject.AddContent(Video("a")).Id.Should().Be(first.Id);
            AllStoredModels.Should().HaveCount(1);
        }

        [Test]
        public void should_not_add_duplicates_when_syncs_overlap()
        {
            var subject = Subject;

            Parallel.For(0, 8, i =>
            {
                subject.AddContents(Enumerable.Range(1, 20).Select(n => Video($"v{n}")).ToList());
                subject.AddContent(Video("v1"));
            });

            AllStoredModels.Select(c => c.PlatformContentId).Should().HaveCount(20).And.OnlyHaveUniqueItems();
        }
    }
}
