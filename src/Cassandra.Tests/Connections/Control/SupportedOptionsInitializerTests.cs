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
using System.IO;
using System.Linq;
using System.Text;
using Cassandra.Connections.Control;
using Cassandra.Responses;
using Cassandra.Serialization;
using NUnit.Framework;

namespace Cassandra.Tests.Connections.Control
{
    [TestFixture]
    public class SupportedOptionsInitializerTests
    {
        private const string UseMetadataIdKey = "SCYLLA_USE_METADATA_ID";

        private static readonly string[] RequiredShardingKeys =
        {
            "SCYLLA_SHARD", "SCYLLA_NR_SHARDS", "SCYLLA_PARTITIONER", "SCYLLA_SHARDING_ALGORITHM",
            "SCYLLA_SHARDING_IGNORE_MSB",
        };

        /// <summary>
        /// Options as ScyllaDB sends them in <c>SUPPORTED</c> (see <c>make_supported</c> in
        /// <c>transport/server.cc</c>), with shard-aware drivers allowed and both shard-aware ports set. Some
        /// keys the driver does not read, such as <c>SCYLLA_FAILURE_REASON_MAP</c>, are left out.
        /// </summary>
        private static Dictionary<string, string[]> ScyllaDbOptions()
        {
            return new Dictionary<string, string[]>
            {
                { "CQL_VERSION", new[] { "3.3.1" } },
                { "COMPRESSION", new[] { "lz4", "snappy" } },
                { "CLIENT_OPTIONS", new[] { string.Empty } },
                { "SCYLLA_HOST_ID", new[] { "9d5bc0c6-2e9b-4b2b-8fd4-0a3c5e8e6f41" } },
                { "SCYLLA_SHARD", new[] { "5" } },
                { "SCYLLA_NR_SHARDS", new[] { "8" } },
                { "SCYLLA_SHARDING_ALGORITHM", new[] { "biased-token-round-robin" } },
                { "SCYLLA_SHARD_AWARE_PORT", new[] { "19042" } },
                { "SCYLLA_SHARD_AWARE_PORT_SSL", new[] { "19142" } },
                { "SCYLLA_SHARDING_IGNORE_MSB", new[] { "12" } },
                { "SCYLLA_PARTITIONER", new[] { "org.apache.cassandra.dht.Murmur3Partitioner" } },
                { "SCYLLA_LWT_ADD_METADATA_MARK", new[] { "LWT_OPTIMIZATION_META_BIT_MASK=2147483648" } },
                { "SCYLLA_RATE_LIMIT_ERROR", new[] { "ERROR_CODE=61440" } },
                { "TABLETS_ROUTING_V1", new[] { string.Empty } },
                { UseMetadataIdKey, new[] { string.Empty } },
            };
        }

        /// <summary>
        /// One response sets everything the connection negotiates afterwards: shard awareness, LWT
        /// detection, tablet routing and result metadata ids.
        /// </summary>
        [Test]
        public void Should_ReadEveryScyllaDbExtension_When_ScyllaDbAdvertisesThem()
        {
            var initializer = SupportedOptionsInitializerTests.Apply(SupportedOptionsInitializerTests.ScyllaDbOptions());

            var sharding = initializer.GetShardingInfo();
            Assert.That(sharding, Is.Not.Null);
            Assert.That(sharding.ScyllaShard, Is.EqualTo(5));
            Assert.That(sharding.ScyllaNrShards, Is.EqualTo(8));
            Assert.That(sharding.ScyllaPartitioner, Is.EqualTo("org.apache.cassandra.dht.Murmur3Partitioner"));
            Assert.That(sharding.ScyllaShardingAlgorithm, Is.EqualTo("biased-token-round-robin"));
            Assert.That(sharding.ScyllaShardingIgnoreMSB, Is.EqualTo(12L));
            Assert.That(sharding.ScyllaShardAwarePort, Is.EqualTo(19042));
            Assert.That(sharding.ScyllaShardAwarePortSSL, Is.EqualTo(19142));
            Assert.That(initializer.GetLwtInfo().GetMask(), Is.EqualTo(int.MinValue));
            Assert.That(initializer.GetTabletInfo().IsEnabled(), Is.True);
            Assert.That(initializer.ShouldUseMetadataId(), Is.True);
        }

