using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Datastore.Migration;
using Streamarr.Core.Test.Framework;

namespace Streamarr.Core.Test.Datastore.Migration
{
    [TestFixture]
    public class unique_channel_contentFixture : MigrationTest<unique_channel_content>
    {
        private static readonly DateTime Date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private void InsertContent(unique_channel_content c, int id, string platformContentId, int channelId = 1, int fileId = 0)
        {
            c.Insert.IntoTable("Contents").Row(new
            {
                Id = id,
                ChannelId = channelId,
                ContentFileId = fileId,
                PlatformContentId = platformContentId,
                Title = $"Video {id}",
                DateAdded = Date
            });
        }

        private void InsertFile(unique_channel_content c, int id, int contentId)
        {
            c.Insert.IntoTable("ContentFiles").Row(new
            {
                Id = id,
                ContentId = contentId,
                RelativePath = $"{id}.mp4",
                Size = 1L,
                DateAdded = Date
            });
        }

        private void InsertHistory(unique_channel_content c, int contentId)
        {
            c.Insert.IntoTable("DownloadHistory").Row(new
            {
                ContentId = contentId,
                ChannelId = 1,
                CreatorId = 1,
                Title = "Video",
                EventType = 1,
                Date
            });
        }

        private static List<Content252> Contents(IDirectDataMapper db)
        {
            return db.Query<Content252>("SELECT \"Id\", \"ChannelId\", \"ContentFileId\", \"PlatformContentId\" FROM \"Contents\" ORDER BY \"Id\"");
        }

        [Test]
        public void should_keep_the_oldest_when_no_duplicate_has_a_file()
        {
            var db = WithMigrationTestDb(c =>
            {
                InsertContent(c, 1, "clip");
                InsertContent(c, 2, "clip");
                InsertContent(c, 3, "clip");
            });

            Contents(db).Select(c => c.Id).Should().Equal(1);
        }

        [Test]
        public void should_keep_the_one_with_a_file_and_move_what_refers_to_the_others()
        {
            var db = WithMigrationTestDb(c =>
            {
                // Refers to a file that no longer exists, so it doesn't count as having one.
                InsertContent(c, 1, "video", fileId: 99);
                InsertContent(c, 2, "video", fileId: 20);
                InsertContent(c, 3, "video", fileId: 30);
                InsertFile(c, 20, 2);
                InsertFile(c, 30, 3);
                InsertHistory(c, 1);
                InsertHistory(c, 2);
            });

            var content = Contents(db).Single();
            content.Id.Should().Be(2);
            content.ContentFileId.Should().Be(20);

            db.Query<Reference252>("SELECT \"ContentId\" FROM \"ContentFiles\"").Select(f => f.ContentId).Should().Equal(2, 2);
            db.Query<Reference252>("SELECT \"ContentId\" FROM \"DownloadHistory\"").Select(h => h.ContentId).Should().Equal(2, 2);
        }

        [Test]
        public void should_not_touch_content_that_is_not_a_duplicate()
        {
            var db = WithMigrationTestDb(c =>
            {
                InsertContent(c, 1, "video");
                InsertContent(c, 2, "video", channelId: 2);
                InsertContent(c, 3, "VIDEO");
                InsertContent(c, 4, "other");
            });

            Contents(db).Select(c => c.Id).Should().Equal(1, 2, 3, 4);
        }

        [Test]
        public void should_keep_all_content_without_an_id()
        {
            var db = WithMigrationTestDb(c =>
            {
                InsertContent(c, 1, string.Empty);
                InsertContent(c, 2, string.Empty);
            });

            Contents(db).Select(c => c.PlatformContentId).Should().Equal("local-1", "local-2");
        }

        [Test]
        public void should_refuse_new_duplicates()
        {
            var db = WithMigrationTestDb(c => InsertContent(c, 1, "video"));

            Action insert = () => db.Query<Reference252>(
                "INSERT INTO \"Contents\" (\"ChannelId\", \"PlatformContentId\", \"Title\", \"DateAdded\") VALUES (1, 'video', 'Again', '2026-01-01')");

            insert.Should().Throw<Exception>().Which.Message.Should().ContainEquivalentOf("unique");
        }

        private class Content252
        {
            public int Id { get; set; }
            public int ChannelId { get; set; }
            public int ContentFileId { get; set; }
            public string PlatformContentId { get; set; }
        }

        private class Reference252
        {
            public int ContentId { get; set; }
        }
    }
}
