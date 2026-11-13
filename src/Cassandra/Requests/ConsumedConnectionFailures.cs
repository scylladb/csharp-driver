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
            ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> failures, Exception returnedError,
            ConcurrentDictionary<Exception, byte> reportedFailures = null, bool canReplaceReturnedError = true,
            Action<IPEndPoint, Exception> retainReturnedFailure = null, Func<Exception> getReturnedError = null)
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
                // The caller can cancel while a result observer still owns a tentative error.
                // Re-read that outcome for every queued item, including cancellation replays.
                var currentError = getReturnedError?.Invoke() ?? returnedError;
                if (!ReferenceEquals(currentError, returnedError))
                {
                    returnedError = currentError;
                    returnedCauses = GetReturnedCauses(returnedError);
                }

                if (returnedCauses != null &&
                    (retainReturnedFailure != null || (canReplaceReturnedError && !Utils.IsFatalException(returnedError))))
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

                if (Utils.IsFatalException(diagnosticError))
                {
                    try
                    {
                        // A successful request has no returned causes to filter. Keep shared
                        // aggregates from expanding again when a logger renders the diagnostic.
                        if (returnedCauses == null && diagnosticError is AggregateException aggregate)
                        {
                            diagnosticError = GetSharedAggregateDiagnostic(aggregate);
                        }

                        Logger.Error("Request consumed a fatal execution failure for {0}: {1}", failure.Key, diagnosticError);
                    }
                    catch (Exception)
                    {
                        // The execution retains its original fatal failure if its diagnostic sink also fails.
                    }

                    continue;
                }

                try
                {
                    Logger.Verbose("Request consumed a failure to obtain a connection to {0}: {1}", failure.Key, diagnosticError);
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
                            foreach (var filtered in filteredFailures)
                            {
                                failures.Enqueue(filtered);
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

        private static Exception GetSharedAggregateDiagnostic(AggregateException failure)
        {
            var pending = new Stack<Exception>();
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var causes = new List<Exception>();
            var sharedAggregate = false;
            pending.Push(failure);
            while (pending.TryPop(out var error))
            {
                if (!visited.Add(error))
                {
                    sharedAggregate |= error is AggregateException;
                    continue;
                }

                if (error is AggregateException aggregate)
                {
                    // Reverse the stack order so the first occurrence of each cause stays first.
                    for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                    {
                        pending.Push(aggregate.InnerExceptions[i]);
                    }
                }
                else
                {
                    causes.Add(error);
                }
            }

            // Flatten only the printable copy of a shared graph. The original fatal result
            // and the identity used to deduplicate observations remain unchanged.
            return sharedAggregate ? new AggregateException("Consumed fatal execution causes", causes) : failure;
        }

        private static void RetainReturnedFailures(
            IPEndPoint host, Exception failure, HashSet<Exception> returnedCauses,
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
            if (error is NoHostAvailableException noHost)
            {
                foreach (var cause in noHost.Errors.Values)
                {
                    pending.Push(cause);
                }
            }

            if (error is ConnectionFailure connectionFailure)
            {
                foreach (var cause in connectionFailure.SupersededConnectionErrors)
                {
                    pending.Push(cause);
                }

                foreach (var cause in connectionFailure.UnresolvedResolutionErrors)
                {
                    pending.Push(cause);
                }
            }

            if (error is AggregateException aggregate)
            {
                foreach (var cause in aggregate.InnerExceptions)
                {
                    pending.Push(cause);
                }
            }
            else
            {
                pending.Push(error.InnerException);
            }
        }

        internal static Exception ExcludeReturnedCauses(Exception failure, Exception returnedError)
        {
            return returnedError == null ? failure : GetUnreturnedFailure(failure, GetReturnedCauses(returnedError));
        }

        private static Exception GetUnreturnedFailure(Exception error, HashSet<Exception> returnedCauses)
        {
            return GetUnreturnedFailure(error, returnedCauses, new ProjectionContext());
        }

        private static Exception GetUnreturnedFailure(
            Exception error, HashSet<Exception> returnedCauses, ProjectionContext context)
        {
            if (returnedCauses.Contains(error))
            {
                return null;
            }

            // Do not render the original wrapper: its message may include returned causes.
            if (!context.ActivePath.Add(error))
            {
                return new DriverException("Consumed connection failure contains a cycle");
            }

            try
            {
                if (context.Completed.TryGetValue(error, out var previous))
                {
                    if (previous == null || (ReferenceEquals(previous, error) &&
                        error.InnerException == null && !(error is AggregateException)))
                    {
                        return previous;
                    }

                    // The first expansion retains this cause. Bound repeated subtree expansion
                    // so a small shared graph cannot produce an exponential diagnostic tree.
                    if (context.RemainingRepeatedExpansions == 0)
                    {
                        var marker = new DriverException("Consumed connection failure cause already reported");
                        var fatal = context.GetFatalCause(previous);
                        return fatal == null ? marker : new FilteredFatalFailure(fatal, marker);
                    }

                    context.RemainingRepeatedExpansions--;
                }

                var projected = ProjectUnreturnedFailure(error, returnedCauses, context);
                context.Completed.TryAdd(error, projected);
                if (projected != null)
                {
                    context.GetFatalCause(projected);
                }

                return projected;
            }
            finally
            {
                // A shared cause remains visible when reached through another sibling path.
                context.ActivePath.Remove(error);
            }
        }

        private static Exception ProjectUnreturnedFailure(
            Exception error, HashSet<Exception> returnedCauses, ProjectionContext context)
        {
            if (error is AggregateException aggregate)
            {
                var remaining = new List<Exception>();
                var unchanged = true;
                foreach (var cause in aggregate.InnerExceptions)
                {
                    var unreturnedCause = GetUnreturnedFailure(cause, returnedCauses, context);
                    unchanged &= ReferenceEquals(cause, unreturnedCause);
                    if (unreturnedCause != null)
                    {
                        remaining.Add(unreturnedCause);
                    }
                }

                // The original aggregate message includes its inner messages, including returned causes.
                return unchanged ? aggregate : remaining.Count == 0 ? null
                    : new AggregateException("Consumed connection candidate failures", remaining);
            }

            if (error is NoHostAvailableException noHost && noHost.Errors.Count > 0)
            {
                // Normalization keeps preferred failures in Errors and supplemental causes in InnerException.
                var remaining = new List<Exception>();
                var hasCause = noHost.InnerException != null;
                foreach (var cause in noHost.Errors.Values)
                {
                    if (cause != null)
                    {
                        hasCause = true;
                        AddUnreturnedFailure(cause, returnedCauses, remaining, context);
                    }
                }

                if (noHost.InnerException != null)
                {
                    AddUnreturnedFailure(noHost.InnerException, returnedCauses, remaining, context);
                }

                return !hasCause ? noHost : remaining.Count == 0 ? null
                    : new AggregateException("Consumed connection candidate failures", remaining);
            }

            if (!(error is ConnectionFailure connectionFailure))
            {
                if (error.InnerException == null)
                {
                    return error;
                }

                var remainingCause = GetUnreturnedFailure(error.InnerException, returnedCauses, context);
                if (ReferenceEquals(remainingCause, error.InnerException))
                {
                    return error;
                }

                if (Utils.IsFatalException(error))
                {
                    return new FilteredFatalFailure(error, remainingCause);
                }

                // An arbitrary wrapper cannot be reconstructed safely, and its message
                // may include the returned cause. Keep only its unreturned inner causes.
                return remainingCause == null ? null
                    : new AggregateException("Consumed connection candidate failures", remainingCause);
            }

            var unreturned = new List<Exception>();
            AddUnreturnedFailure(connectionFailure.PreferredError, returnedCauses, unreturned, context);
            foreach (var cause in connectionFailure.SupersededConnectionErrors)
            {
                AddUnreturnedFailure(cause, returnedCauses, unreturned, context);
            }

            foreach (var cause in connectionFailure.UnresolvedResolutionErrors)
            {
                AddUnreturnedFailure(cause, returnedCauses, unreturned, context);
            }

            return unreturned.Count == 0 ? null : new AggregateException("Consumed connection candidate failures", unreturned);
        }

        private static void AddUnreturnedFailure(
            Exception error, HashSet<Exception> returnedCauses, List<Exception> unreturned, ProjectionContext context)
        {
            var cause = GetUnreturnedFailure(error, returnedCauses, context);
            if (cause != null)
            {
                unreturned.Add(cause);
            }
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

                ConsumedConnectionFailures.Report(_failures, returnedError, reported, canReplaceReturnedError,
                    RetainTentativeReturnedFailure, () => Volatile.Read(ref _callerCancellation));
            }

            internal void SelectCallerCancellation(Exception cancellation)
            {
                Volatile.Write(ref _callerCancellation, cancellation);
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
                while (_tentativeReturnedFailures.TryDequeue(out var failure))
                {
                    _failures.Enqueue(failure);
                }
            }
        }

        private sealed class ProjectionContext
        {
            private readonly Dictionary<Exception, Exception> _fatalCauses =
                new Dictionary<Exception, Exception>(ReferenceEqualityComparer.Instance);

            internal HashSet<Exception> ActivePath { get; } = new HashSet<Exception>(ReferenceEqualityComparer.Instance);

            internal Dictionary<Exception, Exception> Completed { get; } =
                new Dictionary<Exception, Exception>(ReferenceEqualityComparer.Instance);

            // Every distinct cause is visited regardless of this allowance.
            internal int RemainingRepeatedExpansions { get; set; } = 64;

            internal Exception GetFatalCause(Exception error)
            {
                if (_fatalCauses.TryGetValue(error, out var fatal))
                {
                    return fatal;
                }

                if (error is AggregateException aggregate)
                {
                    // Child projections are already cached. Do not Flatten a shared graph.
                    foreach (var cause in aggregate.InnerExceptions)
                    {
                        fatal ??= GetFatalCause(cause);
                    }
                }
                else if (Utils.IsFatalException(error))
                {
                    fatal = error;
                }

                _fatalCauses.Add(error, fatal);
                return fatal;
            }
        }

        // Retain the original fatal wrapper for identity and fatal classification while rendering only unreturned causes.
        private sealed class FilteredFatalFailure : AggregateException
        {
            private readonly Exception _unreturnedCause;

            internal FilteredFatalFailure(Exception original, Exception unreturnedCause)
                : base("Consumed fatal connection failure; returned causes omitted", original)
            {
                _unreturnedCause = unreturnedCause;
            }

            public override string Message => "Consumed fatal connection failure; returned causes omitted";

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
