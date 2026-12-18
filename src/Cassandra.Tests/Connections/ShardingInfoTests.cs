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

using System.Globalization;
using System.Text;
using Cassandra.Connections;
using NUnit.Framework;

namespace Cassandra.Tests.Connections
{
    /// <summary>
    /// <see cref="ShardingInfo.ShardID"/> is what shard-aware routing picks a connection by when a request
    /// has a routing key. If it disagrees with the shard that owns the token on the server, those requests
    /// still succeed, through a cross-shard hop; only the ScyllaDB integration lane's tracing test would
    /// notice.
    /// </summary>
    [TestFixture]
    public class ShardingInfoTests
    {
        [Test]
        public void Create_Should_ParseEveryOption()
        {
            var info = ShardingInfo.Create(
                "3", "8", "org.apache.cassandra.dht.Murmur3Partitioner", "biased-token-round-robin", "12", "19042", "19142");

            Assert.That(info.ScyllaShard, Is.EqualTo(3));
            Assert.That(info.ScyllaNrShards, Is.EqualTo(8));
            Assert.That(info.ScyllaPartitioner, Is.EqualTo("org.apache.cassandra.dht.Murmur3Partitioner"));
            Assert.That(info.ScyllaShardingAlgorithm, Is.EqualTo("biased-token-round-robin"));
            Assert.That(info.ScyllaShardingIgnoreMSB, Is.EqualTo(12L));
            Assert.That(info.ScyllaShardAwarePort, Is.EqualTo(19042));
            Assert.That(info.ScyllaShardAwarePortSSL, Is.EqualTo(19142));
        }

        [Test]
        public void ToString_Should_NameEveryOption()
        {
            var info = ShardingInfo.Create("3", "8", "p", "a", "12", "19042", "19142");

            Assert.That(
                info.ToString(),
                Is.EqualTo(
                    "ShardingInfo: ScyllaShard=3, ScyllaNrShards=8, ScyllaPartitioner=p, ScyllaShardingAlgorithm=a, " +
                    "ScyllaShardingIgnoreMSB=12, ScyllaShardAwarePort=19042, ScyllaShardAwarePortSSL=19142"));
        }

        /// <summary>
        /// Expected shards come from the 128-bit form of ScyllaDB's biased-token-round-robin sharder,
        /// <c>((((token + 2^63) &lt;&lt; msb) mod 2^64) * nrShards) &gt;&gt; 64</c>, as the Rust driver writes it,
        /// computed outside the driver. The C# code instead splits the biased token into two 32-bit halves
        /// and multiplies each by the shard count.
        /// </summary>
        [Test]
        // Taken from gocql by the Rust driver's test_shard_of.
        [TestCase(4, 12, -9219783007514621794L, 3)]
        [TestCase(4, 12, 9222582454147032830L, 3)]
        // With 12 bits ignored and 4 shards, each shard owns a run of 2^50 tokens, from the lowest one up.
        [TestCase(4, 12, long.MinValue, 0, TestName = "the lowest token is on shard 0")]
        [TestCase(4, 12, -9222246136947933185L, 0, TestName = "the last token of the first run is on shard 0")]
        [TestCase(4, 12, -9222246136947933184L, 1, TestName = "the next token starts shard 1")]
        [TestCase(4, 12, -9221120237041090560L, 2)]
        [TestCase(4, 12, -9219994337134247936L, 3)]
        [TestCase(4, 12, -9218868437227405312L, 0, TestName = "after the last shard the runs start over at shard 0")]
        [TestCase(4, 12, -9216616637413720064L, 2, TestName = "a token in the second round")]
        [TestCase(4, 12, -1L, 3)]
        [TestCase(4, 12, 0L, 0)]
        [TestCase(4, 12, long.MaxValue, 3, TestName = "the highest token is on the last shard")]
        // With no bits ignored the token range is cut into nrShards contiguous slices.
        [TestCase(7, 0, long.MinValue, 0)]
        [TestCase(7, 0, -4000000000000000000L, 1)]
        [TestCase(7, 0, 0L, 3)]
        [TestCase(7, 0, 4000000000000000000L, 5)]
        [TestCase(7, 0, long.MaxValue, 6)]
        // 2^64 is not a multiple of 3, so a slice can start where only the carry out of the low half's partial
        // product reaches the next shard.
        [TestCase(3, 0, -3074457345618258603L, 0, TestName = "the last token of the first of three slices")]
        [TestCase(3, 0, -3074457345618258602L, 1, TestName = "the carry from the low half starts the second slice")]
        [TestCase(3, 0, 3074457345618258602L, 1)]
        [TestCase(3, 0, 3074457345618258603L, 2, TestName = "the carry from the low half starts the third slice")]
        // Ignoring the MSBs moves a token to another shard.
        [TestCase(12, 12, 1234567890123456789L, 1, TestName = "12 bits ignored")]
        [TestCase(12, 0, 1234567890123456789L, 6, TestName = "no bits ignored")]
        [TestCase(12, 12, -1234567890123456789L, 10)]
        [TestCase(1, 12, long.MaxValue, 0, TestName = "a single shard owns every token")]
        [TestCase(1, 12, long.MinValue, 0)]
        public void ShardID_Should_MatchTheServerSharder(int nrShards, int ignoreMsb, long token, int expected)
        {
            var info = ShardingInfoTests.Sharding(nrShards, ignoreMsb);

            Assert.That(info.ShardID(new M3PToken(token)), Is.EqualTo(expected));
        }

