using System.Collections.Generic;
using System.Linq;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Notifications;
using Streamarr.Core.Notifications.Plex;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.Notifications
{
    [TestFixture]
    public class PlexServerFixture : CoreTest<PlexServer>
    {
        private PlexServerSettings _settings;

        [SetUp]
        public void SetUp()
        {
            _settings = new PlexServerSettings { Host = "plex", AuthToken = "token" };
            Subject.Definition = new NotificationDefinition { Settings = _settings };
        }

        private void GivenLibraries(params string[] paths)
        {
            Mocker.GetMock<IPlexServerProxy>()
                  .Setup(p => p.GetSections(_settings))
                  .Returns(paths.Select((p, i) => new PlexSection { Key = (i + 1).ToString(), Title = "Library", Paths = new List<string> { p } }).ToList());
        }

        private void VerifyRefresh(string key, string path, Times times) =>
            Mocker.GetMock<IPlexServerProxy>().Verify(p => p.Refresh(_settings, key, path), times);

        private void VerifyRefreshCount(int count) =>
            Mocker.GetMock<IPlexServerProxy>().Verify(p => p.Refresh(It.IsAny<PlexServerSettings>(), It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(count));

        [TestCase("/downloads")]
        [TestCase("/downloads/")]
        [TestCase("/downloads/Penny Puffball")]
        public void should_only_scan_the_folder_in_the_library_that_has_it(string library)
        {
            GivenLibraries("/movies", library, "/downloads2");

            Subject.OnDownload(new ContentDownloadedMessage { FolderPath = "/downloads/Penny Puffball" });

            VerifyRefresh("2", "/downloads/Penny Puffball", Times.Once());
            VerifyRefreshCount(1);
        }

        [TestCase("/downloads", "/media/streams", "/media/streams", "/media/streams/Penny Puffball")]
        [TestCase("/downloads/", "/media/streams/", "/media/streams", "/media/streams/Penny Puffball")]
        [TestCase("/downloads", @"D:\Streams", @"D:\Streams", @"D:\Streams\Penny Puffball")]
        public void should_translate_the_path_for_plex(string from, string to, string library, string expected)
        {
            _settings.MapFrom = from;
            _settings.MapTo = to;
            GivenLibraries("/movies", library);

            Subject.OnFilesChanged("/downloads/Penny Puffball");

            VerifyRefresh("2", expected, Times.Once());
            VerifyRefreshCount(1);
        }

        [Test]
        public void should_scan_everything_and_warn_when_no_library_has_the_folder()
        {
            GivenLibraries("/movies", "/tv");

            Subject.OnDownload(new ContentDownloadedMessage { FolderPath = "/downloads/Penny Puffball" });

            VerifyRefresh("1", null, Times.Once());
            VerifyRefresh("2", null, Times.Once());
            ExceptionVerification.ExpectedWarns(1);
        }
    }
}
