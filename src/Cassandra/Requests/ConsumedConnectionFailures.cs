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

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;

using Cassandra.Connections;

namespace Cassandra.Requests
{
    /// <summary>
    /// Reports connection failures consumed by a request without duplicating causes returned to its caller.
    /// </summary>
    internal static class ConsumedConnectionFailures
    {
        private static readonly Logger Logger = new Logger(typeof(ConsumedConnectionFailures));

        internal static void Report(
            ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> failures,
            Exception returnedError,
            ConcurrentDictionary<Exception, byte> reportedFailures = null,
            bool canReplaceReturnedError = true,
            Action<IPEndPoint, Exception> retainReturnedFailure = null,
            Func<Exception> getReturnedError = null,
            Action<HashSet<Exception>> replayTentativeReturnedFailures = null)
        {
            if (failures == null || failures.IsEmpty)
            {
                return;
            }

            var returnedCauses = returnedError == null ? null : GetReturnedCauses(returnedError);
            reportedFailures ??= new ConcurrentDictionary<Exception, byte>(ReferenceEqualityComparer.Instance);
            var filteredFailures = new List<KeyValuePair<IPEndPoint, Exception>>();
            Exception fatalDiagnostic = null;
            while (failures.TryDequeue(out var failure))
            {
                // Follow cancellation only while the supplied result can still change.
                // A fixed or fatal result also governs observations recorded by later calls.
                var currentError = !canReplaceReturnedError || Utils.IsFatalException(returnedError)
                    ? returnedError
                    : fatalDiagnostic ?? getReturnedError?.Invoke() ?? returnedError;
                if (!ReferenceEquals(currentError, returnedError))
                {
                    returnedError = currentError;
                    returnedCauses = GetReturnedCauses(returnedError);
                }

                // Fixed and fatal outcomes cannot become consumed through cancellation replay.
                if (returnedCauses != null && canReplaceReturnedError && fatalDiagnostic == null &&
                    !Utils.IsFatalException(returnedError))
                {
                    var retainedStart = filteredFailures.Count;
                    RetainReturnedFailures(failure.Key, failure.Value, returnedCauses, filteredFailures);
                    if (retainReturnedFailure != null)
                    {
                        for (var i = retainedStart; i < filteredFailures.Count; i++)
                        {
                            retainReturnedFailure(filteredFailures[i].Key, filteredFailures[i].Value);
                        }
                    }
                }

                var diagnosticError = returnedCauses == null
                    ? failure.Value
                    : GetUnreturnedFailure(failure.Value, returnedCauses);
                if (diagnosticError == null || !reportedFailures.TryAdd(failure.Value, 0))
                {
                    continue;
                }

                var fatalFailure = GetFatalCauses(failure.Value, returnedCauses)[failure.Value] != null;
                try
                {
                    // Bound printable graphs independently of classification and observation identity.
                    diagnosticError = GetSharedDiagnostic(diagnosticError);

                    if (fatalFailure)
                    {
                        Logger.Error("Request consumed a fatal execution failure for {0}: {1}", failure.Key, diagnosticError);
                    }
                    else
                    {
                        Logger.Verbose("Request consumed a failure to obtain a connection to {0}: {1}", failure.Key, diagnosticError);
                    }
                }
                catch (Exception diagnosticFailure)
                {
                    if (Utils.IsFatalException(diagnosticFailure) && !Utils.IsFatalException(returnedError))
                    {
                        // Drain every consumed failure before propagating the first fatal sink error.
                        // Causes filtered against the displaced result are now consumed as well.
                        fatalDiagnostic ??= diagnosticFailure;
                        if (canReplaceReturnedError)
                        {
                            returnedError = diagnosticFailure;
                            returnedCauses = GetReturnedCauses(returnedError);
                            replayTentativeReturnedFailures?.Invoke(returnedCauses);
                            // Cancellation may have drained current-call entries; replay their local copies too.
                            foreach (var filtered in filteredFailures)
                            {
                                if (!returnedCauses.Contains(filtered.Value))
                                {
                                    failures.Enqueue(filtered);
                                }
                            }

                            filteredFailures.Clear();
                        }
                    }
                }
            }

            if (fatalDiagnostic != null)
            {
                ExceptionDispatchInfo.Capture(fatalDiagnostic).Throw();
            }
        }

