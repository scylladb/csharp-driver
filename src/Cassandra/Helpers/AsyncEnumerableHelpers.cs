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
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Cassandra.Helpers
{
    /// <summary>
    /// The operators of <c>System.Linq.AsyncEnumerable</c> that the driver uses, without resuming on the
    /// <see cref="SynchronizationContext"/> of the caller. The operators of <c>System.Linq.AsyncEnumerable</c> resume
    /// on it when a following page is read, so a synchronous method that blocks that context while it waits for them,
    /// or an application that does, would wait until its timeout.
    /// </summary>
    internal static class AsyncEnumerableHelpers
    {
        internal static async IAsyncEnumerable<TResult> Select<TSource, TResult>(
            IAsyncEnumerable<TSource> source,
            Func<TSource, TResult> selector,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return selector(item);
            }
        }

        internal static async Task<T> FirstAsync<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                return item;
            }

            throw new InvalidOperationException("Sequence contains no elements");
        }

        internal static async Task<T> FirstOrDefaultAsync<T>(
            IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                return item;
            }

            return default;
        }

        internal static async Task<T> SingleAsync<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            var (found, item) = await SingleOrNoneAsync(source, cancellationToken).ConfigureAwait(false);
            return found ? item : throw new InvalidOperationException("Sequence contains no elements");
        }

        internal static async Task<T> SingleOrDefaultAsync<T>(
            IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            var (_, item) = await SingleOrNoneAsync(source, cancellationToken).ConfigureAwait(false);
            return item;
        }

        private static async Task<(bool Found, T Item)> SingleOrNoneAsync<T>(
            IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            var enumerator = source.GetAsyncEnumerator(cancellationToken);
            await using (enumerator.ConfigureAwait(false))
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    return (false, default);
                }

                var item = enumerator.Current;
                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Sequence contains more than one element");
                }

                return (true, item);
            }
        }
    }
}
