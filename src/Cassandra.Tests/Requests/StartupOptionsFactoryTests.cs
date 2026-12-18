//
//      Copyright (C) DataStax Inc.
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

using System;
using System.Collections.Generic;
using System.Reflection;
using Cassandra.Connections;
using Cassandra.Connections.Control;
using Cassandra.Helpers;
using Cassandra.Requests;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Cassandra.Tests.Requests
{
    [TestFixture]
    public class StartupOptionsFactoryTests
    {
        [Test]
        public void Should_ReturnCorrectProtocolStartupOptions_When_OptionsAreSet()
        {
            var sessionId = Guid.NewGuid();
            var factory = new StartupOptionsFactory(Guid.NewGuid(), sessionId, null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var options = factory.CreateStartupOptions(new ProtocolOptions().SetNoCompact(true).SetCompression(CompressionType.Snappy));

            Assert.AreEqual(7, options.Count);
            Assert.AreEqual(sessionId.ToString(), options["SESSION_ID"]);
            Assert.AreEqual("snappy", options["COMPRESSION"]);
            Assert.AreEqual("true", options["NO_COMPACT"]);
            var driverName = options["DRIVER_NAME"];
            Assert.True(driverName.Contains("ScyllaDB") && driverName.Contains("C# Driver"), driverName);
            Assert.AreEqual("3.0.0", options["CQL_VERSION"]);

            var assemblyVersion = AssemblyHelpers.GetAssembly(typeof(Cluster)).GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
            Assert.AreEqual(assemblyVersion, options["DRIVER_VERSION"]);
            var indexOfVersionSuffix = assemblyVersion.IndexOf('-');
            var versionPrefix = indexOfVersionSuffix == -1 ? assemblyVersion : assemblyVersion.Substring(0, indexOfVersionSuffix);
            var version = Version.Parse(versionPrefix);
            Assert.Greater(version, new Version(1, 0));

            //// commented this so it doesn't break when version is bumped, tested this with and without suffix
            //// with suffix
            //Assert.AreEqual("3.8.0", versionPrefix);
            //Assert.AreEqual("3.8.0-alpha2", assemblyVersion);
            ////
            //// without suffix
            // Assert.AreEqual("3.8.0", versionPrefix);
            // Assert.AreEqual("3.8.0", assemblyVersion);
        }

        [Test]
        public void Should_NotReturnOptions_When_OptionsAreNull()
        {
            var clusterId = Guid.NewGuid();
            var factory = new StartupOptionsFactory(clusterId, null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var options = factory.CreateStartupOptions(new ProtocolOptions().SetNoCompact(true).SetCompression(CompressionType.Snappy));

            Assert.AreEqual(7, options.Count);
            Assert.IsFalse(options.ContainsKey("APPLICATION_NAME"));
            Assert.IsFalse(options.ContainsKey("APPLICATION_VERSION"));
        }

        [Test]
        public void Should_ReportTheSameSessionId_When_OptionsAreBuiltForSeveralConnections()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var controlConnectionOptions = factory.CreateStartupOptions(new ProtocolOptions(), null, true);
            var poolOptions = factory.CreateStartupOptions(new ProtocolOptions(), null, false);

            Assert.AreEqual(controlConnectionOptions["SESSION_ID"], poolOptions["SESSION_ID"]);
        }

        [Test]
        public void Should_ReportDistinctSessionIds_When_ThereAreSeveralClusters()
        {
            var clusterId = Guid.NewGuid();
            var firstFactory = new StartupOptionsFactory(clusterId, null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));
            var secondFactory = new StartupOptionsFactory(clusterId, null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var firstOptions = firstFactory.CreateStartupOptions(new ProtocolOptions());
            var secondOptions = secondFactory.CreateStartupOptions(new ProtocolOptions());

            Assert.AreNotEqual(firstOptions["SESSION_ID"], secondOptions["SESSION_ID"]);
        }

        [Test]
        public void Should_ReportDriverConfig_When_OptionsAreForTheControlConnection()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var options = factory.CreateStartupOptions(new ProtocolOptions(), null, true);

            // What the report contains is covered by DriverConfigReporterTests; here it only has to arrive.
            Assert.AreEqual(
                DriverConfigReporter.SchemaVersion, JObject.Parse(options["DRIVER_CONFIG"])["version"].Value<int>());
        }

        [Test]
        public void Should_NotReportDriverConfig_When_OptionsAreNotForTheControlConnection()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            var options = factory.CreateStartupOptions(new ProtocolOptions(), null, false);

            Assert.IsTrue(options.ContainsKey("SESSION_ID"));
            Assert.IsFalse(options.ContainsKey("DRIVER_CONFIG"));
        }

        [Test]
        public void Should_OptIntoUseMetadataId_When_TheExtensionShouldBeUsed()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));
            var supported = Mock.Of<ISupportedOptionsInitializer>(i => i.ShouldUseMetadataId() == true);

            var options = factory.CreateStartupOptions(new ProtocolOptions(), supported, false);

            // The key alone is the opt-in, so the value carries no information and must be empty.
            Assert.AreEqual(string.Empty, options[StartupOptionsFactory.UseMetadataIdOption]);
        }

        [Test]
        public void Should_NotOptIntoUseMetadataId_When_TheExtensionShouldNotBeUsed()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));
            var supported = Mock.Of<ISupportedOptionsInitializer>(i => i.ShouldUseMetadataId() == false);

            Assert.IsFalse(
                factory.CreateStartupOptions(new ProtocolOptions(), supported, false)
                       .ContainsKey(StartupOptionsFactory.UseMetadataIdOption));

            // A connection with no initializer at all must not opt in either.
            Assert.IsFalse(
                factory.CreateStartupOptions(new ProtocolOptions(), null, false)
                       .ContainsKey(StartupOptionsFactory.UseMetadataIdOption));
        }

        /// <summary>
        /// ScyllaDB enables an extension when <c>STARTUP</c> names it and does not read the value (see
        /// <c>process_startup</c> in <c>transport/server.cc</c>), so only the key is asserted.
        /// </summary>
        [Test]
        public void Should_OptIntoLwtMarking_When_TheServerAdvertisedIt()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));
            var lwtInfo = LwtInfo.ParseLwtInfo(new Dictionary<string, string[]>
            {
                { StartupOptionsFactory.LwtOption, new[] { "LWT_OPTIMIZATION_META_BIT_MASK=2147483648" } }
            });
            var supported = Mock.Of<ISupportedOptionsInitializer>(i => i.GetLwtInfo() == lwtInfo);

            Assert.IsTrue(
                factory.CreateStartupOptions(new ProtocolOptions(), supported, false)
                       .ContainsKey(StartupOptionsFactory.LwtOption));
        }

        [Test]
        public void Should_NotOptIntoLwtMarking_When_TheServerDidNotAdvertiseIt()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));
            var supported = Mock.Of<ISupportedOptionsInitializer>(i => i.GetLwtInfo() == null);

            Assert.IsFalse(
                factory.CreateStartupOptions(new ProtocolOptions(), supported, false)
                       .ContainsKey(StartupOptionsFactory.LwtOption));
        }

        [Test]
        public void Should_OptIntoTabletRouting_Only_When_TheServerAdvertisedIt()
        {
            var factory = new StartupOptionsFactory(Guid.NewGuid(), null, null, new DriverConfigReporter(new TestConfigurationBuilder().Build()));

            Assert.IsTrue(
                factory.CreateStartupOptions(new ProtocolOptions(), StartupOptionsFactoryTests.WithTablets(true), false)
                       .ContainsKey(StartupOptionsFactory.TabletsRoutingV1Option));
            Assert.IsFalse(
                factory.CreateStartupOptions(new ProtocolOptions(), StartupOptionsFactoryTests.WithTablets(false), false)
                       .ContainsKey(StartupOptionsFactory.TabletsRoutingV1Option));
            Assert.IsFalse(
                factory.CreateStartupOptions(new ProtocolOptions(), Mock.Of<ISupportedOptionsInitializer>(), false)
                       .ContainsKey(StartupOptionsFactory.TabletsRoutingV1Option),
                "no tablet information at all");
        }

        private static ISupportedOptionsInitializer WithTablets(bool advertised)
        {
            var supported = new Dictionary<string, string[]>();
            if (advertised)
            {
                supported.Add(StartupOptionsFactory.TabletsRoutingV1Option, new[] { string.Empty });
            }

            var tabletInfo = TabletInfo.ParseTabletInfo(supported);
            return Mock.Of<ISupportedOptionsInitializer>(i => i.GetTabletInfo() == tabletInfo);
        }
    }
}