        internal static Exception ExcludeReturnedCauses(Exception failure, Exception returnedError)
        {
            return returnedError == null ? failure : GetUnreturnedFailure(failure, GetReturnedCauses(returnedError));
        }

        private static Exception GetSharedDiagnostic(Exception failure)
        {
            var pending = new Stack<(Exception Error, int Depth)>();
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var causes = new List<Exception>();
            var needsProjection = false;
            var boundedHeaders = false;
            pending.Push((failure, 0));
            while (pending.TryPop(out var entry))
            {
                var error = entry.Error;
                if (error == null)
                {
                    continue;
                }

                if (!visited.Add(error))
                {
                    needsProjection = true;
                    boundedHeaders = true;
                    continue;
                }

                // Flatten deep diagnostics before Exception.ToString can recurse through them.
                boundedHeaders |= entry.Depth > 64;
                needsProjection |= boundedHeaders;
                if (error is FilteredFatalFailure filtered)
                {
                    // Its original inner exception is retained only for classification.
                    needsProjection = true;
                    causes.Add(new DiagnosticFailure(filtered));
                    pending.Push((filtered.UnreturnedCause, entry.Depth + 1));
                }
                else if (error is AggregateException aggregate)
                {
                    causes.Add(aggregate);

                    // Reverse the stack order so the first occurrence of each cause stays first.
                    for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                    {
                        pending.Push((aggregate.InnerExceptions[i], entry.Depth + 1));
                    }
                }
                else
                {
                    // No-host messages can omit endpoint errors; render the discovered causes explicitly.
                    needsProjection |= error is NoHostAvailableException noHost && noHost.Errors.Count > 0;
                    needsProjection |= error is ConnectionFailure;
                    causes.Add(error);
                    var children = GetProjectionCauses(error);
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        pending.Push((children[i], entry.Depth + 1));
                    }
                }
            }

            if (!needsProjection)
            {
                return failure;
            }

            // Ordinary wrappers and connection envelopes can hide shared children too.
            // Copy their own diagnostic text without allowing ToString to expand those children again.
            var printableCauses = new List<Exception>();
            foreach (var cause in causes)
            {
                if (cause is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
                {
                    // Aggregate messages expand children; preserve their context only when bounded.
                    if (!boundedHeaders || !string.IsNullOrEmpty(aggregate.StackTrace))
                    {
                        printableCauses.Add(new DiagnosticFailure(aggregate, !boundedHeaders));
                    }

                    continue;
                }

                printableCauses.Add(cause.InnerException != null ||
                    (cause is NoHostAvailableException noHost && noHost.Errors.Count > 0)
                    ? new DiagnosticFailure(cause) : cause);
            }

            // Only the printable copy is flattened. Classification and observation identity
            // continue to use the original graph, including opaque ordinary wrappers.
            return new AggregateException("Consumed execution causes", printableCauses);
        }

        private static void RetainReturnedFailures(
            IPEndPoint host,
            Exception failure,
            HashSet<Exception> returnedCauses,
            List<KeyValuePair<IPEndPoint, Exception>> filteredFailures)
        {
            // Retain matching subtrees rather than the entire original wrapper: its
            // unreturned causes may already have been reported before a sink fails.
            var pending = new Stack<Exception>();
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            pending.Push(failure);
            while (pending.TryPop(out var error))
            {
                if (error == null || !visited.Add(error))
                {
                    continue;
                }

                if (returnedCauses.Contains(error))
                {
                    filteredFailures.Add(new KeyValuePair<IPEndPoint, Exception>(host, error));
                    continue;
                }

                PushChildCauses(error, pending);
            }
        }

        private static HashSet<Exception> GetReturnedCauses(Exception returnedError)
        {
            var causes = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<Exception>();
            pending.Push(returnedError);
            while (pending.TryPop(out var error))
            {
                if (error == null || !causes.Add(error))
                {
                    continue;
                }

                PushChildCauses(error, pending);
            }

            return causes;
        }

        private static void PushChildCauses(Exception error, Stack<Exception> pending)
        {
            foreach (var cause in GetProjectionCauses(error))
            {
                pending.Push(cause);
            }
        }

