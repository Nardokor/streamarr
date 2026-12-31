using System;
using System.IO;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Streamarr.Common.Disk;
using Streamarr.Common.Processes;
using Streamarr.Core.Configuration;
using Streamarr.Core.Download.YtDlp;
using Streamarr.Core.Test.Framework;
using Streamarr.Test.Common;

namespace Streamarr.Core.Test.Download
{
    // Runs a shell script in place of yt-dlp to cover exit codes and files on disk.
    [TestFixture]
    [Platform("Linux")]
    public class YtDlpProcessFixture : CoreTest<YtDlpClient>
    {
        private string _dir;
        private string _merged;
        private string _video;
        private string _audio;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "streamarr_ytdlp_" + Guid.NewGuid());
            Directory.CreateDirectory(_dir);
            _merged = Path.Combine(_dir, "Stream [vid].mp4");
            _video = Path.Combine(_dir, "Stream [vid].f299.mp4");
            _audio = Path.Combine(_dir, "Stream [vid].f140.mp4");

            Mocker.SetConstant<IProcessProvider>(new ProcessProvider(TestLogger));

            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(d => d.FileExists(It.IsAny<string>())).Returns<string>(File.Exists);
            disk.Setup(d => d.GetFileSize(It.IsAny<string>())).Returns<string>(f => new FileInfo(f).Length);
            disk.Setup(d => d.DeleteFile(It.IsAny<string>())).Callback<string>(File.Delete);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_dir, true);
        }

        private void GivenYtDlp(string body)
        {
            var script = Path.Combine(_dir, "fake-yt-dlp");
            File.WriteAllText(script, "#!/bin/sh\n" + body);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Mocker.GetMock<IConfigService>().SetupGet(c => c.YtDlpBinaryPath).Returns(script);
        }

        private string Streams() =>
            $"echo '[download] Destination: {_video}'; head -c 800 /dev/zero > '{_video}'\n" +
            $"echo '[download] Destination: {_audio}'; head -c 200 /dev/zero > '{_audio}'\n";

        private string Merge(int size) =>
            $"echo '[Merger] Merging formats into \"{_merged}\"'; head -c {size} /dev/zero > '{_merged}'\n";

        private YtDlpDownloadResult Download(bool isLive, bool keepPartials = true)
        {
            var result = Subject.DownloadHeld(1, "https://example.invalid", _dir, isLive, keepPartialsOnFailure: keepPartials);
            ExceptionVerification.IgnoreWarns();
            return result;
        }

        [Test]
        public void should_keep_merged_recording_when_yt_dlp_exits_with_an_error()
        {
            GivenYtDlp(Streams() + Merge(990) + "echo 'ERROR: Private video' >&2; exit 1\n");

            var result = Download(isLive: true);

            result.Success.Should().BeTrue();
            result.IsMergedOutput.Should().BeTrue();
            result.FilePath.Should().Be(_merged);
            result.FileSize.Should().Be(990);
        }

        [Test]
        public void should_not_accept_a_merged_recording_much_smaller_than_its_streams()
        {
            GivenYtDlp(Streams() + Merge(100) + "exit 1\n");

            Download(isLive: true).Success.Should().BeFalse();
        }

        [Test]
        public void should_fail_when_merge_did_not_finish()
        {
            GivenYtDlp(Streams() + $"echo '[Merger] Merging formats into \"{_merged}\"'; exit 1\n");

            Download(isLive: true).Success.Should().BeFalse();
            File.Exists(_video).Should().BeTrue();
        }

        [Test]
        public void should_still_fail_a_regular_download_that_exits_with_an_error()
        {
            GivenYtDlp(Streams() + Merge(990) + "exit 1\n");

            Download(isLive: false, keepPartials: false).Success.Should().BeFalse();
        }
    }
}
