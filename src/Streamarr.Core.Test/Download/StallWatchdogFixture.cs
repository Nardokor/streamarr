using System;
using System.Threading;
using NUnit.Framework;
using Streamarr.Core.Download.YtDlp;

namespace Streamarr.Core.Test.Download
{
    [TestFixture]
    public class StallWatchdogFixture
    {
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

        [Test]
        public void should_fire_once_when_nothing_happens()
        {
            var count = 0;
            using var watchdog = new StallWatchdog(TimeSpan.FromMilliseconds(100), Poll, () => Interlocked.Increment(ref count));

            Assert.That(() => watchdog.Stalled, Is.True.After(5000, 20));
            Thread.Sleep(200);
            Assert.That(count, Is.EqualTo(1));
        }

        [Test]
        public void should_not_fire_while_there_is_activity()
        {
            using var watchdog = new StallWatchdog(TimeSpan.FromSeconds(2), Poll, () => { });

            for (var i = 0; i < 15; i++)
            {
                Thread.Sleep(200);
                watchdog.Touch();
            }

            Assert.That(watchdog.Stalled, Is.False);
        }
    }
}