        /// <summary>
        /// What Apache Cassandra sends: none of the ScyllaDB options.
        /// </summary>
        [Test]
        public void Should_NegotiateNoScyllaDbExtension_When_NoneIsAdvertised()
        {
            var initializer = SupportedOptionsInitializerTests.Apply(new Dictionary<string, string[]>
            {
                { "CQL_VERSION", new[] { "3.4.5" } },
                { "COMPRESSION", new[] { "snappy", "lz4" } },
                { "PROTOCOL_VERSIONS", new[] { "3/v3", "4/v4", "5/v5" } },
            });

            Assert.That(initializer.GetShardingInfo(), Is.Null);
            Assert.That(initializer.GetLwtInfo(), Is.Null);
            Assert.That(initializer.GetTabletInfo().IsEnabled(), Is.False);
            Assert.That(initializer.ShouldUseMetadataId(), Is.False);
        }

        /// <summary>
        /// ScyllaDB leaves a shard-aware port out when it does not listen on one. The connection is still
        /// shard-aware, it just cannot pick its shard by source port.
        /// </summary>
        [Test]
        public void Should_DefaultTheShardAwarePortsToZero_When_NotAdvertised()
        {
            var options = SupportedOptionsInitializerTests.ScyllaDbOptions();
            options.Remove("SCYLLA_SHARD_AWARE_PORT");
            options.Remove("SCYLLA_SHARD_AWARE_PORT_SSL");

            var sharding = SupportedOptionsInitializerTests.Apply(options).GetShardingInfo();

            Assert.That(sharding, Is.Not.Null);
            Assert.That(sharding.ScyllaShardAwarePort, Is.EqualTo(0));
            Assert.That(sharding.ScyllaShardAwarePortSSL, Is.EqualTo(0));
            Assert.That(sharding.ScyllaNrShards, Is.EqualTo(8));
        }

        /// <summary>
        /// ScyllaDB sends none of these with <c>allow_shard_aware_drivers: false</c>. The driver also treats a
        /// partial set as no sharding information, although <see cref="Cassandra.Connections.ShardingInfo.ShardID"/>
        /// reads only the shard count and the ignored bits; the Rust driver requires only those and the shard.
        /// </summary>
        [Test]
        [TestCaseSource(nameof(RequiredShardingKeys))]
        public void Should_NotBeShardAware_When_ARequiredShardingOptionIsMissing(string key)
        {
            var options = SupportedOptionsInitializerTests.ScyllaDbOptions();
            options.Remove(key);

            Assert.That(SupportedOptionsInitializerTests.Apply(options).GetShardingInfo(), Is.Null);
        }

        [Test]
        [TestCaseSource(nameof(RequiredShardingKeys))]
        public void Should_NotBeShardAware_When_ARequiredShardingOptionHasNoValue(string key)
        {
            var options = SupportedOptionsInitializerTests.ScyllaDbOptions();
            options[key] = new string[0];

            Assert.That(SupportedOptionsInitializerTests.Apply(options).GetShardingInfo(), Is.Null);
        }

        [Test]
        [TestCase("DATASTAX_APOLLO")]
        [TestCase("datastax_apollo", TestName = "the product type in another case")]
        public void Should_MarkTheClusterAsDbaas_When_TheProductTypeIsApollo(string productType)
        {
            var metadata = new Metadata(new Configuration());

            SupportedOptionsInitializerTests.Apply(
                metadata, new Dictionary<string, string[]> { { "PRODUCT_TYPE", new[] { productType } } });

            Assert.That(metadata.IsDbaas, Is.True);
        }

        [Test]
        public void Should_NotMarkTheClusterAsDbaas_When_TheProductTypeIsNotApollo()
        {
            Assert.That(SupportedOptionsInitializerTests.IsDbaas(new Dictionary<string, string[]>()), Is.False);
            Assert.That(
                SupportedOptionsInitializerTests.IsDbaas(
                    new Dictionary<string, string[]> { { "PRODUCT_TYPE", new string[0] } }),
                Is.False,
                "no value");
            Assert.That(
                SupportedOptionsInitializerTests.IsDbaas(
                    new Dictionary<string, string[]> { { "PRODUCT_TYPE", new[] { "SCYLLA_CLOUD" } } }),
                Is.False,
                "another product");
        }

        [Test]
        public void Should_Throw_When_TheResponseIsNull()
        {
            var initializer = new SupportedOptionsInitializer(new Metadata(new Configuration()));

            Assert.That(() => initializer.ApplySupportedFromResponse(null, ProtocolVersion.V4), Throws.Exception);
        }

        [Test]
        public void Should_Throw_When_TheResponseIsNotSupported()
        {
            var initializer = new SupportedOptionsInitializer(new Metadata(new Configuration()));
            var ready = ReadyResponse.Create(SupportedOptionsInitializerTests.Frame(ProtocolVersion.V4, ReadyResponse.OpCode, new byte[0]));

            var ex = Assert.Throws<DriverInternalError>(() => initializer.ApplySupportedFromResponse(ready, ProtocolVersion.V4));
            Assert.That(ex.Message, Does.Contain(typeof(ReadyResponse).FullName));
        }

