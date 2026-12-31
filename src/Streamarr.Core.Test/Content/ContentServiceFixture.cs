using System.Collections.Generic;
using Moq;
using NUnit.Framework;
using Streamarr.Core.Content;
using Streamarr.Core.Datastore.Events;
using Streamarr.Core.Messaging.Events;
using Streamarr.Core.Test.Framework;
using ContentEntity = Streamarr.Core.Content.Content;

namespace Streamarr.Core.Test.Content
{
    [TestFixture]
    public class ContentServiceFixture : CoreTest<ContentService>
    {
        [Test]
        public void should_publish_one_event_when_adding_many()
        {
            Subject.AddContents(new List<ContentEntity> { new ContentEntity { PlatformContentId = "a" }, new ContentEntity { PlatformContentId = "b" } });

            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent(It.Is<ModelEvent<ContentEntity>>(e => e.Action == ModelAction.Created)), Times.Once);
        }

        [Test]
        public void should_not_publish_event_when_nothing_added()
        {
            Subject.AddContents(new List<ContentEntity>());

            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent(It.IsAny<ModelEvent<ContentEntity>>()), Times.Never);
        }
    }
}