        private static Dictionary<Exception, Exception> GetFatalCauses(Exception failure, HashSet<Exception> returnedCauses)
        {
            var fatalCauses = new Dictionary<Exception, Exception>(ReferenceEqualityComparer.Instance);
            var parents = new Dictionary<Exception, List<Exception>>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<Exception>();
            var fatal = new Queue<Exception>();
            pending.Push(failure);
            while (pending.TryPop(out var error))
            {
                if (error == null || (returnedCauses != null && returnedCauses.Contains(error)) ||
                    !fatalCauses.TryAdd(error, null))
                {
                    continue;
                }

                var transparent = error is AggregateException || error is ConnectionFailure ||
                    (error is NoHostAvailableException noHost && noHost.Errors.Count > 0);
                if (!transparent && Utils.IsFatalException(error))
                {
                    fatalCauses[error] = error;
                    fatal.Enqueue(error);
                }

                foreach (var cause in GetProjectionCauses(error))
                {
                    // Discover hidden nodes for independent sibling paths, but do not
                    // propagate their classification through an ordinary wrapper.
                    pending.Push(cause);
                    if (transparent)
                    {
                        if (!parents.TryGetValue(cause, out var ancestors))
                        {
                            ancestors = new List<Exception>();
                            parents.Add(cause, ancestors);
                        }

                        ancestors.Add(error);
                    }
                }
            }

            // Reverse reachability handles cycles without caching a cycle-cut negative.
            // Each node and edge is processed once, including overlapping sibling chains.
            while (fatal.TryDequeue(out var error))
            {
                if (!parents.TryGetValue(error, out var ancestors))
                {
                    continue;
                }

                foreach (var ancestor in ancestors)
                {
                    if (fatalCauses[ancestor] == null)
                    {
                        fatalCauses[ancestor] = fatalCauses[error];
                        fatal.Enqueue(ancestor);
                    }
                }
            }

            return fatalCauses;
        }

        private static Exception GetUnreturnedFailure(Exception error, HashSet<Exception> returnedCauses)
        {
            var context = new ProjectionContext(error, returnedCauses);
            var pending = new Stack<ProjectionFrame>();
            pending.Push(new ProjectionFrame(error));
            Exception projected = null;
            while (pending.TryPeek(out var frame))
            {
                if (frame.Causes == null)
                {
                    if (TryGetProjectedFailure(frame.Error, returnedCauses, context, out projected))
                    {
                        CompleteProjectionFrame(pending, projected);
                        continue;
                    }

                    frame.Causes = GetProjectionCauses(frame.Error);
                }

                if (frame.Projected.Count < frame.Causes.Count)
                {
                    pending.Push(new ProjectionFrame(frame.Causes[frame.Projected.Count]));
                    continue;
                }

                projected = ProjectUnreturnedFailure(frame, context);
                context.Completed.TryAdd(frame.Error, projected);
                // A shared cause remains visible when reached through another sibling path.
                context.ActivePath.Remove(frame.Error);
                CompleteProjectionFrame(pending, projected);
            }

            return projected;
        }

        private static void CompleteProjectionFrame(Stack<ProjectionFrame> pending, Exception projected)
        {
            pending.Pop();
            if (pending.TryPeek(out var parent))
            {
                parent.Projected.Add(projected);
            }
        }

        private static bool TryGetProjectedFailure(
            Exception error, HashSet<Exception> returnedCauses, ProjectionContext context, out Exception projected)
        {
            projected = null;
            if (returnedCauses.Contains(error))
            {
                return true;
            }

            // Do not render the original wrapper: its message may include returned causes.
            if (!context.ActivePath.Add(error))
            {
                projected = new DriverException("Consumed connection failure contains a cycle");
                return true;
            }

            if (context.Completed.TryGetValue(error, out var previous))
            {
                if (previous == null || (ReferenceEquals(previous, error) &&
                    error.InnerException == null && !(error is AggregateException)))
                {
                    projected = previous;
                    context.ActivePath.Remove(error);
                    return true;
                }

                // The first expansion retains this cause. Bound repeated subtree expansion
                // so a small shared graph cannot produce an exponential diagnostic tree.
                if (context.RemainingRepeatedExpansions == 0)
                {
                    var marker = new DriverException("Consumed connection failure cause already reported");
                    var fatal = context.GetFatalCause(error);
                    projected = fatal == null ? marker : new FilteredFatalFailure(fatal, marker);
                    context.ActivePath.Remove(error);
                    return true;
                }

                context.RemainingRepeatedExpansions--;
            }

            return false;
        }

