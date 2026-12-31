using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Moq;
using NUnit.Framework;
using Streamarr.Common.Disk;
using Streamarr.Core.Channels;
using Streamarr.Core.Configuration;
using Streamarr.Core.Content;
using Streamarr.Core.Download;
using Streamarr.Core.Download.YtDlp;
using Streamarr.Core.MetadataSource;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.Download
{
    [TestFixture]
    public class LiveRecordingSupervisorFixture : CoreTest<LiveRecordingSupervisor>
    {
        private const string OutputPath = "/media/test/live.mp4";
        private const string SidecarPath = "/media/test/live.recovering.tmp";

        private TestClock _clock;
        private LiveRecordingRequest _request;

        [SetUp]
        public void SetUp()
        {
            _clock = new TestClock();
            Mocker.SetConstant<ILiveRetryClock>(_clock);

            _request = new LiveRecordingRequest
            {
                ContentId = 100,
                PlatformContentId = "live123",
                Platform = PlatformType.YouTube,
                Url = "https://www.youtube.com/watch?v=live123",
                OutputPath = "/media/test",
            };

            // Config defaults: 15s backoff, 10 consecutive failures, 30 min window.
            Mocker.GetMock<IConfigService>().Setup(c => c.YtDlpLiveRetryBackoffSeconds).Returns(15);
            Mocker.GetMock<IConfigService>().Setup(c => c.YtDlpLiveMaxConsecutiveFailures).Returns(10);
            Mocker.GetMock<IConfigService>().Setup(c => c.YtDlpLiveMaxRetryWindowMinutes).Returns(30);

            // Default source for live-status probes.
            var source = Mocker.GetMock<IMetadataSource>();
            source.Setup(s => s.LivestreamDelegatePlatform).Returns(PlatformType.YouTube);
            Mocker.GetMock<IMetadataSourceFactory>()
                  .Setup(f => f.GetByPlatform(It.IsAny<PlatformType>()))
                  .Returns(source.Object);
        }

        // ── helpers ───────────────────────────────────────────────────────────

        // Scripts a sequence of yt-dlp attempt results; the last entry repeats once exhausted.
        private void ScriptDownloads(params YtDlpDownloadResult[] results)
        {
            var index = 0;
            Mocker.GetMock<IYtDlpClient>()
                  .Setup(c => c.DownloadHeld(
                      It.IsAny<int>(),
                      It.IsAny<string>(),
                      It.IsAny<string>(),
                      It.IsAny<bool>(),
                      It.IsAny<string>(),
                      It.IsAny<Action<YtDlpProgress>>(),
                      It.IsAny<Action>(),
                      It.IsAny<string>(),
                      It.IsAny<string>(),
                      It.IsAny<bool>(),
                      It.IsAny<bool>()))
                  .Returns(
                      (int id,
                       string url,
                       string outputPath,
                       bool isLive,
                       string cookies,
                       Action<YtDlpProgress> onProgress,
                       Action onStarted,
                       string outFile,
                       string metaTitle,
                       bool keepPartials,
                       bool keepFragments) =>
                  {
                      onStarted?.Invoke();
                      var result = results[Math.Min(index, results.Length - 1)];
                      index++;
                      return result;
                  });
        }

        private void SetupProbe(params ContentType[] sequence)
        {
            var index = 0;
            Mocker.GetMock<IMetadataSource>()
                  .Setup(s => s.GetLivestreamStatusUpdates(It.IsAny<IEnumerable<string>>()))
                  .Returns(() =>
                  {
                      var type = sequence[Math.Min(index, sequence.Length - 1)];
                      index++;
                      return new[]
                      {
                          new ContentStatusUpdate { PlatformContentId = _request.PlatformContentId, NewContentType = type }
                      };
                  });
        }

        // A clean, complete capture: yt-dlp merged a final file with no network errors.
        private static YtDlpDownloadResult Merged() =>
            new YtDlpDownloadResult { Success = true, IsMergedOutput = true, FilePath = "/media/test/live.mp4", FileSize = 5000 };

        // yt-dlp exited 0 and merged a file, but its stderr showed a dropped connection — the file
        // is almost certainly truncated.
        private static YtDlpDownloadResult Interrupted() =>
            new YtDlpDownloadResult { Success = true, IsMergedOutput = true, WasInterrupted = true, FilePath = "/media/test/live.mp4", FileSize = 1000 };

        private static YtDlpDownloadResult Failed() =>
            new YtDlpDownloadResult { Success = false, ErrorMessage = "interrupted" };

        private int DownloadCallCount() => Mocker.GetMock<IYtDlpClient>().Invocations
            .Count(i => i.Method.Name == nameof(IYtDlpClient.DownloadHeld));

        // Make the merged output file appear to exist with a given size so Preserve/Reconcile run.
        private void ExistingOutput(long size = 1000)
        {
            Mocker.GetMock<IDiskProvider>().Setup(d => d.FileExists(OutputPath)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(d => d.GetFileSize(OutputPath)).Returns(size);
        }

        // ── tests ─────────────────────────────────────────────────────────────

        [Test]
        public void should_accept_clean_capture_when_stream_has_ended()
        {
            ScriptDownloads(Merged());
            SetupProbe(ContentType.Vod);

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True);
            Assert.That(result.IsMergedOutput, Is.True);
            Assert.That(DownloadCallCount(), Is.EqualTo(1));
        }

        [Test]
        public void should_preserve_and_resume_when_yt_dlp_succeeds_but_stream_is_still_live()
        {
            // The core bug: yt-dlp exits 0 with a merged (truncated) file on an interruption, but
            // the platform says the stream is still live. The supervisor must NOT accept it as
            // complete — it preserves the truncated file (moves it aside, never deletes the data)
            // and relaunches to resume.
            ScriptDownloads(Merged(), Merged());
            SetupProbe(ContentType.Live, ContentType.Vod);
            ExistingOutput();

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True);

            // attempt 1 (interrupted) + attempt 2 (resume) + final merge pass.
            Assert.That(DownloadCallCount(), Is.EqualTo(3), "a still-live 'success' must trigger a resume");
            Mocker.GetMock<IDiskProvider>()
                  .Verify(
                      d => d.MoveFile(OutputPath, SidecarPath, It.IsAny<bool>()),
                      Times.AtLeastOnce,
                      "the truncated capture must be preserved aside, not deleted");
        }

        [Test]
        public void should_accept_single_capture_at_stream_end_without_a_redundant_pass()
        {
            // A single capture that ran to the stream's end is accepted as-is — even if yt-dlp logged
            // transient fragment warnings (e.g. recording started late). The supervisor must NOT run a
            // redundant final merge pass when it never had to resume.
            ScriptDownloads(Interrupted(), Merged());
            SetupProbe(ContentType.Vod);
            ExistingOutput();

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True);
            Assert.That(DownloadCallCount(), Is.EqualTo(1), "no resume happened, so no second yt-dlp pass");
            Mocker.GetMock<IDiskProvider>()
                  .Verify(
                      d => d.MoveFile(OutputPath, SidecarPath, It.IsAny<bool>()),
                      Times.Never,
                      "a single completed capture must not be moved aside");
        }

        [Test]
        public void should_keep_near_complete_capture_when_resume_cannot_recover_the_tail()
        {
            // Stream interrupts near the end (a near-complete merged file), then ends before the
            // resume can reconnect, and the final pass also fails (archive not yet available). The
            // preserved near-complete capture must be restored to the output path, never lost.
            ScriptDownloads(Merged(), Failed());
            SetupProbe(ContentType.Live, ContentType.Vod);
            ExistingOutput(5000);
            Mocker.GetMock<IDiskProvider>().Setup(d => d.FileExists(SidecarPath)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(d => d.GetFileSize(SidecarPath)).Returns(5000);

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True, "the near-complete capture must be kept, not lost");
            Assert.That(result.FilePath, Is.EqualTo(OutputPath));
            Assert.That(result.FileSize, Is.EqualTo(5000));
            Mocker.GetMock<IDiskProvider>()
                  .Verify(
                      d => d.MoveFile(SidecarPath, OutputPath, It.IsAny<bool>()),
                      Times.AtLeastOnce,
                      "the preserved capture must be restored to the output path");
        }

        [Test]
        public void should_relaunch_on_failure_until_clean_merge()
        {
            // Two failed attempts while still live, then a clean merge once the stream ends.
            ScriptDownloads(Failed(), Failed(), Merged());
            SetupProbe(ContentType.Live, ContentType.Live, ContentType.Vod);

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True);
            Assert.That(DownloadCallCount(), Is.EqualTo(3));
            Assert.That(_clock.WaitCount, Is.EqualTo(2), "should back off before each of the 2 relaunches");
        }

        [Test]
        public void should_recapture_when_first_attempt_fails_and_stream_ended()
        {
            // Attempt fails without a merge; probe says the stream is now a VOD → one recapture
            // pass (which succeeds) and no relaunch loop.
            ScriptDownloads(Failed(), Merged());
            SetupProbe(ContentType.Vod);

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.True);

            // 1 failed attempt + 1 recapture attempt.
            Assert.That(DownloadCallCount(), Is.EqualTo(2));
            Assert.That(_clock.WaitCount, Is.EqualTo(0), "ended stream must not back off/relaunch");
        }

        [Test]
        public void should_give_up_after_max_consecutive_failures()
        {
            Mocker.GetMock<IConfigService>().Setup(c => c.YtDlpLiveMaxConsecutiveFailures).Returns(3);
            ScriptDownloads(Failed()); // always fails
            SetupProbe(ContentType.Live); // always still live

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.False);

            // 3 failures allowed, the 4th trips the budget (consecutiveFailures > max).
            Assert.That(DownloadCallCount(), Is.EqualTo(4));
        }

        [Test]
        public void should_stop_relaunching_when_cancelled()
        {
            // First attempt fails; cancel is requested during that attempt via the onStarted hook
            // so the loop sees cancellation before relaunching.
            ScriptDownloads(Failed());
            SetupProbe(ContentType.Live);

            _request.OnStarted = () => Subject.Cancel(_request.ContentId);

            var result = Subject.Supervise(_request);

            Assert.That(result.Success, Is.False);
            Assert.That(DownloadCallCount(), Is.EqualTo(1), "must not relaunch after cancellation");
        }

        [Test]
        public void should_report_supervising_state_during_run_and_clear_after()
        {
            ScriptDownloads(Merged());
            SetupProbe(ContentType.Vod);

            Assert.That(Subject.IsSupervising(_request.ContentId), Is.False);
            Subject.Supervise(_request);
            Assert.That(Subject.IsSupervising(_request.ContentId), Is.False);
        }

        private void GivenFolder(params (string Name, long Size)[] files)
        {
            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(d => d.FolderExists("/media/test")).Returns(true);
            disk.Setup(d => d.GetFiles("/media/test", false)).Returns(files.Select(f => "/media/test/" + f.Name).ToArray());

            foreach (var file in files)
            {
                disk.Setup(d => d.FileExists("/media/test/" + file.Name)).Returns(true);
                disk.Setup(d => d.GetFileSize("/media/test/" + file.Name)).Returns(file.Size);
            }
        }

        private void VerifyDeleted(string name, bool deleted) =>
            Mocker.GetMock<IDiskProvider>().Verify(d => d.DeleteFile("/media/test/" + name), deleted ? Times.Once() : Times.Never());

        [Test]
        public void should_sweep_leftovers_of_a_stream_that_was_renamed_while_live()
        {
            GivenFolder(("live.mp4", 1000), ("live.f299.mp4", 900), ("Old title [live123].f299.mp4", 900), ("Other [abc].f299.mp4", 900));
            ScriptDownloads(Merged());
            SetupProbe(ContentType.Vod);

            Subject.Supervise(_request);

            VerifyDeleted("live.mp4", false);
            VerifyDeleted("live.f299.mp4", true);
            VerifyDeleted("Old title [live123].f299.mp4", true);
            VerifyDeleted("Other [abc].f299.mp4", false);
        }

        [Test]
        public void should_keep_leftovers_that_hold_more_than_the_capture()
        {
            GivenFolder(("live.mp4", 1000), ("live.f299.mp4.part", 9000));
            ScriptDownloads(Merged());
            SetupProbe(ContentType.Vod);

            Subject.Supervise(_request);

            VerifyDeleted("live.f299.mp4.part", false);
            ExceptionVerification.IgnoreWarns();
        }

        [Test]
        public void should_keep_partial_files_when_the_final_pass_fails()
        {
            ScriptDownloads(Failed());
            SetupProbe(ContentType.Vod);

            Subject.Supervise(_request);

            Mocker.GetMock<IYtDlpClient>().Verify(
                c => c.DownloadHeld(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<Action<YtDlpProgress>>(), It.IsAny<Action>(), It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<bool>()),
                Times.Never);
            ExceptionVerification.IgnoreWarns();
        }

        // Controllable clock: Wait advances virtual time and counts calls so backoff is observable
        // without really sleeping.
        private sealed class TestClock : ILiveRetryClock
        {
            private DateTime _now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            public int WaitCount { get; private set; }

            public DateTime UtcNow => _now;

            public void Wait(TimeSpan duration, CancellationToken token)
            {
                WaitCount++;
                _now = _now.Add(duration);
            }
        }
    }
}
