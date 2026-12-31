using Dapper;
using Streamarr.Core.Datastore;

namespace Streamarr.Core.Housekeeping.Housekeepers
{
    // Content whose channel was deleted while a sync was still adding to it. Such an item can never
    // be downloaded, and one left as "downloading" is retried on every start. Only removes database
    // rows; files on disk are not touched.
    public class CleanupOrphanedContent : IHousekeepingTask
    {
        private readonly IMainDatabase _database;

        public CleanupOrphanedContent(IMainDatabase database)
        {
            _database = database;
        }

        public void Clean()
        {
            using var mapper = _database.OpenConnection();

            mapper.Execute(@"DELETE FROM ""Contents""
                             WHERE ""ChannelId"" NOT IN (SELECT ""Id"" FROM ""Channels"")");
        }
    }
}
