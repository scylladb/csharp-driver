//
//      Copyright (C) ScyllaDB
//
//   Licensed under the Apache License, Version 2.0 (the "License");
//   you may not use this file except in compliance with the License.
//   You may obtain a copy of the License at
//
//      http://www.apache.org/licenses/LICENSE-2.0
//
//   Unless required by applicable law or agreed to in writing, software
//   distributed under the License is distributed on an "AS IS" BASIS,
//   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//   See the License for the specific language governing permissions and
//   limitations under the License.
//

using System.Collections.Generic;
using Cassandra.Connections;
using NUnit.Framework;

namespace Cassandra.Tests.Connections
{
    [TestFixture]
    public class TabletInfoTests
    {
        private const string Key = "TABLETS_ROUTING_V1";

        /// <summary>
        /// ScyllaDB advertises the extension with a single empty value.
        /// </summary>
        [Test]
        public void Should_BeEnabled_When_AdvertisedWithASingleEmptyValue()
        {
            Assert.That(TabletInfoTests.Parse(string.Empty).IsEnabled(), Is.True);
        }

        [Test]
        public void Should_BeDisabled_When_NotAdvertised()
        {
            var info = TabletInfo.ParseTabletInfo(new Dictionary<string, string[]>());

            Assert.That(info, Is.Not.Null);
            Assert.That(info.IsEnabled(), Is.False);
        }

        /// <summary>
        /// Pins the current check, which is the Java driver's (3.x and 4.x) and stricter than the protocol:
        /// ScyllaDB negotiates extensions by the key alone, as do the Rust, Python and Go drivers. A server
        /// that gave this key a parameter would lose tablet routing here, so relaxing the check is a
        /// deliberate change to this test.
        /// </summary>
        [Test]
        public void Should_BeDisabled_When_TheValueIsNotASingleEmptyString()
        {
            Assert.That(TabletInfo.ParseTabletInfo(new Dictionary<string, string[]> { { Key, null } }).IsEnabled(), Is.False);
            Assert.That(TabletInfoTests.Parse().IsEnabled(), Is.False, "no value");
            Assert.That(TabletInfoTests.Parse(string.Empty, string.Empty).IsEnabled(), Is.False, "two values");
            Assert.That(TabletInfoTests.Parse("1").IsEnabled(), Is.False, "a non-empty value");
        }

        private static TabletInfo Parse(params string[] values)
        {
            return TabletInfo.ParseTabletInfo(new Dictionary<string, string[]> { { Key, values } });
        }
    }
}
