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
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Cassandra.Connections;
using Cassandra.Observers.Abstractions;
using Cassandra.Requests;
using Cassandra.Responses;
using Cassandra.Serialization;
using Cassandra.Tasks;

namespace Cassandra
{
    /// <summary>
    /// Represents the state of the ongoing operation for the Connection
    /// </summary>
    internal class OperationState
    {
        private static readonly Logger Logger = new Logger(typeof(OperationState));

        private const int StateInit = 0;
        private const int StateCancelled = 1;
        private const int StateTimedout = 2;
        private const int StateCompleted = 3;
        private const int WriteStateQueued = 0;
        private const int WriteStateWriting = 1;
        internal const int WriteStateWithdrawn = 2;
        private readonly IOperationObserver _operationObserver;
        private Func<IRequestError, Response, long, Task> _callback;
        public static readonly Func<IRequestError, Response, long, Task> Noop = (_, __, ___) => TaskHelper.Completed;
        private volatile bool _timeoutCallbackSet;
        private int _state = StateInit;
        private volatile HashedWheelTimer.ITimeout _timeout;
        private Action _cancellationHandler;
        private Action _wireCompletionHandler;
        private int _wireCompleted;
        private int _writeState = WriteStateQueued;

        /// <summary>
        /// See docs for <see cref="IRequest.ResultMetadata"/>.
        /// </summary>
        public ResultMetadata ResultMetadata { get; }

        /// <summary>
        /// Note: This is set to NULL after this operation is written to a frame.
        /// </summary>
        public IRequest Request { get; private set; }

        /// <summary>
        /// Gets or sets the timeout in milliseconds for the request.
        /// </summary>
        public int TimeoutMillis { get; }

        /// <summary>
        /// Creates a new operation state with the provided callback
        /// </summary>
        public OperationState(Func<IRequestError, Response, Task> callback, IRequest request, int timeoutMillis, IOperationObserver operationObserver)
        {
            Volatile.Write(ref _callback, async (exception, response, timestamp) =>
            {
                try
                {
                    await callback(exception, response).ConfigureAwait(false);
                    operationObserver.OnOperationReceive(exception, response, timestamp);
                }
                catch (Exception ex)
                {
                    OperationState.Logger.Warning("Exception thrown inside an operation callback: {0}", ex.ToString());
                }
            });
            _operationObserver = operationObserver;
            Request = request;
            TimeoutMillis = timeoutMillis;
            ResultMetadata = request?.ResultMetadata;
        }

        /// <summary>
        /// Sets the read timeout associated with the request
        /// </summary>
        public void SetTimeout(HashedWheelTimer.ITimeout value)
        {
            _timeout = value;
        }

        /// <summary>
        /// Writes the frame of the request. The connection's writer calls it once it has claimed the operation with
        /// <see cref="TryStartWriting"/>.
        /// </summary>
        public long WriteFrame(
            short streamId, MemoryStream memoryStream, ISerializer serializer, bool useMetadataId, long timestamp)
        {
            var frameLength = Request.WriteFrame(streamId, memoryStream, serializer, useMetadataId);
            _operationObserver.OnOperationSend(frameLength, timestamp);
            //We will not use the request any more, stop reference it.
            Request = null;
            return frameLength;
        }

        /// <summary>
        /// Claims the operation for the connection's writer, which then writes its frame, unless it was cancelled or
        /// withdrawn with <see cref="TryCancelUnwritten"/> first.
        /// </summary>
        internal bool TryStartWriting()
        {
            return Volatile.Read(ref _state) == OperationState.StateInit
                && Interlocked.CompareExchange(ref _writeState, WriteStateWriting, WriteStateQueued) == WriteStateQueued;
        }

        /// <summary>
        /// Cancels the operation unless the connection's writer has claimed it, atomically with
        /// <see cref="TryStartWriting"/>: either the frame is never written, or it is written and the operation keeps
        /// its read timeout. Returns false in the second case.
        /// </summary>
        internal bool TryCancelUnwritten()
        {
            if (Interlocked.CompareExchange(ref _writeState, WriteStateWithdrawn, WriteStateQueued) != WriteStateQueued)
            {
                return false;
            }

            Cancel();
            return true;
        }

        public bool CanBeWritten()
        {
            return Volatile.Read(ref _state) == OperationState.StateInit;
        }

