using NUnit.Framework;
using Streamarr.Core.Download.YtDlp;

namespace Streamarr.Core.Test.Download
{
    [TestFixture]
    public class YtDlpFileClassifierFixture
    {
        [TestCase("Title [abc].mp4", false)]
        [TestCase("Story.part 2 [abc].mp4", false)]
        [TestCase("Demo.f12.x [abc].mp4", false)]
        [TestCase("Title [abc].f299.mp4", true)]
        [TestCase("Title [abc].f140-drc.m4a", true)]
        [TestCase("Title [abc].f140.mp4.part-Frag12.part", true)]
        [TestCase("Title [abc].temp.mp4", true)]
        [TestCase("Title [abc].f140.mp4.ytdl", true)]
        [TestCase("Title [abc].recovering.tmp", true)]
        [TestCase("Title-abc.f137.mp4", true)]
        [TestCase("Title [abc].final.mp4", false)]
        public void should_judge_by_what_follows_the_id(string fileName, bool expected)
        {
            Assert.That(YtDlpFileClassifier.IsIntermediate(fileName), Is.EqualTo(expected));
        }
    }
}
