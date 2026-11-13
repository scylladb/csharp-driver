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
