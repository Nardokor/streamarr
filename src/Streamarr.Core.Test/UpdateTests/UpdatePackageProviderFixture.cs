using System;
using FluentAssertions;
using NUnit.Framework;
using Streamarr.Core.Test.Framework;
using Streamarr.Core.Update;

namespace Streamarr.Core.Test.UpdateTests
{
    [TestFixture]
    public class UpdatePackageProviderFixture : CoreTest<UpdatePackageProvider>
    {
        [Test]
        public void should_never_offer_an_update()
        {
            Subject.GetLatestUpdate("main", new Version(1, 0)).Should().BeNull();
            Subject.GetRecentUpdates("main", new Version(1, 0)).Should().BeEmpty();
        }
    }
}
