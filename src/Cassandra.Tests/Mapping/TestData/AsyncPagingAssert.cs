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
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Cassandra.Tests.Mapping.TestData
{
    /// <summary>
    /// Helpers for the tests of methods that read the following pages of a <see cref="PagedAsyncRowSet"/>.
    /// </summary>
    internal static class AsyncPagingAssert
    {
        /// <summary>
        /// How long the tests wait for a call, a page or a result.
        /// </summary>
        public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Calls <paramref name="call"/> on the thread pool and returns the task it returns, failing when the call
        /// blocks its thread, for instance on a page, instead of returning.
        /// </summary>
        public static async Task<Task<T>> CallWithoutBlockingAsync<T>(Func<Task<T>> call)
        {
            try
            {
                // Not Task.Run, which would also wait for the returned task
                var started = Task.Factory.StartNew(
                    call, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
                return await started.WaitAsync(WaitTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Assert.Fail("The call blocked its thread instead of returning a task");
                throw;
            }
        }

        /// <summary>
        /// Calls <paramref name="call"/> with a <see cref="SynchronizationContext"/>, releases the following page of
        /// <paramref name="rows"/> from another thread once the call waits for it, and fails when the call resumed on
        /// that context: a call that blocks the context, such as a synchronous method on a UI thread, would then wait
        /// for its own thread until its timeout.
        /// </summary>
        public static T CallWithContext<T>(PagedAsyncRowSet rows, Func<T> call)
        {
            var context = new CountingContext();
            var release = Task.Run(async () =>
            {
                await rows.WaitingForFollowingPage.WaitAsync(WaitTimeout).ConfigureAwait(false);
                // So that the call waits for the page, rather than finding it read
                await Task.Delay(50).ConfigureAwait(false);
                rows.ReleaseFollowingPage();
            });
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            T result;
            try
            {
                result = call();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                rows.ReleaseFollowingPage();
            }

            release.Wait(WaitTimeout);
            NUnit.Framework.Legacy.ClassicAssert.AreEqual(
                0, context.Posts, "The call resumed on the context of its caller");
            return result;
        }

        /// <summary>
        /// Counts the continuations posted to it, and runs them on the thread pool.
        /// </summary>
        private sealed class CountingContext : SynchronizationContext
        {
            private int _posts;

            public int Posts => Volatile.Read(ref _posts);

            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref _posts);
                base.Post(d, state);
            }
        }
    }
}