        /// <summary>
        /// From routing key to shard, as <see cref="HostConnectionPool"/> computes it. The expected shards
        /// are the Python driver's (test_parsing_and_calculating_shard_id), so the Murmur3 hash and the
        /// sharder are checked together against another implementation.
        /// </summary>
        [Test]
        [TestCase("a", 4)]
        [TestCase("b", 6)]
        [TestCase("c", 6)]
        [TestCase("e", 4)]
        [TestCase("100000", 2)]
        public void ShardID_Should_MatchThePythonDriver_ForAHashedRoutingKey(string key, int expected)
        {
            var info = ShardingInfoTests.Sharding(12, 12);

            Assert.That(info.ShardID(M3PToken.Factory.Hash(Encoding.ASCII.GetBytes(key))), Is.EqualTo(expected));
        }

        /// <summary>
        /// <see cref="ShardingInfo.ShardID"/> reads the token back from <see cref="M3PToken.ToString"/>, and
        /// both sides use the current culture. Swedish writes a negative number with U+2212, which an
        /// invariant parse rejects; Persian also puts a direction mark in front of it, so it does not parse
        /// back from an ASCII minus either. Moving only the parse to the invariant culture fails both cases,
        /// moving only the formatting fails the Persian one. The signs are set here, so the cases do not
        /// depend on the machine's culture data or on a user's regional settings.
        /// </summary>
        [Test]
        [TestCase("sv-SE", "\u2212")]
        [TestCase("fa-IR", "\u200E\u2212")]
        public void ShardID_Should_ReadANegativeToken_When_TheCultureWritesANonAsciiMinusSign(string culture, string negativeSign)
        {
            var info = ShardingInfoTests.Sharding(4, 12);
            var previous = CultureInfo.CurrentCulture;
            try
            {
                var withSign = new CultureInfo(culture, useUserOverride: false);
                withSign.NumberFormat.NegativeSign = negativeSign;
                CultureInfo.CurrentCulture = withSign;

                Assert.That(info.ShardID(new M3PToken(-9222246136947933184L)), Is.EqualTo(1));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        private static ShardingInfo Sharding(int nrShards, int ignoreMsb)
        {
            return ShardingInfo.Create(
                "0",
                nrShards.ToString(CultureInfo.InvariantCulture),
                "org.apache.cassandra.dht.Murmur3Partitioner",
                "biased-token-round-robin",
                ignoreMsb.ToString(CultureInfo.InvariantCulture),
                "0",
                "0");
        }
    }
}
