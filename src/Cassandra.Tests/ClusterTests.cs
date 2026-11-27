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
using System.Diagnostics;
using System.Linq;
using System.Net;

using Cassandra.Connections.Control;
using Cassandra.ExecutionProfiles;
using Cassandra.SessionManagement;
using Cassandra.Tests.Connections.TestHelpers;

using Moq;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Cassandra.Tests
{
    [TestFixture]
    public class ClusterUnitTests
    {
        [Test]
        public void DuplicateContactPointsShouldIgnore()
        {
            var listener = new TestTraceListener();
            Trace.Listeners.Add(listener);
            var originalLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Warning;
            try
            {
                const string ip1 = "127.100.100.100";
                const string singleUniqueIp = "127.100.100.101";
                var ip2 = new IPEndPoint(IPAddress.Parse("127.100.100.100"), 9040);
                var ip3 = IPAddress.Parse("127.100.100.100");
                var cluster = Cluster.Builder()
                                     .AddContactPoints(ip1, ip1, ip1)
                                     .AddContactPoints(ip2, ip2, ip2)
                                     // IPAddresses are converted to strings so these 3 will be equal to the previous 3
                                     .AddContactPoints(ip3, ip3, ip3)
                                     .AddContactPoint(singleUniqueIp)
                                     .Build();

                Assert.AreEqual(3, cluster.InternalRef.GetResolvedEndpoints().Count);
                Trace.Flush();
                Assert.AreEqual(5, listener.Queue.Count(msg => msg.Contains("Found duplicate contact point: 127.100.100.100. Ignoring it.")));
                Assert.AreEqual(2, listener.Queue.Count(msg => msg.Contains("Found duplicate contact point: 127.100.100.100:9040. Ignoring it.")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = originalLevel;
            }
        }

        [Test]
        public void ClusterAllHostsReturnsZeroHostsOnDisconnectedCluster()
        {
            const string ip = "127.100.100.100";
            var cluster = Cluster.Builder()
             .AddContactPoint(ip)
             .Build();
            //No ring was discovered
            Assert.AreEqual(0, cluster.AllHosts().Count);
        }

        [Test]
        public void ClusterConnectThrowsNoHostAvailable()
        {
            var cluster = Cluster.Builder()
             .AddContactPoint("127.100.100.100")
             .Build();
            Assert.Throws<NoHostAvailableException>(() => cluster.Connect());
            Assert.Throws<NoHostAvailableException>(() => cluster.Connect("sample_ks"));
        }

        [Test]
        public void ClusterIsDisposableAfterInitError()
        {
            const string ip = "127.100.100.100";
            var cluster = Cluster.Builder()
             .AddContactPoint(ip)
             .Build();
            Assert.Throws<NoHostAvailableException>(() => cluster.Connect());
            Assert.DoesNotThrow(cluster.Dispose);
        }

        [Test]
        public void Should_Not_Leak_Connections_When_Node_Unreacheable_Test()
        {
            var socketOptions = new SocketOptions().SetReadTimeoutMillis(1).SetConnectTimeoutMillis(1);
            var builder = Cluster.Builder()
                                 .AddContactPoint(TestHelper.UnreachableHostAddress)
                                 .WithSocketOptions(socketOptions);
            const int length = 1000;
            using (var cluster = builder.Build())
            {
                decimal initialLength = GC.GetTotalMemory(true);
                for (var i = 0; i < length; i++)
                {
                    var ex = Assert.Throws<NoHostAvailableException>(() => cluster.Connect());
                    Assert.AreEqual(1, ex.Errors.Count);
                }
                GC.Collect();
                Assert.Less(GC.GetTotalMemory(true) / initialLength, 1.3M,
                    "Should not exceed a 20% (1.3) more than was previously allocated");
            }
        }

        [Test]
        public void Connect_Should_Give_The_Hosts_The_Distances_Of_The_Host_Distance_Evaluator()
        {
            // The fake control connection's nodes are in dc1
            var distances = new Dictionary<string, HostDistance?>
            {
                { "127.0.0.1", null },
                { "127.0.0.2", HostDistance.Ignored },
                { "127.0.0.3", HostDistance.Remote }
            };
            var testConfig = new TestConfigurationBuilder
            {
                ControlConnectionFactory = new FakeControlConnectionFactory(),
                ConnectionFactory = new FakeConnectionFactory(),
                Policies = new Cassandra.Policies(
                    new DefaultLoadBalancingPolicy("dc2"),
                    new ConstantReconnectionPolicy(50),
                    new DefaultRetryPolicy(),
                    NoSpeculativeExecutionPolicy.Instance,
                    new AtomicMonotonicTimestampGenerator(),
                    null),
                ExecutionProfiles = new Dictionary<string, IExecutionProfile>
                {
                    {
                        "profile",
                        new ExecutionProfile(null, null, null, new DefaultLoadBalancingPolicy("dc1"), null, null)
                    }
                },
                HostDistanceEvaluator = host => distances[host.Address.Address.ToString()]
            }.Build();
            var initializerMock = Mock.Of<IInitializer>();
            Mock.Get(initializerMock)
                .Setup(i => i.ContactPoints)
                .Returns(distances.Keys.Select(address => new IPEndPoint(IPAddress.Parse(address), 9042)).ToList);
            Mock.Get(initializerMock)
                .Setup(i => i.GetConfiguration())
                .Returns(testConfig);

            using var cluster = Cluster.BuildFrom(initializerMock, new List<string>(), testConfig);
            cluster.Connect();

            // The node the evaluator keeps the distance of is local, whatever the policies' datacenters
            var expected = new Dictionary<string, HostDistance>
            {
                { "127.0.0.1", HostDistance.Local },
                { "127.0.0.2", HostDistance.Ignored },
                { "127.0.0.3", HostDistance.Remote }
            };
            foreach (var h in cluster.AllHosts())
            {
                Assert.AreEqual(expected[h.Address.Address.ToString()], h.GetDistanceUnsafe());
            }
        }


        [Test]
        public void Connect_Should_Give_The_Same_Distances_And_Warm_Up_The_Same_Pools_Whatever_The_Routing_Policies()
        {
            // The connection configuration stays the same: the evaluator keeps full pools in dc1
            var withDefaultPolicy = ClusterUnitTests.ConnectAndGetPools(config => { });
            var withWrappedPolicy = ClusterUnitTests.ConnectAndGetPools(config => config.Policies = new Cassandra.Policies(
                new DelegatingLbp(new DefaultLoadBalancingPolicy("dc1")),
                new ConstantReconnectionPolicy(50),
                new DefaultRetryPolicy(),
                NoSpeculativeExecutionPolicy.Instance,
                new AtomicMonotonicTimestampGenerator(),
                null));
            var withRoutingProfile = ClusterUnitTests.ConnectAndGetPools(
                config => config.ExecutionProfiles = new Dictionary<string, IExecutionProfile>
                {
                    {
                        "routing",
                        new ExecutionProfile(null, null, null, new RandomOrderLbp(), null, null)
                    }
                });

            var expected = new Dictionary<string, HostDistance>
            {
                { "127.0.0.1", HostDistance.Local },
                { "127.0.0.2", HostDistance.Local },
                { "127.0.0.3", HostDistance.Remote }
            };
            foreach (var (distances, pools) in new[] { withDefaultPolicy, withWrappedPolicy, withRoutingProfile })
            {
                CollectionAssert.AreEquivalent(expected, distances);

                // A session warms up the pools of the local nodes when it connects, sized for their distance
                CollectionAssert.AreEquivalent(new[] { "127.0.0.1", "127.0.0.2" }, pools);
            }
        }

        /// <summary>
        /// Connects to a cluster whose nodes are in dc1, but for 127.0.0.3 in dc2, with an evaluator that makes the
        /// nodes of dc2 remote, and returns the distances of the nodes and the addresses of the pools of a session.
        /// </summary>
        private static (Dictionary<string, HostDistance> Distances, List<string> Pools) ConnectAndGetPools(
            Action<TestConfigurationBuilder> configure)
        {
            var addresses = new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3" };
            var builder = new TestConfigurationBuilder
            {
                ControlConnectionFactory = new FakeControlConnectionFactory
                {
                    Datacenters = new Dictionary<string, string> { { "127.0.0.3", "dc2" } }
                },
                ConnectionFactory = new FakeConnectionFactory(),
                HostDistanceEvaluator = host => host.Datacenter == "dc1" ? HostDistance.Local : HostDistance.Remote
            };
            configure(builder);
            var testConfig = builder.Build();
            var initializerMock = Mock.Of<IInitializer>();
            Mock.Get(initializerMock)
                .Setup(i => i.ContactPoints)
                .Returns(addresses.Select(address => new IPEndPoint(IPAddress.Parse(address), 9042)).ToList);
            Mock.Get(initializerMock).Setup(i => i.GetConfiguration()).Returns(testConfig);

            using var cluster = Cluster.BuildFrom(initializerMock, new List<string>(), testConfig);
            var session = (IInternalSession)cluster.Connect();

            var distances = cluster.AllHosts().ToDictionary(h => h.Address.Address.ToString(), h => h.GetDistanceUnsafe());
            var pools = session.GetPools().Select(p => p.Key.Address.ToString()).ToList();
            return (distances, pools);
        }

        /// <summary>
        /// A policy of an application that only routes, through the policy it wraps.
        /// </summary>
        private sealed class DelegatingLbp : ILoadBalancingPolicy
        {
            private readonly ILoadBalancingPolicy _policy;

            public DelegatingLbp(ILoadBalancingPolicy policy)
            {
                _policy = policy;
            }

            public RoutingTarget? Pick(RoutingInfo routing, MetadataSnapshot metadata) => _policy.Pick(routing, metadata);

            public IEnumerable<RoutingTarget> Fallback(RoutingInfo routing, MetadataSnapshot metadata) =>
                _policy.Fallback(routing, metadata);
        }

        [Test]
        public void Should_RemoveSessionFromCluster_When_SessionIsDisposed()
        {
            var testConfig = new TestConfigurationBuilder()
            {
                ControlConnectionFactory = new FakeControlConnectionFactory(),
                ConnectionFactory = new FakeConnectionFactory(),
            }.Build();
            var initializerMock = Mock.Of<IInitializer>();
            Mock.Get(initializerMock)
                .Setup(i => i.ContactPoints)
                .Returns(new List<IPEndPoint>());
            Mock.Get(initializerMock)
                .Setup(i => i.GetConfiguration())
                .Returns(testConfig);

            var cluster = Cluster.BuildFrom(initializerMock, new List<string> { "127.0.0.1" }, testConfig);

            try
            {
                using (cluster.Connect())
                {
                    Assert.AreEqual(1, cluster.InternalRef.GetConnectedSessions().Count());
                }
                Assert.AreEqual(0, cluster.InternalRef.GetConnectedSessions().Count());
            }
            finally
            {
                cluster.Dispose();
            }
            Assert.AreEqual(0, cluster.InternalRef.GetConnectedSessions().Count());
        }

        /// <summary>
        /// A policy that tries every host in a random order.
        /// </summary>
        internal class RandomOrderLbp : ILoadBalancingPolicy
        {
            public RoutingTarget? Pick(RoutingInfo routing, MetadataSnapshot cluster)
            {
                foreach (var target in Fallback(routing, cluster))
                {
                    return target;
                }

                return null;
            }

            public IEnumerable<RoutingTarget> Fallback(RoutingInfo routing, MetadataSnapshot cluster)
            {
                return cluster.Hosts
                    .OrderBy(h => Guid.NewGuid().GetHashCode())
                    .Select(h => new RoutingTarget(h, null));
            }
        }
    }
}