        /// <summary>
        /// Marks this operation as completed and returns the callback.
        /// The returned callback also signals that the operation is no longer active on the wire.
        /// It might invoke no user code when the original callback was already called.
        /// </summary>
        public Func<IRequestError, Response, long, Task> SetCompleted()
        {
            var previousState = Interlocked.CompareExchange(ref _state, StateCompleted, StateInit);
            if (previousState == StateCancelled || previousState == StateCompleted)
            {
                return InvokeAfterWireCompletion(Noop);
            }
            Func<IRequestError, Response, long, Task> callback;
            if (previousState == StateInit)
            {
                callback = Interlocked.Exchange(ref _callback, Noop);
                var timeout = _timeout;
                if (timeout != null)
                {
                    //Cancel it if it hasn't expired
                    timeout.Cancel();
                }
                return InvokeAfterWireCompletion(callback);
            }
            //Operation has timed out
            var spin = new SpinWait();
            while (!_timeoutCallbackSet)
            {
                //Wait for the timeout callback to be set
                spin.SpinOnce();
            }
            callback = Interlocked.Exchange(ref _callback, Noop);
            return InvokeAfterWireCompletion(callback);
        }

        /// <summary>
        /// Marks this operation as completed and invokes the callback with the exception using the default task scheduler.
        /// Its safe to call this method multiple times as the underlying callback will be invoked just once.
        /// </summary>
        public void InvokeCallback(IRequestError error, long timestamp)
        {
            var callback = SetCompleted();
            //Invoke the callback in a new thread in the thread pool
            //This way we don't let the user block on a thread used by the Connection
            Task.Run(() => callback(error, null, timestamp), CancellationToken.None);
        }

        /// <summary>
        /// Marks this operation as timed-out, callbacks with the exception
        /// and sets a handler when the response is received
        /// </summary>
        public bool MarkAsTimedOut(OperationTimedOutException ex, Func<Task> onReceive, long timestamp)
        {
            var previousState = Interlocked.CompareExchange(ref _state, StateTimedout, StateInit);
            if (previousState != StateInit)
            {
                return false;
            }

            // The read timeout starts when the request is queued, so it can expire before the connection's writer claims
            // the operation. Withdrawing it, atomically with the writer's claim, tells whether the writer claimed it:
            // once claimed, the frame is serialized and sent without waiting.
            // A caller cancelling with TryCancelUnwritten may have withdrawn it already: only a claim counts
            var written = Interlocked.CompareExchange(ref _writeState, WriteStateWithdrawn, WriteStateQueued)
                          == WriteStateWriting;

            //When the data is received, invoke on receive callback
            var callback = Interlocked.Exchange(ref _callback, (_, __, ___) => onReceive());

            Thread.MemoryBarrier();

            _timeoutCallbackSet = true;
            Task.Run(
                () => callback(RequestError.CreateTimeoutError(ex, written), null, timestamp), CancellationToken.None);
            return true;
        }

        /// <summary>
        /// Removes the context associated with this request, if possible
        /// </summary>
        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StateInit) != StateInit)
            {
                return;
            }
            //Remove the closure
            Volatile.Write(ref _callback, Noop);
            var timeout = _timeout;
            if (timeout != null)
            {
                //Cancel it if it hasn't expired
                //We should not worry about yielding OperationTimedOutExceptions when this is cancelled.
                timeout.Cancel();
            }
            Interlocked.Exchange(ref _cancellationHandler, null)?.Invoke();
        }

        internal void SetCancellationHandler(Action handler)
        {
            if (Interlocked.CompareExchange(ref _cancellationHandler, handler, null) != null)
            {
                throw new InvalidOperationException("A cancellation handler has already been set.");
            }

            if (Volatile.Read(ref _state) == StateCancelled)
            {
                Interlocked.Exchange(ref _cancellationHandler, null)?.Invoke();
            }
        }

        internal void SetWireCompletionHandler(Action handler)
        {
            if (Interlocked.CompareExchange(ref _wireCompletionHandler, handler, null) != null)
            {
                throw new InvalidOperationException("A wire completion handler has already been set.");
            }

            if (Volatile.Read(ref _wireCompleted) != 0)
            {
                Interlocked.Exchange(ref _wireCompletionHandler, null)?.Invoke();
            }
        }

        internal void CompleteWithoutWire()
        {
            CompleteWire();
        }

        private Func<IRequestError, Response, long, Task> InvokeAfterWireCompletion(
            Func<IRequestError, Response, long, Task> callback)
        {
            return async (error, response, timestamp) =>
            {
                CompleteWire();
                await callback(error, response, timestamp).ConfigureAwait(false);
            };
        }

        private void CompleteWire()
        {
            if (Interlocked.Exchange(ref _wireCompleted, 1) == 0)
            {
                Interlocked.Exchange(ref _wireCompletionHandler, null)?.Invoke();
            }
        }

        /// <summary>
        /// Asynchronously marks the provided operations as completed and invoke the callbacks with the exception.
        /// </summary>
        internal static void CallbackMultiple(IEnumerable<OperationState> ops, IRequestError error, long timestamp)
        {
            Task.Run(async () =>
            {
                foreach (var state in ops)
                {
                    var callback = state.SetCompleted();
                    await callback(error, null, timestamp).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }
    }
}
