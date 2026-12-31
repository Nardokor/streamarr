using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Channels;
using Streamarr.Core.Content;
using Streamarr.Core.ContentFiles;
using Streamarr.Core.Creators;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Import;
using Streamarr.Core.Messaging.Events;
using Streamarr.Core.Notifications;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Creators
{
    [TestFixture]
    public class RescanCreatorCommandExecutorFixture : CoreTest<RescanCreatorCommandExecutor>
    {
        private string _dir;
        private ContentEntity _content;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "streamarr_rescan_" + Guid.NewGuid());
            Directory.CreateDirectory(_dir);
            _content = new ContentEntity { Id = 5, ChannelId = 2, PlatformContentId = "vF9HLsAco4c", Status = ContentStatus.Unwanted };

            Mocker.GetMock<ICreatorService>().Setup(s => s.GetCreator(1)).Returns(new Creator { Id = 1, Title = "C", Path = _dir });
            Mocker.GetMock<IChannelService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<Channel> { new Channel { Id = 2 } });
            Mocker.GetMock<IContentService>().Setup(s => s.GetByChannelId(2)).Returns(new List<ContentEntity> { _content });
            Mocker.GetMock<IUnmatchedFileService>().Setup(s => s.GetByCreatorId(1)).Returns(new List<UnmatchedFile>());
            Mocker.GetMock<IContentFileService>()
                  .Setup(s => s.AddContentFile(It.IsAny<ContentFile>()))
                  .Returns<ContentFile>(f =>
                  {
                      f.Id = 9;
                      return f;
                  });
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_dir, true);
        }

        private void GivenFiles(params string[] suffixes)
        {
            foreach (var suffix in suffixes)
            {
                File.WriteAllText(Path.Combine(_dir, "Stream [vF9HLsAco4c]" + suffix), "x");
            }
        }

        [Test]
        public void should_link_the_finished_file_and_not_a_leftover_stream()
        {
            GivenFiles(".f140.mp4", ".f399.mp4", ".mp4");

            Subject.Execute(new RescanCreatorCommand { CreatorId = 1 });

            _content.Status.Should().Be(ContentStatus.Downloaded);
            Mocker.GetMock<IContentFileService>()
                  .Verify(s => s.AddContentFile(It.Is<ContentFile>(f => f.RelativePath == "Stream [vF9HLsAco4c].mp4")), Times.Once);
            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent(It.Is<CreatorFilesChangedEvent>(e => e.FolderPath == _dir)), Times.Once);
        }

        [TestCase(ContentStatus.Unwanted, ".f140.mp4")]
        [TestCase(ContentStatus.Recording, ".mp4")]
        public void should_not_link(ContentStatus status, string suffix)
        {
            _content.Status = status;
            GivenFiles(suffix);

            Subject.Execute(new RescanCreatorCommand { CreatorId = 1 });

            _content.Status.Should().Be(status);
            Mocker.GetMock<IContentFileService>().Verify(s => s.AddContentFile(It.IsAny<ContentFile>()), Times.Never);
        }
    }
}
