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
using System.IO;
using System.Threading.Tasks;

using NUnit.Framework;
using NUnit.Framework.Internal;

using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.CollectionAssert;
using StringAssert = NUnit.Framework.StringAssert;

namespace Cassandra.Tests
{
    [TestFixture]
    public sealed class TestHelperTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task SuccessfulRetryDoesNotRetainEarlierAssertionFailure(bool useAttemptLimit)
        {
            var attempts = 0;
            Action assertion = () => Assert.AreEqual(2, ++attempts);
            if (useAttemptLimit)
            {
                await TestHelper.RetryAssertAsync(
                    () =>
                    {
                        assertion();
                        return Task.CompletedTask;
                    },
                    msPerRetry: 0,
                    maxRetries: 1).ConfigureAwait(false);
            }
            else
            {
                await TestHelper.RetryAssertUntilAsync(
                    () =>
                    {
                        assertion();
                        return Task.CompletedTask;
                    },
                    TimeSpan.FromSeconds(5),
                    TimeSpan.Zero,
                    "The second attempt should succeed.",
                    ex => !Utils.IsFatalException(ex)).ConfigureAwait(false);
            }
            Assert.AreEqual(2, attempts);
        }

        [TestCase(-1)]
        [TestCase(-2)]
        public async Task WaitUntilRejectsNegativeInterval(int milliseconds)
        {
            var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TestHelper.WaitUntilOrFailAsync(
                () => false,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(milliseconds),
                "The condition was never satisfied.").WaitAsync(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            Assert.AreEqual("interval", exception.ParamName);
        }

        [Test]
        public async Task WaitUntilReportsTimeoutWithinMultipleAssertScope()
        {
            using (new TestExecutionContext.IsolatedContext())
            {
                var helperReturned = false;
                var exception = await Assert.ThrowsAsync<MultipleAssertException>(async () =>
                {
                    using (NUnit.Framework.Assert.EnterMultipleScope())
                    {
                        await TestHelper.WaitUntilOrFailAsync(
                            () => false,
                            TimeSpan.Zero,
                            TimeSpan.Zero,
                            "Timed out inside multiple assertions.").WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        helperReturned = true;
                    }
                }).ConfigureAwait(false);
                StringAssert.Contains("Timed out inside multiple assertions.", exception.Message);
                Assert.IsTrue(helperReturned, "The helper must return after recording the timeout, before the multiple-assert scope ends.");
            }
        }

        [TestCase(-1)]
        [TestCase(-2)]
        public async Task RetryAssertRejectsNegativeInterval(int milliseconds)
        {
            var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TestHelper.RetryAssertUntilAsync(
                () => throw new AssertionException("The assertion never succeeds."),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(milliseconds),
                "Retry timed out.",
                ex => ex is AssertionException).WaitAsync(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            Assert.AreEqual("interval", exception.ParamName);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ExhaustedRetryPreservesTheLastFailure(bool assertionFailure)
        {
            Exception failure = assertionFailure
                ? new AssertionException("The condition was never satisfied.")
                : new IOException("The transport failed.");
            var exception = await Assert.ThrowsAsync<AssertionException>(() => TestHelper.RetryAssertUntilAsync(
                () => throw failure,
                TimeSpan.Zero,
                TimeSpan.Zero,
                "Retry timed out.",
                ex => !Utils.IsFatalException(ex))).ConfigureAwait(false);
            StringAssert.Contains("Retry timed out.", exception.Message);
            StringAssert.Contains(failure.Message, exception.Message);
            Assert.AreSame(failure, exception.InnerException);
        }

        [Test]
        public async Task AttemptLimitedRetryRethrowsTheLastFailure()
        {
            var attempts = 0;
            Exception lastFailure = null;
            var exception = await Assert.ThrowsAsync<AssertionException>(() => TestHelper.RetryAssertAsync(
                () =>
                {
                    lastFailure = new AssertionException("Attempt " + ++attempts);
                    throw lastFailure;
                },
                msPerRetry: 0,
                maxRetries: 1)).ConfigureAwait(false);
            Assert.AreEqual(2, attempts);
            Assert.AreSame(lastFailure, exception);
        }

        [Test]
        public async Task AttemptLimitedRetryDoesNotRetryOtherExceptions()
        {
            var failure = new InvalidOperationException("Do not retry");
            var attempts = 0;
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => TestHelper.RetryAssertAsync(
                () =>
                {
                    attempts++;
                    throw failure;
                },
                msPerRetry: 0,
                maxRetries: 1)).ConfigureAwait(false);
            Assert.AreEqual(1, attempts);
            Assert.AreSame(failure, exception);
        }

        [Test]
        public async Task WaitUntilChecksConditionAfterTheFinalDelay()
        {
            var attempts = 0;
            var interval = TimeSpan.FromSeconds(30);
            await TestHelper.WaitUntilOrFailAsync(
                () => ++attempts == 2,
                TimeSpan.FromMilliseconds(100),
                interval,
                "The final condition check should succeed.").WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreEqual(2, attempts);
        }

        [Test]
        public async Task RetryAssertChecksAssertionAfterTheFinalDelay()
        {
            var attempts = 0;
            var interval = TimeSpan.FromSeconds(30);
            await TestHelper.RetryAssertUntilAsync(
                () =>
                {
                    Assert.AreEqual(2, ++attempts);
                    return Task.CompletedTask;
                },
                TimeSpan.FromMilliseconds(100),
                interval,
                "The final assertion should succeed.",
                ex => ex is AssertionException).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreEqual(2, attempts);
        }

        [Test]
        public async Task RetryAssertAwaitsAsyncAssertionsAndRetriesTheirFailures()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var retry = TestHelper.RetryAssertUntilAsync(
                async () =>
                {
                    await release.Task.ConfigureAwait(false);
                    Assert.AreEqual(2, ++attempts);
                },
                TimeSpan.FromSeconds(5),
                TimeSpan.Zero,
                "The asynchronous assertion should succeed on its second attempt.",
                ex => ex is AssertionException);
            try
            {
                Assert.IsFalse(retry.IsCompleted, "The assertion is still awaiting its release.");
            }
            finally
            {
                release.TrySetResult(true);
            }

            await retry.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreEqual(2, attempts);
        }

        [Test]
        public async Task RetryAssertDoesNotRetryExceptionsExcludedByTheFilter()
        {
            var failure = new InvalidOperationException("Do not retry");
            var attempts = 0;
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => TestHelper.RetryAssertUntilAsync(
                () =>
                {
                    attempts++;
                    throw failure;
                },
                TimeSpan.FromSeconds(1),
                TimeSpan.Zero,
                "Excluded exception",
                ex => ex is AssertionException)).ConfigureAwait(false);
            Assert.AreSame(failure, observed);
            Assert.AreEqual(1, attempts);
        }

        [Test]
        public void RunAllCleanupActionsDoesNotSuppressFatalFailures()
        {
            var failure = new OutOfMemoryException("fatal cleanup failure");
            var subsequentActionRan = false;
            var observed = Assert.Throws<OutOfMemoryException>(() => TestHelper.RunAllCleanupActions(
                () => throw failure,
                () => subsequentActionRan = true));
            Assert.AreSame(failure, observed);
            Assert.IsFalse(subsequentActionRan);
        }

        [Test]
        public void RunAllCleanupActionsExecutesEveryActionAndReportsEveryFailure()
        {
            var calls = new List<int>();
            var firstFailure = new InvalidOperationException("first");
            var secondFailure = new ArgumentException("second");

            var exception = Assert.Throws<AggregateException>(() =>
                TestHelper.RunAllCleanupActions(
                    () =>
                    {
                        calls.Add(1);
                        throw firstFailure;
                    },
                    () => calls.Add(2),
                    () =>
                    {
                        calls.Add(3);
                        throw secondFailure;
                    },
                    () => calls.Add(4)));

            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, calls);
            CollectionAssert.AreEqual(
                new Exception[] { firstFailure, secondFailure },
                exception.InnerExceptions);
        }
    }
}
