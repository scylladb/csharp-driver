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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Cassandra.Connections;
using Cassandra.Metrics;
using Cassandra.Metrics.Abstractions;
using Cassandra.Observers.Abstractions;
using Cassandra.Observers.Metrics;
using Cassandra.Requests;
using Cassandra.Serialization;
using Cassandra.SessionManagement;
using Cassandra.Tasks;
using Cassandra.Tests.Connections.TestHelpers;
using Moq;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using StringAssert = NUnit.Framework.StringAssert;

namespace Cassandra.Tests
{
    [TestFixture]
    public class SessionTests
    {
        private const int StartupSuccess = 0;
        private const int StartupSetupFailure = 1;
        private const int StartupFatalSetupFailure = 2;
        private const int StartupSessionShutdown = 3;
        private const int StartupPoolShutdown = 4;

        [Test]
        public async Task StatusInspection_Should_DistinguishMissingInitializingAndDisconnectedPools()
        {
            var connection = new Mock<IConnection>();
            connection.SetupGet(value => value.ShardID).Returns(-1);
            connection.Setup(value => value.Open()).ThrowsAsync(new SocketException((int)SocketError.ConnectionRefused));
            var resolver = new Mock<IEndPointResolver>();
            resolver.Setup(value => value.GetConnectionEndPointsAsync(It.IsAny<Host>(), It.IsAny<bool>()))
                .ReturnsAsync(new IConnectionEndPoint[] { new FakeConnectionEndPoint("127.0.0.1", 9042) });
            var factory = new Mock<IHostConnectionPoolFactory>(MockBehavior.Strict);
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()))
                .Returns((
                    Host host,
                    Configuration configuration,
                    ISerializerManager serializers,
                    IObserverFactory observers,
                    TokenFactory tokens) =>
                    new HostConnectionPool(host, configuration, serializers, observers, tokens));
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                EndPointResolver = resolver.Object,
                ConnectionFactory = new FakeConnectionFactory((IConnectionEndPoint _) => connection.Object)
            }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(new Metadata(config));
            using var timer = config.Timer;
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "status-inspection");
            var present = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var missing = new Host(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), contactPoint: null);
            var internalSession = (IInternalSession)session;
            var pool = internalSession.GetOrCreateConnectionPool(present, HostDistance.Local);
            factory.Verify(
                value => value.Create(
                    present,
                    config,
                    SerializerManager.Default,
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()),
                Times.Once);
            factory.Invocations.Clear();

            var initializing = internalSession.GetExistingPool(present)?.Status;
            Assert.IsNotNull(initializing);
            Assert.AreEqual(NodeConnectivity.Initializing, initializing.Connectivity);
            Assert.IsNull(internalSession.GetExistingPool(missing)?.Status);

            await Assert.ThrowsAsync<SocketException>(() => pool.Warmup().WaitAsync(TimeSpan.FromSeconds(5))).ConfigureAwait(false);

            var disconnected = internalSession.GetExistingPool(present)?.Status;
            Assert.IsNotNull(disconnected);
            Assert.AreEqual(NodeConnectivity.Disconnected, disconnected.Connectivity);
            Assert.IsNull(internalSession.GetExistingPool(missing)?.Status);
            Assert.AreEqual(1, System.Linq.Enumerable.Count(internalSession.GetPools()));
            factory.VerifyNoOtherCalls();
        }

        [NonParallelizable]
        [Test, Combinatorial]
        public async Task Should_LogInitialPoolFailuresConsumedByWarmup(
            [Values(false, true)] bool allHostsFail,
            [Values(false, true)] bool throwFromDiagnostic,
            [Values(false, true)] bool cancelOpen,
            [Values(false, true)] bool verbose)
        {
            var failedAddress = new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042);
            var otherAddress = new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042);
            var attempts = new ConcurrentDictionary<IPEndPoint, int>();
            var connectionFactory = new FakeConnectionFactory(endPoint =>
            {
                var address = endPoint.GetHostIpEndPointWithFallback();
                attempts.AddOrUpdate(address, 1, (_, count) => count + 1);
                var connection = new Mock<IConnection>();
                connection.SetupGet(value => value.EndPoint).Returns(endPoint);
                if (address.Equals(failedAddress) || allHostsFail)
                {
                    Exception failure = cancelOpen
                        ? new OperationCanceledException("initial warmup failure at " + address)
                        : new InvalidOperationException("initial warmup failure at " + address);
                    connection.Setup(value => value.Open()).ThrowsAsync(failure);
                }
                else
                {
                    connection.Setup(value => value.Open()).ReturnsAsync((Responses.Response)null);
                }

                return connection.Object;
            });
            var config = new TestConfigurationBuilder
            {
                ConnectionFactory = connectionFactory,
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(), new ConstantReconnectionPolicy(3600000), new DefaultRetryPolicy())
            }.Build();
            using var metadata = new Metadata(config);
            foreach (var address in new[] { failedAddress, otherAddress })
            {
                AddHost(metadata, address, Guid.NewGuid());
            }

            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new ConsumedWarmupTraceListener(throwFromDiagnostic);
            Diagnostics.CassandraTraceSwitch.Level = verbose ? TraceLevel.Verbose : TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "initial-warmup-test");
                await ((IInternalSession)session).Init().WaitToCompleteAsync(5000).ConfigureAwait(false);

                foreach (var address in new[] { failedAddress, otherAddress })
                {
                    Assert.AreEqual(1, attempts[address], "A retry must not supply the initial diagnostic.");
                    Assert.AreEqual(address.Equals(failedAddress) || allHostsFail ? 1 : 0,
                        listener.Messages.Values.Count(message =>
                            message.Contains("Connection pool for host " + address) &&
                            message.Contains("initial warmup failure at " + address)));
                }

                Assert.IsFalse(listener.Messages.Values.Any(message =>
                    message.Contains("#WARNING:") && message.Contains("Connection pool for host")));
                Assert.AreEqual(allHostsFail, listener.Messages.Values.Any(message =>
                    message.Contains("Connection pools for 2 host(s) failed to be warmed up")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, "none")]
        [TestCase(false, "ordinary")]
        [TestCase(false, "fatal")]
        [TestCase(true, "none")]
        [NonParallelizable]
        public async Task Should_DistinguishHostUpNotificationFailureFromWarmupFailure(bool fatalNotification, string diagnostic)
        {
            Exception notificationFailure = fatalNotification ? new OutOfMemoryException("Fatal Host.Up callback")
                : new InvalidOperationException("Ordinary Host.Up callback");
            Exception diagnosticFailure = diagnostic == "fatal" ? new OutOfMemoryException("Fatal Host.Up warning sink")
                : new InvalidOperationException("Ordinary Host.Up warning sink");
            var config = new TestConfigurationBuilder
            {
                ConnectionFactory = new FakeConnectionFactory(endPoint =>
                {
                    var connection = new Mock<IConnection>();
                    connection.SetupGet(value => value.EndPoint).Returns(endPoint);
                    connection.Setup(value => value.Open()).ReturnsAsync((Responses.Response)null);
                    return connection.Object;
                }),
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            host.SetDown();
            var callbackCalls = 0;
            host.Up += _ =>
            {
                callbackCalls++;
                throw notificationFailure;
            };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(new[] { host });
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(HostDistance.Local);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (diagnostic != "none" && message.Contains("Host-up notification"))
                {
                    throw diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "warmup-host-up-failure");
                var internalSession = (IInternalSession)session;
                var initialization = internalSession.Init();
                if (fatalNotification || diagnostic == "fatal")
                {
                    var observed = await Assert.ThrowsAsync<OutOfMemoryException>(() => initialization.WaitToCompleteAsync(5000));
                    Assert.AreSame(fatalNotification ? notificationFailure : diagnosticFailure, observed);
                }
                else
                {
                    await initialization.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }

                Assert.AreEqual(1, callbackCalls);
                Assert.AreEqual(1, internalSession.GetPools().Single().Value.OpenConnections);
                Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("failed to warm up") || message.Contains("failed to be warmed up")));
                Assert.AreEqual(fatalNotification ? 0 : 1, listener.Messages.Values.Count(message => message.Contains("Host-up notification")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(1)]
        [TestCase(2)]
        [NonParallelizable]
        public async Task Should_StopWarmupDiagnosticsWhenFirstDiagnosticDisposesSession(int hostCount)
        {
            var connectionFactory = new FakeConnectionFactory(endPoint =>
            {
                var connection = new Mock<IConnection>();
                connection.SetupGet(value => value.EndPoint).Returns(endPoint);
                connection.Setup(value => value.Open())
                    .ThrowsAsync(new InvalidOperationException("initial warmup failure"));
                return connection.Object;
            });
            var config = new TestConfigurationBuilder
            {
                ConnectionFactory = connectionFactory,
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(), new ConstantReconnectionPolicy(3600000), new DefaultRetryPolicy())
            }.Build();
            using var metadata = new Metadata(config);
            foreach (var address in new[] { "127.0.0.11", "127.0.0.12" }.Take(hostCount))
            {
                AddHost(metadata, new IPEndPoint(IPAddress.Parse(address), 9042), Guid.NewGuid());
            }

            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "dispose-during-diagnostic");
            var shutdownReturned = false;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (!shutdownReturned && message.Contains("failed to warm up:"))
                {
                    session.Dispose();
                    shutdownReturned = true;
                }
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    ((IInternalSession)session).Init().WaitToCompleteAsync(5000)).ConfigureAwait(false);

                Assert.IsTrue(shutdownReturned);
                Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains("failed to warm up:")));
                Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("failed to be warmed up")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_CloseDefunctConnectionAfterHostRetirement(
            bool clientRoutesEnabled, bool replaceAddressOwner)
        {
            var timedOutOperations = 0;
            var disposed = 0;
            var connection = new Mock<IConnection>();
            connection.SetupGet(value => value.ShardID).Returns(-1);
            connection.SetupGet(value => value.TimedOutOperations).Returns(() => timedOutOperations);
            connection.SetupGet(value => value.IsDisposed).Returns(() => Volatile.Read(ref disposed) != 0);
            connection.SetupGet(value => value.HasPendingOperations).Returns(true);
            connection.Setup(value => value.SetKeyspace(It.IsAny<string>())).ReturnsAsync(true);
            connection.Setup(value => value.Dispose()).Callback(() =>
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    connection.Raise(value => value.Closing += null, connection.Object);
                }
            });
            connection.Setup(value => value.Open()).ReturnsAsync((Cassandra.Responses.Response)null);
            var resolver = new Mock<IEndPointResolver>();
            resolver.Setup(value => value.GetConnectionEndPointsAsync(It.IsAny<Host>(), It.IsAny<bool>()))
                .ReturnsAsync(new IConnectionEndPoint[] { new FakeConnectionEndPoint("127.0.0.1", 9042) });
            var connections = new Mock<IConnectionFactory>();
            connections.Setup(value => value.Create(
                    It.IsAny<ISerializer>(), It.IsAny<IConnectionEndPoint>(), It.IsAny<Configuration>(),
                    It.IsAny<IConnectionObserver>()))
                .Returns((ISerializer _, IConnectionEndPoint endpoint, Configuration __, IConnectionObserver observer) =>
                {
                    connection.SetupGet(value => value.EndPoint).Returns(endpoint);
                    return connection.Object;
                });
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host owner, Configuration configuration, ISerializerManager serializer,
                    IObserverFactory observers, TokenFactory tokens) =>
                {
                    return new HostConnectionPool(owner, configuration, serializer, observers, tokens);
                });
            var runtime = clientRoutesEnabled
                ? new ClientRoutesRuntime(
                    new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false), false)
                : null;
            try
            {
                var config = new TestConfigurationBuilder
                {
                    HostConnectionPoolFactory = factory.Object,
                    ConnectionFactory = connections.Object,
                    EndPointResolver = runtime == null
                        ? resolver.Object
                        : new ClientRoutesEndPointResolver(runtime, new Mock<IDnsResolver>().Object, resolver.Object),
                    SocketOptions = new SocketOptions().SetDefunctReadTimeoutThreshold(2).SetReadTimeoutMillis(60000),
                    PoolingOptions = new PoolingOptions()
                        .SetCoreConnectionsPerHost(HostDistance.Local, 1)
                        .SetMaxConnectionsPerHost(HostDistance.Local, 1),
                    Policies = new Cassandra.Policies(
                        new RoundRobinPolicy(), new ConstantReconnectionPolicy(60000), new DefaultRetryPolicy())
                }.Build();
                using var timer = config.Timer;
                using var connectionLifetime = connection.Object;
                using var metadata = new Metadata(config);
                var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
                if (clientRoutesEnabled)
                {
                    var routes = new Mock<IMetadataQueryProvider>();
                    routes.Setup(value => value.QueryUnpagedAsync(It.IsAny<string>(), It.IsAny<bool>()))
                        .ReturnsAsync(new IRow[]
                        {
                            new TestHelper.DictionaryBasedRow(new Dictionary<string, object>
                            {
                                { "host_id", host.HostId }, { "address", "127.0.0.1" },
                                { "port", 9042 }, { "tls_port", 9142 }, { "connection_id", "connection-a" }
                            })
                        });
                    await runtime.Bind(routes.Object)
                        .FullRefreshBarrierAsync(new[] { host.HostId }, false)
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    runtime.CompleteLifecyclePass();
                }

                var cluster = new Mock<IInternalCluster>();
                cluster.SetupGet(value => value.Metadata).Returns(metadata);
                cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "retired-health-test");
                var internalSession = (IInternalSession)session;
                var acquired = await RequestHandler.GetConnectionFromHostAsync(
                        host, HostDistance.Local, internalSession, new Dictionary<IPEndPoint, Exception>())
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var originalPool = internalSession.GetExistingPool(host);
                Assert.AreSame(connection.Object, acquired);
                CollectionAssert.Contains(originalPool.ConnectionsSnapshot, acquired);

                timedOutOperations = 1;
                internalSession.CheckHealth(host, acquired);
                Assert.IsFalse(acquired.IsDisposed, "A connection below the threshold must remain open.");
                CollectionAssert.Contains(originalPool.ConnectionsSnapshot, acquired);

                metadata.RemoveHost(host);
                cluster.Raise(value => value.HostRetired += null, host);
                Assert.IsNull(internalSession.GetExistingPool(host));
                CollectionAssert.DoesNotContain(originalPool.ConnectionsSnapshot, acquired);
                Assert.IsFalse(acquired.IsDisposed, "A retired pool must drain its pending connection.");
                internalSession.CheckHealth(host, acquired);
                Assert.IsFalse(acquired.IsDisposed, "The draining connection must remain open below the threshold.");

                var replacementPool = new Mock<IHostConnectionPool>();
                if (replaceAddressOwner)
                {
                    var replacement = AddHost(metadata, host.Address, Guid.NewGuid());
                    Assert.AreSame(replacement, metadata.GetHost(host.Address));
                    factory.Setup(value => value.Create(
                            replacement, config, It.IsAny<ISerializerManager>(),
                            It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                        .Returns(replacementPool.Object);
                    Assert.AreSame(replacementPool.Object,
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    Assert.IsFalse(acquired.IsDisposed, "The pending connection must still await its timeout callback.");
                }

                timedOutOperations = 2;
                internalSession.CheckHealth(host, acquired);
                Assert.IsTrue(acquired.IsDisposed, "The retired host connection must be closed at the threshold.");
                CollectionAssert.DoesNotContain(originalPool.ConnectionsSnapshot, acquired);
                replacementPool.Verify(value => value.CheckHealth(It.IsAny<IConnection>()), Times.Never);
                replacementPool.Verify(value => value.Dispose(), Times.Never);
            }
            finally
            {
                runtime?.Shutdown();
            }
        }

        [Test]
        public async Task Should_PropagateSynchronousFatalPoolWarmupException()
        {
            var failure = new OutOfMemoryException("fatal pool warmup failure");
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Throws(failure);
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object
            }.Build();

            using (var session = CreateWarmupSession(config, "fatal-warmup-failure-test"))
            {
                var ex = await Assert.ThrowsAsync<OutOfMemoryException>(async () =>
                    await ((IInternalSession)session).Init().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.AreSame(failure, ex);
            }
        }

        [Test]
        public async Task Should_PropagateSynchronousPoolWarmupException()
        {
            var failure = new InvalidOperationException("synchronous pool warmup failure");
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Throws(failure);
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object
            }.Build();

            using (var session = CreateWarmupSession(config, "synchronous-warmup-failure-test"))
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await ((IInternalSession)session).Init().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.AreSame(failure, ex);
            }
        }

        [Test]
        public async Task Should_PropagatePoolFactoryNotConnectedExceptionDuringWarmup()
        {
            var failure = new SocketException((int)SocketError.NotConnected);
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Throws(failure);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object
            }.Build();

            using (var session = CreateWarmupSession(config, "factory-not-connected-test"))
            {
                var ex = await Assert.ThrowsAsync<SocketException>(async () =>
                    await ((IInternalSession)session).Init().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.AreSame(failure, ex);
            }
        }

        [NonParallelizable]
        [Test, Combinatorial]
        public async Task Should_ReportDistinctInitialWarmupFailureWhenAnotherHostTerminatesInitialization(
            [Values(false, true)] bool setupFailure,
            [Values(false, true)] bool cancelOpen,
            [Values("none", "ordinary", "fatal", "dispose")] string diagnostic)
        {
            var primaryAddress = new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042);
            var failedAddress = new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042);
            Exception primary = setupFailure ? new InvalidOperationException("selected setup cause")
                : new OutOfMemoryException("selected fatal warmup cause");
            Exception diagnosticFailure = diagnostic == "fatal" ? new OutOfMemoryException("fatal diagnostic cause")
                : new InvalidOperationException("ordinary diagnostic cause");
            Exception consumed = cancelOpen ? new OperationCanceledException("distinct co-host open cause")
                : new InvalidOperationException("distinct co-host open cause");
            var attempts = 0;
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration config, ISerializerManager serializers,
                    IObserverFactory observers, TokenFactory tokens) =>
                {
                    if (host.Address.Equals(primaryAddress))
                    {
                        if (setupFailure)
                        {
                            throw primary;
                        }

                        return Mock.Of<IHostConnectionPool>(value => value.Warmup() == Task.FromException(primary));
                    }

                    return new HostConnectionPool(host, config, serializers, observers, tokens);
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                ConnectionFactory = new FakeConnectionFactory(endpoint =>
                {
                    attempts++;
                    var connection = new Mock<IConnection>();
                    connection.SetupGet(value => value.EndPoint).Returns(endpoint);
                    connection.SetupGet(value => value.ShardID).Returns(-1);
                    connection.Setup(value => value.Open()).ThrowsAsync(consumed);
                    return connection.Object;
                }),
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(new RoundRobinPolicy(),
                    new ConstantReconnectionPolicy(3600000), new DefaultRetryPolicy())
            }.Build();
            using var metadata = new Metadata(config);
            var hosts = new[] { AddHost(metadata, primaryAddress, Guid.NewGuid()), AddHost(metadata, failedAddress, Guid.NewGuid()) };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(hosts);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "terminated-warmup-diagnostics");
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (!message.Contains("Connection pool for host " + failedAddress))
                {
                    return;
                }

                if (diagnostic == "dispose")
                {
                    session.Dispose();
                }
                else if (diagnostic != "none")
                {
                    throw diagnosticFailure;
                }
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = await Assert.CatchAsync<Exception>(() =>
                    ((IInternalSession)session).Init().WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(setupFailure && diagnostic == "fatal" ? diagnosticFailure : primary, observed);
                Assert.AreEqual(1, attempts, "A retry must not supply the initial diagnostic.");
                Assert.AreEqual(1, listener.Messages.Values.Count(message =>
                    message.Contains("Connection pool for host " + failedAddress) && message.Contains(consumed.Message)));
                Assert.IsFalse(listener.Messages.Values.Any(message =>
                    message.Contains("failed to warm up:") && message.Contains(primary.Message)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [NonParallelizable]
        [Test, Combinatorial]
        public async Task Should_ReportRemainingCoHostFailureAfterFirstFatalDiagnostic(
            [Values(false, true)] bool setupFails,
            [Values(false, true)] bool laterDiagnosticFails,
            [Values(false, true)] bool disposeOnFirstDiagnostic,
            [Values(false, true)] bool returnedRemainingCause)
        {
            var setup = new InvalidOperationException("selected ordinary setup cause");
            var firstFailure = new InvalidOperationException("first consumed co-host cause");
            var remainingFailure = new InvalidOperationException("remaining consumed co-host cause");
            var firstFatal = new OutOfMemoryException("first fatal co-host diagnostic",
                returnedRemainingCause ? remainingFailure : null);
            var laterFatal = new BadImageFormatException("later fatal co-host diagnostic");
            var firstPool = Mock.Of<IHostConnectionPool>(value => value.Warmup() == Task.FromException(firstFailure));
            var remainingPool = Mock.Of<IHostConnectionPool>(value => value.Warmup() == Task.FromException(remainingFailure));
            var setupPool = Mock.Of<IHostConnectionPool>(value => value.Warmup() == Task.CompletedTask);
            var setupAddress = new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                {
                    if (host.Address.Equals(setupAddress))
                    {
                        if (setupFails)
                        {
                            throw setup;
                        }

                        return setupPool;
                    }

                    return host.Address.Address.Equals(IPAddress.Parse("127.0.0.12")) ? firstPool : remainingPool;
                });
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var metadata = new Metadata(config);
            var hosts = new[]
            {
                AddHost(metadata, setupAddress, Guid.NewGuid()),
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042), Guid.NewGuid()),
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.13"), 9042), Guid.NewGuid())
            };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(hosts);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "remaining-cohost-diagnostics");
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (!message.Contains("failed to warm up:"))
                {
                    return;
                }

                if (message.Contains(firstFailure.Message))
                {
                    if (disposeOnFirstDiagnostic)
                    {
                        session.Dispose();
                    }

                    throw firstFatal;
                }

                if (message.Contains(remainingFailure.Message) && laterDiagnosticFails)
                {
                    throw laterFatal;
                }
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                    ((IInternalSession)session).Init().WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(firstFatal, observed);
                Assert.AreEqual(1, listener.Messages.Values.Count(message =>
                    message.Contains("failed to warm up:") && message.Contains(firstFailure.Message)));
                Assert.AreEqual(disposeOnFirstDiagnostic || returnedRemainingCause ? 0 : 1, listener.Messages.Values.Count(message =>
                    message.Contains("failed to warm up:") && message.Contains(remainingFailure.Message)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [NonParallelizable]
        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_ExcludeReturnedCauseFromOtherHostWarmupDiagnostic(bool fatalWrapper)
        {
            var sharedCause = new InvalidOperationException("returned and shared warmup cause");
            Exception returned = fatalWrapper
                ? new OutOfMemoryException("returned fatal wrapper", sharedCause)
                : sharedCause;
            var firstAddress = new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042);
            var secondAddress = new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042);
            var otherPool = new Mock<IHostConnectionPool>();
            otherPool.Setup(value => value.Warmup()).Returns(Task.FromException(sharedCause));
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager __,
                    IObserverFactory ___, TokenFactory ____) =>
                {
                    if (host.Address.Equals(firstAddress))
                    {
                        throw returned;
                    }

                    return otherPool.Object;
                });
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var metadata = new Metadata(config);
            // Start the other host first: a synchronous fatal setup must still report only unreturned causes.
            var hosts = new[]
            {
                AddHost(metadata, secondAddress, Guid.NewGuid()),
                AddHost(metadata, firstAddress, Guid.NewGuid())
            };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(hosts);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "returned-warmup-cause");
            using var listener = new ConsumedWarmupTraceListener(false);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = await Assert.CatchAsync<Exception>(() =>
                    ((IInternalSession)session).Init().WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(returned, observed);
                Assert.IsFalse(listener.Messages.Values.Any(message =>
                    message.Contains("failed to warm up:") && message.Contains(sharedCause.Message)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [NonParallelizable]
        [Test]
        public async Task Should_ReportPendingCoHostFailureWithoutDelayingSynchronousFatalSetup()
        {
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ordinary = new InvalidOperationException("pending co-host open cause");
            var fatal = new OutOfMemoryException("synchronous fatal setup cause");
            var firstPool = new Mock<IHostConnectionPool>();
            firstPool.Setup(value => value.Warmup()).Returns(pending.Task);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(firstPool.Object).Throws(fatal);
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var metadata = new Metadata(config);
            var hosts = new[]
            {
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042), Guid.NewGuid()),
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042), Guid.NewGuid())
            };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(hosts);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "pending-warmup-diagnostics");
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("Connection pool for host " + hosts[0].Address) && message.Contains(ordinary.Message))
                {
                    reported.TrySetResult();
                }
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var initialization = ((IInternalSession)session).Init();
                Assert.IsTrue(initialization.IsCompleted, "Fatal setup must not await the pending co-host open.");
                Assert.AreSame(fatal, await Assert.ThrowsAsync<OutOfMemoryException>(() => initialization).ConfigureAwait(false));
                pending.SetException(ordinary);
                await reported.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains(ordinary.Message)));
            }
            finally
            {
                try
                {
                    pending.TrySetException(ordinary);
                    await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                    Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                    config.Timer.Dispose();
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_PreserveOrdinarySetupFailure_WhenAnotherHostWarmupCompletes(bool warmupFails)
        {
            var setupFailure = new InvalidOperationException("Original setup failure");
            var warmupFailure = new InvalidOperationException("Other host warmup failure");
            var warmup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var setupPool = new Mock<IHostConnectionPool>();
            setupPool.Setup(value => value.Warmup()).Throws(setupFailure);
            var otherPool = new Mock<IHostConnectionPool>();
            otherPool.Setup(value => value.Warmup()).Returns(warmup.Task);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()))
                .Returns(setupPool.Object)
                .Returns(otherPool.Object);
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var session = CreateWarmupSession(config, "ordinary-setup-priority");
            var internalSession = (IInternalSession)session;
            AddHost(internalSession.InternalCluster.Metadata, new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042));
            try
            {
                var initialization = internalSession.Init();
                otherPool.Verify(value => value.Warmup(), Times.Once);
                Assert.IsFalse(initialization.IsCompleted, "Initialization must observe the other host's started warmup.");
                if (warmupFails)
                {
                    warmup.SetException(warmupFailure);
                }
                else
                {
                    warmup.SetResult(true);
                }

                var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(setupFailure, observed);
            }
            finally
            {
                warmup.TrySetResult(true);
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, true)]
        public async Task Should_PropagateFatalWarmupFailure_WhenAnotherHostFailsNormally(
            bool synchronousSetupFailure, bool delayedFatalFailure, bool ordinaryWarmupBeforeSetup)
        {
            var ordinaryFailure = new InvalidOperationException("connection unavailable");
            var fatalFailure = new OutOfMemoryException("fatal warmup failure");
            var hosts = new[]
            {
                new Host(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042), contactPoint: null),
                new Host(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), contactPoint: null),
                new Host(new IPEndPoint(IPAddress.Parse("127.0.0.3"), 9042), contactPoint: null)
            };
            var pools = new Dictionary<IPEndPoint, IHostConnectionPool>();
            foreach (var host in hosts)
            {
                pools[host.Address] = Mock.Of<IHostConnectionPool>();
            }

            var setupHostIndex = ordinaryWarmupBeforeSetup ? 1 : 0;
            var fatalHostIndex = ordinaryWarmupBeforeSetup ? 2 : 1;
            var completedHostIndex = ordinaryWarmupBeforeSetup ? 0 : 2;
            if (synchronousSetupFailure)
            {
                Mock.Get(pools[hosts[setupHostIndex].Address]).Setup(pool => pool.Warmup()).Throws(ordinaryFailure);
            }
            else
            {
                Mock.Get(pools[hosts[0].Address]).Setup(pool => pool.Warmup())
                    .Returns(Task.FromException(ordinaryFailure));
            }

            var fatalWarmup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock.Get(pools[hosts[fatalHostIndex].Address]).Setup(pool => pool.Warmup())
                .Returns(delayedFatalFailure ? fatalWarmup.Task : Task.FromException(fatalFailure));
            Mock.Get(pools[hosts[completedHostIndex].Address]).Setup(pool => pool.Warmup())
                .Returns(ordinaryWarmupBeforeSetup ? Task.FromException(ordinaryFailure) : Task.CompletedTask);

            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(factory => factory.Create(
                    It.IsAny<Host>(),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager _, IObserverFactory _, TokenFactory _) =>
                    pools[host.Address]);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object
            }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.Setup(value => value.AllHosts()).Returns(hosts);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>()))
                .Returns(HostDistance.Local);
            var metadata = new Metadata(config);
            foreach (var host in hosts)
            {
                AddHost(metadata, host.Address);
            }

            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, null);
            try
            {
                var initialization = ((IInternalSession)session).Init();
                if (delayedFatalFailure)
                {
                    Assert.IsFalse(initialization.IsCompleted);
                    fatalWarmup.SetException(fatalFailure);
                }

                var actual = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                    initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);

                Assert.AreSame(fatalFailure, actual);
                Mock.Get(pools[hosts[fatalHostIndex].Address]).Verify(pool => pool.Warmup(), Times.Once);
            }
            finally
            {
                fatalWarmup.TrySetResult(true);
            }
        }

        [Test]
        public void Should_GenerateNewSessionId_When_SessionIsCreated()
        {
            var sessionNames = new ConcurrentQueue<string>();
            var sessionFactoryMock = Mock.Of<ISessionFactory>();
            Mock.Get(sessionFactoryMock).Setup(s =>
                    s.CreateSessionAsync(It.IsAny<IInternalCluster>(), It.IsAny<string>(), It.IsAny<ISerializerManager>(), It.IsAny<string>()))
                .ReturnsAsync(Mock.Of<IInternalSession>())
                .Callback<IInternalCluster, string, ISerializerManager, string>((c, ks, serializer, name) => { sessionNames.Enqueue(name); });

            var config = new TestConfigurationBuilder
            {
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(),
                    new ConstantReconnectionPolicy(100),
                    new DefaultRetryPolicy()),
                SessionFactory = sessionFactoryMock,
                ControlConnectionFactory = new FakeControlConnectionFactory(),
                ConnectionFactory = new FakeConnectionFactory()
            }.Build();

            var initializer = Mock.Of<IInitializer>();
            Mock.Get(initializer).Setup(i => i.ContactPoints).Returns(new IPEndPoint[0]);
            Mock.Get(initializer).Setup(i => i.GetConfiguration()).Returns(config);
            using (var cluster = Cluster.BuildFrom(initializer, new[] { "127.0.0.1" }, config))
            {
                var target = cluster.Connect();
                Assert.IsTrue(sessionNames.TryDequeue(out var sessionId));
                var newTarget = cluster.Connect();
                Assert.IsTrue(sessionNames.TryDequeue(out var newSessionId));
                Assert.AreEqual(0, sessionNames.Count);
                Assert.AreNotEqual(Guid.Empty, sessionId);
                Assert.AreNotEqual(sessionId, newSessionId);
            }
        }

        [TestCase(null, false)]
        [TestCase("test_keyspace", false)]
        [TestCase("test_keyspace", true)]
        public async Task Should_NotRegisterSessionWhenShutdownInterruptsConnect(string keyspace, bool shutdownDuringKeyspaceBorrow)
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var warmup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var borrow = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestHandler = new Mock<IRequestHandler>();
            requestHandler.Setup(value => value.GetNextConnectionAsync(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(() =>
                {
                    started.TrySetResult(true);
                    return borrow.Task;
                });
            var requestHandlers = new Mock<IRequestHandlerFactory>();
            requestHandlers.Setup(value => value.CreateAsync(It.IsAny<IInternalSession>(), It.IsAny<ISerializer>()))
                .ReturnsAsync(requestHandler.Object);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Returns(() =>
            {
                if (shutdownDuringKeyspaceBorrow)
                {
                    return Task.CompletedTask;
                }
                started.TrySetResult(true);
                return warmup.Task;
            });
            pool.Setup(value => value.Dispose()).Callback(() =>
            {
                warmup.TrySetResult(true);
                borrow.TrySetResult(Mock.Of<IConnection>());
            });
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            Session created = null;
            var sessionFactory = new Mock<ISessionFactory>();
            sessionFactory.Setup(value => value.CreateSessionAsync(
                    It.IsAny<IInternalCluster>(), It.IsAny<string>(), It.IsAny<ISerializerManager>(), It.IsAny<string>()))
                .Returns((IInternalCluster cluster, string selectedKeyspace, ISerializerManager serializer, string name) =>
                {
                    created = new Session(cluster, cluster.Configuration, selectedKeyspace, serializer, name);
                    return Task.FromResult(created.InternalRef);
                });
            var config = new TestConfigurationBuilder
            {
                SessionFactory = sessionFactory.Object,
                RequestHandlerFactory = requestHandlers.Object,
                HostConnectionPoolFactory = poolFactory.Object,
                ControlConnectionFactory = new FakeControlConnectionFactory(),
                ConnectionFactory = new FakeConnectionFactory()
            }.Build();
            var initializer = Mock.Of<IInitializer>();
            Mock.Get(initializer).Setup(value => value.ContactPoints).Returns(new IPEndPoint[0]);
            Mock.Get(initializer).Setup(value => value.GetConfiguration()).Returns(config);
            using var cluster = Cluster.BuildFrom(initializer, new[] { "127.0.0.1" }, config);
            var connection = cluster.ConnectAsync(keyspace);
            try
            {
                await started.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                await created.ShutdownAsync().WaitToCompleteAsync(5000).ConfigureAwait(false);
                Exception failure = null;
                try
                {
                    await connection.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure = error;
                }
                Assert.IsEmpty(cluster.InternalRef.GetConnectedSessions(),
                    "A session shut down during initialization must not be registered as connected.");
                Assert.IsInstanceOf<ObjectDisposedException>(failure);
                Assert.IsTrue(created.IsDisposed);
                requestHandler.Verify(value => value.GetNextConnectionAsync(It.IsAny<Dictionary<IPEndPoint, Exception>>()),
                    Times.Exactly(shutdownDuringKeyspaceBorrow ? 1 : 0));
                pool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                warmup.TrySetResult(true);
                borrow.TrySetResult(Mock.Of<IConnection>());
                created?.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_WarmUpDownHostsWhenAnotherHostMayFail(
            bool clientRoutesEnabled,
            bool failWarmup)
        {
            var healthyAddress = new IPEndPoint(IPAddress.Parse("127.0.0.7"), 9042);
            var downAddress = new IPEndPoint(IPAddress.Parse("127.0.0.8"), 9042);
            var healthyPool = new Mock<IHostConnectionPool>();
            healthyPool.Setup(value => value.Warmup()).Returns(failWarmup
                ? Task.FromException(new SocketException((int)SocketError.ConnectionRefused))
                : Task.CompletedTask);
            var downPool = new Mock<IHostConnectionPool>();
            downPool.Setup(value => value.Warmup()).Returns(Task.CompletedTask);
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns((Host host, Configuration _, ISerializerManager _, IObserverFactory _, TokenFactory _) =>
                           host.Address.Equals(downAddress) ? downPool.Object : healthyPool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var healthyHost = AddHost(metadata, healthyAddress, Guid.NewGuid());
            var downHost = AddHost(metadata, downAddress, Guid.NewGuid());
            downHost.SetDown();

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "down-host-warmup-test"))
            {
                await ((IInternalSession)session).Init().ConfigureAwait(false);

                healthyPool.Verify(value => value.Warmup(), Times.Once);
                poolFactory.Verify(value => value.Create(
                    It.Is<Host>(host => host.Address.Equals(healthyAddress)),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), Times.Once);
                poolFactory.Verify(value => value.Create(
                    It.Is<Host>(host => host.Address.Equals(downAddress)),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), Times.Once());
                downPool.Verify(value => value.Warmup(), Times.Once());
            }
        }

        [TestCase(false, StartupSuccess)]
        [TestCase(true, StartupSuccess)]
        [TestCase(false, StartupSetupFailure)]
        [TestCase(true, StartupSetupFailure)]
        [TestCase(false, StartupFatalSetupFailure)]
        [TestCase(true, StartupFatalSetupFailure)]
        [TestCase(false, StartupSessionShutdown)]
        [TestCase(true, StartupSessionShutdown)]
        [TestCase(false, StartupPoolShutdown)]
        [TestCase(true, StartupPoolShutdown)]
        public async Task Should_BindConnectionMetricsWhenAnotherSessionBringsHostUpDuringRegistration(bool clientRoutesEnabled, int termination)
        {
            using var registrationEntered = new ManualResetEventSlim();
            using var releaseRegistration = new ManualResetEventSlim();
            var available = 0;
            Exception setupFailure = termination == StartupFatalSetupFailure
                ? new OutOfMemoryException("node metrics setup failed")
                : new InvalidOperationException("node metrics setup failed");
            var provider = CreateMetricsProviderForRemovalTests();
            provider.Setup(value => value.Counter(It.IsAny<string>(), It.IsAny<IMetric>()))
                .Returns((string bucket, IMetric metric) =>
                {
                    if (metric is NodeMetric && bucket.Contains("initializing-session.nodes."))
                    {
                        registrationEntered.Set();
                        if (!releaseRegistration.Wait(10000))
                        {
                            throw new TimeoutException("Metric registration was not released");
                        }
                        if (termination == StartupSetupFailure || termination == StartupFatalSetupFailure)
                        {
                            throw setupFailure;
                        }
                    }
                    return Mock.Of<IDriverCounter>();
                });
            var nodeBytesSent = new Mock<IDriverMeter>();
            provider.Setup(value => value.Meter(
                    It.Is<string>(bucket => bucket.Contains("initializing-session.nodes.")),
                    It.Is<IMetric>(metric => metric.Equals(NodeMetric.Meters.BytesSent))))
                .Returns(nodeBytesSent.Object);
            var resolver = new Mock<IEndPointResolver>();
            resolver.Setup(value => value.GetConnectionEndPointsAsync(It.IsAny<Host>(), It.IsAny<bool>()))
                .ReturnsAsync(new IConnectionEndPoint[] { new FakeConnectionEndPoint("127.0.0.1", 9042) });
            var observers = new ConcurrentDictionary<IConnection, IConnectionObserver>();
            var connections = new Mock<IConnectionFactory>();
            connections.Setup(value => value.Create(
                    It.IsAny<ISerializer>(), It.IsAny<IConnectionEndPoint>(), It.IsAny<Configuration>(),
                    It.IsAny<IConnectionObserver>()))
                .Returns((ISerializer _, IConnectionEndPoint endpoint, Configuration __, IConnectionObserver observer) =>
                {
                    var connection = new Mock<IConnection>();
                    connection.SetupGet(value => value.EndPoint).Returns(endpoint);
                    connection.SetupGet(value => value.NodeMetrics).Returns(() => observer.NodeMetrics);
                    connection.Setup(value => value.Open()).Returns(() => Volatile.Read(ref available) == 0
                        ? Task.FromException<Cassandra.Responses.Response>(new SocketException((int)SocketError.ConnectionRefused))
                        : Task.FromResult<Cassandra.Responses.Response>(null));
                    observers.TryAdd(connection.Object, observer);
                    return connection.Object;
                });
            var pools = new ConcurrentQueue<HostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host node, Configuration configuration, ISerializerManager serializer,
                    IObserverFactory factory, TokenFactory tokens) =>
                {
                    var pool = new HostConnectionPool(node, configuration, serializer, factory, tokens);
                    pools.Enqueue(pool);
                    return pool;
                });
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = poolFactory.Object,
                RequestTracker = Mock.Of<IRequestTracker>(),
                ConnectionFactory = connections.Object,
                EndPointResolver = resolver.Object,
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(), new ConstantReconnectionPolicy(60000), new DefaultRetryPolicy()),
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            if (clientRoutesEnabled)
            {
                var routes = new Mock<IMetadataQueryProvider>();
                routes.Setup(value => value.QueryUnpagedAsync(It.IsAny<string>(), It.IsAny<bool>()))
                    .ReturnsAsync(new IRow[] { new TestHelper.DictionaryBasedRow(new Dictionary<string, object>
                    {
                        { "host_id", host.HostId }, { "address", "127.0.0.1" },
                        { "port", 9042 }, { "tls_port", 9142 }, { "connection_id", "connection-a" }
                    }) });
                await config.ClientRoutesRuntime.Bind(routes.Object)
                    .FullRefreshBarrierAsync(new[] { host.HostId }, false).ConfigureAwait(false);
                config.ClientRoutesRuntime.CompleteLifecyclePass();
            }
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var down = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Down += _ => down.TrySetResult(true);
            var up = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Up += _ => up.TrySetResult(true);
            try
            {
                using var first = new Session(cluster.Object, config, null, SerializerManager.Default, "reconnecting-session");
                await ((IInternalSession)first).Init().WaitToCompleteAsync(5000).ConfigureAwait(false);
                await down.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                Assert.IsFalse(host.IsUp);
                var firstPool = ((IInternalSession)first).GetPools().Single().Value;
                using var second = new Session(cluster.Object, config, null, SerializerManager.Default, "initializing-session");
                var initializing = (IInternalSession)second;
                var initialization = Task.Run(() => initializing.Init());
                Task shutdown = null;
                Exception initializationFailure = null;
                try
                {
                    Assert.IsTrue(registrationEntered.Wait(5000));
                    Volatile.Write(ref available, 1);
                    firstPool.ScheduleReconnection(true);
                    await up.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    Assert.IsTrue(host.IsUp, "The other session must produce the Host-Up event.");
                    Assert.AreEqual(1, firstPool.OpenConnections);
                    var secondPool = pools.Last();
                    var pending = secondPool.BorrowConnectionAsync();
                    Assert.IsFalse(pending.IsCompleted, "Connection opening must wait for pool publication.");
                    Assert.AreEqual(0, secondPool.OpenConnections);
                    var createdBeforePublication = observers.Count;
                    if (termination == StartupSessionShutdown || termination == StartupPoolShutdown)
                    {
                        if (termination == StartupSessionShutdown)
                        {
                            shutdown = Task.Run(() => second.ShutdownAsync());
                        }
                        else
                        {
                            secondPool.Dispose();
                            try
                            {
                                await Assert.CatchAsync<OperationCanceledException>(async () =>
                                    await pending.WaitToCompleteAsync(5000).ConfigureAwait(false));
                                Assert.IsFalse(second.IsDisposed,
                                    "Pool disposal must cancel opening before the session shuts down.");
                            }
                            finally
                            {
                                shutdown = Task.Run(() => second.ShutdownAsync());
                            }
                        }
                        await Assert.CatchAsync<OperationCanceledException>(async () =>
                            await pending.WaitToCompleteAsync(5000).ConfigureAwait(false));
                        Assert.IsTrue(SpinWait.SpinUntil(() => second.IsDisposed, 5000));
                        Assert.AreEqual(createdBeforePublication, observers.Count,
                            "Canceled startup must not create a connection before provider release.");
                    }
                    releaseRegistration.Set();
                    try
                    {
                        await initialization.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        initializationFailure = ex;
                    }
                    if (termination == StartupSuccess)
                    {
                        Assert.IsNull(initializationFailure);
                        await pending.WaitToCompleteAsync(5000).ConfigureAwait(false);
                        var connection = await pending.ConfigureAwait(false);
                        Assert.AreSame(secondPool.NodeMetrics, connection.NodeMetrics,
                            "A healthy connection must retain its pool's published registry.");
                        observers[connection].OnBytesSent(7);
                        nodeBytesSent.Verify(value => value.Mark(7), Times.Once);
                    }
                    else
                    {
                        if (termination == StartupSetupFailure || termination == StartupFatalSetupFailure)
                        {
                            Assert.AreSame(setupFailure, initializationFailure);
                            await Assert.CatchAsync<OperationCanceledException>(async () =>
                                await pending.WaitToCompleteAsync(5000).ConfigureAwait(false));
                        }
                        else
                        {
                            Assert.IsInstanceOf<ObjectDisposedException>(initializationFailure,
                                "Shutdown must fail initialization after releasing pending pool startup.");
                        }
                        Assert.AreEqual(0, secondPool.OpenConnections);
                        Assert.AreEqual(0, initializing.GetPools().Count());
                        Assert.AreEqual(createdBeforePublication, observers.Count);
                    }
                }
                finally
                {
                    releaseRegistration.Set();
                    try
                    {
                        await initialization.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ReferenceEquals(ex, setupFailure) || ex is ObjectDisposedException)
                    {
                        // The assertions above verify the original setup or shutdown failure.
                    }
                    if (shutdown != null)
                    {
                        await shutdown.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [Test]
        public async Task Should_ReconnectDownHostAfterReplacingItsLastSession()
        {
            var available = 0;
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration config, ISerializerManager serializer,
                    IObserverFactory observer, TokenFactory tokens) =>
                {
                    // Keep the real pool's failure handling, timer, and Host-Up producer.
                    var pool = new Mock<HostConnectionPool>(host, config, serializer, observer, tokens);
                    pool.Setup(value => value.DoCreateAndOpen(It.IsAny<bool>(), -1, 0, 0))
                        .Returns(() => Volatile.Read(ref available) == 0
                            ? Task.FromException<IConnection>(new SocketException((int)SocketError.ConnectionRefused))
                            : Task.FromResult(Mock.Of<IConnection>()));
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                PoolingOptions = new PoolingOptions().SetCoreConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(), new ConstantReconnectionPolicy(100), new DefaultRetryPolicy()),
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var down = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var up = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Down += _ => down.TrySetResult(true);
            host.Up += _ => up.TrySetResult(true);
            try
            {
                using (var original = new Session(cluster.Object, config, null, SerializerManager.Default, "original"))
                {
                    await ((IInternalSession)original).Init().WaitToCompleteAsync(5000).ConfigureAwait(false);
                    await down.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
                Assert.IsFalse(host.IsUp);

                using var replacement = new Session(cluster.Object, config, null, SerializerManager.Default, "replacement");
                var session = (IInternalSession)replacement;
                await session.Init().WaitToCompleteAsync(5000).ConfigureAwait(false);
                Assert.AreEqual(1, session.GetPools().Count(), "The replacement must own a recovery pool.");
                Assert.Throws<HostConnectionPoolNotEligibleException>(
                    () => session.GetOrCreateConnectionPool(host, HostDistance.Local));

                Volatile.Write(ref available, 1);
                await up.Task.WaitToCompleteAsync(5000).ConfigureAwait(false);
                var recoveredPool = session.GetOrCreateConnectionPool(host, HostDistance.Local);
                Assert.IsTrue(host.IsUp);
                Assert.AreEqual(1, recoveredPool.ConnectionsSnapshot.Length);
                Assert.IsNotNull(await recoveredPool.BorrowConnectionAsync().ConfigureAwait(false));
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_PropagateMetricsExceptionDuringWarmup(bool cleanupThrows, bool fatalCleanup)
        {
            var failure = new InvalidOperationException("node metrics initialization failed");
            Exception cleanupFailure = fatalCleanup
                ? new BadImageFormatException("fatal pool cleanup failed")
                : new InvalidOperationException("pool cleanup failed");
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            metricsProvider.Setup(value => value.Gauge(
                               It.IsAny<string>(),
                               It.IsAny<IMetric>(),
                               It.IsAny<Func<double?>>()))
                           .Returns((string _, IMetric metric, Func<double?> __) =>
                           {
                               if (metric is NodeMetric)
                               {
                                   throw failure;
                               }
                               return Mock.Of<IDriverGauge>();
                           });
            var pool = new Mock<IHostConnectionPool>();
            if (cleanupThrows)
            {
                pool.Setup(value => value.Dispose()).Throws(cleanupFailure);
            }
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object
            }.Build();

            using (var session = CreateWarmupSession(config, "metrics-failure-test"))
            {
                var expectedFailure = cleanupThrows && fatalCleanup ? cleanupFailure : failure;
                var ex = await Assert.ThrowsAsync(expectedFailure.GetType(), async () =>
                    await ((IInternalSession)session).Init().ConfigureAwait(false));

                Assert.AreSame(expectedFailure, ex);
                pool.Verify(value => value.Warmup(), Times.Never);
                pool.Verify(value => value.Dispose(), Times.Once);
                Assert.IsEmpty(((IInternalSession)session).GetPools());
                Assert.IsEmpty(session.GetMetrics().NodeMetrics);
            }
        }

        [TestCase(false, false, false, false, false)]
        [TestCase(false, false, true, false, false)]
        [TestCase(false, true, false, false, false)]
        [TestCase(false, true, true, false, false)]
        [TestCase(true, false, false, false, false)]
        [TestCase(true, false, true, false, false)]
        [TestCase(true, true, false, false, false)]
        [TestCase(true, true, true, false, false)]
        [TestCase(false, true, false, true, false)]
        [TestCase(false, true, true, true, false)]
        [TestCase(true, true, false, true, false)]
        [TestCase(true, true, true, true, false)]
        [TestCase(true, false, false, false, true)]
        [TestCase(true, false, true, false, true)]
        public void Should_RejectPoolPublicationWhenMetricsCallbackEndsHostLifetime(
            bool clientRoutesEnabled, bool shutdown, bool metricsCleanupThrows, bool crossThread, bool markDown)
        {
            Session session = null;
            Host host = null;
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            metricsProvider.Setup(value => value.Gauge(
                               It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                           .Returns((string _, IMetric metric, Func<double?> __) =>
                           {
                               if (metric is NodeMetric)
                               {
                                   if (shutdown)
                                   {
                                       if (crossThread)
                                       {
                                           Assert.IsTrue(Task.Run(() => session.ShutdownAsync()).Wait(5000),
                                               "Cross-thread shutdown waited for its metrics callback.");
                                       }
                                       else
                                       {
                                           session.ShutdownAsync().GetAwaiter().GetResult();
                                       }
                                   }
                                   else if (markDown)
                                   {
                                       host.SetDown();
                                   }
                                   else
                                   {
                                       ((IInternalSession)session).InternalCluster.Metadata.RemoveHost(host.Address);
                                   }
                               }
                               return Mock.Of<IDriverGauge>();
                           });
            if (metricsCleanupThrows)
            {
                metricsProvider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                               .Throws(new InvalidOperationException("node metrics cleanup failed"));
            }
            var pool = new Mock<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using (session = CreateWarmupSession(config, "metrics-callback-shutdown-test"))
            {
                var internalSession = (IInternalSession)session;
                host = internalSession.InternalCluster.AllHosts().Single();

                var error = Assert.Throws(shutdown ? typeof(ObjectDisposedException) : typeof(HostConnectionPoolNotEligibleException), () =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                if (markDown)
                {
                    StringAssert.Contains("it is down", error.Message);
                    Assert.IsFalse(host.IsUp);
                }

                Assert.AreEqual(shutdown, session.IsDisposed);
                Assert.IsEmpty(internalSession.GetPools());
                Assert.IsEmpty(session.GetMetrics().NodeMetrics);
                pool.Verify(value => value.Dispose(), Times.Once);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_RejectPoolPublicationWhenHostBecomesIgnoredDuringMetricsRegistration(
            bool warmup, bool metricsCleanupThrows)
        {
            using var registering = new ManualResetEventSlim();
            using var completeRegistration = new ManualResetEventSlim();
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            metricsProvider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric)
                    {
                        registering.Set();
                        Assert.IsTrue(completeRegistration.Wait(5000), "Metrics registration was not released.");
                    }
                    return Mock.Of<IDriverGauge>();
                });
            if (metricsCleanupThrows)
            {
                metricsProvider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Throws(new InvalidOperationException("node metrics cleanup failed"));
            }
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var policyDistance = (int)HostDistance.Local;
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns((Host selectedHost) =>
            {
                var distance = (HostDistance)Volatile.Read(ref policyDistance);
                selectedHost.SetDistance(distance);
                return distance;
            });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "ignored-during-metrics-test");
                var internalSession = (IInternalSession)session;
                var attempt = Task.Run(async () =>
                {
                    if (warmup)
                    {
                        await internalSession.Init().ConfigureAwait(false);
                    }
                    else
                    {
                        var error = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                            internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                        StringAssert.Contains("its policy distance is ignored", error.Message);
                    }
                });
                try
                {
                    Assert.IsTrue(registering.Wait(5000), "Pool creation did not reach metrics registration.");
                    Volatile.Write(ref policyDistance, (int)HostDistance.Ignored);
                    // Another request evaluates the policy while registration is pending.
                    Assert.AreEqual(HostDistance.Ignored, cluster.Object.RetrieveAndSetDistance(host));
                }
                finally
                {
                    completeRegistration.Set();
                    await attempt.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
                Assert.IsTrue(host.IsUp);
                Assert.AreEqual(HostDistance.Ignored, host.GetDistanceUnsafe());
                Assert.IsEmpty(internalSession.GetPools());
                Assert.IsEmpty(session.GetMetrics().NodeMetrics);
                pool.Verify(value => value.Warmup(), Times.Never);
                pool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_ReleaseQueuedLookupBeforeRejectedPublicationMetricsTeardown(bool metricsCleanupThrows)
        {
            using var registering = new ManualResetEventSlim();
            using var completeRegistration = new ManualResetEventSlim();
            using var lookupPassedEarlyGuard = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric)
                    {
                        registering.Set();
                        Assert.IsTrue(completeRegistration.Wait(5000), "Metrics registration was not released.");
                    }
                    return Mock.Of<IDriverGauge>();
                });
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var lookupThread = 0;
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(() =>
            {
                if (Environment.CurrentManagedThreadId == Volatile.Read(ref lookupThread))
                {
                    // ResolvePoolHost runs after the unlocked retirement check and before
                    // this unpublished pool's lookup enters the lifecycle lock.
                    lookupPassedEarlyGuard.Set();
                }
                return metadata;
            });
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            Task<Exception> queuedLookup = null;
            var lookupCompletedDuringTeardown = false;
            var teardownCount = 0;
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    Interlocked.Increment(ref teardownCount);
                    lookupCompletedDuringTeardown = queuedLookup != null && queuedLookup.Wait(5000);
                    if (metricsCleanupThrows)
                    {
                        throw new InvalidOperationException("Metrics teardown failed");
                    }
                });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "queued-rejected-pool-test");
                var internalSession = (IInternalSession)session;
                var creating = Task.Run(() =>
                    Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(host, HostDistance.Local)));
                try
                {
                    Assert.IsTrue(registering.Wait(5000), "Pool creation did not reach metrics registration.");
                    queuedLookup = Task.Run(() =>
                    {
                        Volatile.Write(ref lookupThread, Environment.CurrentManagedThreadId);
                        try
                        {
                            internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                            return null;
                        }
                        catch (Exception failure)
                        {
                            return failure;
                        }
                    });
                    Assert.IsTrue(lookupPassedEarlyGuard.Wait(5000), "Queued lookup did not pass its initial retirement guard.");
                    Assert.IsFalse(queuedLookup.IsCompleted);
                    host.SetDown();
                }
                finally
                {
                    completeRegistration.Set();
                    await creating.WaitToCompleteAsync(10000).ConfigureAwait(false);
                    if (queuedLookup != null)
                    {
                        await queuedLookup.WaitToCompleteAsync(10000).ConfigureAwait(false);
                    }
                    Volatile.Write(ref lookupThread, 0);
                }
                Assert.AreEqual(1, teardownCount);
                Assert.IsTrue(lookupCompletedDuringTeardown, "Metrics teardown blocked a queued lookup from entering the lifecycle lock.");
                Assert.IsInstanceOf<HostConnectionPoolNotEligibleException>(queuedLookup.Result);
                StringAssert.Contains("metrics are being retired", queuedLookup.Result.Message);
                Assert.IsEmpty(internalSession.GetPools());
                Assert.IsEmpty(session.GetMetrics().NodeMetrics);
                pool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                completeRegistration.Set();
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_DeferReentrantHostRemovalUntilOuterCreationReleasesItsLock(
            bool secondSession, bool metricsCleanupThrows)
        {
            using var registering = new ManualResetEventSlim();
            using var removeHost = new ManualResetEventSlim();
            using var lookupPassedEarlyGuard = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var pools = new List<Mock<IHostConnectionPool>>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() =>
                {
                    var pool = new Mock<IHostConnectionPool>();
                    pools.Add(pool);
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var lookupThread = 0;
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(() =>
            {
                if (Environment.CurrentManagedThreadId == Volatile.Read(ref lookupThread))
                {
                    lookupPassedEarlyGuard.Set();
                }
                return metadata;
            });
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            Task<Exception> queuedLookup = null;
            var teardownCount = 0;
            var lookupCompletedDuringTeardown = true;
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    var count = Interlocked.Increment(ref teardownCount);
                    lookupCompletedDuringTeardown &= queuedLookup != null && queuedLookup.Wait(5000);
                    if (metricsCleanupThrows && count == 1)
                    {
                        throw new InvalidOperationException("Metrics teardown failed");
                    }
                });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "reentrant-removal-first");
                using var other = secondSession
                    ? new Session(cluster.Object, config, null, SerializerManager.Default, "reentrant-removal-second")
                    : null;
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                ((IInternalSession)other)?.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                var expectedRetirements = pools.Count;
                var reentered = 0;
                provider.Setup(value => value.Gauge(
                        It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string _, IMetric metric, Func<double?> __) =>
                    {
                        if (metric is NodeMetric && Interlocked.Exchange(ref reentered, 1) == 0)
                        {
                            registering.Set();
                            Assert.IsTrue(removeHost.Wait(5000), "Reentrant removal was not released.");
                            metadata.RemoveHost(oldHost.Address);
                            cluster.Raise(value => value.HostRetired += null, oldHost);
                            foreach (var retiringPool in pools.Take(expectedRetirements))
                            {
                                retiringPool.Verify(value => value.Dispose(), Times.Never,
                                    "Pool teardown must wait until the outer creation lock is released.");
                            }
                        }
                        return Mock.Of<IDriverGauge>();
                    });
                var creating = Task.Run(() =>
                {
                    try
                    {
                        internalSession.GetOrCreateConnectionPool(creatingHost, HostDistance.Local);
                        return null;
                    }
                    catch (Exception error)
                    {
                        return error;
                    }
                });
                try
                {
                    Assert.IsTrue(registering.Wait(5000), "Pool creation did not reach metrics registration.");
                    oldHost.SetDown();
                    queuedLookup = Task.Run(() =>
                    {
                        Volatile.Write(ref lookupThread, Environment.CurrentManagedThreadId);
                        try
                        {
                            internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                            return null;
                        }
                        catch (Exception error)
                        {
                            return error;
                        }
                    });
                    Assert.IsTrue(lookupPassedEarlyGuard.Wait(5000), "Queued lookup did not pass its initial retirement guard.");
                    Assert.IsFalse(queuedLookup.IsCompleted);
                }
                finally
                {
                    removeHost.Set();
                    await creating.WaitToCompleteAsync(15000).ConfigureAwait(false);
                    if (queuedLookup != null)
                    {
                        await queuedLookup.WaitToCompleteAsync(15000).ConfigureAwait(false);
                    }
                    Volatile.Write(ref lookupThread, 0);
                }
                Assert.AreEqual(expectedRetirements, teardownCount, "Every session's detached metrics must be retired.");
                Assert.IsTrue(lookupCompletedDuringTeardown, "A recursive outer lifecycle lock blocked the queued lookup.");
                Assert.IsInstanceOf<HostConnectionPoolNotEligibleException>(queuedLookup.Result);
                StringAssert.Contains("metrics are being retired", queuedLookup.Result.Message);
                if (metricsCleanupThrows)
                {
                    Assert.IsInstanceOf<InvalidOperationException>(creating.Result);
                }
                else
                {
                    Assert.IsNull(creating.Result);
                }
                pools[0].Verify(value => value.Dispose(), Times.Once);
                if (secondSession)
                {
                    pools[1].Verify(value => value.Dispose(), Times.Once);
                }
            }
            finally
            {
                removeHost.Set();
                config.Timer.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_DeferReentrantSessionShutdownMetricsUntilOuterCreationReleasesItsLock(bool clientRoutesEnabled)
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var queuedHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.3"), 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var shuttingDown = new Session(cluster.Object, config, null, SerializerManager.Default, "reentrant-shutdown-first");
            using var live = new Session(cluster.Object, config, null, SerializerManager.Default, "reentrant-shutdown-second");
            var internalLive = (IInternalSession)live;
            var shutdownPool = ((IInternalSession)shuttingDown).GetOrCreateConnectionPool(oldHost, HostDistance.Local);
            Task<IHostConnectionPool> queuedLookup = null;
            var registrationReturned = false;
            var teardownWasDeferred = true;
            var lookupCompletedDuringTeardown = true;
            var teardownCount = 0;
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains("reentrant-shutdown-first"))))
                .Callback(() =>
                {
                    teardownCount++;
                    teardownWasDeferred &= registrationReturned;
                    queuedLookup ??= Task.Run(() => internalLive.GetOrCreateConnectionPool(queuedHost, HostDistance.Local));
                    lookupCompletedDuringTeardown &= queuedLookup.Wait(5000);
                });
            var reentered = 0;
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric && Interlocked.Exchange(ref reentered, 1) == 0)
                    {
                        shuttingDown.ShutdownAsync().GetAwaiter().GetResult();
                        Assert.IsTrue(shuttingDown.IsDisposed);
                        Assert.IsEmpty(((IInternalSession)shuttingDown).GetPools());
                        Mock.Get(shutdownPool).Verify(value => value.Dispose(), Times.Once);
                        registrationReturned = true;
                    }
                    return Mock.Of<IDriverGauge>();
                });
            try
            {
                internalLive.GetOrCreateConnectionPool(creatingHost, HostDistance.Local);
            }
            finally
            {
                if (queuedLookup != null)
                {
                    await queuedLookup.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
            }

            Assert.AreEqual(2, teardownCount, "Session and published node metrics must each be retired once.");
            Assert.IsTrue(teardownWasDeferred, "Shutdown invoked provider teardown inside the registration callback.");
            Assert.IsTrue(lookupCompletedDuringTeardown, "The outer creation lock blocked the teardown callback's lookup.");
            Assert.AreSame(queuedLookup.Result, internalLive.GetOrCreateConnectionPool(queuedHost, HostDistance.Local));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Should_RetireMetricsConstructedDuringReentrantSelfRemoval(bool metricsCleanupThrows)
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var removed = 0;
            var retired = 0;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric && Interlocked.Exchange(ref removed, 1) == 0)
                    {
                        metadata.RemoveHost(host.Address);
                        cluster.Raise(value => value.HostRetired += null, host);
                    }

                    return Mock.Of<IDriverGauge>();
                });
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    Interlocked.Increment(ref retired);
                    if (metricsCleanupThrows)
                    {
                        throw new InvalidOperationException("Self-removal retirement failed");
                    }
                });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "constructing-self-removal");
                var internalSession = (IInternalSession)session;
                var failure = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.IsNotNull(failure);
                Assert.IsEmpty(internalSession.GetPools());
                Assert.IsEmpty(session.GetMetrics().NodeMetrics);
                Assert.AreEqual(1, retired);
                var replacement = AddHost(metadata, host.Address, host.HostId);
                if (metricsCleanupThrows)
                {
                    var blocked = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    StringAssert.Contains("metrics could not be retired", blocked.Message);
                    factory.Verify(value => value.Create(
                        It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                        It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Once);
                }
                else
                {
                    internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local);
                    Assert.AreSame(replacement, session.GetMetrics().NodeMetrics.Keys.Single());
                }
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                config.Timer.Dispose();
            }
        }

        [TestCase("none", "none")]
        [TestCase("ordinary", "none")]
        [TestCase("fatal", "none")]
        [TestCase("none", "ordinary")]
        [TestCase("ordinary", "ordinary")]
        [TestCase("fatal", "ordinary")]
        [TestCase("none", "fatal")]
        [TestCase("ordinary", "fatal")]
        [TestCase("fatal", "fatal")]
        [TestCase("none", "reenter")]
        [NonParallelizable]
        public void Should_ReportEverySuppressedDeferredRetirementFailureAfterCleanup(string setup, string diagnostic)
        {
            Exception setupFailure = setup == "fatal"
                ? new OutOfMemoryException("Original setup failure")
                : new InvalidOperationException("Original setup failure");
            Exception diagnosticFailure = diagnostic == "fatal"
                ? new OutOfMemoryException("Retirement warning listener failed")
                : new InvalidOperationException("Retirement warning listener failed");
            var firstFailure = new InvalidOperationException("First distinct retirement failure");
            var secondFailure = new InvalidOperationException("Second distinct retirement failure");
            var thirdFailure = new InvalidOperationException("Reentrant retirement failure");
            var provider = CreateMetricsProviderForRemovalTests();
            var pools = new Dictionary<Host, Mock<IHostConnectionPool>>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                {
                    var pool = new Mock<IHostConnectionPool>();
                    pools.Add(host, pool);
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object, MetricsProvider = provider.Object }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var first = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042), Guid.NewGuid());
            var second = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var creating = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.3"), 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "secondary-retirement-errors");
            var internalSession = session.InternalRef;
            internalSession.GetOrCreateConnectionPool(first, HostDistance.Local);
            internalSession.GetOrCreateConnectionPool(second, HostDistance.Local);
            var completedRetirements = 0;
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.EndsWith(first.MetricKey))))
                .Callback(() => { completedRetirements++; throw firstFailure; });
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.EndsWith(second.MetricKey))))
                .Callback(() => { completedRetirements++; throw secondFailure; });
            if (diagnostic == "reenter")
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.EndsWith(creating.MetricKey))))
                    .Callback(() => { completedRetirements++; throw thirdFailure; });
            }

            var triggered = false;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric && bucket.EndsWith(creating.MetricKey) && !triggered)
                    {
                        triggered = true;
                        foreach (var host in new[] { first, second })
                        {
                            metadata.RemoveHost(host.Address);
                            cluster.Raise(value => value.HostRetired += null, host);
                            pools[host].Verify(value => value.Dispose(), Times.Never);
                        }

                        if (setup != "none")
                        {
                            throw setupFailure;
                        }
                    }

                    return Mock.Of<IDriverGauge>();
                });
            var cleanupCountsAtDiagnostics = new List<int>();
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("while draining metrics retirement"))
                {
                    cleanupCountsAtDiagnostics.Add(completedRetirements);
                    foreach (var host in new[] { first, second })
                    {
                        pools[host].Verify(value => value.Dispose(), Times.Once);
                    }

                    if (diagnostic == "reenter" && cleanupCountsAtDiagnostics.Count == 1)
                    {
                        metadata.RemoveHost(creating.Address);
                        cluster.Raise(value => value.HostRetired += null, creating);
                        pools[creating].Verify(value => value.Dispose(), Times.Never);
                    }
                    else if (diagnostic == "ordinary" || diagnostic == "fatal")
                    {
                        throw diagnosticFailure;
                    }
                }
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(creating, HostDistance.Local));
                var expected = setup == "fatal" ? setupFailure : diagnostic == "fatal" ? diagnosticFailure
                    : setup == "ordinary" ? setupFailure : firstFailure;
                Assert.AreSame(expected, observed);
                Assert.AreEqual(diagnostic == "reenter" ? 3 : 2, completedRetirements);
                foreach (var pair in new[] { (Host: first, Failure: firstFailure), (Host: second, Failure: secondFailure) })
                {
                    pools[pair.Host].Verify(value => value.Dispose(), Times.Once);
                    Assert.AreEqual(ReferenceEquals(pair.Failure, expected) ? 0 : 1,
                        listener.Messages.Values.Count(message => message.Contains("while draining metrics retirement") &&
                            message.Contains(pair.Failure.Message)));
                    var replacement = AddHost(metadata, pair.Host.Address, pair.Host.HostId);
                    var rejection = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    StringAssert.Contains("metrics could not be retired", rejection.Message);
                }

                if (diagnostic == "reenter")
                {
                    CollectionAssert.AreEqual(new[] { 2, 3 }, cleanupCountsAtDiagnostics);
                    pools[creating].Verify(value => value.Dispose(), Times.Once);
                    Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains("while draining metrics retirement") &&
                        message.Contains(thirdFailure.Message)));
                }
                else
                {
                    Assert.IsTrue(cleanupCountsAtDiagnostics.All(count => count == 2));
                }
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_PreserveFirstFatalFailureDuringPoolSetupCleanup(bool fatalSetup, bool fatalCleanup)
        {
            Exception setupFailure = fatalSetup
                ? new OutOfMemoryException("Pool setup failed")
                : new InvalidOperationException("Pool setup failed");
            Exception cleanupFailure = fatalCleanup
                ? new OutOfMemoryException("Pool cleanup failed")
                : new InvalidOperationException("Pool cleanup failed");
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.SetDistance(It.IsAny<HostDistance>())).Throws(setupFailure);
            pool.Setup(value => value.Dispose()).Throws(cleanupFailure);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "pool-failure-priority");
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new LoggingTests.TestTraceListener();
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = Assert.Catch(() =>
                    session.InternalRef.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.AreSame(fatalCleanup && !fatalSetup ? cleanupFailure : setupFailure, observed);
                pool.Verify(value => value.Dispose(), Times.Once);
                Assert.IsEmpty(session.InternalRef.GetPools());
                Assert.AreEqual(!fatalCleanup || fatalSetup, listener.Messages.Values.Any(message =>
                    message.Contains("while disposing a pool after initialization failed") &&
                    message.Contains("Pool cleanup failed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_PreserveFirstFatalFailureDuringNodeMetricsSetupCleanup(bool fatalSetup, bool fatalCleanup)
        {
            Exception setupFailure = fatalSetup
                ? new OutOfMemoryException("Node metrics setup failed")
                : new InvalidOperationException("Node metrics setup failed");
            Exception cleanupFailure = fatalCleanup
                ? new OutOfMemoryException("Node metrics cleanup failed")
                : new InvalidOperationException("Node metrics cleanup failed");
            var provider = CreateMetricsProviderForRemovalTests();
            provider.Setup(value => value.Counter(It.IsAny<string>(), It.IsAny<IMetric>())).Throws(setupFailure);
            provider.Setup(value => value.ShutdownMetricsBucket("failed-node-metrics")).Throws(cleanupFailure);
            var options = new DriverMetricsOptions().SetEnabledNodeMetrics(NodeMetric.AllNodeMetrics);

            var observed = Assert.Catch(() => new Cassandra.Metrics.Registries.NodeMetrics(
                provider.Object, options, true, "failed-node-metrics"));

            Assert.AreSame(fatalCleanup && !fatalSetup ? cleanupFailure : setupFailure, observed);
            provider.Verify(value => value.ShutdownMetricsBucket("failed-node-metrics"), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_FinishInlineRetirementBeforeNestedFailureDiagnostics(bool clientRoutesEnabled)
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                    host.Address.Address.Equals(IPAddress.Parse("127.0.0.1")) ? pool.Object : Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false) : null
            }.Build();
            using var metadata = new Metadata(config);
            var removedHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042), Guid.NewGuid());
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var diagnosticFailure = new OutOfMemoryException("Fatal nested retirement diagnostic");
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            string removedBucket = null;
            var cleanupFinished = false;
            var diagnosticsAfterCleanup = false;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("Could not retire failed pool metrics"))
                {
                    diagnosticsAfterCleanup = cleanupFinished;
                    throw diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "inline-nested-retirement");
                var internalSession = (IInternalSession)session;
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string bucket, IMetric metric, Func<double?> _) =>
                    {
                        if (metric is NodeMetric)
                        {
                            removedBucket = bucket;
                        }

                        return Mock.Of<IDriverGauge>();
                    });
                internalSession.GetOrCreateConnectionPool(removedHost, HostDistance.Local);
                var setupFailure = new InvalidOperationException("Nested registration failed");
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string _, IMetric metric, Func<double?> __) => metric is NodeMetric
                        ? throw setupFailure : Mock.Of<IDriverGauge>());
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Callback((string bucket) =>
                    {
                        if (bucket != removedBucket)
                        {
                            throw new InvalidOperationException("Nested failed-registration cleanup failed");
                        }

                        Assert.AreSame(setupFailure, Assert.Throws<InvalidOperationException>(() =>
                            internalSession.GetOrCreateConnectionPool(creatingHost, HostDistance.Local)));
                        cleanupFinished = true;
                    });
                metadata.RemoveHost(removedHost.Address);
                Assert.AreSame(diagnosticFailure, Assert.Throws<OutOfMemoryException>(() =>
                    cluster.Raise(value => value.HostRetired += null, removedHost)));
                Assert.IsTrue(cleanupFinished);
                Assert.IsTrue(diagnosticsAfterCleanup);
                pool.Verify(value => value.Dispose(), Times.Once);
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns(Mock.Of<IDriverGauge>());
                var replacement = AddHost(metadata, removedHost.Address, Guid.NewGuid());
                internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local);
                Assert.AreSame(replacement, session.GetMetrics().NodeMetrics.Keys.Single());
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase("none", false)]
        [TestCase("ordinary", false)]
        [TestCase("fatal", false)]
        [TestCase("ordinary", true)]
        [TestCase("fatal", true)]
        [NonParallelizable]
        public void Should_LogFailedMetricsRetirementWithoutReplacingSetupFailure(string diagnostic, bool fatalSetup)
        {
            Exception setupFailure = fatalSetup ? new OutOfMemoryException("Original fatal metrics setup failure")
                : new InvalidOperationException("Original metrics setup failure");
            Exception diagnosticFailure = diagnostic == "fatal" ? new OutOfMemoryException("Fatal retirement diagnostic listener")
                : new InvalidOperationException("Retirement diagnostic listener failed");
            var cleanupFailure = new InvalidOperationException("Provider could not retire failed bucket");
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object, MetricsProvider = provider.Object }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            string failedBucket = null;
            var failRegistration = true;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric && failRegistration)
                    {
                        failedBucket = bucket;
                        throw setupFailure;
                    }

                    return Mock.Of<IDriverGauge>();
                });
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == failedBucket))).Throws(cleanupFailure);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (diagnostic != "none" && message.Contains("Could not retire failed pool metrics"))
                {
                    throw diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "failed-retirement-diagnostic");
                var internalSession = (IInternalSession)session;
                var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.AreSame(diagnostic == "fatal" && !fatalSetup ? diagnosticFailure : setupFailure, observed);
                var messages = listener.Messages.Values.Where(message => message.Contains("Could not retire failed pool metrics")).ToArray();
                Assert.AreEqual(1, messages.Length);
                StringAssert.Contains(host.Address.ToString(), messages[0]);
                StringAssert.Contains(cleanupFailure.Message, messages[0]);
                StringAssert.Contains("blocked for the rest of this session", messages[0]);
                failRegistration = false;
                var rejection = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                StringAssert.Contains("metrics could not be retired", rejection.Message);
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false, "none")]
        [TestCase(true, false, "none")]
        [TestCase(false, true, "none")]
        [TestCase(true, true, "none")]
        [TestCase(false, false, "cleanup")]
        [TestCase(true, false, "cleanup")]
        [TestCase(false, true, "cleanup")]
        [TestCase(true, true, "cleanup")]
        [TestCase(false, false, "cleanup-failure")]
        [TestCase(true, false, "cleanup-failure")]
        [TestCase(false, true, "cleanup-failure")]
        [TestCase(true, true, "cleanup-failure")]
        [TestCase(false, false, "diagnostic-failure")]
        [TestCase(true, false, "diagnostic-failure")]
        [TestCase(false, true, "diagnostic-failure")]
        [TestCase(true, true, "diagnostic-failure")]
        [NonParallelizable]
        public void Should_DrainAllFailedMetricsBeforeFatalDiagnostics(bool fatalSetup, bool fatalCleanup, string reentry)
        {
            Exception setupFailure = fatalSetup ? new OutOfMemoryException("Fatal outer setup") : new InvalidOperationException("Ordinary outer setup");
            var cleanupFailure = new OutOfMemoryException("Fatal actual cleanup");
            var diagnosticFailure = new OutOfMemoryException("Fatal optional diagnostic");
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object, MetricsProvider = provider.Object }.Build();
            using var metadata = new Metadata(config);
            var outerHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042), Guid.NewGuid());
            var innerHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var thirdHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.3"), 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            var cleanupCalls = 0;
            var cleanupCompletions = 0;
            var cleanupCountsAtDiagnostics = new List<int>();
            var creatingThirdPool = false;
            var nestedLookupAttempted = false;
            Exception nestedLookupFailure = null;
            IInternalSession internalSession = null;
            void CreateThirdPool()
            {
                nestedLookupAttempted = true;
                creatingThirdPool = true;
                try
                {
                    internalSession.GetOrCreateConnectionPool(thirdHost, HostDistance.Local);
                }
                catch (Exception failure)
                {
                    nestedLookupFailure = failure;
                }
                finally
                {
                    creatingThirdPool = false;
                }
            }

            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("Could not retire failed pool metrics"))
                {
                    if (reentry == "diagnostic-failure" && !nestedLookupAttempted)
                    {
                        CreateThirdPool();
                    }

                    cleanupCountsAtDiagnostics.Add(cleanupCompletions);
                    throw diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "nested-failed-retirements");
                internalSession = (IInternalSession)session;
                var reentered = false;
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string _, IMetric metric, Func<double?> __) =>
                    {
                        if (metric is NodeMetric)
                        {
                            if (creatingThirdPool)
                            {
                                if (reentry.EndsWith("-failure"))
                                {
                                    throw new InvalidOperationException("Ordinary reentrant third setup");
                                }

                                return Mock.Of<IDriverGauge>();
                            }

                            if (!reentered)
                            {
                                reentered = true;
                                Assert.Throws<InvalidOperationException>(() => internalSession.GetOrCreateConnectionPool(innerHost, HostDistance.Local));
                                throw setupFailure;
                            }

                            throw new InvalidOperationException("Ordinary inner setup");
                        }

                        return Mock.Of<IDriverGauge>();
                    });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Callback(() =>
                    {
                        cleanupCalls++;
                        try
                        {
                            if (reentry.StartsWith("cleanup") && cleanupCalls == 2)
                            {
                                CreateThirdPool();
                            }

                            if (fatalCleanup && cleanupCalls == 2)
                            {
                                throw cleanupFailure;
                            }

                            throw new InvalidOperationException("Ordinary actual cleanup");
                        }
                        finally
                        {
                            cleanupCompletions++;
                        }
                    });
                try
                {
                    var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(outerHost, HostDistance.Local));
                    Assert.AreSame(fatalSetup ? setupFailure : fatalCleanup ? cleanupFailure : diagnosticFailure, observed);
                    var hasThirdCleanup = reentry.EndsWith("-failure");
                    Assert.AreEqual(hasThirdCleanup ? 3 : 2, cleanupCalls);
                    Assert.AreEqual(reentry != "none", nestedLookupAttempted);
                    if (hasThirdCleanup)
                    {
                        Assert.IsInstanceOf<InvalidOperationException>(nestedLookupFailure);
                    }
                    else
                    {
                        Assert.IsNull(nestedLookupFailure);
                    }

                    var diagnostics = listener.Messages.Values.Count(message => message.Contains("Could not retire failed pool metrics"));
                    Assert.AreEqual((fatalCleanup && !fatalSetup ? 1 : 2) + (hasThirdCleanup ? 1 : 0), diagnostics);
                    Assert.AreEqual(reentry == "diagnostic-failure" ? 2 : cleanupCalls, cleanupCountsAtDiagnostics[0]);
                    Assert.IsTrue(cleanupCountsAtDiagnostics.Skip(1).All(count => count == cleanupCalls),
                        "Even cleanup queued by a diagnostic must settle before another diagnostic runs.");
                }
                finally
                {
                    provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                }
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false, false)]
        [TestCase(false, false, true)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        [NonParallelizable]
        public void Should_PreserveFatalRemovalFromReentrantRetirementDiagnostic(
            bool clientRoutesEnabled, bool fatalSetup, bool fatalDiagnostic)
        {
            Exception setupFailure = fatalSetup ? new BadImageFormatException("Original fatal setup")
                : new InvalidOperationException("Original ordinary setup");
            var cleanupFailure = new OutOfMemoryException("Fatal stale-owner metrics retirement");
            var diagnosticFailure = new OutOfMemoryException("Optional fatal retirement diagnostic");
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            string oldBucket = null;
            string creatingBucket = null;
            var oldCleanupCalls = 0;
            var creatingCleanupCalls = 0;
            var diagnosticCalls = 0;
            IInternalSession internalSession = null;
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("Could not retire failed pool metrics") && ++diagnosticCalls == 1)
                {
                    metadata.RemoveHost(oldHost.Address);
                    var replacement = AddHost(metadata, oldHost.Address, oldHost.HostId);
                    try
                    {
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local);
                    }
                    catch (HostConnectionPoolNotEligibleException)
                    {
                        // A deferred stale-owner retirement keeps its replacement blocked.
                    }

                    if (fatalDiagnostic)
                    {
                        throw diagnosticFailure;
                    }
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "diagnostic-stale-owner-removal");
                internalSession = (IInternalSession)session;
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string bucket, IMetric metric, Func<double?> _) =>
                    {
                        if (metric is NodeMetric)
                        {
                            oldBucket = bucket;
                        }

                        return Mock.Of<IDriverGauge>();
                    });
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string bucket, IMetric metric, Func<double?> _) =>
                    {
                        if (metric is NodeMetric)
                        {
                            creatingBucket = bucket;
                            throw setupFailure;
                        }

                        return Mock.Of<IDriverGauge>();
                    });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == oldBucket)))
                    .Callback(() =>
                    {
                        oldCleanupCalls++;
                        throw cleanupFailure;
                    });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == creatingBucket)))
                    .Callback(() =>
                    {
                        creatingCleanupCalls++;
                        throw new InvalidOperationException("Ordinary failed-registration retirement");
                    });
                try
                {
                    var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(creatingHost, HostDistance.Local));
                    Assert.AreSame(fatalSetup ? setupFailure : cleanupFailure, observed);
                    Assert.AreEqual(1, oldCleanupCalls);
                    Assert.AreEqual(1, creatingCleanupCalls);
                    Assert.AreEqual(1, diagnosticCalls);
                }
                finally
                {
                    provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                }
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(false, false)]
        public void Should_PreserveInitializationFailureAcrossDeferredMetricsRetirement(
            bool fatalInitialization, bool fatalRetirement)
        {
            var fatalFailure = new OutOfMemoryException("Fatal initialization");
            var fatalRetirementFailure = new OutOfMemoryException("Fatal retirement");
            var ordinaryFailure = new InvalidOperationException("Ordinary initialization or retirement");
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            string oldBucket = null;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric)
                    {
                        oldBucket = bucket;
                    }
                    return Mock.Of<IDriverGauge>();
                });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "fatal-reentrant-removal");
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                var removed = 0;
                provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns((string _, IMetric metric, Func<double?> __) =>
                    {
                        if (metric is NodeMetric && Interlocked.Exchange(ref removed, 1) == 0)
                        {
                            metadata.RemoveHost(oldHost.Address);
                            cluster.Raise(value => value.HostRetired += null, oldHost);
                            throw fatalInitialization ? fatalFailure : ordinaryFailure;
                        }
                        return Mock.Of<IDriverGauge>();
                    });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == oldBucket)))
                    .Throws(fatalRetirement ? fatalRetirementFailure : new InvalidOperationException("Ordinary retirement"));
                try
                {
                    var observed = Assert.Catch(() =>
                        internalSession.GetOrCreateConnectionPool(creatingHost, HostDistance.Local));
                    Assert.AreSame(fatalInitialization ? fatalFailure : fatalRetirement ? fatalRetirementFailure : ordinaryFailure, observed);
                }
                finally
                {
                    provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                }
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase("ordinary", "success", false)]
        [TestCase("ordinary", "ordinary", false)]
        [TestCase("fatal", "ordinary", false)]
        [TestCase("aggregate-fatal", "ordinary", false)]
        [TestCase("ordinary", "fatal", false)]
        [TestCase("fatal", "aggregate-fatal", false)]
        [TestCase("ordinary", "success", true)]
        [TestCase("fatal", "ordinary", true)]
        [TestCase("ordinary", "fatal", true)]
        public async Task Should_DeferFailedMetricsConstructorCleanupAndPreserveItsFailure(
            string setup, string cleanup, bool selfRemoval)
        {
            var setupFailure = setup == "ordinary"
                ? (Exception)new InvalidOperationException("Metric registration failed")
                : new OutOfMemoryException("Fatal metric registration");
            if (setup == "aggregate-fatal")
            {
                setupFailure = new AggregateException(setupFailure);
            }
            var cleanupFailure = cleanup == "ordinary"
                ? (Exception)new InvalidOperationException("Metrics rollback failed")
                : new OutOfMemoryException("Fatal metrics rollback");
            if (cleanup == "aggregate-fatal")
            {
                cleanupFailure = new AggregateException(cleanupFailure);
            }
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042));
            var otherHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042));

            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var failRegistration = true;
            string failedBucket = null;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric && bucket.EndsWith(host.MetricKey) && failRegistration)
                    {
                        failedBucket = bucket;
                        if (selfRemoval)
                        {
                            metadata.RemoveHost(host.Address);
                            cluster.Raise(value => value.HostRetired += null, host);
                        }
                        throw setupFailure;
                    }
                    return Mock.Of<IDriverGauge>();
                });
            Task<Exception> nestedLookup = null;
            var rollbackCalls = 0;
            var lookupCompletedDuringRollback = false;
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "failed-metrics-constructor");
                var internalSession = (IInternalSession)session;
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == failedBucket)))
                    .Callback(() =>
                    {
                        Interlocked.Increment(ref rollbackCalls);
                        nestedLookup = Task.Run(() =>
                        {
                            try
                            {
                                internalSession.GetOrCreateConnectionPool(otherHost, HostDistance.Local);
                                return null;
                            }
                            catch (Exception error)
                            {
                                return error;
                            }
                        });
                        lookupCompletedDuringRollback = nestedLookup.Wait(5000);
                        if (cleanup != "success")
                        {
                            throw cleanupFailure;
                        }
                    });
                try
                {
                    var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                    Assert.AreSame(setup == "ordinary" && (cleanup == "fatal" || cleanup == "aggregate-fatal")
                        ? cleanupFailure : setupFailure, observed);
                    Assert.IsTrue(lookupCompletedDuringRollback, "Constructor rollback retained a creation lock.");
                    Assert.IsNull(nestedLookup.Result);
                    Assert.AreEqual(1, rollbackCalls, "Partially registered metrics must be retired exactly once.");
                    failRegistration = false;
                    var retryHost = selfRemoval ? AddHost(metadata, host.Address, host.HostId) : host;

                    if (cleanup == "success")
                    {
                        Assert.IsNotNull(internalSession.GetOrCreateConnectionPool(retryHost, HostDistance.Local));
                    }
                    else
                    {
                        var rejection = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                            internalSession.GetOrCreateConnectionPool(retryHost, HostDistance.Local));
                        StringAssert.Contains("metrics could not be retired", rejection.Message);
                    }
                }
                finally
                {
                    provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                    if (nestedLookup != null)
                    {
                        await nestedLookup.WaitToCompleteAsync(10000).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_PropagateFatalSetupFailureWhenTwoWarmupRetirementsComplete(bool clientRoutesEnabled)
        {
            using var retirementsStarted = new CountdownEvent(2);
            using var finishFirst = new ManualResetEventSlim();
            using var finishSecond = new ManualResetEventSlim();
            using var ordinarySetup = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var oldHosts = new[]
            {
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042)),
                AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042))
            };
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var buckets = new List<string>();
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric && !buckets.Contains(bucket))
                    {
                        buckets.Add(bucket);
                    }
                    return Mock.Of<IDriverGauge>();
                });
            Task firstRemoval = null;
            Task secondRemoval = null;
            Task initialization = null;
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "fatal-deferred-setup");
                var internalSession = (IInternalSession)session;
                foreach (var host in oldHosts)
                {
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                }
                var replacements = oldHosts.Select(host =>
                {
                    metadata.RemoveHost(host.Address);
                    var replacement = AddHost(metadata, host.Address, host.HostId);
                    return replacement;
                }).ToArray();
                cluster.Setup(value => value.AllHosts()).Returns(replacements);
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == buckets[0])))
                    .Callback(() =>
                    {
                        retirementsStarted.Signal();
                        Assert.IsTrue(finishFirst.Wait(5000));
                    });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket == buckets[1])))
                    .Callback(() =>
                    {
                        retirementsStarted.Signal();
                        Assert.IsTrue(finishSecond.Wait(5000));
                    });
                var fatalFailure = new OutOfMemoryException("Fatal deferred setup");
                factory.Setup(value => value.Create(
                        It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                        It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                    .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                    {
                        if (ReferenceEquals(host, replacements[0]))
                        {
                            ordinarySetup.Set();
                            throw new InvalidOperationException("Ordinary deferred setup");
                        }
                        throw fatalFailure;
                    });
                firstRemoval = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHosts[0]));
                secondRemoval = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHosts[1]));
                try
                {
                    Assert.IsTrue(retirementsStarted.Wait(5000), "Both retirements must be active before initial warmup.");
                    initialization = internalSession.Init();
                    Assert.IsFalse(initialization.IsCompleted);
                    finishFirst.Set();
                    Assert.IsTrue(ordinarySetup.Wait(5000), "First deferred setup did not execute.");
                }
                finally
                {
                    finishFirst.Set();
                    finishSecond.Set();
                    await Task.WhenAll(firstRemoval, secondRemoval).WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
                var observed = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                    initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(fatalFailure, observed);
            }
            finally
            {
                finishFirst.Set();
                finishSecond.Set();
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                config.Timer.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task Should_PreserveDeferredFatalSetupWhenLaterHostWarmupFailsSynchronously(bool fatalWarmup)
        {
            using var retirementStarted = new ManualResetEventSlim();
            using var finishRetirement = new ManualResetEventSlim();
            using var fatalSetupReached = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object, MetricsProvider = provider.Object }.Build();
            using var metadata = new Metadata(config);
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042));
            var secondHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042));

            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            Task removal = null;
            Session diagnosticSession = null;
            var diagnosticCalls = 0;
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new ConsumedWarmupTraceListener(false, message =>
            {
                if (message.Contains("failed to warm up:"))
                {
                    diagnosticCalls++;
                    diagnosticSession.Dispose();
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "mixed-deferred-setup");
                diagnosticSession = session;
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                metadata.RemoveHost(oldHost.Address);
                var replacement = AddHost(metadata, oldHost.Address, oldHost.HostId);
                cluster.Setup(value => value.AllHosts()).Returns(new[] { replacement, secondHost });
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Callback(() =>
                    {
                        retirementStarted.Set();
                        Assert.IsTrue(finishRetirement.Wait(5000));
                    });
                var fatalFailure = new OutOfMemoryException("Fatal deferred setup");
                var secondPool = new Mock<IHostConnectionPool>();
                secondPool.Setup(value => value.Warmup()).Returns(() =>
                {
                    if (fatalWarmup)
                    {
                        throw fatalFailure;
                    }
                    finishRetirement.Set();
                    Assert.IsTrue(fatalSetupReached.Wait(5000), "Deferred setup must fail before synchronous warmup returns.");
                    throw new InvalidOperationException("Ordinary synchronous warmup");
                });
                factory.Setup(value => value.Create(
                        It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                        It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                    .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                    {
                        if (ReferenceEquals(host, replacement))
                        {
                            fatalSetupReached.Set();
                            if (fatalWarmup)
                            {
                                return Mock.Of<IHostConnectionPool>(value => value.Warmup() == Task.CompletedTask);
                            }
                            throw fatalFailure;
                        }
                        return secondPool.Object;
                    });
                removal = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHost));
                Assert.IsTrue(retirementStarted.Wait(5000));
                var initialization = internalSession.Init();
                if (fatalWarmup)
                {
                    var completed = initialization.IsCompleted;
                    finishRetirement.Set();
                    Assert.IsTrue(completed, "A synchronous fatal failure must not wait for another host's retirement.");
                }
                var observed = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                    initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                Assert.AreSame(fatalFailure, observed);
                secondPool.Verify(value => value.Warmup(), Times.Once);
                Assert.AreEqual(0, diagnosticCalls, "Fatal setup must propagate before a warmup diagnostic can dispose the session.");
            }
            finally
            {
                finishRetirement.Set();
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                try
                {
                    if (removal != null)
                    {
                        await removal.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                    Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                    config.Timer.Dispose();
                }
            }
        }

        [Test]
        public void Should_DisposeRegisteredNodeMetricsOnceWhenShutdownRejectsPublication()
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var session = CreateWarmupSession(config, "shutdown-registered-node-metrics");
            var internalSession = (IInternalSession)session;
            var host = internalSession.InternalCluster.AllHosts().Single();
            Mock.Get(internalSession.InternalCluster).Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>()))
                .Returns(() =>
                {
                    if (session.GetMetrics().NodeMetrics.Count != 0)
                    {
                        Assert.IsTrue(Task.Run(() => session.ShutdownAsync()).Wait(5000),
                            "Shutdown must not wait for the in-progress pool constructor.");
                    }
                    return HostDistance.Local;
                });
            Assert.Throws<ObjectDisposedException>(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
            Assert.IsEmpty(internalSession.GetPools());
            pool.Verify(value => value.Dispose(), Times.Once);
            provider.Verify(value => value.ShutdownMetricsBucket(
                It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Once);
        }

        [Test]
        public void Should_KeepPublishedPoolGaugesAfterReentrantFactoryPublication()
        {
            Session session = null;
            var provider = CreateMetricsProviderForRemovalTests();
            Func<double?> openConnections = null;
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> value) =>
                {
                    if (metric == NodeMetric.Gauges.OpenConnections)
                    {
                        openConnections = value;
                    }
                    return Mock.Of<IDriverGauge>();
                });
            var publishedPool = new Mock<IHostConnectionPool>();
            publishedPool.SetupGet(value => value.OpenConnections).Returns(7);
            var outerPool = new Mock<IHostConnectionPool>();
            outerPool.SetupGet(value => value.OpenConnections).Returns(19);
            var factory = new Mock<IHostConnectionPoolFactory>();
            var reentered = false;
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host host, Configuration _, ISerializerManager __, IObserverFactory ___, TokenFactory ____) =>
                {
                    if (reentered)
                    {
                        return publishedPool.Object;
                    }
                    reentered = true;
                    ((IInternalSession)session).GetOrCreateConnectionPool(host, HostDistance.Local);
                    return outerPool.Object;
                });
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object, MetricsProvider = provider.Object }.Build();
            using (session = CreateWarmupSession(config, "reentrant-pool-gauges"))
            {
                var internalSession = (IInternalSession)session;
                var host = internalSession.InternalCluster.AllHosts().Single();
                Assert.Throws<ArgumentException>(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.AreSame(publishedPool.Object, internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                outerPool.Verify(value => value.Dispose(), Times.Once);
                Assert.AreEqual(7, openConnections(), "The published pool must retain its gauge binding.");
                publishedPool.Verify(value => value.Dispose(), Times.Never);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Should_PreservePublishedPoolMetricsWhenOuterInitializationFails(bool clientRoutesEnabled)
        {
            Session session = null;
            Host host = null;
            var reentered = false;
            object publishedMetrics = null;
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            metricsProvider.Setup(value => value.Gauge(
                               It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                           .Returns((string _, IMetric metric, Func<double?> __) =>
                           {
                               if (metric is NodeMetric && !reentered)
                               {
                                   reentered = true;
                                   ((IInternalSession)session).GetOrCreateConnectionPool(host, HostDistance.Local);
                                   publishedMetrics = session.GetMetrics().NodeMetrics[host];
                               }
                               return Mock.Of<IDriverGauge>();
                           });
            var outerPool = new Mock<IHostConnectionPool>();
            var publishedPool = new Mock<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.SetupSequence(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                       .Returns(outerPool.Object)
                       .Returns(publishedPool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using (session = CreateWarmupSession(config, "nested-metrics-initialization-test"))
            {
                var internalSession = (IInternalSession)session;
                host = internalSession.InternalCluster.AllHosts().Single();

                Assert.Throws<ArgumentException>(() =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));

                Assert.IsTrue(reentered);
                Assert.AreSame(publishedPool.Object, internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.AreEqual(1, internalSession.GetPools().Count());
                Assert.AreEqual(1, session.GetMetrics().NodeMetrics.Count);
                Assert.AreSame(publishedMetrics, session.GetMetrics().NodeMetrics[host]);
                metricsProvider.Verify(value => value.ShutdownMetricsBucket(
                    It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Never);
                outerPool.Verify(value => value.Dispose(), Times.Once);
                publishedPool.Verify(value => value.Dispose(), Times.Never);
            }
            publishedPool.Verify(value => value.Dispose(), Times.Once);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_RejectOuterPublicationAfterCaughtNestedMetricsFailure(bool clientRoutesEnabled, bool failRetirement)
        {
            Session session = null;
            Host host = null;
            var reentered = false;
            var failNestedCounter = true;
            var setupFailure = new InvalidOperationException("Nested metric setup failed");
            Exception nestedFailure = null;
            var provider = CreateMetricsProviderForRemovalTests();
            provider.Setup(value => value.Counter(It.IsAny<string>(), It.IsAny<IMetric>()))
                .Returns((string _, IMetric metric) =>
                {
                    if (metric is NodeMetric && !reentered)
                    {
                        reentered = true;
                        try
                        {
                            ((IInternalSession)session).GetOrCreateConnectionPool(host, HostDistance.Local);
                        }
                        catch (Exception error)
                        {
                            nestedFailure = error;
                        }
                    }
                    else if (metric is NodeMetric && failNestedCounter)
                    {
                        failNestedCounter = false;
                        throw setupFailure;
                    }
                    return Mock.Of<IDriverCounter>();
                });
            var pools = new List<Mock<IHostConnectionPool>>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() =>
                {
                    var pool = new Mock<IHostConnectionPool>();
                    pools.Add(pool);
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            try
            {
                using (session = CreateWarmupSession(config, "caught-nested-metrics-failure"))
                {
                    var internalSession = (IInternalSession)session;
                    host = internalSession.InternalCluster.AllHosts().Single();
                    var shutdowns = 0;
                    provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                        .Callback(() =>
                        {
                            shutdowns++;
                            if (failRetirement)
                            {
                                throw new InvalidOperationException("Nested retirement failed");
                            }
                        });
                    try
                    {
                        Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                            internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                        Assert.AreSame(setupFailure, nestedFailure);
                        Assert.AreEqual(0, internalSession.GetPools().Count());
                        Assert.AreEqual(0, session.GetMetrics().NodeMetrics.Count);
                        Assert.AreEqual(1, shutdowns);
                        Assert.AreEqual(2, pools.Count);
                        foreach (var pool in pools)
                        {
                            pool.Verify(value => value.Dispose(), Times.Once);
                        }
                        if (failRetirement)
                        {
                            var rejection = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                            StringAssert.Contains("metrics could not be retired", rejection.Message);
                        }
                        else
                        {
                            Assert.IsNotNull(internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                            Assert.AreEqual(1, internalSession.GetPools().Count());
                            Assert.AreEqual(1, session.GetMetrics().NodeMetrics.Count);
                            Assert.AreEqual(1, shutdowns);
                        }
                    }
                    finally
                    {
                        provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                    }
                }
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false, "ordinary")]
        [TestCase(false, "fatal")]
        [TestCase(false, "aggregate-fatal")]
        [TestCase(true, "ordinary")]
        [TestCase(true, "fatal")]
        [TestCase(true, "aggregate-fatal")]
        public void Should_PreserveOuterSetupFailureAfterNestedFailureAndRemoval(bool clientRoutesEnabled, string setup)
        {
            Session session = null;
            Host host = null;
            var reentered = false;
            var failInitialization = true;
            var innerFailure = new InvalidOperationException("Inner metric setup failed");
            var outerFailure = setup == "ordinary"
                ? (Exception)new InvalidOperationException("Outer metric setup failed")
                : new OutOfMemoryException("Fatal outer metric setup");
            if (setup == "aggregate-fatal")
            {
                outerFailure = new AggregateException(outerFailure);
            }
            Exception nestedFailure = null;
            var provider = CreateMetricsProviderForRemovalTests();
            provider.Setup(value => value.Counter(It.IsAny<string>(), It.IsAny<IMetric>()))
                .Returns((string _, IMetric metric) =>
                {
                    if (metric is NodeMetric && failInitialization)
                    {
                        var internalSession = (IInternalSession)session;
                        if (!reentered)
                        {
                            reentered = true;
                            try
                            {
                                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                            }
                            catch (Exception error)
                            {
                                nestedFailure = error;
                            }
                            throw outerFailure;
                        }
                        internalSession.InternalCluster.Metadata.RemoveHost(host.Address);
                        Mock.Get(internalSession.InternalCluster).Raise(value => value.HostRetired += null, host);
                        throw innerFailure;
                    }
                    return Mock.Of<IDriverCounter>();
                });
            var pools = new List<Mock<IHostConnectionPool>>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() =>
                {
                    var pool = new Mock<IHostConnectionPool>();
                    pools.Add(pool);
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            try
            {
                using (session = CreateWarmupSession(config, "nested-failed-metrics-removal"))
                {
                    var internalSession = (IInternalSession)session;
                    host = internalSession.InternalCluster.AllHosts().Single();
                    var observed = Assert.Catch(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                    Assert.AreSame(outerFailure, observed);
                    Assert.AreSame(innerFailure, nestedFailure);
                    Assert.AreEqual(0, internalSession.GetPools().Count());
                    Assert.AreEqual(0, session.GetMetrics().NodeMetrics.Count);
                    provider.Verify(value => value.ShutdownMetricsBucket(
                        It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Once);
                    Assert.AreEqual(2, pools.Count);
                    foreach (var pool in pools)
                    {
                        pool.Verify(value => value.Dispose(), Times.Once);
                    }
                    failInitialization = false;
                    var replacement = AddHost(internalSession.InternalCluster.Metadata, host.Address, Guid.NewGuid());
                    Assert.IsNotNull(internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    Assert.AreEqual(1, internalSession.GetPools().Count());
                    Assert.AreEqual(1, session.GetMetrics().NodeMetrics.Count);
                }
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_AllowCustomHostMissingFromMetadataOnlyWithoutClientRoutes(
            bool clientRoutesEnabled, bool distinctHostInstance)
        {
            var pool = Mock.Of<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1000));
            var nextHost = distinctHostInstance
                ? new Host(host.Address, new ConstantReconnectionPolicy(1000))
                : host;
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "custom-host-test");
            var internalSession = (IInternalSession)session;
            if (clientRoutesEnabled)
            {
                Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(nextHost, HostDistance.Local));
                Assert.IsEmpty(internalSession.GetPools());
            }
            else
            {
                Assert.AreSame(pool, internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                var metrics = session.GetMetrics().NodeMetrics[host];
                Assert.AreSame(pool, internalSession.GetOrCreateConnectionPool(nextHost, HostDistance.Local));
                Assert.AreEqual(distinctHostInstance ? 2 : 1, internalSession.GetPools().Count());
                Assert.AreSame(metrics, session.GetMetrics().NodeMetrics[host]);
                Mock.Get(pool).Verify(value => value.OnHostRemoved(), Times.Never);
                Mock.Get(pool).Verify(value => value.Dispose(), Times.Never);
            }
            factory.Verify(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()),
                clientRoutesEnabled ? Times.Never() : Times.Exactly(distinctHostInstance ? 2 : 1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_ReuseDiscoveredAliasWithoutWaitingForAnotherPoolRegistration(bool clientRoutesEnabled)
        {
            using var registering = new ManualResetEventSlim();
            using var finishRegistration = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var otherHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var alias = new Host(host.Address, new ConstantReconnectionPolicy(1000));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "alias-cache-test");
            var internalSession = (IInternalSession)session;
            var existing = internalSession.GetOrCreateConnectionPool(alias, HostDistance.Local);
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric)
                    {
                        registering.Set();
                        Assert.IsTrue(finishRegistration.Wait(5000), "Registration was not released.");
                    }
                    return Mock.Of<IDriverGauge>();
                });
            var creating = Task.Run(() => internalSession.GetOrCreateConnectionPool(otherHost, HostDistance.Local));
            Task<IHostConnectionPool> lookup = null;
            try
            {
                Assert.IsTrue(registering.Wait(5000), "The other pool did not reach registration.");
                lookup = Task.Run(() => internalSession.GetOrCreateConnectionPool(alias, HostDistance.Local));
                Assert.IsTrue(lookup.Wait(1000), "A cached alias lookup waited for unrelated pool registration.");
                Assert.AreSame(existing, lookup.Result);
            }
            finally
            {
                finishRegistration.Set();
                await creating.WaitToCompleteAsync(5000).ConfigureAwait(false);
                if (lookup != null)
                {
                    await lookup.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_RejectRetiringAliasWithoutWaitingForAnotherPoolRegistration(
            bool clientRoutesEnabled, bool retireDuringPolicyEvaluation)
        {
            using var registering = new ManualResetEventSlim();
            using var finishRegistration = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var otherHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), Guid.NewGuid());
            var alias = new Host(host.Address, new ConstantReconnectionPolicy(1000));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "alias-retirement-test");
            var internalSession = (IInternalSession)session;
            internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);

            void RetireHost()
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Throws(new InvalidOperationException("node metrics teardown failed"));
                metadata.RemoveHost(host.Address);
                Assert.Throws<InvalidOperationException>(() => cluster.Raise(value => value.HostRetired += null, host));
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>()));
                AddHost(metadata, host.Address, host.HostId);
            }

            if (!retireDuringPolicyEvaluation)
            {
                RetireHost();
            }
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric)
                    {
                        registering.Set();
                        Assert.IsTrue(finishRegistration.Wait(15000), "Registration was not released.");
                    }
                    return Mock.Of<IDriverGauge>();
                });
            Task<IHostConnectionPool> creating = null;
            if (retireDuringPolicyEvaluation)
            {
                var retired = 0;
                cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(() =>
                {
                    if (Interlocked.Exchange(ref retired, 1) == 0)
                    {
                        RetireHost();
                        creating = Task.Run(() => internalSession.GetOrCreateConnectionPool(otherHost, HostDistance.Local));
                        Assert.IsTrue(registering.Wait(5000), "The other pool did not reach registration.");
                    }
                    return HostDistance.Local;
                });
            }

            Task<HostConnectionPoolNotEligibleException> lookup = null;
            try
            {
                if (retireDuringPolicyEvaluation)
                {
                    lookup = Task.Run(() => Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(alias, HostDistance.Local)));
                }
                else
                {
                    creating = Task.Run(() => internalSession.GetOrCreateConnectionPool(otherHost, HostDistance.Local));
                }

                Assert.IsTrue(registering.Wait(5000), "The other pool did not reach registration.");
                lookup ??= Task.Run(() => Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(alias, HostDistance.Local)));
                Assert.IsTrue(lookup.Wait(1000), "A retiring alias lookup waited for unrelated pool registration.");
                StringAssert.Contains("its previous metrics could not be retired", lookup.Result.Message);
            }
            finally
            {
                finishRegistration.Set();
                if (creating != null)
                {
                    await creating.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
                if (lookup != null)
                {
                    await lookup.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
            }
        }

        [TestCase(false, false, false)]
        [TestCase(false, false, true)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        public async Task Should_EvictAliasedConnectionAtDefunctTimeoutThreshold(
            bool clientRoutesEnabled, bool replaceAddressOwner, bool withMetrics)
        {
            var timedOutOperations = 0;
            var disposed = 0;
            var connection = new Mock<IConnection>();
            connection.SetupGet(value => value.ShardID).Returns(-1);
            connection.SetupGet(value => value.TimedOutOperations).Returns(() => timedOutOperations);
            connection.SetupGet(value => value.IsDisposed).Returns(() => Volatile.Read(ref disposed) != 0);
            connection.SetupGet(value => value.HasPendingOperations).Returns(true);
            connection.Setup(value => value.SetKeyspace(It.IsAny<string>())).ReturnsAsync(true);
            connection.Setup(value => value.Dispose()).Callback(() =>
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    connection.Raise(value => value.Closing += null, connection.Object);
                }
            });
            connection.Setup(value => value.Open()).ReturnsAsync((Cassandra.Responses.Response)null);
            var resolver = new Mock<IEndPointResolver>();
            resolver.Setup(value => value.GetConnectionEndPointsAsync(It.IsAny<Host>(), It.IsAny<bool>()))
                .ReturnsAsync(new IConnectionEndPoint[] { new FakeConnectionEndPoint("127.0.0.1", 9042) });
            var connections = new Mock<IConnectionFactory>();
            connections.Setup(value => value.Create(
                    It.IsAny<ISerializer>(), It.IsAny<IConnectionEndPoint>(), It.IsAny<Configuration>(),
                    It.IsAny<IConnectionObserver>()))
                .Returns((ISerializer _, IConnectionEndPoint endpoint, Configuration __, IConnectionObserver observer) =>
                {
                    connection.SetupGet(value => value.EndPoint).Returns(endpoint);
                    connection.SetupGet(value => value.NodeMetrics).Returns(withMetrics ? observer.NodeMetrics : null);
                    return connection.Object;
                });
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns((Host owner, Configuration configuration, ISerializerManager serializer,
                    IObserverFactory observers, TokenFactory tokens) =>
                {
                    return new HostConnectionPool(owner, configuration, serializer, observers, tokens);
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                ConnectionFactory = connections.Object,
                EndPointResolver = resolver.Object,
                SocketOptions = new SocketOptions().SetDefunctReadTimeoutThreshold(2),
                PoolingOptions = new PoolingOptions()
                    .SetCoreConnectionsPerHost(HostDistance.Local, 1)
                    .SetMaxConnectionsPerHost(HostDistance.Local, 1),
                Policies = new Cassandra.Policies(
                    new RoundRobinPolicy(), new ConstantReconnectionPolicy(60000), new DefaultRetryPolicy()),
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var timer = config.Timer;
            using var connectionLifetime = connection.Object;
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            if (clientRoutesEnabled)
            {
                var routes = new Mock<IMetadataQueryProvider>();
                routes.Setup(value => value.QueryUnpagedAsync(It.IsAny<string>(), It.IsAny<bool>()))
                    .ReturnsAsync(new IRow[] { new TestHelper.DictionaryBasedRow(new Dictionary<string, object>
                    {
                        { "host_id", host.HostId }, { "address", "127.0.0.1" },
                        { "port", 9042 }, { "tls_port", 9142 }, { "connection_id", "connection-a" }
                    }) });
                await config.ClientRoutesRuntime.Bind(routes.Object)
                    .FullRefreshBarrierAsync(new[] { host.HostId }, false)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                config.ClientRoutesRuntime.CompleteLifecyclePass();
            }
            var alias = new Host(host.Address, new ConstantReconnectionPolicy(1000));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "alias-health-test");
            var internalSession = (IInternalSession)session;
            var acquired = await RequestHandler.GetConnectionFromHostAsync(
                    alias, HostDistance.Local, internalSession, new Dictionary<IPEndPoint, Exception>())
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var originalPool = internalSession.GetExistingPool(host);
            Assert.AreSame(connection.Object, acquired);
            CollectionAssert.Contains(originalPool.ConnectionsSnapshot, acquired);
            Assert.AreEqual(withMetrics, acquired.NodeMetrics != null,
                "Health checks must work with and without a connection metrics registry.");

            timedOutOperations = 1;
            internalSession.CheckHealth(alias, acquired);
            Assert.IsFalse(acquired.IsDisposed, "A connection below the threshold must remain open.");
            CollectionAssert.Contains(originalPool.ConnectionsSnapshot, acquired);

            var replacementPool = new Mock<IHostConnectionPool>();
            if (replaceAddressOwner)
            {
                var replacement = AddHost(metadata, host.Address, Guid.NewGuid());
                factory.Setup(value => value.Create(
                        replacement, config, It.IsAny<ISerializerManager>(),
                        It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                    .Returns(replacementPool.Object);
                Assert.AreSame(replacementPool.Object,
                    internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                Assert.IsFalse(acquired.IsDisposed, "The pending connection must still await its timeout callback.");
            }

            timedOutOperations = 2;
            internalSession.CheckHealth(alias, acquired);
            Assert.IsTrue(acquired.IsDisposed, "The alias-selected connection must be evicted at the threshold.");
            CollectionAssert.DoesNotContain(originalPool.ConnectionsSnapshot, acquired);
            replacementPool.Verify(value => value.CheckHealth(It.IsAny<IConnection>()), Times.Never);
            replacementPool.Verify(value => value.Dispose(), Times.Never);
        }

        [Test]
        public async Task Should_ReuseCustomHostPoolWhenConcurrentLookupWaitsForPublication()
        {
            using var creatingPool = new ManualResetEventSlim();
            using var publishPool = new ManualResetEventSlim();
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() =>
                {
                    creatingPool.Set();
                    Assert.IsTrue(publishPool.Wait(5000), "Pool publication was not released.");
                    return pool.Object;
                });
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = factory.Object }.Build();
            using var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1000));
            var nextHost = host;
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "concurrent-custom-host-test");
            var internalSession = (IInternalSession)session;
            internalSession.MetricsManager.GetOrCreateNodeMetrics(host);
            var metrics = session.GetMetrics().NodeMetrics[host];
            Thread lookupThread = null;
            var firstLookup = Task.Run(() => internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
            Task<IHostConnectionPool> secondLookup = null;
            try
            {
                Assert.IsTrue(creatingPool.Wait(5000), "The first lookup did not enter the pool factory.");
                secondLookup = Task.Factory.StartNew(() =>
                {
                    Volatile.Write(ref lookupThread, Thread.CurrentThread);
                    return internalSession.GetOrCreateConnectionPool(nextHost, HostDistance.Local);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                // No pool is published until the factory is released. The second lookup
                // must miss the fast path and wait for the lifecycle lock held by the first.
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    var worker = Volatile.Read(ref lookupThread);
                    return secondLookup.IsCompleted || (worker != null &&
                        (worker.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0);
                }, 5000), "The second lookup did not reach the publication wait.");
                Assert.IsFalse(secondLookup.IsCompleted);
                Assert.IsEmpty(internalSession.GetPools());
            }
            finally
            {
                publishPool.Set();
                var lookups = secondLookup == null ? new[] { firstLookup } : new[] { firstLookup, secondLookup };
                await Task.WhenAll(lookups).WaitToCompleteAsync(5000).ConfigureAwait(false);
            }

            Assert.AreSame(pool.Object, firstLookup.Result);
            Assert.AreSame(pool.Object, secondLookup.Result);
            Assert.AreEqual(1, internalSession.GetPools().Count());
            Assert.AreEqual(1, session.GetMetrics().NodeMetrics.Count);
            Assert.AreSame(metrics, session.GetMetrics().NodeMetrics[host]);
            pool.Verify(value => value.OnHostRemoved(), Times.Never);
            pool.Verify(value => value.Dispose(), Times.Never);
            factory.Verify(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Should_RemoveMetricsWithoutPoolUnlessTheyBelongToReplacement(bool replacementExists)
        {
            var config = new TestConfigurationBuilder().Build();
            using var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042));
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "removed-metrics-test");
            var internalSession = (IInternalSession)session;
            metadata.RemoveHost(host.Address);
            var metricsHost = replacementExists ? AddHost(metadata, host.Address) : host;
            internalSession.MetricsManager.GetOrCreateNodeMetrics(metricsHost);
            var registry = session.GetMetrics().NodeMetrics[metricsHost];
            Assert.IsEmpty(internalSession.GetPools());

            cluster.Raise(value => value.HostRetired += null, host);

            Assert.AreEqual(replacementExists ? 1 : 0, session.GetMetrics().NodeMetrics.Count);
            if (replacementExists)
            {
                Assert.AreSame(registry, session.GetMetrics().NodeMetrics[metricsHost]);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_SkipSameIdentityHostIgnoredAfterWarmupSelection(bool poolExists, bool isUp)
        {
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Returns(Task.CompletedTask);
            var failedAddress = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042);
            var failedPool = new Mock<IHostConnectionPool>();
            failedPool.Setup(value => value.Warmup())
                      .Returns(Task.FromException(new SocketException((int)SocketError.ConnectionRefused)));
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns((Host selectedHost, Configuration _, ISerializerManager _, IObserverFactory _, TokenFactory _) =>
                           selectedHost.Address.Equals(failedAddress) ? failedPool.Object : pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var failedHost = AddHost(metadata, failedAddress, Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(failedHost)).Returns(HostDistance.Local);
            var distance = HostDistance.Local;
            var selectingWarmupHosts = false;
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(() =>
            {
                var selectedDistance = distance;
                if (selectingWarmupHosts)
                {
                    // Warmup retains Local, then the policy changes before its pool lookup.
                    distance = HostDistance.Ignored;
                }
                return selectedDistance;
            });

            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new LoggingTests.TestTraceListener();
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "ignored-warmup-test"))
                {
                    var internalSession = (IInternalSession)session;
                    if (poolExists)
                    {
                        internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                    }
                    if (!isUp)
                    {
                        host.SetDown();
                    }
                    selectingWarmupHosts = true;

                    await internalSession.Init().ConfigureAwait(false);

                    Assert.AreEqual(HostDistance.Ignored, distance);
                    Assert.AreSame(host, metadata.GetHost(host.Address));
                    pool.Verify(value => value.Warmup(), Times.Never);
                    failedPool.Verify(value => value.Warmup(), Times.Once);
                    poolFactory.Verify(value => value.Create(
                        host,
                        It.IsAny<Configuration>(),
                        It.IsAny<ISerializerManager>(),
                        It.IsAny<IObserverFactory>(),
                        It.IsAny<TokenFactory>()), poolExists ? Times.Once() : Times.Never());
                    Assert.AreEqual(poolExists ? 2 : 1, internalSession.GetPools().Count());
                    Assert.IsTrue(listener.Messages.Values.Any(message =>
                        message.Contains("Connection pools for 1 host(s) failed to be warmed up")));
                    Assert.IsFalse(listener.Messages.Values.Any(message =>
                        message.Contains("Connection pools for 2 host(s) failed to be warmed up")));
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, HostDistance.Ignored, true)]
        [TestCase(true, HostDistance.Ignored, true)]
        [TestCase(false, HostDistance.Local, false)]
        [TestCase(true, HostDistance.Local, false)]
        public void Should_RejectSameIdentityHostThatBecomesIneligibleBeforePoolLookup(
            bool poolExists,
            HostDistance currentDistance,
            bool isUp)
        {
            var pool = Mock.Of<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var distance = HostDistance.Local;
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(() => distance);

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "ineligible-host-test"))
            {
                var internalSession = (IInternalSession)session;
                if (poolExists)
                {
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                }
                distance = currentDistance;
                if (!isUp)
                {
                    host.SetDown();
                }

                var rejection = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                Assert.IsInstanceOf<DriverException>(rejection);
                StringAssert.Contains(currentDistance == HostDistance.Ignored ? "ignored" : "down", rejection.Message);

                poolFactory.Verify(value => value.Create(
                    It.IsAny<Host>(),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), poolExists ? Times.Once() : Times.Never());
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        [TestCase(true, false, true)]
        public async Task Should_PreserveReplacementMetricsBucketWhenRetirementOverlapsLookup(
            bool clientRoutesEnabled, bool customHost, bool useAlias)
        {
            using var retirementStarted = new ManualResetEventSlim();
            using var finishRetirement = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            string nodeBucket = null;
            var bucketActive = 0;
            var pausedRetirement = 0;
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric metric, Func<double?> _) =>
                {
                    if (metric is NodeMetric)
                    {
                        var previousBucket = Interlocked.CompareExchange(ref nodeBucket, bucket, null);
                        if (previousBucket != null)
                        {
                            Assert.AreEqual(previousBucket, bucket);
                        }
                        Volatile.Write(ref bucketActive, 1);
                    }
                    return Mock.Of<IDriverGauge>();
                });
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    if (Interlocked.Exchange(ref pausedRetirement, 1) == 0)
                    {
                        retirementStarted.Set();
                        Assert.IsTrue(finishRetirement.Wait(5000), "Metrics retirement was not released.");
                    }
                    // Model the provider's node metrics bucket shutdown, including any later registration.
                    Volatile.Write(ref bucketActive, 0);
                });
            var oldPool = new Mock<IHostConnectionPool>();
            var replacementPool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(oldPool.Object).Returns(replacementPool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var address = new IPEndPoint(IPAddress.Loopback, 9042);
            var oldHost = customHost
                ? new Host(address, new ConstantReconnectionPolicy(1000))
                : AddHost(metadata, address, Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "retirement-bucket-test");
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                if (!customHost)
                {
                    metadata.RemoveHost(address);
                }
                var replacementHost = customHost
                    ? oldHost
                    : AddHost(metadata, address, oldHost.HostId);
                var lookupHost = useAlias ? new Host(address, new ConstantReconnectionPolicy(1000)) : replacementHost;

                var removal = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHost));
                Task lookup = null;
                try
                {
                    Assert.IsTrue(retirementStarted.Wait(5000), "Metrics retirement did not start.");
                    var requestObserver = new MetricsRequestObserver(internalSession.MetricsManager, Mock.Of<IDriverTimer>());
                    await requestObserver.OnNodeRequestAbortedAsync(null, new NodeRequestInfo(oldHost, null)).ConfigureAwait(false);
                    requestObserver.OnSpeculativeExecution(oldHost, 0);
                    // A newer Host at the address must not register metrics during retirement.
                    requestObserver.OnSpeculativeExecution(replacementHost, 0);
                    provider.Verify(value => value.Gauge(
                        It.IsAny<string>(), It.Is<IMetric>(metric => metric is NodeMetric), It.IsAny<Func<double?>>()), Times.Exactly(2));
                    lookup = Task.Run(() =>
                    {
                        var error = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                            internalSession.GetOrCreateConnectionPool(lookupHost, HostDistance.Local));
                        StringAssert.Contains("metrics are being retired", error.Message);
                    });
                    Assert.IsTrue(lookup.Wait(5000), "Pool lookup waited for metrics retirement.");
                }
                finally
                {
                    finishRetirement.Set();
                    await removal.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    if (lookup != null)
                    {
                        await lookup.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                }
                var candidate = internalSession.GetOrCreateConnectionPool(lookupHost, HostDistance.Local);
                Assert.AreSame(replacementPool.Object, candidate);
                Assert.AreEqual(customHost, !oldHost.IsRemoved);
                Assert.AreEqual(1, Volatile.Read(ref bucketActive), "Old teardown shut down the replacement bucket.");
                Assert.AreSame(replacementHost, session.GetMetrics().NodeMetrics.Keys.Single());
                var staleObserver = new MetricsRequestObserver(internalSession.MetricsManager, Mock.Of<IDriverTimer>());
                await staleObserver.OnNodeRequestAbortedAsync(null, new NodeRequestInfo(oldHost, null)).ConfigureAwait(false);
                provider.Verify(value => value.Gauge(
                    It.IsAny<string>(), It.Is<IMetric>(metric => metric is NodeMetric), It.IsAny<Func<double?>>()), Times.Exactly(4));
                oldPool.Verify(value => value.Dispose(), Times.Once);
                replacementPool.Verify(value => value.Dispose(), Times.Never);
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [Test]
        public void Should_RejectCachedCustomPoolThroughoutRetirementMapRemoval()
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object
            }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "retirement-map-order");
            var internalSession = (IInternalSession)session;
            var host = new Mock<Host>(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1000))
            {
                CallBase = true
            };
            var retirementThread = 0;
            var teardownFinished = 0;
            var probes = 0;
            var reusedRetiringPool = false;
            host.Setup(value => value.GetHashCode()).Returns(() =>
            {
                // Interleave cached lookups with keyed operations after provider teardown,
                // without depending on a hash-call count or adding a production test hook.
                if (Environment.CurrentManagedThreadId == Volatile.Read(ref retirementThread) &&
                    Volatile.Read(ref teardownFinished) != 0)
                {
                    probes++;
                    var lookup = Task.Run(() =>
                    {
                        try
                        {
                            return internalSession.GetOrCreateConnectionPool(host.Object, HostDistance.Local);
                        }
                        catch (HostConnectionPoolNotEligibleException)
                        {
                            return null;
                        }
                    });
                    Assert.IsTrue(lookup.Wait(5000), "Cached lookup waited for the retirement thread.");
                    reusedRetiringPool |= ReferenceEquals(pool.Object, lookup.Result);
                }
                return 17;
            });
            internalSession.GetOrCreateConnectionPool(host.Object, HostDistance.Local);
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() => Volatile.Write(ref teardownFinished, 1));
            Volatile.Write(ref retirementThread, Environment.CurrentManagedThreadId);
            try
            {
                cluster.Raise(value => value.HostRetired += null, host.Object);
            }
            finally
            {
                Volatile.Write(ref retirementThread, 0);
            }

            Assert.Greater(probes, 0, "No lookup sampled the retirement map transitions.");
            Assert.IsFalse(reusedRetiringPool, "A released metrics barrier exposed the retiring custom pool.");
            pool.Verify(value => value.Dispose(), Times.Once);
        }

        [TestCase(false, "success")]
        [TestCase(true, "success")]
        [TestCase(false, "failure")]
        [TestCase(true, "failure")]
        [TestCase(false, "shutdown")]
        [TestCase(true, "shutdown")]
        [TestCase(true, "ignored")]
        [TestCase(false, "factory-failure")]
        [TestCase(true, "factory-failure")]
        [TestCase(false, "metrics-failure")]
        [TestCase(true, "metrics-failure")]
        [TestCase(false, "sync-warmup-failure")]
        [TestCase(true, "sync-warmup-failure")]
        [NonParallelizable]
        public async Task Should_RetrySelectedWarmupAfterMetricsRetirement(bool clientRoutesEnabled, string outcome)
        {
            using var retirementStarted = new ManualResetEventSlim();
            using var finishRetirement = new ManualResetEventSlim();
            var oldPool = new Mock<IHostConnectionPool>();
            var replacementPool = new Mock<IHostConnectionPool>();
            var setupFailure = new InvalidOperationException("Synchronous replacement " + outcome);
            replacementPool.Setup(value => value.Warmup()).Returns(Task.CompletedTask);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(oldPool.Object).Returns(replacementPool.Object);
            var provider = CreateMetricsProviderForRemovalTests();
            var pauseRetirement = 0;
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    if (Interlocked.Exchange(ref pauseRetirement, 1) == 0)
                    {
                        retirementStarted.Set();
                        Assert.IsTrue(finishRetirement.Wait(5000), "Metrics retirement was not released.");
                        if (outcome == "failure")
                        {
                            throw new InvalidOperationException("Failed retirement");
                        }
                    }
                });
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var address = new IPEndPoint(IPAddress.Loopback, 9042);
            var oldHost = AddHost(metadata, address, Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            var distance = HostDistance.Local;
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(() => distance);
            Task removal = null;
            Task initialization = null;
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new LoggingTests.TestTraceListener();
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "retiring-warmup-test");
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
                metadata.RemoveHost(address);
                var replacementHost = AddHost(metadata, address, oldHost.HostId);
                replacementHost.SetDown();
                if (outcome == "factory-failure")
                {
                    factory.Setup(value => value.Create(
                            It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                            It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                        .Throws(setupFailure);
                }
                if (outcome == "metrics-failure")
                {
                    provider.Setup(value => value.Gauge(
                            It.IsAny<string>(), It.Is<IMetric>(metric => metric is NodeMetric), It.IsAny<Func<double?>>()))
                        .Throws(setupFailure);
                }
                if (outcome == "sync-warmup-failure")
                {
                    replacementPool.Setup(value => value.Warmup()).Throws(setupFailure);
                }
                removal = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHost));
                try
                {
                    Assert.IsTrue(retirementStarted.Wait(5000), "Metrics retirement did not start.");
                    initialization = internalSession.Init();
                    Assert.IsFalse(initialization.IsCompleted, "Warmup dropped the selected host during retirement.");
                    replacementPool.Verify(value => value.Warmup(), Times.Never);
                    if (outcome == "shutdown")
                    {
                        await session.ShutdownAsync().WaitToCompleteAsync(5000).ConfigureAwait(false);
                        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                            initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                        Assert.IsEmpty(internalSession.GetPools());
                    }
                    if (outcome == "ignored")
                    {
                        distance = HostDistance.Ignored;
                    }
                }
                finally
                {
                    finishRetirement.Set();
                    try
                    {
                        await removal.WaitToCompleteAsync(5000).ConfigureAwait(false);
                        Assert.AreNotEqual("failure", outcome, "Expected metrics retirement to fail.");
                    }
                    catch (InvalidOperationException failure) when (outcome == "failure")
                    {
                        Assert.AreEqual("Failed retirement", failure.Message);
                    }
                    if (initialization != null)
                    {
                        if (outcome.EndsWith("-failure", StringComparison.Ordinal))
                        {
                            var observed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                                await initialization.WaitToCompleteAsync(5000).ConfigureAwait(false));
                            Assert.AreSame(setupFailure, observed);
                        }
                        else if (outcome == "shutdown")
                        {
                            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                                initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                        }
                        else
                        {
                            await initialization.WaitToCompleteAsync(5000).ConfigureAwait(false);
                        }
                    }
                }
                replacementPool.Verify(value => value.Warmup(),
                    outcome == "success" || outcome == "sync-warmup-failure" ? Times.Once() : Times.Never());
                if (outcome == "success")
                {
                    Assert.AreSame(replacementPool.Object, internalSession.GetPools().Single().Value);
                    Assert.AreSame(replacementHost, session.GetMetrics().NodeMetrics.Keys.Single());
                }
                if (outcome == "failure")
                {
                    var failure = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacementHost, HostDistance.Local));
                    StringAssert.Contains("metrics could not be retired", failure.Message);
                    Assert.IsTrue(listener.Messages.Values.Any(message => message.Contains("metrics could not be retired")));
                }
            }
            finally
            {
                finishRetirement.Set();
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_CompleteCrossThreadReplacementLookupDuringMetricsRetirement(
            bool clientRoutesEnabled, bool retireDuringLookup)
        {
            var oldPool = new Mock<IHostConnectionPool>();
            var replacementPool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(oldPool.Object).Returns(replacementPool.Object);
            var provider = CreateMetricsProviderForRemovalTests();
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            var address = new IPEndPoint(IPAddress.Loopback, 9042);
            var oldHost = AddHost(metadata, address, Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "retirement-callback-lookup-test");
                var internalSession = (IInternalSession)session;
                Assert.AreSame(oldPool.Object, internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local));
                metadata.RemoveHost(address);
                var replacementHost = AddHost(metadata, address, oldHost.HostId);
                Task replacementLookup = null;
                var reentered = 0;
                provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                    .Callback(() =>
                    {
                        if (Interlocked.Exchange(ref reentered, 1) == 0)
                        {
                            replacementLookup = Task.Run(() =>
                            {
                                var error = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                                    internalSession.GetOrCreateConnectionPool(replacementHost, HostDistance.Local));
                                StringAssert.Contains("metrics are being retired", error.Message);
                            });
                            Assert.IsTrue(replacementLookup.Wait(5000),
                                "Replacement lookup waited for its metrics teardown callback.");
                        }
                    });
                try
                {
                    if (retireDuringLookup)
                    {
                        Assert.AreSame(replacementPool.Object,
                            internalSession.GetOrCreateConnectionPool(replacementHost, HostDistance.Local));
                    }
                    else
                    {
                        cluster.Raise(value => value.HostRetired += null, oldHost);
                    }
                }
                finally
                {
                    if (replacementLookup != null)
                    {
                        await replacementLookup.WaitToCompleteAsync(5000).ConfigureAwait(false);
                    }
                }
                Assert.AreEqual(1, reentered);
                Assert.IsTrue(replacementLookup.IsCompletedSuccessfully);
                Assert.AreSame(replacementPool.Object,
                    internalSession.GetOrCreateConnectionPool(replacementHost, HostDistance.Local));
                Assert.AreSame(replacementPool.Object, internalSession.GetPools().Single().Value);
                Assert.AreSame(replacementHost, session.GetMetrics().NodeMetrics.Keys.Single());
                oldPool.Verify(value => value.OnHostRemoved(), Times.Once);
                oldPool.Verify(value => value.Dispose(), Times.Once);
                replacementPool.Verify(value => value.OnHostRemoved(), Times.Never);
                replacementPool.Verify(value => value.Dispose(), Times.Never);
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_UseCurrentPoolOwnerAndClientRoutesDistanceForReplacement(bool clientRoutesEnabled, bool poolRemovalCompleted)
        {
            var address = new IPEndPoint(IPAddress.Parse("127.0.0.9"), 9042);
            var oldHostId = Guid.NewGuid();
            var replacementHostId = Guid.NewGuid();
            var pools = new Queue<IHostConnectionPool>(new[]
            {
                Mock.Of<IHostConnectionPool>(),
                Mock.Of<IHostConnectionPool>()
            });
            var createdHosts = new List<Host>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(() => pools.Dequeue())
                       .Callback<Host, Configuration, ISerializerManager, IObserverFactory, TokenFactory>(
                           (host, _, __, ___, ____) => createdHosts.Add(host));
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Remote);
            var oldHost = AddHost(metadata, address, oldHostId);

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "replacement-test"))
            {
                var internalSession = (IInternalSession)session;
                var oldPool = internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);

                metadata.RemoveHost(address);
                if (poolRemovalCompleted)
                {
                    cluster.Raise(value => value.HostRetired += null, oldHost);
                }
                var replacementHost = AddHost(metadata, address, replacementHostId);

                Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local));
                var replacementPool = internalSession.GetOrCreateConnectionPool(replacementHost, HostDistance.Local);

                if (!poolRemovalCompleted)
                {
                    // A delayed notification for the retired Host must not remove its replacement's pool.
                    cluster.Raise(value => value.HostRetired += null, oldHost);
                }
                Assert.AreSame(replacementPool, internalSession.GetPools().Single().Value);
                Assert.AreNotSame(oldPool, replacementPool);
                Assert.AreSame(oldHost, createdHosts[0]);
                Assert.AreSame(replacementHost, createdHosts[1]);
                var expectedDistance = clientRoutesEnabled ? HostDistance.Remote : HostDistance.Local;
                Mock.Get(replacementPool).Verify(value => value.SetDistance(expectedDistance), Times.Once);
                cluster.Verify(value => value.RetrieveAndSetDistance(It.Is<Host>(host => ReferenceEquals(host, replacementHost))),
                    clientRoutesEnabled ? Times.Exactly(2) : Times.Never());
                Mock.Get(oldPool).Verify(value => value.OnHostRemoved(), Times.Once);
                Mock.Get(oldPool).Verify(value => value.Dispose(), Times.Once);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_NotWarmRetiredPoolAfterReentrantPolicyRemoval(bool useLockedPath)
        {
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Returns(Task.CompletedTask);
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                PoolingOptions = new PoolingOptions().SetWarmup(true),
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            using var metadata = new Metadata(config);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(new[] { host });
            var removeOnPolicy = -1;
            var removalArmed = false;
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns((Host selected) =>
            {
                if (removeOnPolicy > 0 && --removeOnPolicy == 1 && useLockedPath)
                {
                    return HostDistance.Ignored;
                }
                if (removeOnPolicy == 0 && removalArmed)
                {
                    removalArmed = false;
                    metadata.RemoveHost(host.Address);
                    cluster.Raise(value => value.HostRetired += null, host);
                }
                return HostDistance.Local;
            });
            try
            {
                using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "reentrant-reuse-test");
                var internalSession = (IInternalSession)session;
                Assert.AreSame(pool.Object, internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                removeOnPolicy = useLockedPath ? 3 : 2;
                removalArmed = true;
                await internalSession.Init().ConfigureAwait(false);
                pool.Verify(value => value.Dispose(), Times.Once());
                pool.Verify(value => value.Warmup(), Times.Never());
            }
            finally
            {
                config.Timer.Dispose();
            }
        }

        [TestCase(HostDistance.Ignored, true)]
        [TestCase(HostDistance.Local, false)]
        public void Should_NotCreatePoolForIneligibleHostThatReplacedAStaleHostReference(
            HostDistance replacementDistance,
            bool replacementIsUp)
        {
            var address = new IPEndPoint(IPAddress.Parse("127.0.0.10"), 9042);
            var oldHostId = Guid.NewGuid();
            var replacementHostId = Guid.NewGuid();
            var oldPool = Mock.Of<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(oldPool);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
            }.Build();
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var currentDistance = HostDistance.Local;
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(() => currentDistance);
            var oldHost = AddHost(metadata, address, oldHostId);

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "ignored-replacement-test"))
            {
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);

                metadata.RemoveHost(address);
                cluster.Raise(value => value.HostRetired += null, oldHost);
                var replacementHost = AddHost(metadata, address, replacementHostId);
                currentDistance = replacementDistance;
                if (!replacementIsUp)
                {
                    replacementHost.SetDown();
                }

                var ex = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local));
                StringAssert.Contains("not eligible for a connection pool", ex.Message);

                cluster.Verify(value => value.RetrieveAndSetDistance(It.Is<Host>(host => ReferenceEquals(host, replacementHost))), Times.Never);
                poolFactory.Verify(value => value.Create(
                    It.IsAny<Host>(),
                    It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), Times.Once);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Should_RejectRemovedHostMissingFromMetadata(
            bool clientRoutesEnabled,
            bool poolRemovalCompleted)
        {
            var pool = Mock.Of<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042), Guid.NewGuid());

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "removed-host-test"))
            {
                var internalSession = (IInternalSession)session;
                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);

                metadata.RemoveHost(host.Address);
                Assert.IsFalse(host.IsUp);
                if (poolRemovalCompleted)
                {
                    cluster.Raise(value => value.HostRetired += null, host);
                }

                // HostConnectionPool.CreateOrScheduleReconnectAsync can complete a successful open,
                // then call BringUpIfDown after removal. A retained query plan still holds this Host.
                Assert.IsFalse(host.BringUpIfDown());
                Assert.IsNull(metadata.GetHost(host.Address));

                var ex = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
                StringAssert.Contains("not eligible for a connection pool", ex.Message);

                poolFactory.Verify(value => value.Create(
                    host,
                    config,
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), Times.Once);
            }
        }

        [TestCase(HostDistance.Ignored, true)]
        [TestCase(HostDistance.Local, false)]
        public void Should_AllowPoolCreationAndReuseForSelectedHostWithoutClientRoutes(HostDistance distance, bool isUp)
        {
            var pool = Mock.Of<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                           It.IsAny<Host>(),
                           It.IsAny<Configuration>(),
                           It.IsAny<ISerializerManager>(),
                           It.IsAny<IObserverFactory>(),
                           It.IsAny<TokenFactory>()))
                       .Returns(pool);
            var config = new TestConfigurationBuilder { HostConnectionPoolFactory = poolFactory.Object }.Build();
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            var host = AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042));
            if (!isUp)
            {
                host.SetDown();
            }

            using (var session = new Session(cluster.Object, config, null, SerializerManager.Default, "selected-host-test"))
            {
                var internalSession = (IInternalSession)session;

                Assert.AreSame(pool, internalSession.GetOrCreateConnectionPool(host, distance));
                Assert.AreSame(pool, internalSession.GetOrCreateConnectionPool(host, distance));

                poolFactory.Verify(value => value.Create(
                    host,
                    config,
                    It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(),
                    It.IsAny<TokenFactory>()), Times.Once);
                Mock.Get(pool).Verify(value => value.SetDistance(distance), Times.Once);

                // Both modes check membership. Only the client routes path re-evaluates policy distance.
                cluster.Verify(value => value.RetrieveAndSetDistance(It.IsAny<Host>()), Times.Never);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_DisposeRemovedPoolWhenMetricsTeardownThrows(bool clientRoutesEnabled)
        {
            var failure = new InvalidOperationException("node metrics teardown failed");
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            metricsProvider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                           .Throws(failure);
            var pool = new Mock<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using (var session = CreateWarmupSession(config, "removal-metrics-failure-test"))
            {
                var internalSession = (IInternalSession)session;
                var host = internalSession.InternalCluster.AllHosts().Single();
                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                internalSession.InternalCluster.Metadata.RemoveHost(host.Address);

                var ex = Assert.Throws<InvalidOperationException>(() =>
                    Mock.Get(internalSession.InternalCluster).Raise(value => value.HostRetired += null, host));
                Assert.AreSame(failure, ex);
                pool.Verify(value => value.OnHostRemoved(), Times.Once);
                pool.Verify(value => value.Dispose(), Times.Once);
                Assert.IsEmpty(internalSession.GetPools());

                await session.ShutdownAsync().ConfigureAwait(false);
                pool.Verify(value => value.Dispose(), Times.Once);
                Assert.IsEmpty(internalSession.GetPools());
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Should_ClosePoolsWhenSessionMetricsTeardownThrows(bool clientRoutesEnabled)
        {
            var failure = new InvalidOperationException("session metrics teardown failed");
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var timer = config.Timer;
            using var session = CreateWarmupSession(config, "shutdown-metrics-failure");
            var internalSession = (IInternalSession)session;
            var metadata = internalSession.InternalCluster.Metadata;
            var first = metadata.AllHosts().Single();
            var second = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042), Guid.NewGuid());
            var firstPool = internalSession.GetOrCreateConnectionPool(first, HostDistance.Local);
            var secondPool = internalSession.GetOrCreateConnectionPool(second, HostDistance.Local);
            provider.Setup(value => value.ShutdownMetricsBucket("shutdown-metrics-failure")).Throws(failure);

            Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() =>
                session.ShutdownAsync().GetAwaiter().GetResult()));

            Assert.IsTrue(session.IsDisposed);
            Assert.IsEmpty(internalSession.GetPools());
            Mock.Get(firstPool).Verify(value => value.Dispose(), Times.Once);
            Mock.Get(secondPool).Verify(value => value.Dispose(), Times.Once);
            Mock.Get(internalSession.InternalCluster).VerifyRemove(
                value => value.HostRetired -= It.IsAny<Action<Host>>(), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_RetainReplacedPoolForShutdownWhenMetricsTeardownThrows(bool clientRoutesEnabled)
        {
            var failure = new InvalidOperationException("replacement metrics teardown failed");
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var session = CreateWarmupSession(config, "replacement-metrics-failure-test");
            var internalSession = (IInternalSession)session;
            var host = internalSession.InternalCluster.AllHosts().Single();
            internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
            internalSession.InternalCluster.Metadata.RemoveHost(host.Address);
            var replacement = AddHost(internalSession.InternalCluster.Metadata, host.Address, host.HostId);
            metricsProvider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                           .Throws(failure);

            Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() =>
                internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local)));
            pool.Verify(value => value.Dispose(), Times.Never);
            Assert.AreSame(pool.Object, internalSession.GetExistingPool(host.Address));
            var blocked = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
            StringAssert.Contains("its previous metrics could not be retired", blocked.Message);
            poolFactory.Verify(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Once);

            await session.ShutdownAsync().ConfigureAwait(false);
            pool.Verify(value => value.Dispose(), Times.Once);
        }

        [Test, Combinatorial]
        public async Task Should_CloseExactOwnerAfterFailedMetricsRetirement(
            [Values(false, true)] bool clientRoutesEnabled,
            [Values(false, true)] bool lookupFirst,
            [Values(false, true)] bool poolCleanupFails)
        {
            var metricsFailure = new InvalidOperationException("metrics retirement failed");
            var poolFailure = new InvalidOperationException("pool removal failed");
            var provider = CreateMetricsProviderForRemovalTests();
            var oldPool = new Mock<IHostConnectionPool>();
            var healthyPool = new Mock<IHostConnectionPool>();
            if (poolCleanupFails)
            {
                oldPool.Setup(value => value.OnHostRemoved()).Throws(poolFailure);
                oldPool.Setup(value => value.Dispose()).Throws(new InvalidOperationException("pool disposal failed"));
            }
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(oldPool.Object).Returns(healthyPool.Object);
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var session = CreateWarmupSession(config, "late-explicit-retirement");
            var internalSession = (IInternalSession)session;
            var cluster = Mock.Get(internalSession.InternalCluster);
            var metadata = internalSession.InternalCluster.Metadata;
            var oldHost = internalSession.InternalCluster.AllHosts().Single();
            internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
            metadata.RemoveHost(oldHost.Address);
            var replacement = AddHost(metadata, oldHost.Address, oldHost.HostId);
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Throws(metricsFailure);

            try
            {
                if (lookupFirst)
                {
                    Assert.AreSame(metricsFailure, Assert.Throws<InvalidOperationException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local)));
                    oldPool.Verify(value => value.Dispose(), Times.Never);
                }
                if (!lookupFirst || poolCleanupFails)
                {
                    var observed = Assert.Throws<InvalidOperationException>(() =>
                        cluster.Raise(value => value.HostRetired += null, oldHost));
                    Assert.AreSame(lookupFirst ? poolFailure : metricsFailure, observed);
                }
                else
                {
                    cluster.Raise(value => value.HostRetired += null, oldHost);
                }

                oldPool.Verify(value => value.OnHostRemoved(), Times.Once);
                oldPool.Verify(value => value.Dispose(), Times.Once);
                var blocked = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                StringAssert.Contains("its previous metrics could not be retired", blocked.Message);
                provider.Verify(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Once);
                metadata.RemoveHost(replacement.Address);
                var healthyHost = AddHost(metadata, oldHost.Address, Guid.NewGuid());
                Assert.AreSame(healthyPool.Object, internalSession.GetOrCreateConnectionPool(healthyHost, HostDistance.Local));
                cluster.Raise(value => value.HostRetired += null, oldHost);
                oldPool.Verify(value => value.Dispose(), Times.Once);
                healthyPool.Verify(value => value.OnHostRemoved(), Times.Never);
                healthyPool.Verify(value => value.Dispose(), Times.Never);
                Assert.AreSame(healthyPool.Object, internalSession.GetOrCreateConnectionPool(healthyHost, HostDistance.Local));
                provider.Verify(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Once);
                factory.Verify(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Exactly(2));

                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
                await session.ShutdownAsync().ConfigureAwait(false);
                oldPool.Verify(value => value.Dispose(), Times.Once);
                healthyPool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
                oldPool.Setup(value => value.Dispose()).Callback(() => { });
                await session.ShutdownAsync().ConfigureAwait(false);
            }
        }

        [Test, Combinatorial]
        public async Task Should_DeferLateExplicitPoolDisposalUntilCreationUnwinds(
            [Values(false, true)] bool clientRoutesEnabled,
            [Values(false, true)] bool setupFails)
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var oldPool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var session = CreateWarmupSession(config, "deferred-late-explicit-retirement");
            var internalSession = (IInternalSession)session;
            var cluster = Mock.Get(internalSession.InternalCluster);
            var metadata = internalSession.InternalCluster.Metadata;
            var oldHost = internalSession.InternalCluster.AllHosts().Single();
            factory.Setup(value => value.Create(
                    oldHost, config, It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(oldPool.Object);
            internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
            metadata.RemoveHost(oldHost.Address);
            var replacement = AddHost(metadata, oldHost.Address, oldHost.HostId);
            var metricsFailure = new InvalidOperationException("old metrics retirement failed");
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Throws(metricsFailure);
            Assert.AreSame(metricsFailure, Assert.Throws<InvalidOperationException>(() =>
                internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local)));
            provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
            var creatingHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.12"), 9042), Guid.NewGuid());
            var probeHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.13"), 9042), Guid.NewGuid());
            var setupFailure = new InvalidOperationException("new pool setup failed");
            var poolFailure = new InvalidOperationException("old pool removal failed");
            var entered = 0;
            Task<IHostConnectionPool> probe = null;
            var probeCompletedDuringDisposal = false;
            oldPool.Setup(value => value.OnHostRemoved()).Throws(poolFailure);
            oldPool.Setup(value => value.Dispose()).Callback(() =>
            {
                probe = Task.Run(() => internalSession.GetOrCreateConnectionPool(probeHost, HostDistance.Local));
                probeCompletedDuringDisposal = probe.Wait(5000);
            });
            provider.Setup(value => value.Gauge(
                    It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string _, IMetric metric, Func<double?> __) =>
                {
                    if (metric is NodeMetric && Interlocked.Exchange(ref entered, 1) == 0)
                    {
                        cluster.Raise(value => value.HostRetired += null, oldHost);
                        oldPool.Verify(value => value.OnHostRemoved(), Times.Never);
                        oldPool.Verify(value => value.Dispose(), Times.Never,
                            "Late retirement must defer pool callbacks beneath a creation lock.");
                        if (setupFails)
                        {
                            throw setupFailure;
                        }
                    }
                    return Mock.Of<IDriverGauge>();
                });
            try
            {
                var observed = Assert.Throws<InvalidOperationException>(() =>
                    internalSession.GetOrCreateConnectionPool(creatingHost, HostDistance.Local));
                Assert.AreSame(setupFails ? setupFailure : poolFailure, observed);
                Assert.IsTrue(probeCompletedDuringDisposal, "Pool disposal blocked a fresh lookup on the creation lock.");
                Assert.IsNotNull(probe);
                await probe.WaitToCompleteAsync(5000).ConfigureAwait(false);
                oldPool.Verify(value => value.OnHostRemoved(), Times.Once);
                oldPool.Verify(value => value.Dispose(), Times.Once);
                var blocked = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                    internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                StringAssert.Contains("its previous metrics could not be retired", blocked.Message);
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
                oldPool.Setup(value => value.Dispose()).Callback(() => { });
                if (probe != null)
                {
                    await probe.WaitToCompleteAsync(5000).ConfigureAwait(false);
                }
            }
        }

        [Test, Combinatorial]
        public async Task Should_CloseExplicitlyRetiredPoolWhileLookupMetricsTeardownIsInProgress(
            [Values(false, true)] bool clientRoutesEnabled,
            [Values(false, true)] bool metricsFail)
        {
            var provider = CreateMetricsProviderForRemovalTests();
            var pool = new Mock<IHostConnectionPool>();
            var replacementPool = new Mock<IHostConnectionPool>();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.SetupSequence(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(pool.Object)
                .Returns(replacementPool.Object);
            var config = new TestConfigurationBuilder
            {
                MetricsProvider = provider.Object,
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var session = CreateWarmupSession(config, "in-progress-explicit-retirement");
            var internalSession = (IInternalSession)session;
            var cluster = Mock.Get(internalSession.InternalCluster);
            var metadata = internalSession.InternalCluster.Metadata;
            var oldHost = internalSession.InternalCluster.AllHosts().Single();
            internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
            metadata.RemoveHost(oldHost.Address);
            var replacement = AddHost(metadata, oldHost.Address, oldHost.HostId);
            var failure = new InvalidOperationException("in-progress metrics failure");
            provider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                .Callback(() =>
                {
                    cluster.Raise(value => value.HostRetired += null, oldHost);
                    pool.Verify(value => value.OnHostRemoved(), Times.Once);
                    pool.Verify(value => value.Dispose(), Times.Once);
                    if (metricsFail)
                    {
                        throw failure;
                    }
                });
            try
            {
                if (metricsFail)
                {
                    Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local)));
                    var blocked = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    StringAssert.Contains("its previous metrics could not be retired", blocked.Message);
                }
                else
                {
                    Assert.AreSame(replacementPool.Object,
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    Assert.AreSame(replacementPool.Object,
                        internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                    replacementPool.Verify(value => value.OnHostRemoved(), Times.Never);
                    replacementPool.Verify(value => value.Dispose(), Times.Never);
                }
                pool.Verify(value => value.OnHostRemoved(), Times.Once);
                pool.Verify(value => value.Dispose(), Times.Once);
                provider.Verify(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))), Times.Once);
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
                await session.ShutdownAsync().ConfigureAwait(false);
                pool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                provider.Setup(value => value.ShutdownMetricsBucket(It.IsAny<string>())).Callback(() => { });
            }
        }

        [Test, Combinatorial]
        public void Should_RetryPoolPublicationAfterRemovalMetricsCallback(
            [Values(false, true)] bool clientRoutesEnabled,
            [Values(false, true)] bool replacementLookup)
        {
            var metricsProvider = CreateMetricsProviderForRemovalTests();
            var oldPool = new Mock<IHostConnectionPool>();
            var replacementPool = new Mock<IHostConnectionPool>();
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.SetupSequence(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                       .Returns(oldPool.Object)
                       .Returns(replacementPool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                MetricsProvider = metricsProvider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using (var session = CreateWarmupSession(config, "removal-metrics-replacement-test"))
            {
                var internalSession = (IInternalSession)session;
                var host = internalSession.InternalCluster.AllHosts().Single();
                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local);
                internalSession.InternalCluster.Metadata.RemoveHost(host.Address);
                var replacement = AddHost(internalSession.InternalCluster.Metadata, host.Address, host.HostId);
                var callbackRan = false;
                metricsProvider.Setup(value => value.ShutdownMetricsBucket(It.Is<string>(bucket => bucket.Contains(".nodes."))))
                               .Callback(() =>
                               {
                                   if (!callbackRan)
                                   {
                                       callbackRan = true;
                                       var error = Assert.Throws<HostConnectionPoolNotEligibleException>(() =>
                                           internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                                       StringAssert.Contains("metrics are being retired", error.Message);
                                   }
                               });

                if (replacementLookup)
                {
                    // A stale-owner lookup retires the old bucket before its outer
                    // lookup can publish replacement metrics in that bucket.
                    Assert.AreSame(replacementPool.Object, internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                }
                else
                {
                    Mock.Get(internalSession.InternalCluster).Raise(value => value.HostRetired += null, host);
                }

                Assert.IsTrue(callbackRan);
                Assert.AreSame(replacementPool.Object, internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local));
                Assert.AreEqual(1, internalSession.GetPools().Count());
                Assert.IsTrue(session.GetMetrics().NodeMetrics.ContainsKey(replacement));
                poolFactory.Verify(value => value.Create(
                    It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                    It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Exactly(2));
                oldPool.Verify(value => value.Dispose(), Times.Once);
                replacementPool.Verify(value => value.Dispose(), Times.Never);
            }
            replacementPool.Verify(value => value.Dispose(), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_RejectPoolLookupAfterShutdown(bool clientRoutesEnabled)
        {
            var pool = Mock.Of<IHostConnectionPool>();
            Mock.Get(pool).Setup(value => value.Warmup()).Returns(Task.CompletedTask);
            var poolFactory = new Mock<IHostConnectionPoolFactory>();
            poolFactory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var session = CreateWarmupSession(config, "shutdown-pool-test");
            var internalSession = (IInternalSession)session;
            await internalSession.Init().ConfigureAwait(false);
            var host = internalSession.InternalCluster.AllHosts().Single();
            Assert.AreEqual(1, internalSession.GetPools().Count());

            await session.ShutdownAsync().ConfigureAwait(false);

            Assert.IsEmpty(internalSession.GetPools());
            Assert.Throws<ObjectDisposedException>(() =>
                internalSession.GetOrCreateConnectionPool(host, HostDistance.Local));
            Mock.Get(pool).Verify(value => value.Dispose(), Times.Once);
            poolFactory.Verify(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_SkipWarmupWhenShutdownFollowsHostSelection(bool clientRoutesEnabled)
        {
            var poolFactory = new Mock<IHostConnectionPoolFactory>(MockBehavior.Strict);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = poolFactory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            using var metadata = new Metadata(config);
            AddHost(metadata, new IPEndPoint(IPAddress.Loopback, 9042));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            Session session = null;
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(() =>
            {
                session.ShutdownAsync().GetAwaiter().GetResult();
                return HostDistance.Local;
            });
            using (session = new Session(cluster.Object, config, null, SerializerManager.Default, "shutdown-warmup-test"))
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    ((IInternalSession)session).Init()).ConfigureAwait(false);
                Assert.IsTrue(session.IsDisposed);
                Assert.IsEmpty(((IInternalSession)session).GetPools());
                poolFactory.VerifyNoOtherCalls();
            }
        }

        [NonParallelizable]
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Should_SkipRecoverableWarmupDiagnosticsAfterShutdown(
            bool clientRoutesEnabled, bool fatalFailure)
        {
            var warmup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception failure = fatalFailure
                ? new OutOfMemoryException("shutdown warmup failure")
                : new InvalidOperationException("shutdown warmup failure");
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.Warmup()).Returns(warmup.Task);
            pool.Setup(value => value.Dispose()).Callback(() => warmup.TrySetException(failure));
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(
                It.IsAny<Host>(), It.IsAny<Configuration>(), It.IsAny<ISerializerManager>(),
                It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>())).Returns(pool.Object);
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false)
                    : null
            }.Build();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new LoggingTests.TestTraceListener();
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Info;
            Trace.Listeners.Add(listener);
            try
            {
                using var session = CreateWarmupSession(config, "shutdown-pending-warmup-test");
                var initialization = ((IInternalSession)session).Init();
                pool.Verify(value => value.Warmup(), Times.Once);
                Assert.IsFalse(initialization.IsCompleted);

                await session.ShutdownAsync().WaitToCompleteAsync(5000).ConfigureAwait(false);

                if (fatalFailure)
                {
                    var actual = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                        initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                    Assert.AreSame(failure, actual);
                }
                else
                {
                    await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                        initialization.WaitToCompleteAsync(5000)).ConfigureAwait(false);
                }
                Assert.IsFalse(listener.Messages.Values.Any(message =>
                    message.Contains("failed to warm up") || message.Contains("failed to be warmed up")));
                pool.Verify(value => value.Dispose(), Times.Once);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        private static Mock<IDriverMetricsProvider> CreateMetricsProviderForRemovalTests()
        {
            var provider = new Mock<IDriverMetricsProvider>();
            provider.Setup(value => value.Timer(It.IsAny<string>(), It.IsAny<IMetric>())).Returns(Mock.Of<IDriverTimer>());
            provider.Setup(value => value.Meter(It.IsAny<string>(), It.IsAny<IMetric>())).Returns(Mock.Of<IDriverMeter>());
            provider.Setup(value => value.Counter(It.IsAny<string>(), It.IsAny<IMetric>())).Returns(Mock.Of<IDriverCounter>());
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                    .Returns(Mock.Of<IDriverGauge>());
            return provider;
        }

        private static IRow CreateHostInfo(Guid hostId)
        {
            return new TestHelper.DictionaryBasedRow(new Dictionary<string, object>
            {
                { "host_id", hostId },
                { "data_center", "dc1" },
                { "rack", "rack1" },
                { "release_version", "2026.1" },
                { "tokens", Array.Empty<string>() }
            });
        }

        private static Session CreateWarmupSession(Configuration config, string sessionName)
        {
            var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.AllHosts()).Returns(() => metadata.AllHosts());
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.11"), 9042), Guid.NewGuid());
            return new Session(cluster.Object, config, null, SerializerManager.Default, sessionName);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_PublishDifferentIdentityWhileOldAddressOwnerRetires(bool clientRoutesEnabled)
        {
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var provider = CreateMetricsProviderForRemovalTests();
            var factory = new Mock<IHostConnectionPoolFactory>();
            factory.Setup(value => value.Create(It.IsAny<Host>(), It.IsAny<Configuration>(),
                    It.IsAny<ISerializerManager>(), It.IsAny<IObserverFactory>(), It.IsAny<TokenFactory>()))
                .Returns(() => Mock.Of<IHostConnectionPool>());
            var config = new TestConfigurationBuilder
            {
                HostConnectionPoolFactory = factory.Object,
                MetricsProvider = provider.Object,
                ClientRoutesOptions = clientRoutesEnabled
                    ? new ClientRoutesOptions(new[] { new ClientRouteProxy("connection-a") }, 9042, false) : null
            }.Build();
            using var timer = config.Timer;
            using var metadata = new Metadata(config);
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            using var session = new Session(cluster.Object, config, null, SerializerManager.Default, "identity-retirement");
            var internalSession = (IInternalSession)session;
            var oldHost = AddHost(metadata, new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042));
            var oldPool = internalSession.GetOrCreateConnectionPool(oldHost, HostDistance.Local);
            var oldBucket = "identity-retirement.nodes." + oldHost.MetricKey;
            var activeBuckets = new HashSet<string> { oldBucket };
            provider.Setup(value => value.Gauge(It.IsAny<string>(), It.IsAny<IMetric>(), It.IsAny<Func<double?>>()))
                .Returns((string bucket, IMetric _, Func<double?> __) =>
                {
                    lock (activeBuckets)
                    {
                        activeBuckets.Add(bucket);
                    }
                    return Mock.Of<IDriverGauge>();
                });
            provider.Setup(value => value.ShutdownMetricsBucket(oldBucket)).Callback(() =>
            {
                started.Set();
                Assert.IsTrue(release.Wait(5000));
                lock (activeBuckets)
                {
                    activeBuckets.Remove(oldBucket);
                }
            });
            metadata.RemoveHost(oldHost);
            var replacement = AddHost(metadata, oldHost.Address);
            var removal = Task.Run(() => cluster.Raise(value => value.HostRetired += null, oldHost));
            IHostConnectionPool replacementPool;
            try
            {
                Assert.IsTrue(started.Wait(5000));
                replacementPool = await Task.Run(() => internalSession.GetOrCreateConnectionPool(replacement, HostDistance.Local))
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreNotSame(oldPool, replacementPool);
                Assert.IsFalse(removal.IsCompleted);
            }
            finally
            {
                release.Set();
                await removal.WaitToCompleteAsync(5000).ConfigureAwait(false);
            }
            Assert.IsTrue(activeBuckets.Contains("identity-retirement.nodes." + replacement.MetricKey));
            Assert.IsFalse(activeBuckets.Contains(oldBucket));
            Assert.AreSame(replacementPool, internalSession.GetExistingPool(replacement));
            Mock.Get(oldPool).Verify(value => value.Dispose(), Times.Once);
            Mock.Get(replacementPool).Verify(value => value.Dispose(), Times.Never);
        }

        private static Host AddHost(Metadata metadata, IPEndPoint address, Guid? hostId = null)
        {
            if (hostId == null && metadata.GetHost(address) is Host existing)
            {
                return existing;
            }
            var id = hostId ?? Guid.NewGuid();
            return metadata.AddOrUpdateHost(id, address, null, CreateHostInfo(id));
        }

        private sealed class ConsumedWarmupTraceListener : LoggingTests.TestTraceListener
        {
            private readonly bool _throwFromDiagnostic;
            private readonly Action<string> _onMessage;

            public ConsumedWarmupTraceListener(bool throwFromDiagnostic, Action<string> onMessage = null)
            {
                _throwFromDiagnostic = throwFromDiagnostic;
                _onMessage = onMessage;
            }

            public override void WriteLine(string message)
            {
                base.WriteLine(message);
                _onMessage?.Invoke(message);
                if (_throwFromDiagnostic && message.Contains("initial warmup failure at "))
                {
                    throw new InvalidOperationException("warmup diagnostic sink failed");
                }
            }
        }
    }
}
