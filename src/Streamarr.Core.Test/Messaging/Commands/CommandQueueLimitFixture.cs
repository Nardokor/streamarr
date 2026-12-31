using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Creators.Commands;
using Streamarr.Core.Download;
using Streamarr.Core.Messaging.Commands;

namespace Streamarr.Core.Test.Messaging.Commands
{
    [TestFixture]
    public class CommandQueueLimitFixture
    {
        private CommandQueue _queue;
        private CancellationTokenSource _cts;
        private BlockingCollection<CommandModel> _started;
        private List<Thread> _threads;
        private int _downloadLimit;

        [SetUp]
        public void SetUp()
        {
            _downloadLimit = 2;
            _queue = new CommandQueue { GroupLimit = _ => _downloadLimit, LongRunningLimit = () => 4 };
            _cts = new CancellationTokenSource();
            _started = new BlockingCollection<CommandModel>();
            _threads = new List<Thread>();
        }

        [TearDown]
        public void TearDown()
        {
            _cts.Cancel();
            _threads.ForEach(t => t.Join(2000));
            _cts.Dispose();
        }

        // Workers take commands but never finish them, like a long download.
        private void StartWorkers(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var thread = new Thread(() =>
                {
                    foreach (var command in _queue.GetConsumingEnumerable(_cts.Token))
                    {
                        _started.Add(command);
                        _cts.Token.WaitHandle.WaitOne();
                    }
                });
                thread.IsBackground = true;
                thread.Start();
                _threads.Add(thread);
            }
        }

        private void Queue(Command command, int minutesAgo = 0) =>
            _queue.Add(new CommandModel { Name = command.Name, Body = command, Status = CommandStatus.Queued, QueuedAt = DateTime.UtcNow.AddMinutes(-minutesAgo) });

        private void QueueDownloads(int count, bool live = false) =>
            Enumerable.Range(1, count).ToList().ForEach(i => Queue(new DownloadContentCommand { ContentId = i, IsLive = live }, 60));

        private List<CommandModel> TakeStarted(int expected)
        {
            var result = new List<CommandModel>();

            while (result.Count < expected && _started.TryTake(out var command, 5000))
            {
                result.Add(command);
            }

            // Nothing beyond what was expected.
            _started.TryTake(out _, 200).Should().BeFalse();
            result.Should().HaveCount(expected);

            return result;
        }

        [Test]
        public void should_start_a_sync_and_a_recording_while_many_downloads_wait()
        {
            QueueDownloads(50);
            StartWorkers(6);
            TakeStarted(2);

            Queue(new RefreshCreatorCommand { CreatorId = 1 });
            Queue(new DownloadContentCommand { ContentId = 99, IsLive = true });

            TakeStarted(2).Select(c => c.Name).Should().BeEquivalentTo("RefreshCreator", "DownloadContent");
            _queue.All().Count(c => c.Status == CommandStatus.Queued).Should().Be(48);
        }

        [Test]
        public void should_start_the_next_download_when_one_finishes()
        {
            QueueDownloads(3);
            StartWorkers(4);
            var first = TakeStarted(2)[0];

            first.Status = CommandStatus.Completed;
            _queue.PulseAllConsumers();

            TakeStarted(1);
        }

        [Test]
        public void should_apply_a_changed_limit()
        {
            QueueDownloads(5);
            StartWorkers(6);
            TakeStarted(2);

            _downloadLimit = 3;
            _queue.PulseAllConsumers();

            TakeStarted(1);
        }

        [Test]
        public void should_keep_threads_free_when_there_are_many_recordings()
        {
            QueueDownloads(10, live: true);
            StartWorkers(6);
            TakeStarted(4);

            Queue(new RefreshCreatorCommand { CreatorId = 1 });

            TakeStarted(1).Single().Name.Should().Be("RefreshCreator");
        }
    }
}