        private static List<Exception> GetProjectionCauses(Exception error)
        {
            if (error is AggregateException aggregate)
            {
                return new List<Exception>(aggregate.InnerExceptions);
            }

            var causes = new List<Exception>();
            if (error is NoHostAvailableException noHost && noHost.Errors.Count > 0)
            {
                // Normalization keeps preferred failures in Errors and supplemental causes in InnerException.
                foreach (var cause in noHost.Errors.Values)
                {
                    if (cause != null)
                    {
                        causes.Add(cause);
                    }
                }
            }
            else if (error is ConnectionFailure connectionFailure)
            {
                causes.AddRange(connectionFailure.SupersededConnectionErrors.Where(cause => cause != null));
                causes.AddRange(connectionFailure.UnresolvedResolutionErrors.Where(cause => cause != null));
                causes.Insert(0, connectionFailure.PreferredError);
                return causes;
            }

            if (error.InnerException != null)
            {
                causes.Add(error.InnerException);
            }

            return causes;
        }

        private static Exception ProjectUnreturnedFailure(ProjectionFrame frame, ProjectionContext context)
        {
            var error = frame.Error;
            var remaining = frame.Projected.Where(cause => cause != null).ToList();
            if (error is AggregateException aggregate)
            {
                var unchanged = true;
                for (var i = 0; i < frame.Causes.Count; i++)
                {
                    unchanged &= ReferenceEquals(frame.Causes[i], frame.Projected[i]);
                }

                if (unchanged)
                {
                    return aggregate;
                }

                if (remaining.Count == 0)
                {
                    return null;
                }

                // The original aggregate message includes its inner messages, including returned causes.
                if (context.ReturnedAncestors.Contains(error))
                {
                    return new AggregateException("Consumed connection candidate failures", remaining);
                }

                return new ProjectedAggregateFailure(aggregate, remaining, !context.BoundedHeaders);
            }

            if (error is ConnectionFailure ||
                (error is NoHostAvailableException noHost && noHost.Errors.Count > 0))
            {
                return frame.Causes.Count == 0 ? error : remaining.Count == 0 ? null
                    : new AggregateException("Consumed connection candidate failures", remaining);
            }

            if (error.InnerException == null || ReferenceEquals(frame.Projected[0], error.InnerException))
            {
                return error;
            }

            var remainingCause = frame.Projected[0];
            if (!context.ReturnedAncestors.Contains(error))
            {
                return Utils.IsFatalException(error)
                    ? new FilteredFatalFailure(error, remainingCause, false)
                    : new ProjectedOrdinaryFailure(error, remainingCause);
            }

            if (Utils.IsFatalException(error))
            {
                return new FilteredFatalFailure(error, remainingCause);
            }

            // An arbitrary wrapper's message may include returned causes. Preserve its
            // opacity to fatal classification with a neutral wrapper around the remaining graph.
            return remainingCause == null ? null
                : new DriverException("Consumed connection candidate failures", remainingCause);
        }

        private static HashSet<Exception> GetReturnedAncestors(Exception failure, HashSet<Exception> returnedCauses)
        {
            var parents = new Dictionary<Exception, List<Exception>>(ReferenceEqualityComparer.Instance);
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<Exception>();
            var matching = new Stack<Exception>();
            pending.Push(failure);
            while (pending.TryPop(out var error))
            {
                if (!visited.Add(error))
                {
                    continue;
                }

                if (returnedCauses.Contains(error))
                {
                    matching.Push(error);
                }

                foreach (var cause in GetProjectionCauses(error))
                {
                    if (!parents.TryGetValue(cause, out var ancestors))
                    {
                        ancestors = new List<Exception>();
                        parents.Add(cause, ancestors);
                    }

                    ancestors.Add(error);
                    pending.Push(cause);
                }
            }

            // Reverse reachability distinguishes filtering from shape-only changes, including cycles.
            var returnedAncestors = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            while (matching.TryPop(out var error))
            {
                if (returnedAncestors.Add(error) && parents.TryGetValue(error, out var ancestors))
                {
                    foreach (var ancestor in ancestors)
                    {
                        matching.Push(ancestor);
                    }
                }
            }

            return returnedAncestors;
        }

