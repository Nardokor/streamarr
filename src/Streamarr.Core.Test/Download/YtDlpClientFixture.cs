using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Common.Processes;
using Streamarr.Core.Configuration;
using Streamarr.Core.Download.YtDlp;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.Download
{
    [TestFixture]
    public class YtDlpClientFixture : CoreTest<YtDlpClient>
    {
        [SetUp]
        public void SetUp()
        {
            Mocker.GetMock<IConfigService>()
                  .Setup(c => c.YtDlpBinaryPath)
                  .Returns("yt-dlp");

            Mocker.GetMock<IConfigService>()
                  .Setup(c => c.YtDlpPreferredFormat)
                  .Returns("bestvideo+bestaudio/best");
        }

        private static ProcessOutput OkOutput(params string[] lines)
        {
            var output = new ProcessOutput { ExitCode = 0 };
            output.Lines.AddRange(lines.Select(l => new ProcessOutputLine(ProcessOutputLevel.Standard, l)));
            return output;
        }

        private static ProcessOutput ErrorOutput(int exitCode = 1, string error = "error")
        {
            var output = new ProcessOutput { ExitCode = exitCode };
            output.Lines.Add(new ProcessOutputLine(ProcessOutputLevel.Error, error));
            return output;
        }

        // ── Argument quoting ──────────────────────────────────────────────────

        private string GetDownloadArgs(string metadataTitle)
        {
            string args = null;

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.Start(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StringDictionary>(), It.IsAny<Action<string>>(), It.IsAny<Action<string>>()))
                  .Callback<string, string, StringDictionary, Action<string>, Action<string>>((_, a, _, _, _) => args = a)
                  .Throws(new OperationCanceledException());

            Assert.Throws<OperationCanceledException>(() => Subject.Download(1, "https://stream.mux.com/x", "/tmp", metadataTitle: metadataTitle));

            return args;
        }

        [TestCase("Part 2: 100%", @"""Part 2: 100%""")]
        [TestCase(@"say ""hi""", @"""say \""hi\""""")]
        [TestCase(@"evil \"" --exec ""echo", @"""evil \\\\\"" --exec \""echo""")]
        [TestCase(@"ends with \", @"""ends with \\\\""")]
        public void title_should_stay_a_single_argument(string title, string expected)
        {
            GetDownloadArgs(title).Should().Contain($@"--replace-in-metadata title ""(?s)^.*$"" {expected} --");
        }

        [Test]
        public void probe_should_not_report_a_timeout_as_inaccessible()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(new ProcessOutput { ExitCode = -1, TimedOut = true });

            Subject.ProbeVideoAccessibility("vid").IsRateLimited.Should().BeTrue();

            ExceptionVerification.ExpectedWarns(1);
        }

        // ── Members-only listing ──────────────────────────────────────────────

        private void GivenMembersPlaylist(ProcessOutput output)
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.Is<string>(a => a.Contains("list=UUMOabc\"") && a.Contains("--flat-playlist")), null, It.IsAny<TimeSpan>()))
                  .Returns(output);
        }

        [Test]
        public void should_list_members_only_videos()
        {
            GivenMembersPlaylist(OkOutput("{\"id\":\"m1\",\"title\":\"One\"}", "{\"id\":\"m2\",\"title\":\"Two\"}"));

            Subject.GetMembersOnlyVideos("UCabc").Select(v => v.Id).Should().Equal("m1", "m2");
        }

        [Test]
        public void should_return_nothing_for_a_channel_without_members_videos()
        {
            GivenMembersPlaylist(ErrorOutput(1, "ERROR: [youtube:tab] UUMOabc: YouTube said: The playlist does not exist."));

            Subject.GetMembersOnlyVideos("UCabc").Should().BeEmpty();
        }

        [Test]
        public void should_throw_when_members_listing_fails()
        {
            GivenMembersPlaylist(ErrorOutput(1, "ERROR: timed out"));

            Assert.Throws<InvalidOperationException>(() => Subject.GetMembersOnlyVideos("UCabc"));
        }

        // ── IsAvailable ───────────────────────────────────────────────────────

        [Test]
        public void is_available_should_return_true_when_version_string_returned()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", "--version", null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput("2024.01.01"));

            Subject.IsAvailable().Should().BeTrue();
        }

        [Test]
        public void is_available_should_return_false_when_process_throws()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", "--version", null, It.IsAny<TimeSpan>()))
                  .Throws(new Exception("yt-dlp not found"));

            Subject.IsAvailable().Should().BeFalse();
        }

        [Test]
        public void is_available_should_return_false_when_exit_code_is_nonzero()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", "--version", null, It.IsAny<TimeSpan>()))
                  .Returns(ErrorOutput());

            Subject.IsAvailable().Should().BeFalse();
        }

        // ── GetVersion ────────────────────────────────────────────────────────

        [Test]
        public void get_version_should_return_trimmed_first_line()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", "--version", null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput("  2024.01.01  "));

            Subject.GetVersion().Should().Be("2024.01.01");
        }

        [Test]
        public void get_version_should_throw_when_exit_code_is_nonzero()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", "--version", null, It.IsAny<TimeSpan>()))
                  .Returns(ErrorOutput(1));

            Action act = () => Subject.GetVersion();

            act.Should().Throw<InvalidOperationException>()
               .WithMessage("*yt-dlp*");
        }

        // ── GetChannelInfo ────────────────────────────────────────────────────

        [Test]
        public void get_channel_info_should_deserialize_json_from_stdout()
        {
            var json = "{\"channel\":\"Test Channel\",\"channel_id\":\"UCtest123\",\"channel_url\":\"https://youtube.com/c/test\",\"description\":\"\",\"thumbnail\":\"\",\"uploader\":\"\",\"uploader_id\":\"\",\"uploader_url\":\"\",\"entries\":[]}";

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(json));

            var result = Subject.GetChannelInfo("https://www.youtube.com/@test");

            result.Channel.Should().Be("Test Channel");
            result.ChannelId.Should().Be("UCtest123");
        }

        [Test]
        public void get_channel_info_should_throw_when_exit_code_is_nonzero()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(ErrorOutput(1, "Unable to extract channel info"));

            Action act = () => Subject.GetChannelInfo("https://www.youtube.com/@missing");

            act.Should().Throw<InvalidOperationException>()
               .WithMessage("*channel info*");
        }

        // ── GetVideoInfo ──────────────────────────────────────────────────────

        [Test]
        public void get_video_info_should_deserialize_json_from_stdout()
        {
            var json = "{\"id\":\"abc123\",\"title\":\"Test Video\",\"description\":\"desc\",\"thumbnail\":\"\",\"upload_date\":\"20240101\",\"channel\":\"Test\",\"channel_id\":\"UCtest\",\"channel_url\":\"\",\"uploader_url\":\"\",\"webpage_url\":\"\"}";

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(json));

            var result = Subject.GetVideoInfo("https://www.youtube.com/watch?v=abc123");

            result.Id.Should().Be("abc123");
            result.Title.Should().Be("Test Video");
        }

        [Test]
        public void get_video_info_should_throw_when_exit_code_is_nonzero()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(ErrorOutput(1, "Video unavailable"));

            Action act = () => Subject.GetVideoInfo("https://www.youtube.com/watch?v=gone");

            act.Should().Throw<InvalidOperationException>()
               .WithMessage("*video info*");
        }

        // ── GetChannelVideos ──────────────────────────────────────────────────

        [Test]
        public void get_channel_videos_should_aggregate_results_across_all_three_tabs()
        {
            var video1Json = "{\"id\":\"vid1\",\"title\":\"Video 1\",\"description\":\"\",\"thumbnail\":\"\",\"upload_date\":\"20240101\",\"channel\":\"\",\"channel_id\":\"\",\"channel_url\":\"\",\"uploader_url\":\"\",\"webpage_url\":\"\"}";
            var short1Json = "{\"id\":\"short1\",\"title\":\"Short 1\",\"description\":\"\",\"thumbnail\":\"\",\"upload_date\":\"20240101\",\"channel\":\"\",\"channel_id\":\"\",\"channel_url\":\"\",\"uploader_url\":\"\",\"webpage_url\":\"\"}";
            var stream1Json = "{\"id\":\"stream1\",\"title\":\"Stream 1\",\"description\":\"\",\"thumbnail\":\"\",\"upload_date\":\"20240101\",\"channel\":\"\",\"channel_id\":\"\",\"channel_url\":\"\",\"uploader_url\":\"\",\"webpage_url\":\"\"}";

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.Is<string>(a => a.Contains("/videos")), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(video1Json));

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.Is<string>(a => a.Contains("/shorts")), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(short1Json));

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.Is<string>(a => a.Contains("/streams")), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(stream1Json));

            var result = Subject.GetChannelVideos("https://www.youtube.com/c/test");

            result.Should().HaveCount(3);
            result.Select(v => v.Id).Should().Contain(new[] { "vid1", "short1", "stream1" });
        }

        [Test]
        public void get_channel_videos_should_deduplicate_items_that_appear_in_multiple_tabs()
        {
            var sharedJson = "{\"id\":\"shared1\",\"title\":\"Shared\",\"description\":\"\",\"thumbnail\":\"\",\"upload_date\":\"20240101\",\"channel\":\"\",\"channel_id\":\"\",\"channel_url\":\"\",\"uploader_url\":\"\",\"webpage_url\":\"\"}";

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(OkOutput(sharedJson));

            var result = Subject.GetChannelVideos("https://www.youtube.com/c/test");

            result.Should().HaveCount(1);
            result[0].Id.Should().Be("shared1");
        }

        [Test]
        public void get_channel_videos_should_strip_existing_tab_suffix_before_appending()
        {
            var capturedArgs = new List<string>();

            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Callback<string, string, StringDictionary, TimeSpan>(
                      (_, args, _, _) => capturedArgs.Add(args))
                  .Returns(OkOutput());

            Subject.GetChannelVideos("https://www.youtube.com/c/test/videos");

            capturedArgs.Should().NotContain(a => a.Contains("/videos/videos"),
                "the existing /videos suffix should be stripped before new tabs are appended");
        }

        [Test]
        public void get_channel_videos_should_return_empty_list_when_all_tabs_fail()
        {
            Mocker.GetMock<IProcessProvider>()
                  .Setup(p => p.StartAndCapture("yt-dlp", It.IsAny<string>(), null, It.IsAny<TimeSpan>()))
                  .Returns(ErrorOutput(1, "tab unavailable"));

            var result = Subject.GetChannelVideos("https://www.youtube.com/c/test");

            result.Should().BeEmpty();
        }
    }
}
