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
        [TestCase("connection", false, false)]
        [TestCase("connection", true, false)]
        [TestCase("no-host", false, false)]
        [TestCase("no-host", true, false)]
        [TestCase("connection", false, true)]
        [TestCase("connection", true, true)]
        [TestCase("no-host", false, true)]
        [TestCase("no-host", true, true)]
        [NonParallelizable]
        public void Should_ClassifyFatalEnvelopeCausesConsistently(string envelope, bool returnedError, bool fatalSink)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var fatal = new OutOfMemoryException("Distinct fatal envelope cause");
            Exception failure = envelope == "connection"
                ? new ConnectionFailure(fatal, Array.Empty<Exception>(), Array.Empty<Exception>())
                : new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = fatal });
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(fatalSink, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                Exception returned = returnedError ? new InvalidOperationException("Unrelated returned cause") : null;
                if (fatalSink)
                {
                    Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(() => collector.Report(returned)));
                }
                else
                {
                    collector.Report(returned);
                }

                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains("Request consumed a fatal execution failure", message);
                StringAssert.Contains(fatal.Message, message);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("connection", false)]
        [TestCase("connection", true)]
        [TestCase("no-host", false)]
        [TestCase("no-host", true)]
        [NonParallelizable]
        public void Should_PreserveAggregateContextWhenOnlyEnvelopeShapeChanges(string envelope, bool returnedInside)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var leaf = new InvalidOperationException("Aggregate shape-only child");
            Exception child = envelope == "connection"
                ? new ConnectionFailure(leaf, Array.Empty<Exception>(), Array.Empty<Exception>())
                : new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = leaf });
            AggregateException aggregate = null;
            try
            {
                throw new AggregateException("Distinct aggregate shape-only context", child);
            }
            catch (AggregateException error)
            {
                aggregate = error;
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, aggregate);
                collector.Report(returnedInside ? leaf : new InvalidOperationException("Unrelated returned cause"));
                var messages = listener.Messages.Values.Where(value => value.Contains("Request consumed")).ToArray();
                if (returnedInside)
                {
                    Assert.AreEqual(0, messages.Length);
                }
                else
                {
                    var message = messages.Single();
                    StringAssert.Contains(aggregate.Message, message);
                    StringAssert.Contains(aggregate.StackTrace, message);
                    StringAssert.Contains(leaf.Message, message);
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
        public void Should_PreserveShallowWideAggregateContext(bool thrown)
        {
            var leaves = Enumerable.Range(0, 128).Select(i => new InvalidOperationException("Wide leaf " + i)).ToArray();
            var aggregate = new AggregateException("Distinct shallow wide context", leaves);
            if (thrown)
            {
                try
                {
                    throw aggregate;
                }
                catch (AggregateException error)
                {
                    aggregate = error;
                }
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(new IPEndPoint(IPAddress.Loopback, 9042), aggregate);
                collector.Report(null);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains(aggregate.Message, message);
                if (thrown)
                {
                    StringAssert.Contains(aggregate.StackTrace, message);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [Test]
        public void Should_ProjectOverlappingCauseChainsWithoutRepeatingReachabilityWalks()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var nodes = Enumerable.Range(0, 20000)
                .Select(_ => new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>())).ToArray();
            var leaf = new InvalidOperationException("Distinct overlapping chain leaf");
            for (var i = 0; i < nodes.Length - 1; i++)
            {
                nodes[i].Errors[host] = nodes[i + 1];
            }

            nodes[nodes.Length - 1].Errors[host] = leaf;
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(new AggregateException(nodes),
                new InvalidOperationException("Unrelated returned cause"));
            Assert.IsNotNull(projected);
            Assert.IsFalse(Utils.IsFatalException(projected));
            Assert.AreSame(leaf, nodes[nodes.Length - 1].Errors[host]);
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
            using var listener = new RecoveredConnectionTraceListener(false, false);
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

        [Test]
        [NonParallelizable]
        public void Should_ProjectDeepCyclicGraphWithoutUsingCallStack()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var nodes = Enumerable.Range(0, 20000)
                .Select(_ => new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>())).ToArray();
            for (var i = 0; i < nodes.Length; i++)
            {
                nodes[i].Errors[host] = nodes[(i + 1) % nodes.Length];
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, nodes[0]);
                collector.Report(new InvalidOperationException("Different returned cause"));
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains("contains a cycle", message);
                Assert.Less(message.Length, 20000);
                Assert.AreSame(nodes[0], nodes[nodes.Length - 1].Errors[host]);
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
        public void Should_RenderDeepOrdinaryGraphWithoutUsingCallStack(bool filterReturned)
        {
            var leaf = new InvalidOperationException("Deep distinct leaf");
            var returned = new InvalidOperationException("Deep returned cause must not be logged");
            Exception graph = filterReturned ? new AggregateException(returned, leaf) : leaf;
            for (var i = 0; i < 10000; i++)
            {
                graph = new DriverException("Deep wrapper " + i, graph);
            }

            if (filterReturned)
            {
                graph = new OutOfMemoryException(returned.Message, graph);
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(new IPEndPoint(IPAddress.Loopback, 9042), graph);
                collector.Report(returned);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains(leaf.Message, message);
                if (filterReturned)
                {
                    StringAssert.DoesNotContain(returned.Message, message);
                    StringAssert.Contains("System.OutOfMemoryException", message);
                }
                else
                {
                    StringAssert.Contains(graph.Message, message);
                }

                Assert.Less(message.Length, 2000000);
                Assert.AreEqual(filterReturned, Utils.IsFatalException(graph));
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
        public void Should_RenderSupplementalFailuresOnlyInConsumedDiagnostic(bool noHostWrapper)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var preferred = new InvalidOperationException("Preferred diagnostic cause");
            var superseded = new InvalidOperationException("Superseded diagnostic cause");
            var unresolved = new InvalidOperationException("Unresolved diagnostic cause");
            var envelope = new ConnectionFailure(preferred, new[] { superseded }, new[] { unresolved });
            Exception failure = noHostWrapper
                ? new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = envelope })
                : envelope;
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                StringAssert.DoesNotContain(superseded.Message, envelope.ToString());
                StringAssert.DoesNotContain(unresolved.Message, envelope.ToString());
                collector.Record(host, failure);
                collector.Report(null);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains(preferred.ToString(), message);
                StringAssert.Contains(superseded.ToString(), message);
                StringAssert.Contains(unresolved.ToString(), message);
                Assert.AreSame(preferred, envelope.InnerException);
                Assert.AreSame(superseded, envelope.SupersededConnectionErrors[0]);
                Assert.AreSame(unresolved, envelope.UnresolvedResolutionErrors[0]);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("preferred", false)]
        [TestCase("superseded", false)]
        [TestCase("unresolved", false)]
        [TestCase("preferred", true)]
        [TestCase("superseded", true)]
        [TestCase("unresolved", true)]
        [NonParallelizable]
        public void Should_PreserveShallowAggregateDiagnosticContext(string category, bool shared)
        {
            var leaf = new InvalidOperationException("Aggregate child cause");
            AggregateException aggregate = null;
            try
            {
                throw new AggregateException("Distinct aggregate context for " + category,
                    shared ? new AggregateException(leaf, leaf) : leaf);
            }
            catch (AggregateException error)
            {
                aggregate = error;
            }

            var preferred = category == "preferred" ? (Exception)aggregate : new InvalidOperationException("Preferred cause");
            var failure = new ConnectionFailure(preferred,
                category == "superseded" ? new[] { aggregate } : Array.Empty<Exception>(),
                category == "unresolved" ? new[] { aggregate } : Array.Empty<Exception>());
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(new IPEndPoint(IPAddress.Loopback, 9042), failure);
                collector.Report(null);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                if (!shared)
                {
                    StringAssert.Contains(aggregate.Message, message);
                }

                StringAssert.Contains(aggregate.StackTrace, message);
                StringAssert.Contains(leaf.Message, message);
                Assert.Less(message.Length, 20000);
                Assert.AreSame(preferred, failure.PreferredError);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("same", false)]
        [TestCase("same", true)]
        [TestCase("aggregate", false)]
        [TestCase("aggregate", true)]
        [TestCase("ordinary", false)]
        [TestCase("ordinary", true)]
        [TestCase("no-host", false)]
        [TestCase("no-host", true)]
        [TestCase("connection", false)]
        [TestCase("connection", true)]
        [NonParallelizable]
        public void Should_NotReplayCausesReturnedByCallerCancellation(string wrapper, bool retainBeforeCancellation)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new OperationCanceledException("Already returned cancellation cause");
            Exception inner = returned;
            if (wrapper == "aggregate")
            {
                inner = new AggregateException(returned, returned);
            }
            else if (wrapper == "ordinary")
            {
                inner = new DriverException("Cancellation inner wrapper", returned);
            }
            else if (wrapper == "no-host")
            {
                inner = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = returned });
            }
            else if (wrapper == "connection")
            {
                inner = new ConnectionFailure(returned, Array.Empty<Exception>(), null);
            }

            var cancellation = wrapper == "same" ? returned : new OperationCanceledException("Caller canceled", inner);
            var consumed = new InvalidOperationException("Distinct consumed cause after cancellation");
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                if (retainBeforeCancellation)
                {
                    collector.Record(host, returned);
                    collector.Record(host, consumed);
                    collector.Report(new AggregateException(returned, consumed));
                }

                collector.SelectCallerCancellation(cancellation);
                collector.Record(host, returned);
                collector.Report(cancellation);
                Assert.AreEqual(
                    retainBeforeCancellation ? 1 : 0,
                    listener.Messages.Values.Count(message => message.Contains("Request consumed")));
                collector.Record(host, consumed);
                collector.Record(host, consumed);
                collector.Report(cancellation);
                collector.Record(host, returned);
                collector.Report(cancellation);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(1, messages.Length);
                StringAssert.Contains(consumed.Message, messages[0]);
                StringAssert.DoesNotContain(returned.Message, messages[0]);
                if (wrapper != "same")
                {
                    Assert.AreSame(inner, cancellation.InnerException);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [Test]
        [NonParallelizable]
        public void Should_NotRetainCausesReachableFromFatalReplacement()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cancellation = new OperationCanceledException("Selected caller cancellation");
            var trigger = new InvalidOperationException("Diagnostic trigger");
            var returnedThroughSink = new InvalidOperationException("Returned through fatal sink");
            var sinkFailure = new AggregateException(new OutOfMemoryException("Fatal sink"), returnedThroughSink);
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, trigger));
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, returnedThroughSink));
            var retained = 0;
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(sinkFailure);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                var actual = Assert.Throws<AggregateException>(() => ConsumedConnectionFailures.Report(
                    failures, cancellation, retainReturnedFailure: (retainedHost, error) =>
                    {
                        if (++retained > 3)
                        {
                            throw new InvalidOperationException("Retention replay did not terminate");
                        }

                        failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(retainedHost, error));
                    }, getReturnedError: () => cancellation));
                Assert.AreSame(sinkFailure, actual);
                Assert.AreEqual(0, retained);
                Assert.IsTrue(failures.IsEmpty);
                Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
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
        public void Should_PreserveFatalReplacementWhenLaterCausesAreRecorded(bool canReplaceReturnedError)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cancellation = new OperationCanceledException("Displaced caller cancellation");
            var returnedCause = new InvalidOperationException("Cause returned through fatal replacement");
            var sinkFailure = new AggregateException(new OutOfMemoryException("Fatal replacement"), returnedCause);
            var collector = new ConsumedConnectionFailures.Collector();
            collector.SelectCallerCancellation(cancellation);
            collector.Record(host, new InvalidOperationException("Initial diagnostic trigger"));
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(sinkFailure);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                Assert.AreSame(sinkFailure, Assert.Throws<AggregateException>(() => collector.Report(cancellation)));
                collector.Record(host, returnedCause);
                collector.Record(host, new InvalidOperationException("Later unrelated consumed cause"));

                Assert.DoesNotThrow(() => collector.Report(sinkFailure, canReplaceReturnedError));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(2, messages.Length);
                Assert.IsTrue(messages.Any(message => message.Contains("Later unrelated consumed cause")));
                Assert.IsFalse(messages.Any(message => message.Contains(returnedCause.Message)));
                collector.Report(sinkFailure, canReplaceReturnedError);
                Assert.AreEqual(messages.Length,
                    listener.Messages.Values.Count(message => message.Contains("Request consumed")));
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
        public void Should_DrainEarlierTentativeCausesWhenFatalSinkReplacesResult(bool returnedThroughSink)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var earlier = new InvalidOperationException("Earlier tentative cause");
            var fatal = new OutOfMemoryException("Fatal replacement");
            var sinkFailure = returnedThroughSink ? new AggregateException(fatal, earlier) : new AggregateException(fatal);
            var collector = new ConsumedConnectionFailures.Collector();
            collector.Record(host, earlier);
            collector.Report(earlier);
            collector.Record(host, new InvalidOperationException("Later diagnostic trigger"));
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(sinkFailure);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                Assert.AreSame(sinkFailure, Assert.Throws<AggregateException>(() => collector.Report(earlier)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedThroughSink ? 1 : 2, messages.Length);
                Assert.AreEqual(!returnedThroughSink, messages.Any(message => message.Contains(earlier.Message)));
                collector.SelectCallerCancellation(new OperationCanceledException("Later caller cancellation"));
                collector.Report(earlier, canReplaceReturnedError: false);
                Assert.AreEqual(messages.Length,
                    listener.Messages.Values.Count(message => message.Contains("Request consumed")));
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
        public void Should_PreserveWrapperContextWhenProjectionChangesOnlyGraphShape(bool returnedInside)
        {
            var returned = new InvalidOperationException("Returned wrapper text must not be logged");
            var leaf = new InvalidOperationException("Unreturned wrapper leaf");
            Exception graph = returnedInside ? new AggregateException(returned, leaf) : leaf;
            for (var i = 0; i < 12; i++)
            {
                graph = new AggregateException(graph, graph);
            }

            DriverException wrapper = null;
            try
            {
                throw new DriverException(returnedInside ? returned.Message : "Distinct ordinary wrapper context", graph);
            }
            catch (DriverException error)
            {
                wrapper = error;
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(new IPEndPoint(IPAddress.Loopback, 9042), wrapper);
                collector.Report(returned);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                StringAssert.Contains(leaf.Message, message);
                if (returnedInside)
                {
                    StringAssert.DoesNotContain(returned.Message, message);
                }
                else
                {
                    StringAssert.Contains(wrapper.Message, message);
                    StringAssert.Contains(wrapper.StackTrace, message);
                }

                Assert.IsFalse(Utils.IsFatalException(ConsumedConnectionFailures.ExcludeReturnedCauses(wrapper, returned)));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("success", false)]
        [TestCase("success", true)]
        [TestCase("ordinary", false)]
        [TestCase("ordinary", true)]
        [TestCase("fatal", false)]
        [TestCase("fatal", true)]
        [NonParallelizable]
        public void Should_PropagateFatalDiagnosticSinkUnlessReturnedFailureIsAlreadyFatal(string outcome, bool fatalConsumed)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            Exception returned = outcome == "success" ? null
                : outcome == "fatal" ? new OutOfMemoryException("Original returned fatal")
                : new InvalidOperationException("Original returned ordinary");
            Exception consumed = fatalConsumed ? new OutOfMemoryException("Consumed fatal")
                : new InvalidOperationException("Consumed ordinary");
            var collector = new ConsumedConnectionFailures.Collector();
            collector.Record(host, consumed);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                if (outcome == "fatal")
                {
                    Assert.DoesNotThrow(() => collector.Report(returned));
                }
                else
                {
                    Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(() => collector.Report(returned)));
                }

                Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
                collector.Report(returned);
                Assert.AreEqual(1, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        [NonParallelizable]
        public void Should_RespectCancellationOutcomeWhenDiagnosticSinkFails(bool fatalConsumed, bool canReplaceReturnedError)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cancellation = new OperationCanceledException("Caller cancellation displaced only when allowed");
            Exception consumed = fatalConsumed ? new OutOfMemoryException("Consumed fatal before sink failure")
                : new InvalidOperationException("Consumed ordinary before sink failure");
            var collector = new ConsumedConnectionFailures.Collector();
            collector.SelectCallerCancellation(cancellation);
            collector.Record(host, cancellation);
            collector.Record(host, consumed);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, true);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(
                    () => collector.Report(cancellation, canReplaceReturnedError)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(canReplaceReturnedError ? 2 : 1, messages.Length);
                Assert.IsTrue(messages.Any(message => message.Contains(consumed.Message)));
                Assert.AreEqual(canReplaceReturnedError, messages.Any(message => message.Contains(cancellation.Message)));
                collector.Report(canReplaceReturnedError ? listener.Failure : cancellation, canReplaceReturnedError);
                Assert.AreEqual(messages.Length, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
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
        public void Should_ReplayEarlierCancellationWhenLaterDiagnosticSinkReplacesResult(bool returnedThroughSink)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cancellation = new OperationCanceledException("Earlier provisional cancellation");
            var fatal = new OutOfMemoryException("Fatal replacement of provisional cancellation");
            var sinkFailure = returnedThroughSink ? new AggregateException(fatal, cancellation) : new AggregateException(fatal);
            using var listener = new RecoveredConnectionTraceListener(sinkFailure);
            var collector = new ConsumedConnectionFailures.Collector();
            collector.SelectCallerCancellation(cancellation);
            collector.Record(host, cancellation);
            collector.Report(cancellation);

            var consumed = new InvalidOperationException("Later consumed cause");
            collector.Record(host, consumed);
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                Assert.AreSame(sinkFailure, Assert.Throws<AggregateException>(() => collector.Report(cancellation)));
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(returnedThroughSink ? 1 : 2, messages.Length);
                Assert.IsTrue(messages.Any(message => message.Contains(consumed.Message)));
                Assert.AreEqual(!returnedThroughSink, messages.Any(message => message.Contains(cancellation.Message)));
                collector.Report(listener.Failure);
                Assert.AreEqual(messages.Length, listener.Messages.Values.Count(message => message.Contains("Request consumed")));
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [Test]
        [NonParallelizable]
        public async Task Should_ReplayTentativeFailuresWhenCancellationRacesWithRetention()
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var cancellation = new OperationCanceledException("Caller cancelled during retention");
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                for (var i = 0; i < 1000; i++)
                {
                    var collector = new ConsumedConnectionFailures.Collector();
                    var tentative = new InvalidOperationException("Tentative cause [" + i + "]");
                    collector.Record(host, tentative);
                    await Task.WhenAll(
                        Task.Run(() => collector.Report(tentative)),
                        Task.Run(() => collector.SelectCallerCancellation(cancellation))).WaitAsync(TimeSpan.FromSeconds(10));
                    collector.Report(cancellation, canReplaceReturnedError: false);
                    var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                    Assert.AreEqual(1, messages.Length);
                    StringAssert.Contains(tentative.Message, messages[0]);
                    listener.Messages.Clear();
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase(10, true, false, false, TraceLevel.Error)]
        [TestCase(10, true, false, false, TraceLevel.Verbose)]
        [TestCase(0, true, true, false, TraceLevel.Verbose)]
        [TestCase(10, true, false, true, TraceLevel.Verbose)]
        [TestCase(10, false, false, false, TraceLevel.Error)]
        [TestCase(0, false, true, true, TraceLevel.Error)]
        [NonParallelizable]
        public void Should_PreserveOpaqueWrapperClassificationWhenProjectingInnerCauses(
            int depth,
            bool opaque,
            bool returnedInner,
            bool fatalSink,
            TraceLevel level)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var returned = new InvalidQueryException("Returned opaque cause must not be printed");
            var hidden = new OutOfMemoryException("Unreturned hidden fatal cause");
            Exception graph = returnedInner ? new AggregateException(returned, hidden) : hidden;
            for (var i = 0; i < depth; i++)
            {
                graph = new AggregateException(graph, graph);
            }

            var failure = opaque ? new DriverException("Opaque ordinary wrapper", graph) : graph;
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(failure, returned);
            Assert.AreEqual(!opaque, Utils.IsFatalException(failure));
            Assert.AreEqual(!opaque, Utils.IsFatalException(projected));
            var failures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(true, fatalSink);
            Diagnostics.CassandraTraceSwitch.Level = level;
            Trace.Listeners.Add(listener);
            try
            {
                if (fatalSink && (level == TraceLevel.Verbose || !opaque))
                {
                    Assert.AreSame(listener.Failure, Assert.Throws<OutOfMemoryException>(
                        () => ConsumedConnectionFailures.Report(failures, returned)));
                }
                else
                {
                    Assert.DoesNotThrow(() => ConsumedConnectionFailures.Report(failures, returned));
                }

                Assert.IsEmpty(failures);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(level == TraceLevel.Verbose || !opaque ? 1 : 0, messages.Length);
                if (messages.Length != 0)
                {
                    Assert.AreEqual(!opaque, messages[0].Contains("Request consumed a fatal execution failure"));
                    StringAssert.Contains(hidden.Message, messages[0]);
                    StringAssert.DoesNotContain(returned.Message, messages[0]);
                }

                Assert.AreEqual(!opaque, Utils.IsFatalException(failure));
                if (opaque)
                {
                    Assert.AreSame(graph, failure.InnerException);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("connection", false)]
        [TestCase("connection", true)]
        [TestCase("no-host", false)]
        [TestCase("no-host", true)]
        [NonParallelizable]
        public void Should_BoundEnvelopeHeadersContainingSharedAggregateMessages(string envelope, bool fatalRoot)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var leaf = new InvalidOperationException("Distinct expanded envelope leaf");
            Exception graph = leaf;
            for (var i = 0; i < 16; i++)
            {
                graph = new AggregateException(graph, graph);
            }

            Exception failure = envelope == "connection"
                ? new ConnectionFailure(graph, Array.Empty<Exception>(), null)
                : new NoHostAvailableException(new Dictionary<IPEndPoint, Exception> { [host] = graph });
            if (fatalRoot)
            {
                failure = new AggregateException(new OutOfMemoryException("Independent envelope fatal"), failure);
            }

            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                collector.Report(null);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                Assert.Less(message.Length, 20000);
                StringAssert.Contains(leaf.Message, message);
                Assert.AreEqual(fatalRoot, message.Contains("Request consumed a fatal execution failure"));
                Assert.AreEqual(fatalRoot, Utils.IsFatalException(failure));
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
        public void Should_ClassifyRepeatedCyclicCausesIndependentlyOfCutProjections(bool fatalReturned, bool opaqueSecond)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            var fatal = new OutOfMemoryException("Fatal reachable through cyclic no-host causes");
            var first = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
            var second = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
            first.Errors[host] = second;
            first.Errors[new IPEndPoint(IPAddress.Loopback, 9043)] = fatal;
            second.Errors[host] = first;
            Exception repeated = new DriverException("First opaque cyclic path", first);
            for (var i = 0; i < 10; i++)
            {
                repeated = new AggregateException(repeated, repeated);
            }

            Exception secondPath = opaqueSecond ? new DriverException("Second opaque cyclic path", second) : second;
            var graph = new AggregateException(repeated, secondPath);
            Exception returned = fatalReturned ? fatal : new InvalidOperationException("Different returned cause");
            var expectedFatal = !fatalReturned && !opaqueSecond;
            var projected = ConsumedConnectionFailures.ExcludeReturnedCauses(graph, returned);
            Assert.AreEqual(expectedFatal, Utils.IsFatalException(projected));
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Error;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, graph);
                collector.Report(returned);
                Assert.AreEqual(expectedFatal ? 1 : 0,
                    listener.Messages.Values.Count(value => value.Contains("Request consumed a fatal execution failure")));
                Assert.AreSame(second, first.Errors[host]);
                Assert.AreSame(fatal, first.Errors[new IPEndPoint(IPAddress.Loopback, 9043)]);
                Assert.AreSame(first, second.Errors[host]);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("no-host")]
        [TestCase("ordinary")]
        [TestCase("fatal")]
        [TestCase("connection")]
        [NonParallelizable]
        public void Should_ReportEveryDistinctEndpointCauseAfterSuccess(string wrapper)
        {
            var errors = new Dictionary<IPEndPoint, Exception>();
            for (var i = 0; i < 3; i++)
            {
                errors.Add(new IPEndPoint(IPAddress.Loopback, 9042 + i),
                    new InvalidOperationException("Distinct successful endpoint cause " + i));
            }

            var noHost = new NoHostAvailableException(errors);
            Exception failure = wrapper == "ordinary" ? new DriverException("Ordinary no-host wrapper", noHost)
                : wrapper == "fatal" ? new OutOfMemoryException("Fatal no-host wrapper", noHost)
                : wrapper == "connection" ? new ConnectionFailure(noHost, Array.Empty<Exception>(), null)
                : noHost;
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = TraceLevel.Verbose;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(errors.Keys.First(), failure);
                collector.Report(null);
                collector.Record(errors.Keys.First(), failure);
                collector.Report(null);
                var message = listener.Messages.Values.Single(value => value.Contains("Request consumed"));
                foreach (var error in errors)
                {
                    StringAssert.Contains(error.Value.Message, message);
                    Assert.AreSame(error.Value, noHost.Errors[error.Key]);
                }

                Assert.AreEqual(wrapper == "fatal", message.Contains("Request consumed a fatal execution failure"));
                Assert.AreEqual(wrapper == "fatal", Utils.IsFatalException(failure));
                Assert.IsNull(noHost.InnerException);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
        }

        [TestCase("aggregate", false, false, TraceLevel.Verbose)]
        [TestCase("aggregate", true, false, TraceLevel.Error)]
        [TestCase("ordinary", false, true, TraceLevel.Error)]
        [TestCase("ordinary", true, false, TraceLevel.Verbose)]
        [TestCase("connection-failure", false, true, TraceLevel.Error)]
        [TestCase("no-host", false, true, TraceLevel.Error)]
        [TestCase("ordinary", false, true, TraceLevel.Off)]
        [TestCase("aggregate", false, false, TraceLevel.Off)]
        [NonParallelizable]
        public void Should_BoundSuccessfulSharedFailureDiagnostics(string wrapper, bool fatalLeaf, bool fatalRoot, TraceLevel level)
        {
            var host = new IPEndPoint(IPAddress.Loopback, 9042);
            Exception leaf = fatalLeaf
                ? new OutOfMemoryException("Shared successful fatal leaf")
                : new InvalidOperationException("Shared successful ordinary leaf");
            var distinct = new List<Exception> { leaf };
            var originalEdges = new List<AggregateException>();
            Exception graph = leaf;
            for (var i = 0; i < 10; i++)
            {
                var late = new InvalidOperationException("Distinct successful cause " + i);
                distinct.Add(late);
                var aggregate = new AggregateException(graph, graph, late);
                originalEdges.Add(aggregate);
                graph = aggregate;
            }

            Exception failure = graph;
            if (wrapper == "ordinary")
            {
                failure = new DriverException("Successful ordinary wrapper", graph);
            }
            else if (wrapper == "connection-failure")
            {
                failure = new ConnectionFailure(new DriverException("Preferred successful cause"), new[] { graph }, null);
            }
            else if (wrapper == "no-host")
            {
                var noHost = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());
                noHost.Errors[host] = graph;
                failure = noHost;
            }

            if (fatalRoot)
            {
                failure = new AggregateException(new OutOfMemoryException("Independent fatal cause"), failure);
            }

            var expectedFatal = fatalRoot || (wrapper == "aggregate" && fatalLeaf);
            Assert.AreEqual(expectedFatal, Utils.IsFatalException(failure));
            var collector = new ConsumedConnectionFailures.Collector();
            var previousLevel = Diagnostics.CassandraTraceSwitch.Level;
            using var listener = new RecoveredConnectionTraceListener(false, false);
            Diagnostics.CassandraTraceSwitch.Level = level;
            Trace.Listeners.Add(listener);
            try
            {
                collector.Record(host, failure);
                collector.Report(null);
                collector.Record(host, failure);
                collector.Report(null);
                var messages = listener.Messages.Values.Where(message => message.Contains("Request consumed")).ToArray();
                Assert.AreEqual(level == TraceLevel.Off ? 0 : 1, messages.Length);
                if (messages.Length != 0)
                {
                    Assert.Less(messages[0].Length, 20000, "A small shared graph must have bounded diagnostic output.");
                    foreach (var cause in distinct)
                    {
                        StringAssert.Contains(cause.Message, messages[0]);
                    }

                    if (wrapper == "ordinary")
                    {
                        StringAssert.Contains("Successful ordinary wrapper", messages[0]);
                    }

                    Assert.AreEqual(expectedFatal, messages[0].Contains("Request consumed a fatal execution failure"));
                }

                Assert.AreEqual(expectedFatal, Utils.IsFatalException(failure));
                for (var i = 0; i < originalEdges.Count; i++)
                {
                    var original = i == 0 ? leaf : originalEdges[i - 1];
                    Assert.AreSame(original, originalEdges[i].InnerExceptions[0]);
                    Assert.AreSame(original, originalEdges[i].InnerExceptions[1]);
                }
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                Diagnostics.CassandraTraceSwitch.Level = previousLevel;
            }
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
            internal RecoveredConnectionTraceListener(Exception failure)
            {
                Failure = failure;
            }

            internal RecoveredConnectionTraceListener(bool throwFromDiagnostic, bool fatal)
            {
                if (throwFromDiagnostic)
                {
                    Failure = fatal
                        ? (Exception)new OutOfMemoryException("fatal diagnostic callback")
                        : new InvalidOperationException("diagnostic callback failed");
                }
            }

            internal Exception Failure { get; }

            public override void WriteLine(string message)
            {
                base.WriteLine(message);
                if (message.Contains("Request consumed") && Failure != null)
                {
                    throw Failure;
                }
            }
        }
    }
}