        /// <summary>
        /// Retains observation identity across completion and late speculative failures.
        /// Allocated only when a request records an acquisition or late fatal execution failure.
        /// </summary>
        internal sealed class Collector
        {
            private readonly ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> _failures =
                new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();

            private readonly ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> _tentativeReturnedFailures =
                new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();

            private readonly Lock _replayLock = new Lock();

            private ConcurrentDictionary<Exception, byte> _reported;
            private Exception _callerCancellation;

            internal void Record(IPEndPoint host, Exception failure)
            {
                _failures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));
            }

            internal void Report(Exception returnedError, bool canReplaceReturnedError = true)
            {
                if (_failures.IsEmpty)
                {
                    return;
                }

                var reported = Volatile.Read(ref _reported);
                if (reported == null)
                {
                    var created = new ConcurrentDictionary<Exception, byte>(ReferenceEqualityComparer.Instance);
                    reported = Interlocked.CompareExchange(ref _reported, created, null) ?? created;
                }

                ConsumedConnectionFailures.Report(
                    _failures,
                    returnedError,
                    reported,
                    canReplaceReturnedError,
                    RetainTentativeReturnedFailure,
                    () => Volatile.Read(ref _callerCancellation),
                    ReplayTentativeReturnedFailures);
            }

            internal void SelectCallerCancellation(Exception cancellation)
            {
                // Publish cancellation before inspecting the queue, including when it is still empty.
                // A release write alone permits both sides of the enqueue/drain handshake to miss each other.
                Interlocked.Exchange(ref _callerCancellation, cancellation);
                ReplayTentativeReturnedFailures();
            }

