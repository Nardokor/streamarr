using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Notifications;
using Streamarr.Core.Notifications.Plex;
using Streamarr.Core.Test.Framework;

namespace Streamarr.Core.Test.Notifications
{
    [TestFixture]
    public class NotificationRepositoryFixture : DbTest<NotificationRepository, NotificationDefinition>
    {
        [Test]
        public void should_save_and_load_a_connection()
        {
            Subject.Insert(new NotificationDefinition
            {
                Name = "Plex",
                Implementation = nameof(PlexServer),
                OnDownload = true,
                SupportsOnGrab = true,
                Settings = new PlexServerSettings { Host = "plex", AuthToken = "token", MapFrom = "/downloads", MapTo = "/media" }
            });

            var saved = Subject.All().Single();

            saved.OnDownload.Should().BeTrue();
            saved.Settings.Should().BeOfType<PlexServerSettings>().Which.MapTo.Should().Be("/media");
        }
    }
}
