using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Content;
using Streamarr.Core.Download;
using Streamarr.Core.Lifecycle;
using Streamarr.Core.Messaging.Commands;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Download
{
    [TestFixture]
    public class ResumeInterruptedDownloadsServiceFixture : CoreTest<ResumeInterruptedDownloadsService>
    {
        [SetUp]
        public void SetUp()
        {
            Mocker.GetMock<IContentService>().Setup(s => s.GetAllRecording()).Returns(new List<ContentEntity>());
            Mocker.GetMock<IContentService>().Setup(s => s.GetAllDownloading()).Returns(new List<ContentEntity>());
            Mocker.GetMock<IContentService>().Setup(s => s.GetAllQueued()).Returns(new List<ContentEntity>());
            Mocker.GetMock<IManageCommandQueue>().Setup(s => s.All()).Returns(new List<CommandModel>());
        }

        [Test]
        public void should_release_queued_content_without_a_download()
        {
            var kept = new ContentEntity { Id = 1, Status = ContentStatus.Queued };
            var abandoned = new ContentEntity { Id = 2, Status = ContentStatus.Queued, PreviousStatus = ContentStatus.Unwanted };
            var unknown = new ContentEntity { Id = 3, Status = ContentStatus.Queued };

            Mocker.GetMock<IContentService>().Setup(s => s.GetAllQueued()).Returns(new List<ContentEntity> { kept, abandoned, unknown });
            Mocker.GetMock<IManageCommandQueue>().Setup(s => s.All()).Returns(new List<CommandModel>
            {
                new CommandModel { Status = CommandStatus.Queued, Body = new DownloadContentCommand { ContentId = 1 } }
            });

            Subject.Handle(new ApplicationStartedEvent());

            kept.Status.Should().Be(ContentStatus.Queued);
            abandoned.Status.Should().Be(ContentStatus.Unwanted);
            unknown.Status.Should().Be(ContentStatus.Missing);
        }

        [Test]
        public void should_resume_a_recording_without_waiting_for_downloads()
        {
            Mocker.GetMock<IContentService>()
                  .Setup(s => s.GetAllRecording())
                  .Returns(new List<ContentEntity> { new ContentEntity { Id = 4, ContentType = ContentType.Live, Status = ContentStatus.Recording } });

            Subject.Handle(new ApplicationStartedEvent());

            Mocker.GetMock<IManageCommandQueue>()
                  .Verify(s => s.Push(It.Is<DownloadContentCommand>(c => c.ContentId == 4 && c.IsLive && c.IsResume), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()), Times.Once);
        }
    }
}