            private void RetainTentativeReturnedFailure(IPEndPoint host, Exception failure)
            {
                _tentativeReturnedFailures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host, failure));

                // Pair publication with enqueue: cancellation may have drained just before this enqueue.
                if (Volatile.Read(ref _callerCancellation) != null)
                {
                    ReplayTentativeReturnedFailures();
                }
            }

            private void ReplayTentativeReturnedFailures()
            {
                ReplayTentativeReturnedFailures(GetReturnedCauses(Volatile.Read(ref _callerCancellation)), true);
            }

            private void ReplayTentativeReturnedFailures(HashSet<Exception> returnedCauses)
            {
                ReplayTentativeReturnedFailures(returnedCauses, false);
            }

            private void ReplayTentativeReturnedFailures(HashSet<Exception> returnedCauses, bool retainMatching)
            {
                lock (_replayLock)
                {
                    // Cancellation is provisional: a later fatal sink failure can displace it.
                    // Bound this pass so matching causes can remain queued for that replacement.
                    var count = _tentativeReturnedFailures.Count;
                    for (var i = 0; i < count && _tentativeReturnedFailures.TryDequeue(out var failure); i++)
                    {
                        if (!returnedCauses.Contains(failure.Value))
                        {
                            _failures.Enqueue(failure);
                        }
                        else if (retainMatching)
                        {
                            _tentativeReturnedFailures.Enqueue(failure);
                        }
                    }
                }
            }
        }

        private sealed class DiagnosticFailure : DriverException
        {
            private readonly Exception _original;
            private readonly bool _includeMessage;

            internal DiagnosticFailure(Exception original, bool includeMessage = true)
                : base(original.GetType().FullName)
            {
                _original = original;
                _includeMessage = includeMessage;
            }

            public override string ToString()
            {
                // Known envelope messages expand their children; those causes are rendered separately.
                var original = _original is FilteredFatalFailure filtered ? filtered.InnerException
                    : _original is ProjectedOrdinaryFailure ordinary ? ordinary.Original
                    : _original is ProjectedAggregateFailure aggregate ? aggregate.Original : _original;
                var message = !_includeMessage ? "Aggregate causes rendered separately."
                    : _original is ConnectionFailure ? ConnectionFailure.DiagnosticMessage
                    : _original is NoHostAvailableException noHost && noHost.Errors.Count > 0
                        ? NoHostAvailableException.DiagnosticMessage + "."
                        : _original.Message;
                var description = original.GetType().FullName + ": " + message;
                return string.IsNullOrEmpty(original.StackTrace) ? description
                    : description + Environment.NewLine + original.StackTrace;
            }
        }

        private sealed class ProjectionFrame
        {
            internal ProjectionFrame(Exception error)
            {
                Error = error;
            }

            internal Exception Error { get; }

            internal List<Exception> Causes { get; set; }

            internal List<Exception> Projected { get; } = new List<Exception>();
        }

        private sealed class ProjectionContext
        {
            private readonly Exception _failure;
            private readonly HashSet<Exception> _returnedCauses;
            private Dictionary<Exception, Exception> _fatalCauses;

            internal ProjectionContext(Exception failure, HashSet<Exception> returnedCauses)
            {
                _failure = failure;
                _returnedCauses = returnedCauses;
                ReturnedAncestors = GetReturnedAncestors(failure, returnedCauses);
                var pending = new Stack<(Exception Error, int Depth)>();
                var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
                pending.Push((failure, 0));
                while (pending.TryPop(out var entry))
                {
                    if (!visited.Add(entry.Error) || entry.Depth > 64)
                    {
                        BoundedHeaders = true;
                        break;
                    }

                    foreach (var cause in GetProjectionCauses(entry.Error))
                    {
                        pending.Push((cause, entry.Depth + 1));
                    }
                }
            }

            internal bool BoundedHeaders { get; }

            internal HashSet<Exception> ReturnedAncestors { get; }

            internal HashSet<Exception> ActivePath { get; } = new HashSet<Exception>(ReferenceEqualityComparer.Instance);

            internal Dictionary<Exception, Exception> Completed { get; } =
                new Dictionary<Exception, Exception>(ReferenceEqualityComparer.Instance);

            // Every distinct cause is visited regardless of this allowance.
            internal int RemainingRepeatedExpansions { get; set; } = 64;

            internal Exception GetFatalCause(Exception error)
            {
                // Printable projections can cut cycle edges. Classify the original
                // unreturned graph once, independently of those printable cuts.
                _fatalCauses ??= GetFatalCauses(_failure, _returnedCauses);
                return _fatalCauses[error];
            }
        }

        private sealed class ProjectedAggregateFailure : AggregateException
        {
            private readonly bool _includeMessage;

            internal ProjectedAggregateFailure(
                AggregateException original, IEnumerable<Exception> remainingCauses, bool includeMessage)
                : base("Consumed connection candidate failures", remainingCauses)
            {
                Original = original;
                _includeMessage = includeMessage;
            }

            internal AggregateException Original { get; }

            public override string Message => _includeMessage ? Original.Message : "Aggregate causes rendered separately.";

            public override string StackTrace => Original.StackTrace;
        }

        private sealed class ProjectedOrdinaryFailure : DriverException
        {
            internal ProjectedOrdinaryFailure(Exception original, Exception remainingCause)
                : base(original.Message, remainingCause)
            {
                Original = original;
            }

            internal Exception Original { get; }

            public override string StackTrace => Original.StackTrace;

            public override string ToString()
            {
                var description = Original.GetType().FullName + ": " + Message;
                if (InnerException != null)
                {
                    description += Environment.NewLine + InnerException;
                }

                return string.IsNullOrEmpty(StackTrace) ? description : description + Environment.NewLine + StackTrace;
            }
        }

        // Retain the original fatal wrapper for identity and fatal classification while rendering only unreturned causes.
        private sealed class FilteredFatalFailure : AggregateException
        {
            private readonly Exception _unreturnedCause;
            private readonly bool _omitMessage;

            internal FilteredFatalFailure(Exception original, Exception unreturnedCause, bool omitMessage = true)
                : base("Consumed fatal connection failure; returned causes omitted", original)
            {
                _unreturnedCause = unreturnedCause;
                _omitMessage = omitMessage;
            }

            public override string Message => _omitMessage
                ? "Consumed fatal connection failure; returned causes omitted" : InnerException.Message;

            internal Exception UnreturnedCause => _unreturnedCause;

            public override string ToString()
            {
                var description = InnerException.GetType().FullName + ": " + Message;
                if (_unreturnedCause != null)
                {
                    description += Environment.NewLine + _unreturnedCause;
                }

                return string.IsNullOrEmpty(InnerException.StackTrace) ? description
                    : description + Environment.NewLine + InnerException.StackTrace;
            }
        }
    }
}