        [Test]
        public void Should_UseMetadataId_When_AdvertisedOnProtocolV4()
        {
            Assert.That(
                SupportedOptionsInitializerTests.ShouldUse(ProtocolVersion.V4, UseMetadataIdKey), Is.True);
        }

        [Test]
        public void Should_NotUseMetadataId_When_NotAdvertised()
        {
            Assert.That(
                SupportedOptionsInitializerTests.ShouldUse(ProtocolVersion.V4, "TABLETS_ROUTING_V1"), Is.False);
            Assert.That(SupportedOptionsInitializerTests.ShouldUse(ProtocolVersion.V4), Is.False);
        }

        /// <summary>
        /// Opting in changes the wire format, so it may only happen on the one version where the field is
        /// neither undefined nor already mandatory: on v3 EXECUTE has no result metadata id and asking for
        /// it would desynchronise the connection, and on v5 it is mandatory already.
        /// </summary>
        [Test]
        [TestCase(ProtocolVersion.V3)]
        [TestCase(ProtocolVersion.V5)]
        public void Should_NotUseMetadataId_When_ProtocolVersionIsNotV4(ProtocolVersion version)
        {
            Assert.That(
                SupportedOptionsInitializerTests.ShouldUse(version, UseMetadataIdKey), Is.False);
        }

        /// <summary>
        /// Drives the real <c>SUPPORTED</c> parse path, so the version gate is exercised where it lives
        /// rather than through a helper that no longer knows about versions.
        /// </summary>
        private static bool ShouldUse(ProtocolVersion version, params string[] advertisedKeys)
        {
            var initializer = new SupportedOptionsInitializer(new Metadata(new Configuration()));
            initializer.ApplySupportedFromResponse(
                SupportedOptionsInitializerTests.SupportedResponseWith(version, advertisedKeys), version);
            return initializer.ShouldUseMetadataId();
        }

        private static SupportedOptionsInitializer Apply(IDictionary<string, string[]> options)
        {
            return SupportedOptionsInitializerTests.Apply(new Metadata(new Configuration()), options);
        }

        private static SupportedOptionsInitializer Apply(Metadata metadata, IDictionary<string, string[]> options)
        {
            var initializer = new SupportedOptionsInitializer(metadata);
            initializer.ApplySupportedFromResponse(
                SupportedOptionsInitializerTests.SupportedResponseWith(ProtocolVersion.V4, options), ProtocolVersion.V4);
            return initializer;
        }

        private static bool IsDbaas(IDictionary<string, string[]> options)
        {
            var metadata = new Metadata(new Configuration());
            SupportedOptionsInitializerTests.Apply(metadata, options);
            return metadata.IsDbaas;
        }

        private static SupportedResponse SupportedResponseWith(ProtocolVersion version, params string[] keys)
        {
            // Each key with a single empty value, as ScyllaDB advertises a protocol extension.
            return SupportedOptionsInitializerTests.SupportedResponseWith(
                version, keys.ToDictionary(key => key, _ => new[] { string.Empty }));
        }

        private static SupportedResponse SupportedResponseWith(ProtocolVersion version, IDictionary<string, string[]> options)
        {
            // Body of a SUPPORTED response: a [string multimap], a [string list] for each key.
            var body = new List<byte>();
            body.AddRange(BeConverter.GetBytes((ushort)options.Count));
            foreach (var option in options)
            {
                body.AddRange(SupportedOptionsInitializerTests.ProtocolString(option.Key));
                body.AddRange(BeConverter.GetBytes((ushort)option.Value.Length));
                foreach (var value in option.Value)
                {
                    body.AddRange(SupportedOptionsInitializerTests.ProtocolString(value));
                }
            }

            return SupportedResponse.Create(
                SupportedOptionsInitializerTests.Frame(version, SupportedResponse.OpCode, body.ToArray()));
        }

        private static Frame Frame(ProtocolVersion version, byte opCode, byte[] body)
        {
            // <version><flags><stream:2><opcode><length:4>
            var header = FrameHeader.ParseResponseHeader(
                new byte[] { (byte)(0x80 | (int)version), 0, 0, 0, opCode }
                    .Concat(BeConverter.GetBytes(body.Length)).ToArray(),
                0);

            return new Frame(
                header, new MemoryStream(body), new SerializerManager(version).GetCurrentSerializer(), null, false);
        }

        private static IEnumerable<byte> ProtocolString(string value)
        {
            var encoded = Encoding.UTF8.GetBytes(value);
            return BeConverter.GetBytes((ushort)encoded.Length).Concat(encoded);
        }
    }
}
