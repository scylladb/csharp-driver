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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Cassandra.Connections;
using Cassandra.Connections.Control;
using Cassandra.ExecutionProfiles;
using Cassandra.Observers.Abstractions;
using Cassandra.Observers.Null;
using Cassandra.Observers.RequestTracker;
using Cassandra.Requests;
using Cassandra.Responses;
using Cassandra.Serialization;
using Cassandra.SessionManagement;
using Cassandra.Tests.Requests;
using Moq;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Cassandra.Tests
{
    [TestFixture]
    public class RequestExecutionTests
    {
        [TestCase(12, false, TraceLevel.Off)]
        [TestCase(24, false, TraceLevel.Off)]
        [TestCase(12, false, TraceLevel.Verbose)]
        [TestCase(24, false, TraceLevel.Verbose)]
        [TestCase(4, true, TraceLevel.Off)]
        [TestCase(4, true, TraceLevel.Verbose)]
        [TestCase(12, true, TraceLevel.Off)]
        [TestCase(24, true, TraceLevel.Off)]
        [TestCase(12, true, TraceLevel.Verbose)]
        [TestCase(24, true, TraceLevel.Verbose)]
        [NonParallelizable]
        public async Task Should_BoundSuccessTrackerAggregateClassification(int depth, bool fatal, TraceLevel level)
        {
            Exception graph = fatal ? new OutOfMemoryException("fatal success tracker")
                : new InvalidOperationException("ordinary success tracker");
            if (fatal && depth >= 12)
            {
                graph = new AggregateException(graph, new InvalidOperationException("supplemental success tracker cause"));
            }

            for (var i = 0; i < depth; i++)
            {
                graph = new AggregateException(graph, graph);
            }

            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(new[] { new RoutingTarget(host, null) });
            var config = new TestConfigurationBuilder { Policies = new Cassandra.Policies(policy.Object, null, null) }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(HostDistance.Local);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var sent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(It.IsAny<IRequest>(), It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>(
                    (_, __, callback, ___, ____) => sent.TrySetResult(callback))
                .ReturnsAsync((OperationState)null);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(It.IsAny<IDictionary<IPEndPoint, Exception>>(),
                    It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1)).ReturnsAsync(connection.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var tracker = new Mock<IRequestTracker>();
            tracker.Setup(value => value.OnSuccessAsync(It.IsAny<SessionRequestInfo>())).Returns(Task.FromException(graph));
            tracker.Setup(value => value.OnNodeSuccessAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()))
                .Returns(Task.CompletedTask);
            var observer = new RequestTrackerObserver(tracker.Object);
            var info = new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                info, config.DefaultRequestOptions, observer);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Task<RowSet> result = null;
            Task completion = null;
            Diagnostics.CassandraTraceSwitch.Level = level;
            Trace.Listeners.Add(listener);
            try
            {
                result = handler.SendAsync(CancellationToken.None);
                var callback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var response = new ProxyResultResponse(ResultResponse.ResultResponseKind.Void);
                Utils.IsFatalException(new AggregateException(new InvalidOperationException()));
                var before = GC.GetAllocatedBytesForCurrentThread();
                completion = callback(null, response);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.IsTrue(completion.IsCompleted, "The completed tracker callback must be measured on this thread.");
                if (fatal)
                {
                    Assert.AreSame(graph, await Assert.CatchAsync(() => completion.WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else
                {
                    await completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                Assert.Less(allocated, 256 * 1024, "Shared tracker aggregates must have bounded classification and diagnostic rendering.");
                Assert.IsNotNull(await result.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                var diagnostics = listener.Messages.Values
                    .Where(message => message.Contains("Request consumed a fatal execution failure")).ToArray();
                Assert.AreEqual(fatal && level >= TraceLevel.Error ? 1 : 0, diagnostics.Length);
                if (diagnostics.Length != 0)
                {
                    StringAssert.Contains(host.Address.ToString(), diagnostics[0]);
                    StringAssert.Contains("fatal success tracker", diagnostics[0]);
                    if (depth >= 12)
                    {
                        StringAssert.Contains("supplemental success tracker cause", diagnostics[0]);
                    }
                }

                tracker.Verify(value => value.OnSuccessAsync(It.IsAny<SessionRequestInfo>()), Times.Once);
                tracker.Verify(value => value.OnErrorAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<Exception>()), Times.Never);
            }
            finally
            {
                try
                {
                    if (result != null)
                    {
                        if (completion == null)
                        {
                            var callback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            completion = callback(null, new ProxyResultResponse(ResultResponse.ResultResponseKind.Void));
                        }

                        await completion.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        await result.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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

        [TestCase("thrown-acquisition", TraceLevel.Verbose, false)]
        [TestCase("recovered", TraceLevel.Verbose, false)]
        [TestCase("recovered", TraceLevel.Verbose, true)]
        [TestCase("recovered", TraceLevel.Warning, false)]
        [TestCase("all-failed", TraceLevel.Verbose, false)]
        [TestCase("first-success", TraceLevel.Verbose, false)]
        [TestCase("fatal-diagnostic", TraceLevel.Verbose, true)]
        [TestCase("later-error", TraceLevel.Verbose, false)]
        [TestCase("later-error", TraceLevel.Verbose, true)]
        [TestCase("external-timeout", TraceLevel.Verbose, false)]
        [TestCase("caller-cancelled", TraceLevel.Verbose, false)]
        [TestCase("fatal-terminal-oom", TraceLevel.Verbose, false)]
        [TestCase("fatal-terminal-oom", TraceLevel.Verbose, true)]
        [TestCase("fatal-terminal-bad-image", TraceLevel.Verbose, false)]
        [TestCase("fatal-terminal-bad-image", TraceLevel.Verbose, true)]
        [TestCase("fatal-terminal-aggregate", TraceLevel.Verbose, false)]
        [TestCase("fatal-terminal-aggregate", TraceLevel.Verbose, true)]
        [TestCase("late-acquisition", TraceLevel.Verbose, false)]
        [TestCase("init-fatal-oom", TraceLevel.Verbose, false)]
        [TestCase("init-fatal-oom", TraceLevel.Verbose, true)]
        [TestCase("init-fatal-bad-image", TraceLevel.Verbose, false)]
        [TestCase("init-fatal-bad-image", TraceLevel.Verbose, true)]
        [TestCase("init-fatal-aggregate", TraceLevel.Verbose, false)]
        [TestCase("init-fatal-aggregate", TraceLevel.Verbose, true)]
        [TestCase("init-recovered", TraceLevel.Verbose, false)]
        [TestCase("init-all-failed", TraceLevel.Verbose, false)]
        [TestCase("init-later-error", TraceLevel.Verbose, false)]
        [TestCase("recovered-composite", TraceLevel.Verbose, false)]
        [TestCase("all-failed-composite", TraceLevel.Verbose, false)]
        [TestCase("later-error-composite", TraceLevel.Verbose, false)]
        [TestCase("init-recovered-composite", TraceLevel.Verbose, false)]
        [TestCase("init-all-failed-composite", TraceLevel.Verbose, false)]
        [TestCase("init-later-error-composite", TraceLevel.Verbose, false)]
        [TestCase("inline-response", TraceLevel.Verbose, false)]
        [TestCase("inline-response", TraceLevel.Verbose, true)]
        [TestCase("inline-fatal-diagnostic", TraceLevel.Verbose, true)]
        [TestCase("recovered", TraceLevel.Info, false)]
        [NonParallelizable]
        public async Task Should_ReportConsumedConnectionFailuresAfterRequestRecovery(
            string scenario, TraceLevel traceLevel, bool throwFromDiagnostic)
        {
            var composite = scenario.EndsWith("-composite");
            scenario = scenario.Replace("-composite", "");
            var hosts = new[]
            {
                new Host(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9042), contactPoint: null),
                new Host(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), contactPoint: null)
            };
            Exception preferredFailure = scenario == "thrown-acquisition"
                ? new SocketException((int)SocketError.ConnectionReset)
                : new InvalidOperationException("initial foreground connection failed");
            var superseded = new InvalidOperationException("superseded route cause");
            var unresolved = new InvalidOperationException("unresolved backup DNS");
            Exception failure = composite
                ? new ConnectionFailure(preferredFailure, new[] { superseded }, new[] { unresolved })
                : preferredFailure;
            Exception terminalError = (scenario == "fatal-terminal-oom" || scenario == "init-fatal-oom") ? new OutOfMemoryException("Original fatal request")
                : (scenario == "fatal-terminal-bad-image" || scenario == "init-fatal-bad-image") ? new BadImageFormatException("Original fatal request")
                : (scenario == "fatal-terminal-aggregate" || scenario == "init-fatal-aggregate") ? new AggregateException(new OutOfMemoryException("Original fatal request"))
                : new InvalidQueryException("query failed after connection failover");
            var acquisitionStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquisitionResult = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(hosts.Select(host => new RoutingTarget(host, null)));
            var config = new TestConfigurationBuilder
            {
                Policies = new Cassandra.Policies(policy.Object, null, null)
            }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var sent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>(
                    (_, __, callback, ___, ____) =>
                    {
                        sent.TrySetResult(callback);
                        if (scenario.StartsWith("inline-"))
                        {
                            callback(null, new ProxyResultResponse(ResultResponse.ResultResponseKind.Void))
                                .WaitAsync(TimeSpan.FromSeconds(5))
                                .GetAwaiter().GetResult();
                        }
                    })
                .ReturnsAsync((OperationState)null);
            for (var i = 0; i < hosts.Length; i++)
            {
                var host = hosts[i];
                var fails = scenario == "all-failed" || scenario == "init-all-failed" || (i == 0 && scenario != "first-success");
                var pool = new Mock<IHostConnectionPool>();
                pool.Setup(value => value.GetConnectionFromHostAsync(
                        It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(),
                        It.IsAny<RoutingKey>(), -1))
                    .Returns<IDictionary<IPEndPoint, Exception>, Func<string>, RoutingKey, int>((tried, _, __, ___) =>
                    {
                        if (fails)
                        {
                            tried[host.Address] = failure;
                            if (scenario == "late-acquisition")
                            {
                                acquisitionStarted.TrySetResult(true);
                                return acquisitionResult.Task;
                            }

                            return scenario == "thrown-acquisition"
                                ? Task.FromException<IConnection>(preferredFailure)
                                : Task.FromResult<IConnection>(null);
                        }

                        return scenario == "init-later-error" || scenario.StartsWith("init-fatal-")
                            ? Task.FromException<IConnection>(terminalError)
                            : Task.FromResult(connection.Object);
                    });
                session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            }

            var serializer = SerializerManager.Default.GetCurrentSerializer();
            var statement = new SimpleStatement("SELECT * FROM table1");
            var handler = new RequestHandler(
                session.Object, serializer,
                new QueryRequest(serializer, statement.QueryString, QueryProtocolOptions.Default, false, null),
                new SessionRequestInfo(statement, null), config.DefaultRequestOptions, NullRequestObserver.Instance);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(throwFromDiagnostic, scenario.Contains("fatal-diagnostic") || scenario.StartsWith("fatal-terminal-") || scenario.StartsWith("init-fatal-"));
            Task<RowSet> responseTask = null;
            using var cancellation = new CancellationTokenSource();
            Diagnostics.CassandraTraceSwitch.Level = traceLevel;
            Trace.Listeners.Add(listener);
            try
            {
                if (scenario.StartsWith("init-"))
                {
                    var connectionTask = handler.GetNextConnectionAsync(new Dictionary<IPEndPoint, Exception>())
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    if (scenario == "init-all-failed")
                    {
                        var error = await Assert.ThrowsAsync<NoHostAvailableException>(() => connectionTask);
                        Assert.AreSame(preferredFailure, error.Errors[hosts[0].Address]);
                        Assert.AreSame(preferredFailure, error.Errors[hosts[1].Address]);
                    }
                    else if (scenario == "init-later-error" || scenario.StartsWith("init-fatal-"))
                    {
                        var error = await Assert.CatchAsync(() => connectionTask);
                        Assert.AreSame(terminalError, error);
                    }
                    else
                    {
                        Assert.AreSame(connection.Object, await connectionTask.ConfigureAwait(false));
                    }
                }
                else
                {
                    responseTask = handler.SendAsync(scenario == "caller-cancelled" ? cancellation.Token : CancellationToken.None);
                    if (scenario == "late-acquisition")
                    {
                        await acquisitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        await handler.SetCompletedAsync(terminalError).ConfigureAwait(false);
                        acquisitionResult.TrySetResult(null);
                        await listener.Reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        var error = await Assert.ThrowsAsync<InvalidQueryException>(
                            () => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                        Assert.AreSame(terminalError, error);
                    }
                    else if (scenario == "all-failed")
                    {
                        var error = await Assert.ThrowsAsync<NoHostAvailableException>(
                            () => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                        Assert.AreSame(preferredFailure, error.Errors[hosts[0].Address]);
                        Assert.AreSame(preferredFailure, error.Errors[hosts[1].Address]);
                    }
                    else
                    {
                        if (!scenario.StartsWith("inline-"))
                        {
                            var callback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("Request consumed")));
                            if (scenario == "caller-cancelled")
                            {
                                cancellation.Cancel();
                            }
                            else if (scenario == "external-timeout" || scenario.StartsWith("fatal-terminal-"))
                            {
                                await handler.SetCompletedAsync(terminalError).ConfigureAwait(false);
                            }
                            else
                            {
                                await callback(
                                        scenario == "later-error" ? RequestError.CreateClientError(terminalError, false) : null,
                                        new ProxyResultResponse(ResultResponse.ResultResponseKind.Void))
                                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            }
                        }

                        if (scenario == "caller-cancelled")
                        {
                            var error = await Assert.CatchAsync<OperationCanceledException>(
                                () => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                            Assert.AreEqual(cancellation.Token, error.CancellationToken);
                            await listener.Reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                        else if (scenario.StartsWith("fatal-terminal-"))
                        {
                            var error = await Assert.CatchAsync(() => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                            Assert.AreSame(terminalError, error);
                        }
                        else if (scenario == "later-error" || scenario == "external-timeout")
                        {
                            var error = await Assert.ThrowsAsync<InvalidQueryException>(
                                () => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                            Assert.AreSame(terminalError, error);
                        }
                        else if (scenario.Contains("fatal-diagnostic"))
                        {
                            var error = await Assert.ThrowsAsync<OutOfMemoryException>(
                                () => responseTask.WaitAsync(TimeSpan.FromSeconds(5)));
                            Assert.AreSame(listener.Failure, error);
                        }
                        else
                        {
                            var result = await responseTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            CollectionAssert.AreEquivalent(
                                scenario == "first-success" ? new[] { hosts[0].Address } : hosts.Select(host => host.Address),
                                result.Info.TriedHosts);
                        }
                    }
                }

                var diagnostics = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                var expected = scenario != "all-failed" && scenario != "init-all-failed" && scenario != "first-success" && traceLevel >= TraceLevel.Verbose ? 1 : 0;
                Assert.AreEqual(expected, diagnostics.Length);
                if (expected != 0)
                {
                    Assert.IsTrue(diagnostics[0].Contains(preferredFailure.Message));
                    Assert.IsTrue(diagnostics[0].Contains(hosts[0].Address.ToString()));
                    if (composite)
                    {
                        Assert.IsTrue(diagnostics[0].Contains(superseded.Message));
                        Assert.IsTrue(diagnostics[0].Contains(unresolved.Message));
                    }
                }
            }
            finally
            {
                acquisitionResult.TrySetResult(null);
                try
                {
                    if (sent.Task.IsCompletedSuccessfully && responseTask?.IsCompleted == false)
                    {
                        var callback = await sent.Task.ConfigureAwait(false);
                        await callback(null, new ProxyResultResponse(ResultResponse.ResultResponseKind.Void))
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }

                    if (responseTask != null)
                    {
                        await responseTask.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        [NonParallelizable]
        public async Task Should_DeferSpeculativeConnectionDiagnosticsUntilTheRequestCompletes(bool sharedCause, bool requestSucceeds)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var winningHost = new Host(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9042), contactPoint: null);
            var firstFailure = new InvalidOperationException("first speculative connection failure");
            var failures = new[]
            {
                firstFailure,
                sharedCause ? firstFailure : new InvalidOperationException("last speculative connection failure")
            };
            var releases = new[]
            {
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var bothStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquisitions = 0;
            async Task<IConnection> Acquire(IDictionary<IPEndPoint, Exception> triedHosts)
            {
                var index = Interlocked.Increment(ref acquisitions) - 1;
                if (index == 1)
                {
                    bothStarted.TrySetResult(true);
                }

                await releases[index].Task.ConfigureAwait(false);
                triedHosts[host.Address] = failures[index];
                return null;
            }

            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns((requestSucceeds ? new[] { host, host, winningHost } : new[] { host, host }).Select(value => new RoutingTarget(value, null)));
            var config = new TestConfigurationBuilder
            {
                Policies = new Cassandra.Policies(policy.Object, null, null,
                    new ConstantSpeculativeExecutionPolicy(1, 1), null, null)
            }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(
                    It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1))
                .Returns<IDictionary<IPEndPoint, Exception>, Func<string>, RoutingKey, int>((tried, _, __, ___) => Acquire(tried));
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var winningResponse = new TaskCompletionSource<Func<IRequestError, Response, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(It.IsAny<IRequest>(), It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>((_, __, callback, ___, ____) => winningResponse.TrySetResult(callback))
                .ReturnsAsync((OperationState)null);
            var winningPool = new Mock<IHostConnectionPool>();
            winningPool.Setup(value => value.GetConnectionFromHostAsync(It.IsAny<IDictionary<IPEndPoint, Exception>>(),
                    It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1)).ReturnsAsync(connection.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(winningHost, HostDistance.Local)).Returns(winningPool.Object);
            var statement = new SimpleStatement("SELECT * FROM table1").SetIdempotence(true);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(statement, null), config.DefaultRequestOptions, NullRequestObserver.Instance);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Task<RowSet> response = null;
            Task winningCompletion = null;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                response = handler.SendAsync(CancellationToken.None);
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                releases[0].TrySetResult(true);
                if (requestSucceeds)
                {
                    var callback = await winningResponse.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    releases[1].TrySetResult(true);
                    await listener.SpeculativeExecutionExhausted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("Request consumed")));
                    winningCompletion = callback(null, new ProxyResultResponse(ResultResponse.ResultResponseKind.Void));
                    await winningCompletion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.IsNotNull(await response.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                }
                else
                {
                    await listener.SpeculativeExecutionExhausted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("Request consumed")));
                    releases[1].TrySetResult(true);
                    var error = await Assert.ThrowsAsync<NoHostAvailableException>(() => response.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.AreSame(failures[1], error.Errors[host.Address]);
                }

                var diagnostics = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(requestSucceeds ? sharedCause ? 1 : 2 : sharedCause ? 0 : 1, diagnostics.Length);
                if (!sharedCause)
                {
                    Assert.IsTrue(diagnostics.Any(message => message.Contains(firstFailure.Message)));
                    Assert.AreEqual(requestSucceeds, diagnostics.Any(message => message.Contains(failures[1].Message)));
                }
            }
            finally
            {
                foreach (var release in releases)
                {
                    release.TrySetResult(true);
                }

                try
                {
                    if (response != null)
                    {
                        if (requestSucceeds)
                        {
                            if (winningCompletion == null)
                            {
                                var callback = await winningResponse.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                winningCompletion = callback(null, new ProxyResultResponse(ResultResponse.ResultResponseKind.Void));
                            }

                            await winningCompletion.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }

                        await response.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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

        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        [NonParallelizable]
        public async Task Should_RetainCompletionCausesAcrossLateRecorders(
            bool concurrent, bool fatalDiagnostic, bool originalFatal)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var filtered = new InvalidOperationException("Cause initially included in the request result");
            var consumed = new InvalidOperationException("Consumed failure that invokes a late recorder");
            Exception selected = originalFatal ? new OutOfMemoryException("Original fatal result", filtered)
                : new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = filtered });
            var diagnosticFailure = new OutOfMemoryException("Fatal completion diagnostic");
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null), config.DefaultRequestOptions, NullRequestObserver.Instance);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            var reentered = 0;
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed") && message.Contains(consumed.Message) &&
                    Interlocked.Exchange(ref reentered, 1) == 0)
                {
                    if (concurrent)
                    {
                        Task.Run(() => handler.RecordConnectionFailure(host, filtered))
                            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    }
                    else
                    {
                        handler.RecordConnectionFailure(host, filtered);
                    }

                    if (fatalDiagnostic)
                    {
                        throw diagnosticFailure;
                    }
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                handler.RecordConnectionFailure(host, consumed);
                handler.RecordConnectionFailure(host, filtered);
                Assert.IsTrue(await handler.SetCompletedAsync(selected).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                var result = await Assert.CatchAsync(() => resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreSame(fatalDiagnostic && !originalFatal ? diagnosticFailure : selected, result);
                Assert.AreEqual(1, reentered);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(1, messages.Count(message => message.Contains(consumed.Message)));
                Assert.AreEqual(fatalDiagnostic && !originalFatal ? 1 : 0,
                    messages.Count(message => message.Contains(filtered.Message)));
                handler.RecordConnectionFailure(host, filtered);
                Assert.AreEqual(messages.Length, listener.Messages.Values.Count(message => message.Contains("Request consumed")),
                    "Late duplicate recording must retain the final result filter and observation identity.");
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase("success", true, false)]
        [TestCase("ordinary", true, false)]
        [TestCase("success", true, true)]
        [TestCase("ordinary", true, true)]
        [TestCase("success", false, false)]
        [TestCase("ordinary", false, false)]
        [TestCase("fatal", true, false)]
        [TestCase("fatal", false, false)]
        [TestCase("observer-fatal", true, true)]
        [TestCase("observer-fatal", false, true)]
        [NonParallelizable]
        public async Task Should_PreserveDeferredResponseDiagnosticFailure(string outcome, bool fatalDiagnostic, bool asyncObserver)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var consumed = new InvalidOperationException("Consumed failure queued by the response observer");
            var observerFailure = new OutOfMemoryException("Original fatal response observer");
            Exception selectedError = outcome == "fatal" ? new OutOfMemoryException("Original fatal response")
                : outcome == "ordinary" ? new InvalidQueryException("Original ordinary response") : null;
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            RequestHandler handler = null;
            async Task RecordAsync()
            {
                if (asyncObserver)
                {
                    await Task.Yield();
                }

                handler.RecordConnectionFailure(host.Address, consumed);
                if (outcome == "observer-fatal")
                {
                    throw observerFailure;
                }
            }

            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestSuccessAsync(It.IsAny<SessionRequestInfo>())).Returns(RecordAsync);
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>())).Returns(RecordAsync);
            var requestInfo = new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null);
            handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                requestInfo, config.DefaultRequestOptions, observer.Object);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            var sent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>(
                    (_, __, callback, ___, ____) => sent.TrySetResult(callback))
                .ReturnsAsync((OperationState)null);
            var execution = new RequestExecution(handler, session.Object, Mock.Of<IRequest>(), observer.Object, requestInfo);
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(execution, connection.Object);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, fatalDiagnostic);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                var callbackMethod = typeof(RequestExecution).GetMethod("HandleResponseAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var callback = (Func<IRequestError, Response, NodeRequestInfo, Task>)callbackMethod.CreateDelegate(
                    typeof(Func<IRequestError, Response, NodeRequestInfo, Task>), execution);
                await ((Task)typeof(RequestExecution).GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(execution, new object[] { Mock.Of<IRequest>(), host, callback })).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var responseCallback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var responseTask = responseCallback(selectedError == null ? null : RequestError.CreateClientError(selectedError, false),
                    selectedError == null ? new ProxyResultResponse(ResultResponse.ResultResponseKind.Void) : null);
                var propagates = fatalDiagnostic && outcome != "fatal";
                if (outcome == "observer-fatal")
                {
                    Assert.AreSame(observerFailure, await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                        responseTask.WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else if (propagates)
                {
                    Assert.AreSame(listener.Failure, await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                        responseTask.WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else
                {
                    await responseTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                // Result publication survives observer failures; the callback still retains the original fatal error.
                if (selectedError == null)
                {
                    Assert.IsNotNull(await resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                }
                else
                {
                    Assert.AreSame(selectedError, await Assert.CatchAsync(() => resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5))));
                }

                Assert.AreEqual(1, listener.Messages.Values.Count(message =>
                    message.Contains("Request consumed a failure to obtain") && message.Contains(consumed.Message)));
                Assert.AreEqual(propagates || outcome == "observer-fatal" ? 1 : 0, listener.Messages.Values.Count(message =>
                    message.Contains("Request consumed a fatal execution failure") &&
                    message.Contains(outcome == "observer-fatal" ? observerFailure.Message : listener.Failure.Message)));
                Assert.IsFalse(await handler.SetCompletedAsync(new InvalidOperationException("Duplicate completion")).ConfigureAwait(false));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase("schema-success", false, false)]
        [TestCase("schema-success", false, true)]
        [TestCase("schema-success", true, false)]
        [TestCase("schema-success", true, true)]
        [TestCase("schema-ordinary", false, false)]
        [TestCase("schema-ordinary", false, true)]
        [TestCase("schema-ordinary", true, false)]
        [TestCase("schema-ordinary", true, true)]
        [TestCase("schema-fatal", false, false)]
        [TestCase("schema-fatal", false, true)]
        [TestCase("schema-fatal", true, false)]
        [TestCase("schema-fatal", true, true)]
        [TestCase("direct", false, false)]
        [TestCase("direct", false, true)]
        [TestCase("direct", true, false)]
        [TestCase("direct", true, true)]
        [NonParallelizable]
        public async Task Should_CompleteAndDrainDiagnosticsAfterOrdinaryAbortFailure(
            string entry, bool asyncAbort, bool fatalDiagnostic)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var queuedFailure = new InvalidOperationException("Queued acquisition before ordinary abort");
            var lateFailure = new InvalidOperationException("Late acquisition after ordinary abort");
            var abortFailure = new InvalidOperationException("Ordinary node abort observer failure");
            var diagnosticFailure = new OutOfMemoryException("Fatal diagnostic after ordinary abort");
            Exception actionFailure = entry == "schema-fatal"
                ? new OutOfMemoryException("Selected fatal schema action")
                : entry == "schema-ordinary"
                    ? new InvalidQueryException("Selected ordinary schema action")
                    : null;
            var initialError = actionFailure ?? abortFailure;
            var expectedError = fatalDiagnostic && entry != "schema-fatal" ? diagnosticFailure : actionFailure;
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(new[] { new RoutingTarget(host, null) });
            var config = new TestConfigurationBuilder { Policies = new Cassandra.Policies(policy.Object, null, null) }.Build();
            using var metadata = new Metadata(config);
            metadata.AddHost(host.Address);
            var control = new Mock<IControlConnection>();
            control.Setup(value => value.HandleSchemaChangeEvent(It.IsAny<SchemaChangeEventArgs>(), true))
                .Returns(() => actionFailure == null ? Task.CompletedTask : Task.FromException(actionFailure));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.GetControlConnection()).Returns(control.Object);
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(HostDistance.Local);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var abortEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var abortRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var abortExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task AbortAfterReleaseAsync()
            {
                try
                {
                    await abortRelease.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    throw abortFailure;
                }
                finally
                {
                    abortExited.TrySetResult(true);
                }
            }

            Task AbortAsync()
            {
                abortEntered.TrySetResult(true);
                if (asyncAbort)
                {
                    return AbortAfterReleaseAsync();
                }

                abortExited.TrySetResult(true);
                throw abortFailure;
            }

            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestSuccessAsync(It.IsAny<SessionRequestInfo>())).Returns(Task.CompletedTask);
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>()))
                .Returns(Task.CompletedTask);
            observer.Setup(value => value.OnNodeRequestAbortedAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()))
                .Returns(AbortAsync);
            var sent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(),
                    It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(),
                    It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>(
                    (_, __, callback, ___, ____) => sent.TrySetResult(callback))
                .ReturnsAsync((OperationState)null);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(
                    It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1))
                .ReturnsAsync(connection.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var serializer = SerializerManager.Default.GetCurrentSerializer();
            var statement = new SimpleStatement("CREATE KEYSPACE ordinary_abort_diagnostic");
            statement.SetIdempotence(true);
            var handler = new RequestHandler(
                session.Object,
                serializer,
                new QueryRequest(serializer, statement.QueryString, QueryProtocolOptions.Default, false, null),
                new SessionRequestInfo(statement, null),
                config.DefaultRequestOptions,
                observer.Object);
            handler.OnNewNodeExecution(new NodeRequestInfo(host, null));
            using var body = new MemoryStream();
            var writer = new FrameWriter(body, serializer, false);
            writer.WriteString("UPDATED");
            writer.WriteString("KEYSPACE");
            writer.WriteString("ordinary_abort_diagnostic");
            body.Position = 0;
            var response = new ProxyResultResponse(
                ResultResponse.ResultResponseKind.SchemaChange,
                new OutputSchemaChange(new FrameReader(body, serializer, false), null));
            var lateReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed a failure to obtain") && message.Contains(lateFailure.Message))
                {
                    lateReported.TrySetResult(true);
                }

                if (message.Contains("Request consumed a failure to obtain") && message.Contains(queuedFailure.Message))
                {
                    throw fatalDiagnostic ? diagnosticFailure : new InvalidOperationException("Ordinary diagnostic listener failure");
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            Task<RowSet> resultTask = null;
            Task completion = null;
            var lateFailureRecorded = false;
            try
            {
                handler.RecordConnectionFailure(host.Address, new AggregateException(initialError));
                handler.RecordConnectionFailure(host.Address, queuedFailure);
                handler.RecordConnectionFailure(host.Address, queuedFailure);
                resultTask = handler.SendAsync(CancellationToken.None);
                var callback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                completion = entry == "direct"
                    ? handler.SetCompletedAsync(new RowSet(), (Func<Task>)null)
                    : callback(null, response);
                await abortEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (asyncAbort)
                {
                    Assert.IsFalse(resultTask.IsCompleted, "The abort observer is still held by its explicit gate.");
                    Assert.IsFalse(listener.Messages.Values.Any(message => message.Contains("Request consumed")));
                }

                abortRelease.TrySetResult(true);
                await abortExited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (entry == "direct")
                {
                    Assert.AreSame(abortFailure, await Assert.ThrowsAsync<InvalidOperationException>(
                        () => completion.WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else
                {
                    await completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                if (expectedError == null)
                {
                    Assert.IsNotNull(await resultTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                }
                else
                {
                    Assert.AreSame(expectedError,
                        await Assert.CatchAsync(() => resultTask.WaitAsync(TimeSpan.FromSeconds(5))).ConfigureAwait(false),
                        "An ordinary abort must preserve the selected action outcome, subject to fatal diagnostic priority.");
                }

                handler.RecordConnectionFailure(host.Address, queuedFailure);
                lateFailureRecorded = true;
                handler.RecordConnectionFailure(host.Address, lateFailure);
                handler.RecordConnectionFailure(host.Address, lateFailure);
                if (expectedError != null)
                {
                    handler.RecordConnectionFailure(host.Address, new AggregateException(expectedError));
                }

                await lateReported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(1, messages.Count(message => message.Contains(queuedFailure.Message)));
                Assert.AreEqual(1, messages.Count(message => message.Contains(lateFailure.Message)));
                if (expectedError != null)
                {
                    Assert.AreEqual(0, messages.Count(message => message.Contains(expectedError.Message)),
                        "The actual returned cause must not be repeated, including inside a late aggregate.");
                }

                if (!ReferenceEquals(initialError, expectedError))
                {
                    Assert.AreEqual(
                        1,
                        messages.Count(message => message.Contains(initialError.Message)),
                        "A cause displaced by a fatal diagnostic is now consumed and must be retained.");
                }

                if (expectedError == null)
                {
                    observer.Verify(value => value.OnRequestSuccessAsync(It.IsAny<SessionRequestInfo>()), Times.Once);
                }
                else
                {
                    observer.Verify(value => value.OnRequestFailureAsync(expectedError, It.IsAny<SessionRequestInfo>()), Times.Once);
                }

                control.Verify(
                    value => value.HandleSchemaChangeEvent(It.IsAny<SchemaChangeEventArgs>(), true),
                    entry == "direct" ? Times.Never() : Times.Once());
                Assert.IsFalse(await handler.SetCompletedAsync(new InvalidOperationException("Duplicate completion"))
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            }
            finally
            {
                try
                {
                    abortRelease.TrySetResult(true);
                    if (completion != null)
                    {
                        // Abort callback exit precedes request completion and its diagnostic drains.
                        await completion.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        await resultTask.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        if (lateFailureRecorded)
                        {
                            handler.RecordConnectionFailure(host.Address, lateFailure);
                            await lateReported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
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

        [TestCase("success", true, false, false)]
        [TestCase("success", true, true, false)]
        [TestCase("success", true, false, true)]
        [TestCase("success", true, true, true)]
        [TestCase("ordinary", true, false, false)]
        [TestCase("ordinary", true, true, false)]
        [TestCase("success", false, false, false)]
        [TestCase("success", false, true, false)]
        [TestCase("fatal", true, false, false)]
        [TestCase("fatal", true, true, false)]
        [TestCase("observer-fatal", true, false, false)]
        [TestCase("observer-fatal", true, true, true)]
        [TestCase("abort-fatal", true, false, false)]
        [TestCase("abort-fatal", true, true, true)]
        [NonParallelizable]
        public async Task Should_ReportFatalDiagnosticsFromDetachedSchemaCompletion(
            string outcome, bool fatalDiagnostic, bool asyncObserver, bool throwFromError)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var consumed = new InvalidOperationException("Connection failure deferred by schema completion");
            var observerFailure = new OutOfMemoryException("Original fatal schema result observer");
            var diagnosticFailure = new OutOfMemoryException("Fatal schema completion diagnostic");
            Exception selectedError = outcome == "fatal" ? new OutOfMemoryException("Returned fatal schema action")
                : outcome == "ordinary" ? new InvalidQueryException("Returned ordinary schema action") : null;
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(new[] { new RoutingTarget(host, null) });
            var config = new TestConfigurationBuilder { Policies = new Cassandra.Policies(policy.Object, null, null) }.Build();
            using var metadata = new Metadata(config);
            metadata.AddHost(host.Address);
            var control = new Mock<IControlConnection>();
            control.Setup(value => value.HandleSchemaChangeEvent(It.IsAny<SchemaChangeEventArgs>(), true))
                .Returns(() => selectedError == null ? Task.CompletedTask : Task.FromException(selectedError));
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.SetupGet(value => value.Metadata).Returns(metadata);
            cluster.Setup(value => value.GetControlConnection()).Returns(control.Object);
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(HostDistance.Local);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            RequestHandler handler = null;
            async Task RecordAsync()
            {
                if (asyncObserver)
                {
                    await Task.Yield();
                }

                handler.RecordConnectionFailure(host.Address, consumed);
                if (outcome == "observer-fatal")
                {
                    throw observerFailure;
                }
            }

            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestSuccessAsync(It.IsAny<SessionRequestInfo>())).Returns(RecordAsync);
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>())).Returns(RecordAsync);
            observer.Setup(value => value.OnNodeRequestAbortedAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()))
                .Returns(async () =>
                {
                    if (asyncObserver)
                    {
                        await Task.Yield();
                    }

                    throw observerFailure;
                });
            var sent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()))
                .Callback<IRequest, string, Func<IRequestError, Response, Task>, int, bool>(
                    (_, __, callback, ___, ____) => sent.TrySetResult(callback))
                .ReturnsAsync((OperationState)null);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(
                    It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1))
                .ReturnsAsync(connection.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var serializer = SerializerManager.Default.GetCurrentSerializer();
            var statement = new SimpleStatement("CREATE KEYSPACE schema_diagnostic");
            statement.SetIdempotence(true);
            handler = new RequestHandler(session.Object, serializer,
                new QueryRequest(serializer, statement.QueryString, QueryProtocolOptions.Default, false, null),
                new SessionRequestInfo(statement, null), config.DefaultRequestOptions, observer.Object);
            if (outcome == "abort-fatal")
            {
                handler.OnNewNodeExecution(new NodeRequestInfo(host, null));
            }

            using var body = new MemoryStream();
            var writer = new FrameWriter(body, serializer, false);
            writer.WriteString("UPDATED");
            writer.WriteString("KEYSPACE");
            writer.WriteString("schema_diagnostic");
            body.Position = 0;
            var response = new ProxyResultResponse(ResultResponse.ResultResponseKind.SchemaChange,
                new OutputSchemaChange(new FrameReader(body, serializer, false), null));
            var consumedReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fatalReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed a failure to obtain") && message.Contains(consumed.Message))
                {
                    consumedReported.TrySetResult(true);
                    throw fatalDiagnostic ? diagnosticFailure : new InvalidOperationException("Ordinary schema diagnostic");
                }

                if (message.Contains("Request consumed a fatal execution failure"))
                {
                    fatalReported.TrySetResult(true);
                    if (throwFromError)
                    {
                        throw new BadImageFormatException("Secondary Error listener failure");
                    }
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                var resultTask = handler.SendAsync(CancellationToken.None);
                var callback = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await callback(null, response).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (outcome != "abort-fatal")
                {
                    await consumedReported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                var observerFatal = outcome == "observer-fatal" || outcome == "abort-fatal";
                var expectsFatalReport = observerFatal || (fatalDiagnostic && outcome != "fatal");
                if (expectsFatalReport)
                {
                    Assert.IsTrue(await fatalReported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                        "A fatal detached schema-completion failure must reach Error diagnostics.");
                }

                if (selectedError != null)
                {
                    Assert.AreSame(selectedError, await Assert.CatchAsync(() => resultTask.WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else
                {
                    Assert.IsNotNull(await resultTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                }

                control.Verify(value => value.HandleSchemaChangeEvent(It.IsAny<SchemaChangeEventArgs>(), true), Times.Once);
                var fatalMessages = listener.Messages.Values.Where(message => message.Contains("Request consumed a fatal execution failure")).ToArray();
                Assert.AreEqual(expectsFatalReport ? 1 : 0, fatalMessages.Length);
                if (expectsFatalReport)
                {
                    Assert.That(fatalMessages[0], Does.Contain(observerFatal ? observerFailure.Message : diagnosticFailure.Message));
                    Assert.That(fatalMessages[0], Does.Contain(host.Address.ToString()));
                    Assert.That(fatalMessages[0], Does.Not.Contain("Secondary Error listener failure"));
                }

                Assert.IsFalse(await handler.SetCompletedAsync(new InvalidOperationException("Duplicate completion")).ConfigureAwait(false));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, "fatal", false, false)]
        [TestCase(true, "fatal", false, false)]
        [TestCase(false, "fatal", true, false)]
        [TestCase(true, "fatal", true, false)]
        [TestCase(false, "fatal", false, true)]
        [TestCase(true, "fatal", false, true)]
        [TestCase(false, "fatal", true, true)]
        [TestCase(true, "fatal", true, true)]
        [TestCase(false, "ordinary", false, false)]
        [TestCase(true, "ordinary", false, false)]
        [TestCase(false, "ordinary", true, false)]
        [TestCase(true, "ordinary", true, false)]
        [TestCase(false, "returned-fatal", false, false)]
        [TestCase(true, "returned-fatal", false, false)]
        [TestCase(false, "returned-fatal", true, false)]
        [TestCase(true, "returned-fatal", true, false)]
        [NonParallelizable]
        public async Task Should_ReportFatalNodeObserverFromAlreadyCompletedResponse(
            bool errorResponse, string observerKind, bool asyncObserver, bool throwFromError)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            Exception observerFailure = observerKind == "ordinary"
                ? new InvalidOperationException("Ordinary late node observer") : new OutOfMemoryException("Original fatal late node observer");
            Exception selectedError = observerKind == "returned-fatal"
                ? new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host.Address] = observerFailure })
                : new InvalidQueryException("Original completed request result");
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            async Task FailAsync()
            {
                if (asyncObserver)
                {
                    await Task.Yield();
                }

                throw observerFailure;
            }

            var tracker = new Mock<IRequestTracker>();
            tracker.Setup(value => value.OnNodeSuccessAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>())).Returns(FailAsync);
            tracker.Setup(value => value.OnNodeErrorAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>(), It.IsAny<Exception>())).Returns(FailAsync);
            var observer = new RequestTrackerObserver(tracker.Object);
            var requestInfo = new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                requestInfo, config.DefaultRequestOptions, observer);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            OperationState operation = null;
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()))
                .Returns<IRequest, string, Func<IRequestError, Response, Task>, int, bool>((request, _, callback, timeout, __) =>
                    Task.FromResult(operation = new OperationState(callback, request, timeout, NullOperationObserver.Instance)));
            var execution = new RequestExecution(handler, session.Object, Mock.Of<IRequest>(), observer, requestInfo);
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(execution, connection.Object);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (throwFromError && message.Contains("Request consumed a fatal execution failure"))
                {
                    throw new BadImageFormatException("Secondary late observer Error listener");
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                var callbackMethod = typeof(RequestExecution).GetMethod("HandleResponseAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var callback = (Func<IRequestError, Response, NodeRequestInfo, Task>)callbackMethod.CreateDelegate(
                    typeof(Func<IRequestError, Response, NodeRequestInfo, Task>), execution);
                await ((Task)typeof(RequestExecution).GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(execution, new object[] { Mock.Of<IRequest>(), host, callback })).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var extracted = operation.SetCompleted();
                Assert.IsTrue(await handler.SetCompletedAsync(selectedError).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                operation.Cancel();
                var responseError = errorResponse ? RequestError.CreateClientError(new InvalidQueryException("Late response error"), false) : null;
                await extracted(responseError,
                    errorResponse ? null : new ProxyResultResponse(ResultResponse.ResultResponseKind.Void), 0)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreSame(selectedError, await Assert.CatchAsync(() => resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5))));
                tracker.Verify(value => value.OnNodeSuccessAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()),
                    errorResponse ? Times.Never() : Times.Once());
                tracker.Verify(value => value.OnNodeErrorAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>(), It.IsAny<Exception>()),
                    errorResponse ? Times.Once() : Times.Never());
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed a fatal execution failure")).ToArray();
                Assert.AreEqual(observerKind == "fatal" ? 1 : 0, messages.Length,
                    "An unreturned fatal late node observer must be visible with only Error logging enabled.");
                if (messages.Length != 0)
                {
                    Assert.That(messages[0], Does.Contain(observerFailure.Message));
                    Assert.That(messages[0], Does.Not.Contain("Secondary late observer Error listener"));
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(TraceLevel.Off, false)]
        [TestCase(TraceLevel.Verbose, false)]
        [TestCase(TraceLevel.Verbose, true)]
        [NonParallelizable]
        public void Should_ReportCyclicNoHostFailuresWithoutReturnedCauses(TraceLevel level, bool returnedWhole)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var failure = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
            failure.Errors[host] = failure;
            Exception returned = returnedWhole ? failure : new InvalidQueryException("Different returned failure");
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(failure, returned);
            if (returnedWhole)
            {
                Assert.IsNull(projected);
            }
            else
            {
                var marker = ((AggregateException)projected).InnerExceptions.Single();
                Assert.AreEqual("Consumed connection failure contains a cycle", marker.Message);
                Assert.IsNull(marker.InnerException);
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = level;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                collector.Report(returned);
                collector.Record(host, failure);
                collector.Report(returned);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedWhole || level == TraceLevel.Off ? 0 : 1, messages.Length);
                if (messages.Length != 0)
                {
                    StringAssert.Contains("Consumed connection failure contains a cycle", messages[0]);
                }

                Assert.AreSame(failure, failure.Errors[host]);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("self", false, false)]
        [TestCase("aggregate", false, false)]
        [TestCase("wrapper", false, false)]
        [TestCase("preferred", false, false)]
        [TestCase("superseded", false, false)]
        [TestCase("unresolved", false, false)]
        [TestCase("self", true, false)]
        [TestCase("aggregate", true, false)]
        [TestCase("wrapper", false, true)]
        [NonParallelizable]
        public void Should_FilterCyclicNoHostCausesWithoutLosingDistinctFailures(string backEdge, bool fatalLeaf, bool fatalWrapper)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new InvalidOperationException("Returned cyclic cause must not be logged");
            Exception consumed = fatalLeaf ? new OutOfMemoryException("Unreturned cyclic fatal leaf")
                : new InvalidOperationException("Unreturned cyclic ordinary leaf");
            var failure = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = returned });
            StringAssert.Contains(returned.Message, failure.Message);
            Exception edge = backEdge == "aggregate" ? new AggregateException(failure)
                : backEdge == "wrapper" ? new DriverException(returned.Message, failure)
                : backEdge == "preferred" ? new ConnectionFailure(failure, Array.Empty<Exception>(), Array.Empty<Exception>())
                : backEdge == "superseded" ? new ConnectionFailure(returned, new[] { failure }, Array.Empty<Exception>())
                : backEdge == "unresolved" ? new ConnectionFailure(returned, Array.Empty<Exception>(), new[] { failure })
                : failure;
            var second = new IPEndPoint(IPAddress.Loopback, 9043);
            var third = new IPEndPoint(IPAddress.Loopback, 9044);
            var nested = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
            nested.Errors[host] = edge;
            failure.Errors[second] = nested;
            failure.Errors[third] = consumed;
            Exception recorded = fatalWrapper ? new OutOfMemoryException(returned.Message, failure) : failure;
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(recorded, returned);
            Assert.AreEqual(fatalLeaf || fatalWrapper, Utils.IsFatalException(projected));
            if (fatalWrapper)
            {
                Assert.AreSame(recorded, ((AggregateException)projected).InnerExceptions.Single());
            }
            else
            {
                var leaves = ((AggregateException)projected).Flatten().InnerExceptions;
                Assert.AreEqual(1, leaves.Count(cause => ReferenceEquals(cause, consumed)));
                Assert.IsFalse(leaves.Any(cause => ReferenceEquals(cause, returned)));
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(fatalLeaf || fatalWrapper, true);
            Diagnostics.CassandraTraceSwitch.Level = fatalLeaf || fatalWrapper ? TraceLevel.Error : TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, recorded);
                collector.Report(returned);
                collector.Record(host, recorded);
                collector.Report(returned);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains("Consumed connection failure contains a cycle", message);
                StringAssert.Contains(consumed.Message, message);
                StringAssert.DoesNotContain(returned.Message, message);
                if (fatalLeaf || fatalWrapper)
                {
                    StringAssert.Contains("Request consumed a fatal execution failure", message);
                }

                if (fatalWrapper)
                {
                    StringAssert.Contains(recorded.GetType().FullName, message);
                }

                Assert.AreSame(returned, failure.Errors[host]);
                Assert.AreSame(nested, failure.Errors[second]);
                Assert.AreSame(edge, nested.Errors[host]);
                Assert.AreSame(consumed, failure.Errors[third]);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("aggregate")]
        [TestCase("no-host")]
        [TestCase("connection-failure")]
        public void Should_PreserveSiblingOccurrencesInSharedNoHostProjection(string wrapper)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var leaf = new InvalidOperationException("Shared unreturned leaf");
            var shared = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = leaf });
            Exception failure = wrapper == "no-host"
                ? new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
                {
                    [host] = shared,
                    [new IPEndPoint(IPAddress.Loopback, 9043)] = shared
                })
                : wrapper == "connection-failure" ? new ConnectionFailure(shared, new[] { shared }, Array.Empty<Exception>())
                : new AggregateException(shared, shared);
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(failure, new InvalidQueryException("Different returned failure"));
            var leaves = ((AggregateException)projected).Flatten().InnerExceptions;
            Assert.AreEqual(2, leaves.Count);
            Assert.AreSame(leaf, leaves[0]);
            Assert.AreSame(leaf, leaves[1]);
            Assert.AreSame(leaf, shared.Errors[host]);
        }

        [TestCase(12, false, false, TraceLevel.Off)]
        [TestCase(12, false, false, TraceLevel.Verbose)]
        [TestCase(12, false, true, TraceLevel.Off)]
        [TestCase(12, false, true, TraceLevel.Verbose)]
        [TestCase(12, true, false, TraceLevel.Off)]
        [TestCase(12, true, false, TraceLevel.Verbose)]
        [TestCase(12, true, true, TraceLevel.Off)]
        [TestCase(12, true, true, TraceLevel.Verbose)]
        [TestCase(24, false, false, TraceLevel.Off)]
        [TestCase(24, false, false, TraceLevel.Verbose)]
        [TestCase(24, false, true, TraceLevel.Off)]
        [TestCase(24, false, true, TraceLevel.Verbose)]
        [TestCase(24, true, false, TraceLevel.Off)]
        [TestCase(24, true, false, TraceLevel.Verbose)]
        [TestCase(24, true, true, TraceLevel.Off)]
        [TestCase(24, true, true, TraceLevel.Verbose)]
        [NonParallelizable]
        public void Should_BoundSharedDiagnosticGraphsWithoutLosingDistinctCauses(
            int depth, bool aggregateGraph, bool fatalLeaf, TraceLevel level)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var second = new IPEndPoint(IPAddress.Loopback, 9043);
            var third = new IPEndPoint(IPAddress.Loopback, 9044);
            var returned = new InvalidQueryException("Returned shared-graph cause must not be rendered");
            var distinct = new List<Exception> { new InvalidOperationException("Distinct shared graph leaf") };
            var originalEdges = new List<KeyValuePair<Exception, Exception>>();
            Exception failure = distinct[0];
            if (!aggregateGraph)
            {
                var initial = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = returned });
                initial.Errors[second] = failure;
                failure = initial;
            }

            for (var i = 0; i < depth; i++)
            {
                // The late leaf is first reached after the repeated subtree has used its allowance.
                Exception leaf = fatalLeaf && i == depth - 1
                    ? new OutOfMemoryException("Distinct shared graph fatal leaf")
                    : new InvalidOperationException("Distinct shared graph leaf " + i);
                distinct.Add(leaf);
                Exception wrapper;
                if (aggregateGraph)
                {
                    wrapper = new AggregateException(failure, failure, leaf);
                }
                else
                {
                    var noHost = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
                    noHost.Errors[host] = failure;
                    noHost.Errors[second] = failure;
                    noHost.Errors[third] = leaf;
                    wrapper = noHost;
                }

                originalEdges.Add(new KeyValuePair<Exception, Exception>(wrapper, failure));
                failure = wrapper;
            }

            var projected = (AggregateException)ConsumedConnectionFailures.ExcludeReturnedCauses(failure, returned);
            var leaves = projected.Flatten().InnerExceptions;
            Assert.Less(leaves.Count, 500, "A small shared input must not expand into thousands of diagnostic leaves.");
            foreach (var leaf in distinct)
            {
                Assert.IsTrue(leaves.Any(cause => ReferenceEquals(cause, leaf)), leaf.Message);
            }

            Assert.IsFalse(leaves.Any(cause => ReferenceEquals(cause, returned)));
            Assert.AreEqual(fatalLeaf, Utils.IsFatalException(projected));
            var rendered = projected.ToString();
            StringAssert.Contains("Consumed connection failure cause already reported", rendered);
            StringAssert.DoesNotContain(returned.Message, rendered);
            Assert.Less(rendered.Length, 1000000);

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = level;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                collector.Report(returned);
                collector.Record(host, failure);
                collector.Report(returned);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(level == TraceLevel.Off ? 0 : 1, messages.Length);
                if (messages.Length != 0)
                {
                    StringAssert.Contains(distinct.Last().Message, messages[0]);
                    StringAssert.DoesNotContain(returned.Message, messages[0]);
                    Assert.AreEqual(fatalLeaf, messages[0].Contains("Request consumed a fatal execution failure"));
                }

                foreach (var edge in originalEdges)
                {
                    if (edge.Key is AggregateException aggregate)
                    {
                        Assert.AreSame(edge.Value, aggregate.InnerExceptions[0]);
                        Assert.AreSame(edge.Value, aggregate.InnerExceptions[1]);
                    }
                    else
                    {
                        Assert.AreSame(edge.Value, ((NoHostAvailableException)edge.Key).Errors[host]);
                        Assert.AreSame(edge.Value, ((NoHostAvailableException)edge.Key).Errors[second]);
                    }
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [Test]
        public void Should_PreserveFatalClassificationWhenARepeatedAggregateWasFirstHiddenByAnOpaqueWrapper()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            Exception repeated = new InvalidOperationException("Repeated ordinary leaf");
            for (var i = 0; i < 12; i++)
            {
                var noHost = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
                noHost.Errors[host] = repeated;
                noHost.Errors[new IPEndPoint(IPAddress.Loopback, 9043)] = repeated;
                repeated = noHost;
            }

            var fatal = new OutOfMemoryException("Fatal repeated aggregate leaf");
            var shared = new AggregateException(fatal);
            var opaque = new DriverException("Opaque ordinary wrapper", shared);
            var projected = (AggregateException)ConsumedConnectionFailures.ExcludeReturnedCauses(
                new AggregateException(repeated, opaque, shared), new InvalidQueryException("Different returned error"));
            Assert.IsFalse(Utils.IsFatalException(opaque));
            Assert.IsTrue(Utils.IsFatalException(projected));
            Assert.IsTrue(projected.Flatten().InnerExceptions.Any(cause => ReferenceEquals(cause, fatal)));
            StringAssert.Contains("Consumed connection failure cause already reported", projected.ToString());
        }

        [Test]
        [NonParallelizable]
        public void Should_PreserveFirstFatalDiagnosticWhenCyclicNoHostCausesAreReplayed()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new InvalidOperationException("Returned cyclic cause displaced by fatal diagnostic");
            var consumed = new InvalidOperationException("Consumed cyclic cause before fatal diagnostic");
            var failure = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = returned });
            failure.Errors[new IPEndPoint(IPAddress.Loopback, 9043)] = failure;
            failure.Errors[new IPEndPoint(IPAddress.Loopback, 9044)] = consumed;
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(() => collector.Report(returned)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(2, messages.Length);
                Assert.AreEqual(1, messages.Count(message => message.Contains(consumed.Message)));
                Assert.AreEqual(1, messages.Count(message => message.Contains(returned.Message)));
                Assert.AreEqual(1, messages.Count(message => message.Contains("Consumed connection failure contains a cycle")));
                collector.Record(host, failure);
                collector.Report(listener.Failure);
                Assert.AreEqual(2, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("inner", false)]
        [TestCase("preferred", false)]
        [TestCase("all", false)]
        [TestCase("none", false)]
        [TestCase("inner", true)]
        [TestCase("preferred", true)]
        [TestCase("all", true)]
        [NonParallelizable]
        public void Should_FilterNormalizedNoHostErrorsWithoutLosingDistinctCauses(string returnedPart, bool nested)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var preferred = new InvalidOperationException("Normalized preferred failure");
            var superseded = new InvalidOperationException("Normalized superseded failure");
            var normalized = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
            {
                [host] = new ConnectionFailure(preferred, new[] { superseded }, Array.Empty<Exception>()),
                [new IPEndPoint(IPAddress.Loopback, 9043)] = null
            });
            Assert.AreSame(preferred, normalized.Errors[host]);
            Assert.AreSame(superseded, ((AggregateException)normalized.InnerException).InnerExceptions.Single());
            Exception returned = returnedPart == "inner" ? superseded : returnedPart == "preferred" ? preferred
                : returnedPart == "all" ? normalized : new InvalidQueryException("Unrelated returned error");
            Exception recorded = nested ? new AggregateException(new DriverException("Nested no-host failure", normalized)) : normalized;
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, recorded);
                collector.Report(returned);
                collector.Record(host, recorded);
                collector.Report(returned);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedPart == "all" ? 0 : 1, messages.Length);
                if (messages.Length != 0)
                {
                    Assert.AreEqual(returnedPart != "preferred", messages[0].Contains(preferred.Message));
                    Assert.AreEqual(returnedPart != "inner", messages[0].Contains(superseded.Message));
                }

                Assert.AreSame(preferred, normalized.Errors[host]);
                Assert.AreSame(superseded, ((AggregateException)normalized.InnerException).InnerExceptions.Single());
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_RetainNormalizedNoHostReturnedCausesAfterFatalDiagnostic(bool returnedPreferred)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var preferred = new InvalidOperationException("Preferred cause displaced by fatal diagnostic");
            var superseded = new InvalidOperationException("Supplemental cause displaced by fatal diagnostic");
            var failure = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
            {
                [host] = new ConnectionFailure(preferred, new[] { superseded }, Array.Empty<Exception>())
            });
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(() =>
                    collector.Report(returnedPreferred ? preferred : superseded)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(2, messages.Length);
                Assert.AreEqual(1, messages.Count(message => message.Contains(preferred.Message)));
                Assert.AreEqual(1, messages.Count(message => message.Contains(superseded.Message)));
                collector.Record(host, failure);
                collector.Report(listener.Failure);
                Assert.AreEqual(2, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_PreserveFatalPriorityInNormalizedNoHostDiagnostics(bool fatalPreferred)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var fatal = new OutOfMemoryException("Unreturned normalized fatal failure");
            var ordinary = new InvalidOperationException("Returned normalized ordinary failure");
            var failure = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
            {
                [host] = new ConnectionFailure(fatalPreferred ? fatal : ordinary,
                    new[] { fatalPreferred ? ordinary : (Exception)fatal }, Array.Empty<Exception>())
            });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                var collector = new ConsumedConnectionFailures.Collector();
                collector.Record(host, failure);
                collector.Report(ordinary);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains("Request consumed a fatal execution failure", message);
                StringAssert.Contains(fatal.Message, message);
                StringAssert.DoesNotContain(ordinary.Message, message);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_RetainNoHostDiagnosticsWithoutChildCauses(bool nullEntry)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var errors = new Dictionary<IPEndPoint, Exception>();
            if (nullEntry)
            {
                errors[host] = null;
            }

            var failure = new NoHostAvailableException(errors);
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                collector.Report(new InvalidQueryException("Different returned cause"));
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains(failure.ToString(), message);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, true)]
        [NonParallelizable]
        public async Task Should_ReportFilteredAcquisitionCausesWhenCallerCancelsDuringResultObserver(
            bool cancel, bool observerFails, bool blockDiagnostic)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var acquisitionFailure = new InvalidOperationException("Acquisition cause hidden by tentative result");
            var lateFailure = new InvalidOperationException("Acquisition cause recorded during blocked observer");
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(new[] { new RoutingTarget(host, null) });
            var config = new TestConfigurationBuilder { Policies = new Cassandra.Policies(policy.Object, null, null) }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.Setup(value => value.RetrieveAndSetDistance(host)).Returns(HostDistance.Local);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(It.IsAny<IDictionary<IPEndPoint, Exception>>(),
                    It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1))
                .Returns<IDictionary<IPEndPoint, Exception>, Func<string>, RoutingKey, int>((tried, _, __, ___) =>
                {
                    tried[host.Address] = acquisitionFailure;
                    return Task.FromResult<IConnection>(null);
                });
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>()))
                .Returns(async () =>
                {
                    started.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    if (observerFails)
                    {
                        throw new InvalidOperationException("blocked result observer failed");
                    }
                });
            var serializer = SerializerManager.Default.GetCurrentSerializer();
            var statement = new SimpleStatement("SELECT * FROM table1");
            var handler = new RequestHandler(session.Object, serializer,
                new QueryRequest(serializer, statement.QueryString, QueryProtocolOptions.Default, false, null),
                new SessionRequestInfo(statement, null), config.DefaultRequestOptions, observer.Object);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            using var cancellation = new CancellationTokenSource();
            var level = Diagnostics.CassandraTraceSwitch.Level;
            using var releaseDiagnostic = new ManualResetEventSlim(false);
            var diagnosticStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateDiagnosticReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquisitionCallbackExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateCallbackExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed") && message.Contains(lateFailure.Message))
                {
                    try
                    {
                        lateDiagnosticReported.TrySetResult(true);
                    }
                    finally
                    {
                        lateCallbackExited.TrySetResult(true);
                    }
                }

                if (message.Contains("Request consumed") && message.Contains(acquisitionFailure.Message))
                {
                    diagnosticStarted.TrySetResult(true);
                    try
                    {
                        if (blockDiagnostic)
                        {
                            Assert.IsTrue(releaseDiagnostic.Wait(TimeSpan.FromSeconds(5)), "Release diagnostic listener after caller cancellation.");
                        }
                    }
                    finally
                    {
                        acquisitionCallbackExited.TrySetResult(true);
                    }
                }
            });
            Trace.Listeners.Add(listener);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Task<RowSet> sending = null;
            var lateFailureRecorded = false;
            try
            {
                sending = handler.SendAsync(cancellation.Token);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(sending.IsCompleted);
                handler.RecordConnectionFailure(host.Address, acquisitionFailure);
                if (cancel)
                {
                    cancellation.Cancel();
                    var error = await Assert.CatchAsync(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.IsInstanceOf<OperationCanceledException>(error);
                    Assert.AreEqual(cancellation.Token, ((OperationCanceledException)error).CancellationToken);
                    Assert.IsFalse(resultHandler.Task.IsCompleted, "Caller cancellation must not wait for the observer.");
                    if (blockDiagnostic)
                    {
                        await diagnosticStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.IsTrue(sending.IsCompleted, "Caller cancellation must not wait for diagnostic listeners.");
                        releaseDiagnostic.Set();
                    }
                }

                lateFailureRecorded = true;
                handler.RecordConnectionFailure(host.Address, lateFailure);
                release.TrySetResult(true);
                var selected = await Assert.ThrowsAsync<NoHostAvailableException>(() =>
                    resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreSame(acquisitionFailure, selected.Errors[host.Address]);
                if (!cancel)
                {
                    Assert.AreSame(selected, await Assert.ThrowsAsync<NoHostAvailableException>(() =>
                        sending.WaitAsync(TimeSpan.FromSeconds(5))));
                }

                await lateDiagnosticReported.Task.WaitAsync(TimeSpan.FromSeconds(5));
                handler.RecordConnectionFailure(host.Address, acquisitionFailure);
                handler.RecordConnectionFailure(host.Address, lateFailure);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(cancel ? 1 : 0, messages.Count(message => message.Contains(acquisitionFailure.Message)));
                Assert.AreEqual(1, messages.Count(message => message.Contains(lateFailure.Message)));
            }
            finally
            {
                releaseDiagnostic.Set();
                release.TrySetResult(true);
                try
                {
                    if (sending != null)
                    {
                        await sending.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5));
                        await resultHandler.Task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5));
                        handler.RecordConnectionFailure(host.Address, acquisitionFailure);
                        if (lateFailureRecorded)
                        {
                            handler.RecordConnectionFailure(host.Address, lateFailure);
                        }

                        // A result promise can precede its final drain. Join the known diagnostic
                        // callbacks as well, including a detached cancellation drain that owns them.
                        if (sending.IsCanceled)
                        {
                            await Task.WhenAll(diagnosticStarted.Task, acquisitionCallbackExited.Task).WaitAsync(TimeSpan.FromSeconds(5));
                        }

                        if (lateFailureRecorded)
                        {
                            await Task.WhenAll(lateDiagnosticReported.Task, lateCallbackExited.Task).WaitAsync(TimeSpan.FromSeconds(5));
                        }
                    }
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                    Diagnostics.CassandraTraceSwitch.Level = level;
                    config.Timer.Dispose();
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task Should_ReportFatalCancellationDiagnosticAfterCompletingObserver(bool failingErrorSink)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var consumed = new InvalidOperationException("Connection failure before caller cancellation");
            var fatalDiagnostic = new OutOfMemoryException("Fatal diagnostic during cancellation completion");
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var observer = new Mock<IRequestObserver>();
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null), config.DefaultRequestOptions, observer.Object);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            handler.RecordConnectionFailure(host, consumed);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed"))
                {
                    throw fatalDiagnostic;
                }

                if (failingErrorSink && message.Contains("A diagnostic failed after caller cancellation"))
                {
                    throw new BadImageFormatException("Secondary error sink failure");
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                var notification = (Task)typeof(RequestHandler)
                    .GetMethod("SetCanceledAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(handler, new object[] { cancellation.Token });
                Assert.AreSame(fatalDiagnostic, await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                    notification.WaitAsync(TimeSpan.FromSeconds(5))));
                var error = await Assert.CatchAsync(() => resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsInstanceOf<OperationCanceledException>(error);
                Assert.AreEqual(cancellation.Token, ((OperationCanceledException)error).CancellationToken);
                observer.Verify(value => value.OnRequestFailureAsync(
                    It.IsAny<OperationCanceledException>(), It.IsAny<SessionRequestInfo>()), Times.Once);
                var messages = listener.Messages.Values.Where(message =>
                    message.Contains("A diagnostic failed after caller cancellation")).ToArray();
                Assert.AreEqual(1, messages.Length);
                Assert.IsTrue(messages[0].Contains(fatalDiagnostic.Message));
                Assert.IsTrue(messages[0].Contains("#ERROR:"));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase("late")]
        [TestCase("observer")]
        [TestCase("async-observer")]
        [NonParallelizable]
        public async Task Should_KeepPublishedCausesExcludedAfterLateFatalDiagnostics(string timing)
        {
            var fromResultObserver = timing != "late";
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var selected = new InvalidOperationException("Already selected request result");
            var consumed = new InvalidOperationException("Late consumed aggregate component");
            var recorded = new AggregateException(selected, consumed);
            var diagnosticFailure = new OutOfMemoryException("Fatal late diagnostic");
            var secondFailure = new InvalidOperationException("Another queued observer failure");
            var secondDiagnostic = new OutOfMemoryException("Second fatal diagnostic must not replace the first");
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            RequestHandler handler = null;
            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>()))
                .Returns(async () =>
                {
                    if (timing == "async-observer")
                    {
                        await Task.Yield();
                    }

                    if (fromResultObserver)
                    {
                        handler.RecordConnectionFailure(host, recorded);
                        handler.RecordConnectionFailure(host, secondFailure);
                    }
                });
            handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null), config.DefaultRequestOptions, observer.Object);
            var resultHandler = (IRequestResultHandler)typeof(RequestHandler)
                .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed"))
                {
                    throw message.Contains(secondFailure.Message) ? secondDiagnostic : diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                if (fromResultObserver)
                {
                    Assert.AreSame(diagnosticFailure, await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                        handler.SetCompletedAsync(selected).WaitAsync(TimeSpan.FromSeconds(5))));
                }
                else
                {
                    Assert.IsTrue(await handler.SetCompletedAsync(selected).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                    Assert.AreSame(diagnosticFailure, Assert.Throws<OutOfMemoryException>(() => handler.RecordConnectionFailure(host, recorded)));
                }

                Assert.AreSame(selected, await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    resultHandler.Task.WaitAsync(TimeSpan.FromSeconds(5))));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(fromResultObserver ? 2 : 1, messages.Length);
                Assert.IsTrue(messages.Any(message => message.Contains(consumed.Message)));
                Assert.IsTrue(messages.All(message => !message.Contains(selected.Message)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task Should_DrainObserverReentryWithoutReplacingFatalObserverFailure(bool fatalObserver)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var consumed = new InvalidOperationException("Failure queued by a failing result observer");
            Exception observerFailure = fatalObserver ? new OutOfMemoryException("Original fatal observer")
                : new InvalidOperationException("Ordinary observer failure");
            var diagnosticFailure = new OutOfMemoryException("Fatal diagnostic after observer failure");
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            RequestHandler handler = null;
            var observer = new Mock<IRequestObserver>();
            observer.Setup(value => value.OnRequestFailureAsync(It.IsAny<Exception>(), It.IsAny<SessionRequestInfo>()))
                .Returns(async () =>
                {
                    await Task.Yield();
                    handler.RecordConnectionFailure(host, consumed);
                    throw observerFailure;
                });
            handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null), config.DefaultRequestOptions, observer.Object);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false, message =>
            {
                if (message.Contains("Request consumed"))
                {
                    throw diagnosticFailure;
                }
            });
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                var observed = await Assert.CatchAsync(() => handler.SetCompletedAsync(
                    new InvalidQueryException("Selected ordinary request error")).WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreSame(fatalObserver ? observerFailure : diagnosticFailure, observed);
                Assert.AreEqual(1, listener.Messages.Values.Count(message =>
                    message.Contains("Request consumed") && message.Contains(consumed.Message)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [NonParallelizable]
        public void Should_DrainConsumedFailuresAfterFatalDiagnostic(bool returnedOrdinaryFailure, bool partialFailure)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var selected = new InvalidOperationException("Initially selected ordinary failure");
            var first = new InvalidOperationException("First consumed failure");
            var last = new InvalidOperationException("Last consumed failure");
            var collector = new ConsumedConnectionFailures.Collector();
            if (returnedOrdinaryFailure)
            {
                collector.Record(host, partialFailure ? new AggregateException(selected, new InvalidOperationException("Unreturned aggregate component")) : selected);
            }

            collector.Record(host, first);
            collector.Record(host, last);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(() =>
                    collector.Report(returnedOrdinaryFailure ? selected : null)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(partialFailure ? 4 : returnedOrdinaryFailure ? 3 : 2, messages.Length);
                Assert.IsTrue(messages.Any(message => message.Contains(first.Message)));
                Assert.IsTrue(messages.Any(message => message.Contains(last.Message)));
                if (returnedOrdinaryFailure)
                {
                    Assert.IsTrue(messages.Any(message => message.Contains(selected.Message)),
                        "A failure replaced by a fatal diagnostic is now consumed and must be reported.");
                }

                collector.Report(listener.Failure);
                Assert.AreEqual(messages.Length, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        [NonParallelizable]
        public async Task Should_DeduplicateLateConsumedFailuresByIdentity(bool sharedCause, bool fatal, bool returned)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            Exception firstFailure = fatal ? new OutOfMemoryException("Identical diagnostic message")
                : new InvalidOperationException("Identical diagnostic message");
            var secondFailure = sharedCause ? firstFailure : fatal ? (Exception)new OutOfMemoryException(firstFailure.Message)
                : new InvalidOperationException(firstFailure.Message);
            var config = new TestConfigurationBuilder().Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                new SessionRequestInfo(new SimpleStatement("SELECT * FROM table1"), null), config.DefaultRequestOptions, NullRequestObserver.Instance);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = fatal ? TraceLevel.Error : TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                handler.RecordConnectionFailure(host, firstFailure);
                Assert.IsTrue(await handler.SetCompletedAsync(returned ? firstFailure : null, new RowSet()).ConfigureAwait(false));
                handler.RecordConnectionFailure(host, secondFailure);
                Assert.AreEqual(returned ? (sharedCause ? 0 : 1) : sharedCause ? 1 : 2,
                    listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                config.Timer.Dispose();
            }
        }

        [TestCase(false, false, "none", false, false)]
        [TestCase(true, false, "none", false, false)]
        [TestCase(false, true, "none", false, false)]
        [TestCase(false, true, "ordinary", false, false)]
        [TestCase(false, true, "fatal", false, false)]
        [TestCase(true, true, "none", false, false)]
        [TestCase(true, true, "ordinary", false, false)]
        [TestCase(true, true, "fatal", false, false)]
        [TestCase(false, false, "none", true, true)]
        [TestCase(true, false, "none", true, true)]
        [TestCase(false, true, "none", true, true)]
        [TestCase(false, true, "ordinary", true, true)]
        [TestCase(false, true, "fatal", true, true)]
        [TestCase(true, true, "none", true, true)]
        [TestCase(true, true, "ordinary", true, true)]
        [TestCase(true, true, "fatal", true, true)]
        [NonParallelizable]
        public async Task Should_PreserveLateFatalDiagnosticInExecutionTask(
            bool currentHost, bool fatalDiagnostic, string errorDiagnostic, bool thrownAcquisition, bool callerSucceeded)
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), contactPoint: null);
            var acquisitionStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAcquisition = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception failure = thrownAcquisition ? new SocketException((int)SocketError.ConnectionReset)
                : new InvalidOperationException("Consumed late acquisition failure");
            var policy = new Mock<ILoadBalancingPolicy>();
            policy.Setup(value => value.Fallback(It.IsAny<RoutingInfo>(), It.IsAny<MetadataSnapshot>()))
                .Returns(Array.Empty<RoutingTarget>());
            var config = new TestConfigurationBuilder { Policies = new Cassandra.Policies(policy.Object, null, null) }.Build();
            var cluster = new Mock<IInternalCluster>();
            cluster.SetupGet(value => value.Configuration).Returns(config);
            cluster.Setup(value => value.RetrieveAndSetDistance(It.IsAny<Host>())).Returns(HostDistance.Local);
            var pool = new Mock<IHostConnectionPool>();
            pool.Setup(value => value.GetConnectionFromHostAsync(
                    It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1))
                .Returns<IDictionary<IPEndPoint, Exception>, Func<string>, RoutingKey, int>(async (tried, _, __, ___) =>
                {
                    acquisitionStarted.TrySetResult(true);
                    await releaseAcquisition.Task.ConfigureAwait(false);
                    tried[host.Address] = failure;
                    if (thrownAcquisition)
                    {
                        throw failure;
                    }

                    return null;
                });
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster).Returns(cluster.Object);
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            session.Setup(value => value.GetOrCreateConnectionPool(host, HostDistance.Local)).Returns(pool.Object);
            var statement = new SimpleStatement("SELECT * FROM table1");
            var requestInfo = new SessionRequestInfo(statement, null);
            var handler = new RequestHandler(session.Object, SerializerManager.Default.GetCurrentSerializer(),
                requestInfo, config.DefaultRequestOptions, NullRequestObserver.Instance);
            var execution = new RequestExecution(handler, session.Object, Mock.Of<IRequest>(), NullRequestObserver.Instance, requestInfo);
            typeof(RequestExecution).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(execution, host);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, fatalDiagnostic);
            var errorListener = new Mock<TraceListener> { CallBase = true };
            errorListener.Setup(value => value.WriteLine(It.Is<string>(message =>
                    message.Contains("Request consumed a fatal execution failure"))))
                .Callback(() =>
                {
                    if (errorDiagnostic == "ordinary")
                    {
                        throw new InvalidOperationException("Error listener failed");
                    }

                    if (errorDiagnostic == "fatal")
                    {
                        throw new OutOfMemoryException("Error listener failed fatally");
                    }
                });
            Task acquisition = null;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(errorListener.Object);
            Trace.Listeners.Add(listener);
            try
            {
                var method = typeof(RequestExecution).GetMethod(currentHost ? "SendToCurrentHostAsync" : "SendToNextHostAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                acquisition = (Task)method.Invoke(execution, currentHost ? null : new object[] { ValidHost.New(host, HostDistance.Local) });
                await acquisitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var returnedResult = new RowSet();
                var returnedError = callerSucceeded ? null : new InvalidQueryException("Already returned error");
                Assert.IsTrue(await handler.SetCompletedAsync(returnedError, returnedResult).ConfigureAwait(false));
                var callerTask = ((IRequestResultHandler)typeof(RequestHandler)
                    .GetField("_requestResultHandler", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(handler)).Task;
                if (callerSucceeded)
                {
                    Assert.AreSame(returnedResult, await callerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                }
                else
                {
                    Assert.AreSame(returnedError, await Assert.ThrowsAsync<InvalidQueryException>(() => callerTask));
                }

                releaseAcquisition.TrySetResult(true);
                if (fatalDiagnostic)
                {
                    var observed = await Assert.ThrowsAsync<OutOfMemoryException>(() => acquisition.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.AreSame(listener.Failure, observed);
                }
                else
                {
                    await acquisition.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                Assert.IsTrue(listener.Reported.Task.IsCompleted);
                pool.Verify(value => value.GetConnectionFromHostAsync(
                    It.IsAny<IDictionary<IPEndPoint, Exception>>(), It.IsAny<Func<string>>(), It.IsAny<RoutingKey>(), -1),
                    Times.Exactly(thrownAcquisition ? 2 : 1));
                if (callerSucceeded)
                {
                    Assert.AreSame(returnedResult, await callerTask.ConfigureAwait(false));
                }

                errorListener.Verify(value => value.WriteLine(It.Is<string>(message =>
                    message.Contains("Request consumed a fatal execution failure") &&
                    message.Contains(host.Address.ToString()) && message.Contains(listener.Failure.Message))),
                    fatalDiagnostic ? Times.Once() : Times.Never());
            }
            finally
            {
                releaseAcquisition.TrySetResult(true);
                try
                {
                    if (acquisition != null)
                    {
                        await acquisition.ContinueWith(completed => _ = completed.Exception, TaskScheduler.Default)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                    Trace.Listeners.Remove(errorListener.Object);
                    errorListener.Object.Dispose();
                    Diagnostics.CassandraTraceSwitch.Level = previousLevel;
                    config.Timer.Dispose();
                }
            }
        }

        [TestCase("aggregate")]
        [TestCase("preferred")]
        [TestCase("superseded")]
        [TestCase("unresolved")]
        [TestCase("wrapper")]
        [TestCase("wrapped-preferred")]
        [TestCase("wrapped-superseded")]
        [TestCase("wrapped-unresolved")]
        [NonParallelizable]
        public void Should_FilterReturnedCausesInsideNestedAggregates(string component)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new InvalidOperationException("Returned leaf must not be logged");
            var consumed = new InvalidOperationException("Consumed leaf must remain visible");
            Exception aggregate = new AggregateException(new AggregateException(returned, consumed));
            if (component.StartsWith("wrap"))
            {
                aggregate = new DriverException("Earlier route resolution failed", aggregate);
                component = component.Replace("wrapped-", "");
            }

            Exception failure = component == "preferred" ? new ConnectionFailure(aggregate, Array.Empty<Exception>(), Array.Empty<Exception>())
                : component == "superseded" ? new ConnectionFailure(returned, new[] { aggregate }, Array.Empty<Exception>())
                : component == "unresolved" ? new ConnectionFailure(returned, Array.Empty<Exception>(), new[] { aggregate })
                : aggregate;
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            var returnedError = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = returned });
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                ConsumedConnectionFailures.Report(failures, returnedError);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(1, messages.Length);
                StringAssert.Contains(consumed.Message, messages[0]);
                StringAssert.DoesNotContain(returned.Message, messages[0]);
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
        [NonParallelizable]
        public void Should_RetainUnreturnedAggregateFailures(bool returnedWhole, bool empty)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var failure = new AggregateException("Original aggregate diagnostic", empty ? Array.Empty<Exception>()
                : new[] { new InvalidOperationException("Original consumed cause") });
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            var returnedError = returnedWhole ? (Exception)failure : new InvalidQueryException("Different returned failure");
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                ConsumedConnectionFailures.Report(failures, returnedError);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedWhole ? 0 : 1, messages.Length);
                if (!returnedWhole)
                {
                    StringAssert.Contains(failure.ToString(), messages[0]);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("oom", false, false, "direct")]
        [TestCase("oom", true, false, "direct")]
        [TestCase("bad-image", false, false, "direct")]
        [TestCase("bad-image", true, false, "direct")]
        [TestCase("ordinary", false, false, "direct")]
        [TestCase("ordinary", true, false, "direct")]
        [TestCase("oom", false, true, "direct")]
        [TestCase("oom", true, true, "direct")]
        [TestCase("oom", false, false, "aggregate")]
        [TestCase("oom", false, false, "preferred")]
        [TestCase("oom", false, false, "superseded")]
        [TestCase("oom", false, false, "unresolved")]
        [TestCase("oom", true, false, "aggregate")]
        [TestCase("oom", true, false, "preferred")]
        [TestCase("oom", true, false, "superseded")]
        [TestCase("oom", true, false, "unresolved")]
        [NonParallelizable]
        public void Should_RetainDistinctFatalWrappersWhenFilteringReturnedInnerCauses(
            string wrapper, bool partiallyReturned, bool returnedWhole, string component)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new InvalidOperationException("Returned inner cause must not be logged");
            var consumed = new InvalidOperationException("Unreturned inner cause remains visible");
            Exception inner = partiallyReturned ? new AggregateException(returned, consumed) : returned;
            Exception failure = wrapper == "oom" ? new OutOfMemoryException(returned.Message, inner)
                : wrapper == "bad-image" ? new BadImageFormatException(returned.Message, inner)
                : new DriverException(returned.Message, inner);
            var originalText = failure.ToString();
            Exception recorded = component == "aggregate" ? new AggregateException(returned, failure)
                : component == "preferred" ? new ConnectionFailure(failure, Array.Empty<Exception>(), Array.Empty<Exception>())
                : component == "superseded" ? new ConnectionFailure(returned, new[] { failure }, Array.Empty<Exception>())
                : component == "unresolved" ? new ConnectionFailure(returned, Array.Empty<Exception>(), new[] { failure })
                : failure;
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = wrapper == "ordinary" ? TraceLevel.Verbose : TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, recorded);
                collector.Report(returnedWhole ? failure : returned);
                collector.Record(host, recorded);
                collector.Report(returnedWhole ? failure : returned);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                var expected = returnedWhole || (wrapper == "ordinary" && !partiallyReturned) ? 0 : 1;
                Assert.AreEqual(expected, messages.Length);
                if (expected != 0)
                {
                    StringAssert.DoesNotContain(returned.Message, messages[0]);
                    if (wrapper != "ordinary")
                    {
                        StringAssert.Contains("Request consumed a fatal execution failure", messages[0]);
                        StringAssert.Contains(failure.GetType().FullName, messages[0]);
                    }

                    if (partiallyReturned)
                    {
                        StringAssert.Contains(consumed.Message, messages[0]);
                    }
                }

                Assert.AreSame(inner, failure.InnerException);
                Assert.AreEqual(originalText, failure.ToString());
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_FilterOrdinaryWrappersOnlyWhenTheirInnerCauseWasReturned(bool returnedInner)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cause = new InvalidOperationException("Original wrapped cause");
            var failure = new DriverException("Original wrapper diagnostic", cause);
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            var returnedError = returnedInner
                ? (Exception)new DriverException("Later attempt wrapper", cause)
                : new InvalidQueryException("Different returned failure");
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                ConsumedConnectionFailures.Report(failures, returnedError);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedInner ? 0 : 1, messages.Length);
                if (!returnedInner)
                {
                    StringAssert.Contains(failure.ToString(), messages[0]);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void Should_LogOnlyCompositeCausesAbsentFromTheReturnedError(bool partiallyReturned)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var preferred = new InvalidOperationException("returned preferred cause");
            var superseded = new InvalidOperationException("returned supplemental cause");
            var unresolved = new InvalidOperationException("consumed DNS cause");
            var failure = new ConnectionFailure(preferred, new[] { superseded }, new[] { unresolved });
            var terminalFailure = partiallyReturned
                ? new ConnectionFailure(preferred, new[] { superseded }, Array.Empty<Exception>())
                : failure;
            var returnedError = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
            {
                [host] = terminalFailure
            });
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                ConsumedConnectionFailures.Report(failures, returnedError);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(partiallyReturned ? 1 : 0, messages.Length);
                if (partiallyReturned)
                {
                    Assert.IsTrue(messages[0].Contains(unresolved.Message));
                    Assert.IsFalse(messages[0].Contains(preferred.Message));
                    Assert.IsFalse(messages[0].Contains(superseded.Message));
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [Test]
        public async Task Should_Cancel_Operation_When_Cancelled_Before_Keyspace_Send_Completes()
        {
            var serializer = new SerializerManager(ProtocolVersion.V4).GetCurrentSerializer();
            var request = new QueryRequest(serializer, "USE ks2", QueryProtocolOptions.Default, false, null);
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(value => value.RequestOptions)
                .Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            var pendingSend = new TaskCompletionSource<OperationState>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            connection.Setup(value => value.SendWithKeyspace(
                    request, It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), true))
                .Returns(pendingSend.Task);
            var execution = new RequestExecution(
                parent.Object, Mock.Of<IInternalSession>(), request, NullRequestObserver.Instance,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(execution, connection.Object);
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1));
            var send = (Task)typeof(RequestExecution)
                .GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(execution, new object[]
                {
                    request, host, (Func<IRequestError, Response, NodeRequestInfo, Task>)((_, __, ___) => Task.CompletedTask)
                });
            var operation = OperationStateExtensions.CreateMock((ex, response) => { });

            execution.Cancel();
            pendingSend.SetResult(operation);
            await send.ConfigureAwait(false);

            Assert.IsFalse(operation.CanBeWritten());
        }

        [Test]
        [TestCase(true)]
        [TestCase(false)]
        public async Task Should_Not_Send_Or_Try_Other_Hosts_When_Cancelled_While_Waiting_For_A_Connection(bool connectionObtained)
        {
            var config = new TestConfigurationBuilder().Build();
            var host = new Host(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047), new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(host, HostDistance.Local);
            // Completing it runs the execution's continuation synchronously, so the checks below don't need to wait
            var pendingConnection = new TaskCompletionSource<IConnection>();
            var connection = new Mock<IConnection>();
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(m => m.RequestOptions).Returns(config.DefaultRequestOptions);
            // Without the cancellation check, the next host would be asked for: fail instead of looping on this one
            parent
                .SetupSequence(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost)
                .Throws(new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>()));
            parent
                .Setup(m => m.GetConnectionToValidHostAsync(validHost, It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(pendingConnection.Task);
            var execution = new RequestExecution(
                parent.Object, Mock.Of<IInternalSession>(), Mock.Of<IRequest>(), NullRequestObserver.Instance,
                new SessionRequestInfo(Mock.Of<IStatement>(), "ks1"));

            execution.Start(false);
            execution.Cancel();
            pendingConnection.SetResult(connectionObtained ? connection.Object : null);

            connection.Verify(
                c => c.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()),
                Times.Never);
            // Only the host chosen when the execution started
            parent.Verify(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()), Times.Once);
        }

        [Test]
        public async Task Should_Not_Send_When_Cancelled_Before_Sending()
        {
            var connection = new Mock<IConnection>();
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(m => m.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            parent.Setup(m => m.OnNewNodeExecution(It.IsAny<NodeRequestInfo>())).Returns(true);
            var observer = new Mock<IRequestObserver>();
            var execution = new RequestExecution(
                parent.Object, Mock.Of<IInternalSession>(), Mock.Of<IRequest>(), observer.Object,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(execution, connection.Object);
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1));

            execution.CancelUnsent();
            await ((Task)typeof(RequestExecution)
                .GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(execution, new object[]
                {
                    Mock.Of<IRequest>(), host, (Func<IRequestError, Response, NodeRequestInfo, Task>)((_, __, ___) => Task.CompletedTask)
                })).ConfigureAwait(false);

            connection.Verify(
                c => c.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()),
                Times.Never);
            // Stopped before the execution is even reported as started
            observer.Verify(o => o.OnNodeStartAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()), Times.Never);
        }

        [Test]
        public async Task Should_Not_Send_When_Cancelled_While_The_Request_Observer_Is_Notified()
        {
            var connection = new Mock<IConnection>();
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(m => m.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            parent.Setup(m => m.OnNewNodeExecution(It.IsAny<NodeRequestInfo>())).Returns(true);
            var nodeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = new Mock<IRequestObserver>();
            observer
                .Setup(o => o.OnNodeStartAsync(It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>()))
                .Returns(nodeStart.Task);
            var execution = new RequestExecution(
                parent.Object, Mock.Of<IInternalSession>(), Mock.Of<IRequest>(), observer.Object,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(execution, connection.Object);
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1));

            var send = (Task)typeof(RequestExecution)
                .GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(execution, new object[]
                {
                    Mock.Of<IRequest>(), host, (Func<IRequestError, Response, NodeRequestInfo, Task>)((_, __, ___) => Task.CompletedTask)
                });
            execution.CancelUnsent();
            nodeStart.SetResult();
            await send.ConfigureAwait(false);

            connection.Verify(
                c => c.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(), It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(), It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public async Task Should_Not_Retry_When_Cancelled_While_Handling_An_Error()
        {
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(m => m.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            var execution = new RequestExecution(
                parent.Object, Mock.Of<IInternalSession>(), Mock.Of<IRequest>(), NullRequestObserver.Instance,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1));

            execution.CancelUnsent();
            await ((Task)typeof(RequestExecution)
                .GetMethod("RetryExecutionAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(execution, new object[] { false, host })).ConfigureAwait(false);

            parent.Verify(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()), Times.Never);
        }

        [Test]
        public async Task Should_Check_The_Connection_When_A_Request_Left_Running_After_Cancellation_Times_Out()
        {
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9042), new ConstantReconnectionPolicy(1));
            var connection = Mock.Of<IConnection>();
            var session = new Mock<IInternalSession>();
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(m => m.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            // The caller cancelled the request, which completed the handler
            parent.Setup(m => m.HasCompleted()).Returns(true);
            var execution = new RequestExecution(
                parent.Object, session.Object, Mock.Of<IRequest>(), NullRequestObserver.Instance,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));
            typeof(RequestExecution).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(execution, connection);
            var timeout = RequestError.CreateClientError(new OperationTimedOutException(host.Address, 1000), false);

            await ((Task)typeof(RequestExecution)
                .GetMethod("HandleResponseAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(execution, new object[] { timeout, null, new NodeRequestInfo(host, null) })).ConfigureAwait(false);

            session.Verify(s => s.CheckHealth(host, connection), Times.Once);
        }

        [TestCase("USE ks2", true)]
        [TestCase("  use \"ks2\";", true)]
        [TestCase("USE\"ks2\"", true)]
        [TestCase("/* leading comment */ -- another comment\nUSE ks2", true)]
        [TestCase("// leading comment\r\nUSE ks2", true)]
        [TestCase("SELECT * FROM ks2.table", false)]
        [TestCase("USEFUL ks2", false)]
        [TestCase("/* unfinished comment", false)]
        public void Should_Recognize_Keyspace_Switch_Queries(string query, bool expected)
        {
            Assert.AreEqual(expected, CqlQueryTools.IsUseKeyspaceCql(query));
        }

        [Test, TestCase(true), TestCase(false)]
        public void Should_ThrowException_When_NoValidHosts(bool currentHostRetry)
        {
            var mockSession = Mock.Of<IInternalSession>();
            var mockStatement = Mock.Of<IStatement>();
            var requestHandlerFactory = Mock.Of<IRequestHandlerFactory>();
            var requestTrackingInfo = new SessionRequestInfo(mockStatement, null);
            Mock.Get(requestHandlerFactory)
                .Setup(r => r.CreateAsync(
                    It.IsAny<IInternalSession>(),
                    It.IsAny<ISerializer>(),
                    It.IsAny<IRequest>(),
                    It.IsAny<IStatement>(),
                    It.IsAny<IRequestOptions>()))
                .Returns(Task.FromResult(Mock.Of<IRequestHandler>()));
            var config = new TestConfigurationBuilder
            {
                RequestHandlerFactory = requestHandlerFactory
            }.Build();
            Mock.Get(mockSession).SetupGet(m => m.Cluster.Configuration).Returns(config);
            var mockRequest = Mock.Of<IRequest>();
            var mockRequestExecution = Mock.Of<IRequestHandler>();
            Mock.Get(mockRequestExecution)
                .Setup(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Throws(new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>()));
            var sut = new RequestExecution(mockRequestExecution, mockSession, mockRequest, NullRequestObserver.Instance, requestTrackingInfo);

            Assert.Throws<NoHostAvailableException>(() => sut.Start(currentHostRetry));
        }

        [Test, TestCase(true), TestCase(false)]
        public void Should_NotThrowException_When_AValidHostIsObtained(bool currentHostRetry)
        {
            var mockSession = Mock.Of<IInternalSession>();
            var requestHandlerFactory = Mock.Of<IRequestHandlerFactory>();
            var mockStatement = Mock.Of<IStatement>();
            var requestTrackingInfo = new SessionRequestInfo(mockStatement, null);
            Mock.Get(requestHandlerFactory)
                .Setup(r => r.CreateAsync(
                    It.IsAny<IInternalSession>(),
                    It.IsAny<ISerializer>(),
                    It.IsAny<IRequest>(),
                    It.IsAny<IStatement>(),
                    It.IsAny<IRequestOptions>()))
                .Returns(Task.FromResult(Mock.Of<IRequestHandler>()));
            var config = new TestConfigurationBuilder
            {
                RequestHandlerFactory = requestHandlerFactory
            }.Build();
            Mock.Get(mockSession).SetupGet(m => m.Cluster.Configuration).Returns(config);
            var mockRequest = Mock.Of<IRequest>();
            var mockRequestExecution = Mock.Of<IRequestHandler>();
            var host = new Host(
                new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047),
                new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(
                host,
                HostDistance.Local);
            Mock.Get(mockRequestExecution)
                .SetupSequence(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost)
                .Throws(new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>()));
            var sut = new RequestExecution(mockRequestExecution, mockSession, mockRequest, NullRequestObserver.Instance, requestTrackingInfo);

            sut.Start(currentHostRetry);
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void Should_SendRequest_When_AConnectionIsObtained(bool currentHostRetry, bool useKeyspaceSwitch)
        {
            var mockSession = Mock.Of<IInternalSession>();
            var requestHandlerFactory = Mock.Of<IRequestHandlerFactory>();
            var mockStatement = Mock.Of<IStatement>();
            var requestTrackingInfo = new SessionRequestInfo(mockStatement, "ks1");
            Mock.Get(requestHandlerFactory)
                .Setup(r => r.CreateAsync(
                    It.IsAny<IInternalSession>(),
                    It.IsAny<ISerializer>(),
                    It.IsAny<IRequest>(),
                    It.IsAny<IStatement>(),
                    It.IsAny<IRequestOptions>()))
                .Returns(Task.FromResult(Mock.Of<IRequestHandler>()));
            var config = new TestConfigurationBuilder
            {
                RequestHandlerFactory = requestHandlerFactory
            }.Build();
            Mock.Get(mockSession).SetupGet(m => m.Cluster.Configuration).Returns(config);
            var mockRequest = useKeyspaceSwitch
                ? (IRequest)new QueryRequest(
                    new SerializerManager(ProtocolVersion.V4).GetCurrentSerializer(),
                    "USE ks2", QueryProtocolOptions.Default, false, null)
                : Mock.Of<IRequest>();
            var mockParent = Mock.Of<IRequestHandler>();
            var connection = Mock.Of<IConnection>();
            var host = new Host(
                new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047),
                new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(
                host,
                HostDistance.Local);
            Mock.Get(mockParent)
                .Setup(m => m.GetConnectionToValidHostAsync(validHost, It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .ReturnsAsync(connection);
            Mock.Get(mockParent)
                .Setup(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost);
            Mock.Get(mockParent)
                .Setup(m => m.RequestOptions)
                .Returns(config.DefaultRequestOptions);
            Mock.Get(connection)
                .Setup(c => c.SendWithKeyspace(
                    It.IsAny<IRequest>(),
                    It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(),
                    It.IsAny<bool>()))
                .ReturnsAsync((OperationState)null);
            var sut = new RequestExecution(mockParent, mockSession, mockRequest, NullRequestObserver.Instance, requestTrackingInfo);

            sut.Start(currentHostRetry);
            TestHelper.RetryAssert(
                () =>
                {
                    Mock.Get(connection)
                        .Verify(
                            c => c.SendWithKeyspace(
                                mockRequest,
                                "ks1",
                                It.IsAny<Func<IRequestError, Response, Task>>(),
                                It.IsAny<int>(),
                                useKeyspaceSwitch),
                            Times.Once);
                });
        }

        [TestCase(null)]
        [TestCase(3)]
        public void Should_RetryRequestToSameHost_When_ConnectionFailsAndRetryDecisionIsRetrySameHost(int? shard)
        {
            var mockSession = Mock.Of<IInternalSession>();
            var requestHandlerFactory = Mock.Of<IRequestHandlerFactory>();
            var mockStatement = Mock.Of<IStatement>();
            var requestTrackingInfo = new SessionRequestInfo(mockStatement, null);
            Mock.Get(requestHandlerFactory)
                .Setup(r => r.CreateAsync(
                    It.IsAny<IInternalSession>(),
                    It.IsAny<ISerializer>(),
                    It.IsAny<IRequest>(),
                    It.IsAny<IStatement>(),
                    It.IsAny<IRequestOptions>()))
                .Returns(Task.FromResult(Mock.Of<IRequestHandler>()));
            var config = new TestConfigurationBuilder
            {
                RequestHandlerFactory = requestHandlerFactory
            }.Build();
            Mock.Get(mockSession).SetupGet(m => m.Cluster.Configuration).Returns(config);
            var mockRequest = Mock.Of<IRequest>();
            var mockParent = Mock.Of<IRequestHandler>();
            var connection = Mock.Of<IConnection>();

            // Setup hosts
            var host = new Host(
                new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047),
                new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(
                host,
                HostDistance.Local,
                shard);
            var secondHost = new Host(
                new IPEndPoint(IPAddress.Parse("127.0.0.2"), 9047),
                new ConstantReconnectionPolicy(1)); // second host should never be used if test passes
            var secondValidHost = ValidHost.New(
                secondHost,
                HostDistance.Local);

            // Setup query plan
            Mock.Get(mockParent)
                .SetupSequence(m => m.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost)
                .Returns(secondValidHost)
                .Throws(new NoHostAvailableException("shouldn't reach here"));

            // Setup retry policy
            var exception = new OverloadedException(string.Empty);
            Mock.Get(mockParent)
                .SetupGet(m => m.RetryPolicy)
                .Returns(() =>
                    Mock.Of<IExtendedRetryPolicy>(a =>
                        a.OnRequestError(
                            It.IsAny<IStatement>(), config, exception, 0)
                        == RetryDecision.Retry(null, true)));

            // Setup connection failure
            Mock.Get(mockParent)
                .Setup(m => m.GetConnectionToValidHostAsync(validHost, It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .ThrowsAsync(exception);

            // Setup successful second connection on the same host retry (different method call - ValidateHostAndGetConnectionAsync),
            // on the shard the query plan chose
            Mock.Get(mockParent)
                .Setup(m => m.ValidateHostAndGetConnectionAsync(new RoutingTarget(validHost.Host, shard), It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .ReturnsAsync(connection);

            Mock.Get(mockParent)
                .Setup(m => m.RequestOptions)
                .Returns(config.DefaultRequestOptions);
            Mock.Get(connection)
                .Setup(c => c.SendWithKeyspace(
                    It.IsAny<IRequest>(),
                    It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(),
                    It.IsAny<int>(),
                    It.IsAny<bool>()))
                .ReturnsAsync((OperationState)null);

            var sut = new RequestExecution(mockParent, mockSession, mockRequest, NullRequestObserver.Instance, requestTrackingInfo);
            sut.Start(false);

            // Validate request is sent
            TestHelper.RetryAssert(
                () =>
                {
                    Mock.Get(connection).Verify(
                        c => c.SendWithKeyspace(
                            mockRequest,
                            null,
                            It.IsAny<Func<IRequestError, Response, Task>>(),
                            It.IsAny<int>(),
                            false),
                        Times.Once);
                });

            // Validate that there were 2 connection attempts (1 with each method)
            Mock.Get(mockParent).Verify(
                m => m.GetConnectionToValidHostAsync(validHost, It.IsAny<Dictionary<IPEndPoint, Exception>>()),
                Times.Once);
            Mock.Get(mockParent).Verify(
                m => m.ValidateHostAndGetConnectionAsync(new RoutingTarget(validHost.Host, shard), It.IsAny<Dictionary<IPEndPoint, Exception>>()),
                Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_PreserveFatalAcquisitionFailure_When_RetryingCurrentHost(bool fatal)
        {
            var config = new TestConfigurationBuilder().Build();
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Cluster.Configuration).Returns(config);
            var parent = new Mock<IRequestHandler>();
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9047), new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(host, HostDistance.Local);
            var initialFailure = new OverloadedException("retry current host");
            Exception retryFailure = fatal
                ? new OutOfMemoryException("fatal connection acquisition")
                : new InvalidOperationException("ordinary connection acquisition");
            var exhausted = new NoHostAvailableException("query plan exhausted");
            var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            parent.SetupSequence(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost)
                .Throws(exhausted);
            parent.Setup(value => value.GetConnectionToValidHostAsync(
                    validHost, It.IsAny<IDictionary<IPEndPoint, Exception>>()))
                .ThrowsAsync(initialFailure);
            parent.Setup(value => value.ValidateHostAndGetConnectionAsync(
                    new RoutingTarget(host, null), It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .ThrowsAsync(retryFailure);
            parent.SetupGet(value => value.RetryPolicy)
                .Returns(Mock.Of<IExtendedRetryPolicy>(value =>
                    value.OnRequestError(It.IsAny<IStatement>(), config, initialFailure, 0)
                        == RetryDecision.Retry(null, true)));
            parent.SetupGet(value => value.RequestOptions).Returns(config.DefaultRequestOptions);
            parent.Setup(value => value.SetCompletedAsync(It.IsAny<Exception>(), It.IsAny<RowSet>()))
                .Callback<Exception, RowSet>((error, _) => completed.TrySetResult(error))
                .ReturnsAsync(true);
            parent.Setup(value => value.SetNoMoreHostsAsync(It.IsAny<NoHostAvailableException>(), It.IsAny<IRequestExecution>()))
                .Callback<NoHostAvailableException, IRequestExecution>((error, _) => completed.TrySetResult(error))
                .Returns(Task.CompletedTask);
            var execution = new RequestExecution(
                parent.Object, session.Object, Mock.Of<IRequest>(), NullRequestObserver.Instance,
                new SessionRequestInfo(Mock.Of<IStatement>(), null));

            execution.Start(false);

            var returnedError = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreSame(fatal ? retryFailure : exhausted, returnedError);
            parent.Verify(value => value.ValidateHostAndGetConnectionAsync(
                new RoutingTarget(host, null), It.IsAny<Dictionary<IPEndPoint, Exception>>()), Times.Once);
            parent.Verify(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()),
                Times.Exactly(fatal ? 1 : 2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Should_Not_Block_Response_Callback_When_Reprepare_Waits_For_Another_Keyspace(bool useBatch)
        {
            var serializerManager = new SerializerManager(ProtocolVersion.V4);
            var serializer = serializerManager.GetCurrentSerializer();
            var preparedStatement = new PreparedStatement(
                null, new byte[] { 1 }, null, "SELECT * FROM table1", "ks1", serializerManager, false);
            var boundStatement = preparedStatement.Bind();
            var statement = useBatch ? (IStatement)new BatchStatement().Add(boundStatement) : boundStatement;
            var request = Mock.Of<IRequest>();
            var host = new Host(new IPEndPoint(IPAddress.Loopback, 9047), new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(host, HostDistance.Local);
            var executeSent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reprepareStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingSend = new TaskCompletionSource<OperationState>(TaskCreationOptions.RunContinuationsAsynchronously);
            InternalPrepareRequest reprepareRequest = null;
            var connection = new Mock<IConnection>();
            var connectionEndPoint = new Mock<IConnectionEndPoint>();
            connectionEndPoint.SetupGet(value => value.EndpointFriendlyName).Returns("test-node");
            connection.SetupGet(value => value.EndPoint).Returns(connectionEndPoint.Object);
            connection.SetupGet(value => value.Keyspace).Returns("ks2");
            connection
                .Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns<IRequest, string, Func<IRequestError, Response, Task>, int, bool>((sentRequest, keyspace, callback, _, __) =>
                {
                    if (sentRequest is InternalPrepareRequest prepareRequest)
                    {
                        reprepareRequest = prepareRequest;
                        reprepareStarted.SetResult(keyspace);
                        // The ks1 send waits until a later ks2 response releases its reservation.
                        return pendingSend.Task;
                    }
                    executeSent.SetResult(callback);
                    return Task.FromResult<OperationState>(null);
                });
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Keyspace).Returns("ks2");
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(value => value.Serializer).Returns(serializer);
            parent.SetupGet(value => value.Statement).Returns(statement);
            parent.SetupGet(value => value.RequestOptions)
                .Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            parent.Setup(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost);
            parent.Setup(value => value.GetConnectionToValidHostAsync(
                    validHost, It.IsAny<IDictionary<IPEndPoint, Exception>>()))
                .ReturnsAsync(connection.Object);
            var execution = new RequestExecution(
                parent.Object, session.Object, request, NullRequestObserver.Instance,
                new SessionRequestInfo(statement, "ks2"));
            var laterOperation = OperationStateExtensions.CreateMock((_, __) => { });
            laterOperation.SetWireCompletionHandler(() => pendingSend.TrySetResult(null));

            execution.Start(false);
            var executeCallback = await executeSent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var callbackTask = executeCallback(
                RequestError.CreateServerError(new PreparedQueryNotFoundException("not prepared", new byte[] { 1 })), null);
            try
            {
                // Connection.InvokeReadCallbacks awaits callbacks sequentially within a response buffer.
                Assert.IsTrue(callbackTask.IsCompleted, "UNPREPARED must release the dispatcher before the keyspace drain completes.");
                await callbackTask.ConfigureAwait(false);
                Assert.AreEqual("ks1", await reprepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                Assert.AreEqual("ks1", reprepareRequest.Keyspace);
                Assert.IsFalse(pendingSend.Task.IsCompleted);

                await laterOperation.SetCompleted()(null, null, 0).ConfigureAwait(false);
                Assert.IsTrue(pendingSend.Task.IsCompleted);
                connection.Verify(value => value.SetKeyspace(It.IsAny<string>()), Times.Never);
            }
            finally
            {
                pendingSend.TrySetResult(null);
                await callbackTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task Should_Not_Retry_A_Reprepare_That_Fails_After_The_Request_Completed()
        {
            var serializerManager = new SerializerManager(ProtocolVersion.V4);
            var preparedStatement = new PreparedStatement(
                null, new byte[] { 1 }, null, "SELECT * FROM table1", null, serializerManager, false);
            var boundStatement = preparedStatement.Bind();
            var host = new Host(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047), new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(host, HostDistance.Local);
            var executeSent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reprepareSent = new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            var connectionEndPoint = new Mock<IConnectionEndPoint>();
            connectionEndPoint.SetupGet(value => value.EndpointFriendlyName).Returns("test-node");
            connection.SetupGet(value => value.EndPoint).Returns(connectionEndPoint.Object);
            connection
                .Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns<IRequest, string, Func<IRequestError, Response, Task>, int, bool>((sentRequest, _, callback, __, ___) =>
                {
                    (sentRequest is InternalPrepareRequest ? reprepareSent : executeSent).SetResult(callback);
                    return Task.FromResult<OperationState>(null);
                });
            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.Keyspace).Returns((string)null);
            var retryPolicy = new Mock<IExtendedRetryPolicy>(MockBehavior.Strict);
            var completed = false;
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(value => value.Serializer).Returns(serializerManager.GetCurrentSerializer());
            parent.SetupGet(value => value.Statement).Returns(boundStatement);
            parent.SetupGet(value => value.RetryPolicy).Returns(retryPolicy.Object);
            parent.SetupGet(value => value.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            parent.Setup(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>())).Returns(validHost);
            parent
                .Setup(value => value.GetConnectionToValidHostAsync(validHost, It.IsAny<IDictionary<IPEndPoint, Exception>>()))
                .ReturnsAsync(connection.Object);
            parent.Setup(value => value.SetNodeExecutionCompleted(It.IsAny<Guid>())).Returns(true);
            parent.Setup(value => value.HasCompleted()).Returns(() => completed);
            var execution = new RequestExecution(
                parent.Object, session.Object, Mock.Of<IRequest>(), NullRequestObserver.Instance,
                new SessionRequestInfo(boundStatement, null));

            execution.Start(false);
            var executeCallback = await executeSent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await executeCallback(
                RequestError.CreateServerError(new PreparedQueryNotFoundException("not prepared", new byte[] { 1 })), null)
                .ConfigureAwait(false);
            var reprepareCallback = await reprepareSent.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            // The caller cancels while the PREPARE runs, then the PREPARE fails
            completed = true;
            await reprepareCallback(RequestError.CreateServerError(new OverloadedException("overloaded")), null).ConfigureAwait(false);

            retryPolicy.VerifyNoOtherCalls();
            parent.Verify(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()), Times.Once);
            parent.Verify(value => value.SetCompletedAsync(It.IsAny<Exception>(), It.IsAny<RowSet>()), Times.Never);
        }

        [Test]
        public async Task Should_Snapshot_Unprepared_Id_Before_Invoking_Request_Tracker()
        {
            var serializerManager = new SerializerManager(ProtocolVersion.V4);
            var serializer = serializerManager.GetCurrentSerializer();
            var originalId = new byte[] { 1 };
            var preparedStatement = new PreparedStatement(
                null, originalId, null, "SELECT * FROM table1", null, serializerManager, false);
            var boundStatement = preparedStatement.Bind();
            var request = Mock.Of<IRequest>();
            var host = new Host(
                new IPEndPoint(IPAddress.Parse("127.0.0.1"), 9047),
                new ConstantReconnectionPolicy(1));
            var validHost = ValidHost.New(host, HostDistance.Local);

            var executeSent =
                new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var reprepareSent =
                new TaskCompletionSource<Func<IRequestError, Response, Task>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<IConnection>();
            var connectionEndPoint = new Mock<IConnectionEndPoint>();
            connectionEndPoint.SetupGet(value => value.EndpointFriendlyName).Returns("test-node");
            connection.SetupGet(value => value.EndPoint).Returns(connectionEndPoint.Object);
            connection
                .Setup(value => value.SendWithKeyspace(
                    It.IsAny<IRequest>(), It.IsAny<string>(),
                    It.IsAny<Func<IRequestError, Response, Task>>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns<IRequest, string, Func<IRequestError, Response, Task>, int, bool>((sentRequest, _, callback, __, ___) =>
                {
                    if (sentRequest is InternalPrepareRequest)
                    {
                        reprepareSent.SetResult(callback);
                    }
                    else
                    {
                        executeSent.SetResult(callback);
                    }
                    return Task.FromResult<OperationState>(null);
                });

            byte[] invalidatedId = null;
            var cluster = new Mock<IInternalCluster>();
            cluster
                .Setup(value => value.InvalidatePreparedStatement(
                    It.IsAny<byte[]>(), preparedStatement.Cql, preparedStatement.Keyspace))
                .Callback<byte[], string, string>((id, _, __) => invalidatedId = id);

            var session = new Mock<IInternalSession>();
            session.SetupGet(value => value.InternalCluster).Returns(cluster.Object);
            session.SetupGet(value => value.Keyspace).Returns((string)null);

            Exception completedException = null;
            var parent = new Mock<IRequestHandler>();
            parent.SetupGet(value => value.Serializer).Returns(serializer);
            parent.SetupGet(value => value.Statement).Returns(boundStatement);
            parent.SetupGet(value => value.RequestOptions).Returns(new TestConfigurationBuilder().Build().DefaultRequestOptions);
            parent
                .Setup(value => value.GetNextValidHost(It.IsAny<Dictionary<IPEndPoint, Exception>>()))
                .Returns(validHost);
            parent
                .Setup(value => value.GetConnectionToValidHostAsync(
                    validHost, It.IsAny<IDictionary<IPEndPoint, Exception>>()))
                .ReturnsAsync(connection.Object);
            parent.Setup(value => value.SetNodeExecutionCompleted(It.IsAny<Guid>())).Returns(true);
            parent
                .Setup(value => value.SetCompletedAsync(It.IsAny<Exception>(), It.IsAny<RowSet>()))
                .Callback<Exception, RowSet>((ex, _) => completedException = ex)
                .ReturnsAsync(true);

            var requestTracker = new Mock<IRequestTracker>();
            requestTracker
                .Setup(value => value.OnNodeErrorAsync(
                    It.IsAny<SessionRequestInfo>(), It.IsAny<NodeRequestInfo>(), It.IsAny<Exception>()))
                .Returns<SessionRequestInfo, NodeRequestInfo, Exception>((_, __, ex) =>
                {
                    if (ex is PreparedQueryNotFoundException preparedQueryNotFound)
                    {
                        // Public request trackers can mutate the exception's byte[] property.
                        preparedQueryNotFound.UnknownId[0] = 9;
                    }
                    return Task.CompletedTask;
                });
            var observer = new RequestTrackerObserver(requestTracker.Object);
            var requestTrackingInfo = new SessionRequestInfo(boundStatement, null);
            var execution = new RequestExecution(
                parent.Object, session.Object, request, observer, requestTrackingInfo);

            execution.Start(false);
            var executeCallback = await executeSent.Task.ConfigureAwait(false);
            var protocolException = new PreparedQueryNotFoundException(
                "not prepared", new byte[] { 1 });
            await executeCallback(
                RequestError.CreateServerError(protocolException), null).ConfigureAwait(false);

            var reprepareCallback = await reprepareSent.Task.ConfigureAwait(false);
            var response = new ProxyResultResponse(
                ResultResponse.ResultResponseKind.Prepared,
                new OutputPrepared(
                    new byte[] { 2 },
                    new RowSetMetadata { Columns = Array.Empty<CqlColumn>() },
                    new RowSetMetadata { Columns = Array.Empty<CqlColumn>() }));
            await reprepareCallback(null, response).ConfigureAwait(false);

            Assert.IsNotNull(invalidatedId);
            Assert.AreEqual(1, invalidatedId[0]);
            Assert.IsInstanceOf<PreparedStatementIdMismatchException>(completedException);
            Assert.AreEqual(1, ((PreparedStatementIdMismatchException)completedException).Id[0]);
        }

        private sealed class RecoveredConnectionTraceListener : LoggingTests.TestTraceListener
        {
            private readonly Action<string> _callback;

            internal RecoveredConnectionTraceListener(bool throwFromDiagnostic, bool fatal, Action<string> callback = null)
            {
                _callback = callback;
                if (throwFromDiagnostic)
                {
                    Failure = fatal
                        ? (Exception)new OutOfMemoryException("fatal diagnostic callback")
                        : new InvalidOperationException("diagnostic callback failed");
                }
            }

            internal Exception Failure { get; }

            internal TaskCompletionSource<bool> Reported { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TaskCompletionSource<bool> SpeculativeExecutionExhausted { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override void WriteLine(string message)
            {
                base.WriteLine(message);
                _callback?.Invoke(message);
                if (message.Contains("Could not obtain an available host for speculative execution"))
                {
                    SpeculativeExecutionExhausted.TrySetResult(true);
                }

                if (message.Contains("Request consumed"))
                {
                    Reported.TrySetResult(true);
                    if (Failure != null)
                    {
                        throw Failure;
                    }
                }
            }
        }
    }
}
