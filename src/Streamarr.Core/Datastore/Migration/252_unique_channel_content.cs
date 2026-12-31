using System.Data;
using System.Linq;
using Dapper;
using FluentMigrator;
using Streamarr.Core.Datastore.Migration.Framework;

namespace Streamarr.Core.Datastore.Migration
{
    // The same video could be added to a channel more than once, after which every sync of that
    // channel failed. Merges existing duplicates and prevents new ones.
    [Migration(252)]
    public class unique_channel_content : StreamarrMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            // Without an ID there is no telling whether two items are the same video, so keep them all.
            Execute.Sql("UPDATE \"Contents\" SET \"PlatformContentId\" = 'local-' || \"Id\" WHERE \"PlatformContentId\" = ''");

            Execute.WithConnection(MergeDuplicates);

            Create.Index("IX_Contents_ChannelId_PlatformContentId")
                  .OnTable("Contents")
                  .OnColumn("ChannelId").Ascending()
                  .OnColumn("PlatformContentId").Ascending()
                  .WithOptions().Unique();
        }

        private void MergeDuplicates(IDbConnection conn, IDbTransaction tran)
        {
            var duplicates = conn.Query<Content252>(
                "SELECT c.\"Id\", c.\"ChannelId\", c.\"PlatformContentId\", f.\"Id\" AS \"FileId\" " +
                "FROM \"Contents\" c " +
                "JOIN (SELECT \"ChannelId\", \"PlatformContentId\" FROM \"Contents\" " +
                "GROUP BY \"ChannelId\", \"PlatformContentId\" HAVING COUNT(*) > 1) d " +
                "ON d.\"ChannelId\" = c.\"ChannelId\" AND d.\"PlatformContentId\" = c.\"PlatformContentId\" " +
                "LEFT JOIN \"ContentFiles\" f ON f.\"Id\" = c.\"ContentFileId\"",
                transaction: tran).ToList();

            foreach (var group in duplicates.GroupBy(c => (c.ChannelId, c.PlatformContentId)))
            {
                // Keep the one that has a file, otherwise the oldest.
                var ordered = group.OrderBy(c => c.FileId.HasValue ? 0 : 1).ThenBy(c => c.Id).ToList();
                var keep = ordered[0].Id;

                foreach (var remove in ordered.Skip(1).Select(c => c.Id))
                {
                    var ids = new { Keep = keep, Remove = remove };

                    conn.Execute("UPDATE \"ContentFiles\" SET \"ContentId\" = @Keep WHERE \"ContentId\" = @Remove", ids, tran);
                    conn.Execute("UPDATE \"DownloadHistory\" SET \"ContentId\" = @Keep WHERE \"ContentId\" = @Remove", ids, tran);
                    conn.Execute("DELETE FROM \"Contents\" WHERE \"Id\" = @Remove", ids, tran);
                }

                _logger.Info("Merged {0} entries for '{1}' in channel {2} into content {3}", ordered.Count, group.Key.PlatformContentId, group.Key.ChannelId, keep);
            }
        }

        private class Content252
        {
            public int Id { get; set; }
            public int ChannelId { get; set; }
            public string PlatformContentId { get; set; }
            public int? FileId { get; set; }
        }
    }
}
