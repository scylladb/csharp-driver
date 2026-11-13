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
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Cassandra.Serialization;
using Cassandra.Tasks;
using Moq;

using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.CollectionAssert;
using NUnit.Framework.Internal;
using IgnoreAttribute = Cassandra.Mapping.Attributes.IgnoreAttribute;

namespace Cassandra.Tests
{
    internal static class TestHelper
    {
        /// <summary>
        /// Returns an address that's supposed to be unreachable.
        /// </summary>
        /// <remarks>
        /// Use the last address in the 172.16.0.0 – 172.31.255.255 range
        /// reserved for private networks (not commonly used) see RFC 1918.
        /// </remarks>
        public const string UnreachableHostAddress = "172.31.255.255";

        public static Row CreateRow(ICollection<KeyValuePair<string, object>> valueMap)
        {
            var columns = new List<CqlColumn>();
            var rowValues = new List<object>();
            var serializer = new SerializerManager(ProtocolVersion.MaxSupported).GetCurrentSerializer();
            foreach (var kv in valueMap)
            {
                if (kv.Value != null)
                {
                    var typeCode = serializer.GetCqlType(kv.Value.GetType(), out IColumnInfo typeInfo);
                    columns.Add(new CqlColumn { Name = kv.Key, TypeCode = typeCode, TypeInfo = typeInfo });
                }
                else
                {
                    columns.Add(new CqlColumn() { Name = kv.Key, TypeCode = ColumnTypeCode.Text });
                }
                rowValues.Add(kv.Value);
            }
            var i = 0;
            return new Row(rowValues.ToArray(), columns.ToArray(), valueMap.ToDictionary(kv => kv.Key, kv => i++));
        }

        public static IEnumerable<IRow> CreateRows(IEnumerable<IDictionary<string, object>> valueMapList)
        {
            return valueMapList.Select(CreateRow);
        }

        private static CqlColumn[] CreateColumns(ICollection<KeyValuePair<string, object>> rowValues)
        {
            var columns = new CqlColumn[rowValues.Count];
            var index = 0;
            var serializer = new SerializerManager(ProtocolVersion.MaxSupported).GetCurrentSerializer();
            foreach (var kv in rowValues)
            {
                CqlColumn c;
                if (kv.Value != null)
                {
                    var typeCode = serializer.GetCqlType(kv.Value.GetType(), out IColumnInfo typeInfo);
                    c = new CqlColumn
                    {
                        Name = kv.Key,
                        TypeCode = typeCode,
                        TypeInfo = typeInfo,
                        Type = kv.Value.GetType(),
                        Index = index
                    };
                }
                else
                {
                    // Default to type Text
                    c = new CqlColumn
                    {
                        Name = kv.Key,
                        TypeCode = ColumnTypeCode.Text,
                        Type = typeof(string),
                        Index = index
                    };
                }
                columns[index++] = c;
            }
            return columns;
        }

        /// <summary>
        /// Creates a RowSet given a list of rows, each row represented as a collection of keys (column names) and values (cell values).
        /// </summary>
        public static RowSet CreateRowSet(IList<ICollection<KeyValuePair<string, object>>> valueMapList)
        {
            if (valueMapList.Count == 0)
            {
                throw new NotSupportedException("This test helper can't create empty rowsets");
            }
            var rs = new RowSet { Columns = CreateColumns(valueMapList[0]) };
            foreach (var row in valueMapList.Select(CreateRow))
            {
                rs.AddRow(row);
            }
            return rs;
        }

        /// <summary>
        /// Creates a RowSet given a list of rows, each row represented as a collection of keys (column names) and values (cell values).
        /// </summary>
        public static RowSet CreateRowSetFromSingle(ICollection<KeyValuePair<string, object>> valueMap)
        {
            if (valueMap == null)
            {
                throw new ArgumentNullException("valueMap");
            }
            var rs = new RowSet { Columns = CreateColumns(valueMap) };
            rs.AddRow(CreateRow(valueMap));
            return rs;
        }

        public static KeyValuePair<TKey, TValue> CreateKeyValue<TKey, TValue>(TKey key, TValue value)
        {
            return new KeyValuePair<TKey, TValue>(key, value);
        }

        public static Host CreateHost(string address, string dc = "dc1", string rack = "rack1",
                                      IEnumerable<string> tokens = null, string cassandraVersion = null)
        {
            // Repeated uses of an address in a fixture describe the same test node.
            var id = CreateHostId(IPAddress.Parse(address));
            var h = new Host(id, new IPEndPoint(IPAddress.Parse(address), ProtocolOptions.DefaultPort), contactPoint: null);
            h.SetInfo(new DictionaryBasedRow(new Dictionary<string, object>
            {
                { "data_center", dc },
                { "rack", rack },
                { "tokens", tokens },
                { "release_version", cassandraVersion },
            }));
            return h;
        }

        public static Guid CreateHostId(IPAddress address)
        {
            return new Guid(address.MapToIPv6().GetAddressBytes());
        }

        internal class DictionaryBasedRow : IRow
        {
            private readonly IDictionary<string, object> _values;

            internal DictionaryBasedRow(IDictionary<string, object> values)
            {
                _values = values;
            }

            public T GetValue<T>(string name)
            {
                return (T)_values[name];
            }

            public bool ContainsColumn(string name)
            {
                return _values.ContainsKey(name);
            }

            public bool IsNull(string name)
            {
                return _values[name] == null;
            }

            public T GetValue<T>(int index)
            {
                return (T)_values.ElementAt(index).Value;
            }

            public CqlColumn GetColumn(string name)
            {
                return null;
            }
        }

        public static byte GetLastAddressByte(Host h)
        {
            return GetLastAddressByte(h.Address);
        }

        public static byte GetLastAddressByte(IPEndPoint ep)
        {
            return GetLastAddressByte(ep.Address);
        }

        public static byte GetLastAddressByte(IPAddress address)
        {
            return address.GetAddressBytes()[3];
        }

        /// <summary>
        /// Invokes actions in parallel using 1 thread per action
        /// </summary>
        public static void ParallelInvoke(IEnumerable<Action> actions)
        {
            var parallelOptions = new ParallelOptions
            {
                TaskScheduler = new ThreadPerTaskScheduler(),
                MaxDegreeOfParallelism = 1000
            };
            Parallel.Invoke(parallelOptions, actions.ToArray());
        }

        public static byte[] HexToByteArray(string hex)
        {
            return Enumerable.Range(0, hex.Length)
                             .Where(x => x % 2 == 0)
                             .Select(x => Convert.ToByte(hex.Substring(x, 2), 16))
                             .ToArray();
        }

        /// <summary>
        /// Invokes the same action multiple times in parallel using 1 thread per action
        /// </summary>
        public static void ParallelInvoke(Action action, int times)
        {
            ParallelInvoke(new List<Action>(Enumerable.Repeat(action, times)));
        }

        /// <summary>
        /// Invokes the same action multiple times serially using the current thread
        /// </summary>
        public static void Invoke(Action action, int times)
        {
            for (var i = 0; i < times; i++)
            {
                action();
            }
        }

        /// <summary>
        /// Invokes the same action multiple times serially using the current thread
        /// </summary>
        public static void Invoke(Action<int> action, int times)
        {
            for (var i = 0; i < times; i++)
            {
                action(i);
            }
        }

        /// <summary>
        /// Runs every cleanup action and reports nonfatal failures after cleanup has finished.
        /// Fatal failures escape immediately.
        /// </summary>
        public static void RunAllCleanupActions(params Action[] cleanupActions)
        {
            if (cleanupActions == null)
            {
                throw new ArgumentNullException(nameof(cleanupActions));
            }

            List<Exception> exceptions = null;
            foreach (var cleanupAction in cleanupActions)
            {
                if (cleanupAction == null)
                {
                    continue;
                }

                try
                {
                    cleanupAction();
                }
                catch (Exception ex) when (!Utils.IsFatalException(ex))
                {
                    if (exceptions == null)
                    {
                        exceptions = new List<Exception>();
                    }

                    exceptions.Add(ex);
                }
            }

            if (exceptions != null)
            {
                throw new AggregateException("One or more cleanup actions failed.", exceptions);
            }
        }

        /// <summary>
        /// Waits on the current thread until the condition is met and returns the number of attempts made
        /// </summary>
        public static int WaitUntil(Func<bool> condition, int intervals = 500, int attempts = 10)
        {
            var i = 0;
            for (; i < attempts && !condition(); i++)
            {
                Thread.Sleep(intervals);
            }
            return i;
        }

        /// <summary>
        /// Waits on the current thread until the condition is met and returns the number of attempts made
        /// </summary>
        public static async Task<int> WaitUntilAsync(Func<bool> condition, int intervals = 500, int attempts = 10)
        {
            var i = 0;
            for (; i < attempts && !condition(); i++)
            {
                await Task.Delay(intervals).ConfigureAwait(false);
            }
            return i;
        }

        /// <summary>
        /// Waits until the condition is met or records an assertion failure when the timeout expires.
        /// Inside a multiple-assert scope, a timeout records the failure and returns normally.
        /// </summary>
        public static async Task WaitUntilOrFailAsync(
            Func<bool> condition,
            TimeSpan timeout,
            TimeSpan interval,
            string failureMessage)
        {
            if (interval < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(interval), "The polling interval must not be negative.");
            }

            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                var remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    Assert.Fail(failureMessage);
                    return;
                }

                await Task.Delay(interval < remaining ? interval : remaining).ConfigureAwait(false);
            }
        }

        public static void AssertPropertiesEqual(object actual, object expected)
        {
            var properties = expected.GetType().GetProperties();
            foreach (var property in properties)
            {
                var expectedValue = property.GetValue(expected, null);
                var actualValue = property.GetValue(actual, null);

                if (actualValue is IList)
                {
                    CollectionAssert.AreEqual((IList)expectedValue, (IList)actualValue, new SimplifiedComparer(), "Values from property {0} do not match", property.Name);
                    continue;
                }
                SimplifyValues(ref actualValue, ref expectedValue);
                Assert.AreEqual(expectedValue, actualValue,
                    // ReSharper disable once PossibleNullReferenceException
                    string.Format("Property {0}.{1} does not match. Expected: {2} but was: {3}", property.DeclaringType.Name, property.Name, expectedValue, actualValue));
            }
        }

        /// <summary>
        /// Gets a DateTimeOffset down to millisecond precision using the same method that C* driver does when storing timestamps.
        /// </summary>
        public static DateTimeOffset ToMillisecondPrecision(this DateTimeOffset dateTime)
        {
            return new DateTimeOffset(dateTime.Ticks - (dateTime.Ticks % TimeSpan.TicksPerMillisecond), dateTime.Offset);
        }

        /// <summary>
        /// Gets a nullable DateTimeOffset down to millisecond precision using the same method that C* driver does when storing timestamps.
        /// </summary>
        public static DateTimeOffset? ToMillisecondPrecision(this DateTimeOffset? dateTime)
        {
            if (dateTime.HasValue == false)
                return null;

            return dateTime.Value.ToMillisecondPrecision();
        }

        /// <summary>
        /// Wraps the RowSet like <see cref="ISession.ExecuteAsync(IStatement, System.Threading.CancellationToken)"/> does, for mocks of that method.
        /// </summary>
        public static AsyncRowSet ToAsyncRowSet(this RowSet rowSet)
        {
            return new AsyncRowSet(rowSet);
        }

        /// <summary>
        /// Wraps the RowSet of the task like <see cref="ISession.ExecuteAsync(IStatement, System.Threading.CancellationToken)"/> does, for mocks of that
        /// method.
        /// </summary>
        public static async Task<AsyncRowSet> ToAsyncRowSet(this Task<RowSet> rowSet)
        {
            return (await rowSet.ConfigureAwait(false)).ToAsyncRowSet();
        }

        public static async Task<T> DelayedTask<T>(T result, int dueTimeMs = 50, Action afterDelay = null)
        {
            await Task.Delay(dueTimeMs).ConfigureAwait(false);
            afterDelay?.Invoke();
            return result;
        }

        public static async Task<T> DelayedTask<T>(Func<T> result, int dueTimeMs = 50)
        {
            await Task.Delay(dueTimeMs).ConfigureAwait(false);
            return result();
        }

        /// <summary>
        /// Uses the precision
        /// </summary>
        internal static void SimplifyValues(ref object actualValue, ref object expectedValue)
        {
            if (actualValue is DateTimeOffset && expectedValue is DateTimeOffset)
            {
                actualValue = ((DateTimeOffset)actualValue).ToMillisecondPrecision();
                expectedValue = ((DateTimeOffset)expectedValue).ToMillisecondPrecision();
                return;
            }
            if (actualValue is DateTime && expectedValue is DateTime)
            {
                actualValue = ((DateTimeOffset)(DateTime)actualValue).ToMillisecondPrecision();
                expectedValue = ((DateTimeOffset)(DateTime)expectedValue).ToMillisecondPrecision();
                // ReSharper disable once RedundantJumpStatement
                return;
            }
        }

        /// <summary>
        /// Converts an object to a dictionary containing the public properties name and values
        /// </summary>
        public static Dictionary<string, object> ToDictionary(object someObject)
        {
            return someObject.GetType()
                             .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                             .Where(p => !p.GetCustomAttributes(typeof(IgnoreAttribute), true).Any())
                             .ToDictionary(prop => prop.Name, prop => prop.GetValue(someObject, null));
        }

        internal class PropertyComparer : IComparer
        {
            public int Compare(object x, object y)
            {
                AssertPropertiesEqual(y, x);
                return 0;
            }
        }

        internal class SimplifiedComparer : IComparer
        {
            public int Compare(object x, object y)
            {
                SimplifyValues(ref x, ref y);
                return Comparer<object>.Default.Compare(x, y);
            }
        }

        /// <summary>
        /// Returns the first value (recursive) converted to string
        /// </summary>
        internal static string FirstString(IEnumerable collection)
        {
            foreach (var p in collection)
            {
                if (p is IEnumerable)
                {
                    return FirstString((IEnumerable)p);
                }
                return Convert.ToString(p);
            }
            return null;
        }

        /// <summary>
        /// Gets the path string to home (via HOME or USERPROFILE env variables)
        /// </summary>
        public static string GetHomePath()
        {
            var home = Environment.GetEnvironmentVariable("USERPROFILE");
            if (!string.IsNullOrEmpty(home))
            {
                return home;
            }
            home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home))
            {
                throw new NotSupportedException("HOME or USERPROFILE are not defined");
            }
            return home;
        }

        /// <summary>
        /// Returns true if the sequence is considered to be equal, allowing null parameters.
        /// </summary>
        public static bool SequenceEqual<T>(IEnumerable<T> first, IEnumerable<T> second)
        {
            if (Equals(first, second))
            {
                return true;
            }
            if (first == null || second == null)
            {
                return false;
            }
            return first.SequenceEqual(second);
        }

        public static bool IsWin
        {
            get
            {
                switch (Environment.OSVersion.Platform)
                {
                    case PlatformID.Win32NT:
                    case PlatformID.Win32S:
                    case PlatformID.Win32Windows:
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Executes the <see cref="Func{T}"/> provided n times, awaiting for the task to be completed, limiting the
        /// concurrency.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="action"></param>
        /// <param name="times"></param>
        /// <param name="limit"></param>
        /// <returns>A Task that can be awaited.</returns>
        public static Task TimesLimit<T>(Func<Task<T>> action, int times, int limit)
        {
            var tcs = new TaskCompletionSource<bool>();
            var counter = new SendReceiveCounter();
            for (var i = 0; i < limit; i++)
            {
                SendNew(action, tcs, counter, times);
            }
            return tcs.Task;
        }

        private static void SendNew<T>(Func<Task<T>> action, TaskCompletionSource<bool> tcs, SendReceiveCounter counter, int maxLength)
        {
            var sendCount = counter.IncrementSent();
            if (sendCount > maxLength)
            {
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    await action().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    return;
                }

                var received = counter.IncrementReceived();
                if (received == maxLength)
                {
                    tcs.TrySetResult(true);
                    return;
                }
                SendNew(action, tcs, counter, maxLength);
            }).Forget();
        }

        public static async Task<Exception> EatUpException(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The idea is to await for the exception to occur but catch it
                // and return a completed task (not faulted)
                return ex;
            }

            return null;
        }

        internal static async Task RetryAssertUntilAsync(
            Func<Task> assertion,
            TimeSpan timeout,
            TimeSpan interval,
            string failureMessage,
            Func<Exception, bool> exceptionFilter)
        {
            if (interval < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(interval), "The polling interval must not be negative.");
            }

            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                var lastException = await TryAssertAsync(assertion, exceptionFilter).ConfigureAwait(false);
                if (lastException == null)
                {
                    return;
                }

                var remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new AssertionException(failureMessage + Environment.NewLine + lastException.Message, lastException);
                }

                await Task.Delay(interval < remaining ? interval : remaining).ConfigureAwait(false);
            }
        }

        internal static void VerifyUpdateCqlColumns(string tableName, string query, string[] setColumns, string[] whereColumns,
                                                    object[] expectedValues, object[] values, string complement = null)
        {
            var columnsRegex = new Regex(
                $"UPDATE {tableName} SET (.* = (?:\\?|(?:.*\\s?\\-\\s\\?))\\,?)+ WHERE ((?:.* [=\\>\\<] \\?)\\s?(?:AND)?)+\\s*{complement}");
            var cqlParamCount = query.Count(x => x == '?');
            var queryColumnsOrder = new int[cqlParamCount];
            var queryColumnsOrderIndex = 0;
            var columnsMatch = columnsRegex.Match(query);
            Assert.IsTrue(columnsMatch.Success);
            Assert.GreaterOrEqual(columnsMatch.Groups.Count, 3);
            var setColumnsGroup = columnsMatch.Groups[1].Value;
            var setCQlColumns = (from x in setColumnsGroup.Split(',') select x.Replace(" = ?", "").Trim()).ToArray();
            foreach (var setColumn in setColumns)
            {
                Assert.Contains(setColumn, setCQlColumns);
                queryColumnsOrder[queryColumnsOrderIndex++] = Array.IndexOf(setCQlColumns, setColumn);
            }

            var whereColumnsGroup = columnsMatch.Groups[2].Value;
            var whereColumnsRegex = new Regex("([\\w\"]+)");

            var whereColumnsNamesMatchCollection = whereColumnsRegex.Matches(whereColumnsGroup);
            var whereCQlColumns = new string[whereColumnsGroup.Count(x => x == '?')];
            var whereCQlColumnsIndex = 0;
            if (whereColumnsNamesMatchCollection.Count > 0)
            {
                foreach (var variableMatchName in whereColumnsNamesMatchCollection)
                {
                    if (variableMatchName.ToString().Equals("AND")) continue;
                    whereCQlColumns[whereCQlColumnsIndex++] = variableMatchName.ToString();
                }
            }

            foreach (var whereColumn in whereColumns)
            {
                Assert.Contains(whereColumn, whereCQlColumns);
                queryColumnsOrder[queryColumnsOrderIndex++] = setColumns.Length + Array.IndexOf(whereCQlColumns, whereColumn);
            }

            for (; queryColumnsOrderIndex < cqlParamCount; queryColumnsOrderIndex++)
            {
                queryColumnsOrder[queryColumnsOrderIndex] = queryColumnsOrderIndex;
            }
            Assert.AreEqual(expectedValues.Length, cqlParamCount);
            Assert.AreEqual(expectedValues.Length, values.Length);
            for (var i = 0; i < expectedValues.Length; i++)
            {
                Assert.AreEqual(expectedValues[i], values[queryColumnsOrder[i]]);
            }
        }

        internal static void VerifyInsertCqlColumns(string tableName, string query, string[] columns, object[] expectedValues,
                                                    object[] values, string complement = null)
        {
            var cqlParamCount = query.Count(x => x == '?');
            var insertColumnsRegex = new Regex($"INSERT INTO {tableName} \\((.*)\\) VALUES \\((.*)\\)\\s?(.*)", RegexOptions.IgnoreCase);
            var matchInsertColumnsMatch = insertColumnsRegex.Match(query);
            Assert.IsTrue(matchInsertColumnsMatch.Success);
            Assert.GreaterOrEqual(matchInsertColumnsMatch.Groups.Count, 3);
            Assert.AreEqual(columns.Length, matchInsertColumnsMatch.Groups[2].Value.Count(c => c == '?'));
            if (complement != null)
            {
                Assert.AreEqual(4, matchInsertColumnsMatch.Groups.Count);
                Assert.AreEqual(complement, matchInsertColumnsMatch.Groups[3].Value);
            }
            var insertColumnsGroup = matchInsertColumnsMatch.Groups[1].Value;
            var insertColumns = (from x in insertColumnsGroup.Split(',') select x.Trim()).ToArray();
            CollectionAssert.AreEquivalent(columns, insertColumns);
            var queryColumnsOrder = new int[cqlParamCount];
            //creating array with the order of params (including complement params: ttl etc..
            for (var i = 0; i < cqlParamCount; i++)
            {
                queryColumnsOrder[i] = (i < columns.Length) ? Array.IndexOf(insertColumns, columns[i]) : i;
            }

            Assert.AreEqual(expectedValues.Length, cqlParamCount);
            Assert.AreEqual(expectedValues.Length, values.Length);
            for (var i = 0; i < expectedValues.Length; i++)
            {
                Assert.AreEqual(expectedValues[i], values[queryColumnsOrder[i]]);
            }
        }

        internal static void RetryAssert(Action act, int msPerRetry = 5, int maxRetries = 100)
        {
            TestHelper.RetryAssertAsync(
                () =>
                {
                    act();
                    return Task.FromResult(true);
                },
                msPerRetry,
                maxRetries).GetAwaiter().GetResult();
        }

        internal static async Task RetryAssertAsync(Func<Task> func, int msPerRetry = 2, int maxRetries = 100)
        {
            Exception lastException;
            var i = 0;
            do
            {
                lastException = await TryAssertAsync(
                    func,
                    ex => ex is MockException || ex is AssertionException).ConfigureAwait(false);
                if (lastException == null)
                {
                    return;
                }

                await Task.Delay(msPerRetry).ConfigureAwait(false);
            } while (i++ < maxRetries);

            throw lastException;
        }

        private static async Task<Exception> TryAssertAsync(Func<Task> assertion, Func<Exception, bool> exceptionFilter)
        {
            using (new TestExecutionContext.IsolatedContext())
            {
                try
                {
                    await assertion().ConfigureAwait(false);
                    return null;
                }
                catch (Exception ex) when (exceptionFilter(ex))
                {
                    return ex;
                }
            }
        }

        private class SendReceiveCounter
        {
            private int _receiveCounter;
            private int _sendCounter;

            public int IncrementSent()
            {
                return Interlocked.Increment(ref _sendCounter);
            }

            public int IncrementReceived()
            {
                return Interlocked.Increment(ref _receiveCounter);
            }
        }

        internal class TestLoggerHandler : Logger.ILoggerHandler
        {
            public long InfoCount = 0;
            public long VerboseCount = 0;
            public long WarningCount = 0;

            public void Error(Exception ex)
            {
            }

            public void Error(string message, Exception ex = null)
            {
            }

            public void Error(string message, params object[] args)
            {
            }

            public void Verbose(string message, params object[] args)
            {
                Interlocked.Increment(ref VerboseCount);
            }

            public void Info(string message, params object[] args)
            {
                Interlocked.Increment(ref InfoCount);
            }

            public void Warning(string message, params object[] args)
            {
                Interlocked.Increment(ref WarningCount);
            }
        }

        /// <summary>
        /// Builds a query plan the way the driver does for a statement executed with <paramref name="keyspace"/> as
        /// the session keyspace. <paramref name="routeAsLwt"/> overrides the statement's own LWT routing, as a
        /// confirmed LWT or a statement with a non-serial consistency level. The metadata snapshot is the cluster's
        /// when it has metadata and <paramref name="replicas"/> is null; otherwise it has the cluster's hosts and
        /// the replicas of <paramref name="replicas"/>.
        /// </summary>
        internal static IEnumerable<RoutingTarget> Plan(
            this ILoadBalancingPolicy policy,
            ICluster cluster,
            string keyspace,
            IStatement statement,
            bool? routeAsLwt = null,
            Func<RoutingInfo, IReadOnlyList<RoutingTarget>> replicas = null)
        {
            var routing = statement == null
                ? new RoutingInfo { Keyspace = keyspace, IsConfirmedLwt = routeAsLwt == true }
                : new RoutingInfo
                {
                    Keyspace = statement.Keyspace ?? keyspace,
                    Table = statement.TableName,
                    RoutingKey = statement.RoutingKey,
                    IsConfirmedLwt = routeAsLwt ?? statement.IsLwt(),
                    Consistency = routeAsLwt == null ? statement.ConsistencyLevel : ConsistencyLevel.LocalOne
                };
            return policy.Plan(routing, TestHelper.Snapshot(cluster, replicas));
        }

        /// <summary>
        /// Builds the query plan of <paramref name="policy"/> as the driver does: its pick, then its fallback targets.
        /// </summary>
        internal static IEnumerable<RoutingTarget> Plan(this ILoadBalancingPolicy policy, RoutingInfo routing, MetadataSnapshot metadata)
        {
            return QueryPlan.Create(policy, routing, metadata);
        }

        /// <summary>
        /// Gets the metadata snapshot of <paramref name="cluster"/> when it has metadata and
        /// <paramref name="replicas"/> is null, or else a snapshot with its hosts and the replicas of
        /// <paramref name="replicas"/>.
        /// </summary>
        internal static MetadataSnapshot Snapshot(ICluster cluster, Func<RoutingInfo, IReadOnlyList<RoutingTarget>> replicas = null)
        {
            if (replicas == null && TryGetMetadata(cluster) is { } metadata)
            {
                return metadata.GetSnapshot();
            }

            var hosts = cluster?.AllHosts();
            return new MetadataSnapshot(
                hosts as IReadOnlyCollection<Host> ?? hosts?.ToList() ?? new List<Host>(),
                replicas ?? (_ => Array.Empty<RoutingTarget>()));
        }

        private static Metadata TryGetMetadata(ICluster cluster)
        {
            try
            {
                return cluster?.Metadata;
            }
            catch (MockException)
            {
                // A strict mock without metadata
                return null;
            }
        }

        /// <summary>
        /// Policy ONLY suitable for testing, it creates a fixed query plan containing nodes always in the same order.
        /// </summary>
        internal class OrderedLoadBalancingPolicy : ILoadBalancingPolicy
        {
            private ICollection<Host> _hosts;
            private readonly ILoadBalancingPolicy _childPolicy;
            private volatile bool _useRoundRobin;

            public OrderedLoadBalancingPolicy UseRoundRobin()
            {
                _useRoundRobin = true;
                return this;
            }

            public OrderedLoadBalancingPolicy UseFixedOrder()
            {
                _useRoundRobin = false;
                return this;
            }

            public OrderedLoadBalancingPolicy()
            {
                _childPolicy = new RoundRobinPolicy();
            }

            public void Initialize(ICluster cluster)
            {
                _hosts = cluster.AllHosts();
                _childPolicy.Initialize(cluster);
            }

            public HostDistance Distance(Host host)
            {
                return _childPolicy.Distance(host);
            }

            public RoutingTarget? Pick(RoutingInfo routing, MetadataSnapshot cluster)
            {
                foreach (var target in Fallback(routing, cluster))
                {
                    return target;
                }

                return null;
            }

            public IEnumerable<RoutingTarget> Fallback(RoutingInfo routing, MetadataSnapshot cluster)
            {
                return !_useRoundRobin ? _hosts.Select(h => new RoutingTarget(h, null)) : _childPolicy.Fallback(routing, cluster);
            }
        }

        /// <summary>
        /// A policy only suitable for testing that lets you specify the handlers for the query plan and distance
        /// methods.
        /// </summary>
        internal class CustomLoadBalancingPolicy : ILoadBalancingPolicy
        {
            private ICluster _cluster;
            private readonly Func<ICluster, Host, HostDistance> _distanceHandler;
            private readonly Func<ICluster, RoutingInfo, IEnumerable<Host>> _queryPlanHandler;

            public CustomLoadBalancingPolicy(
                Func<ICluster, RoutingInfo, IEnumerable<Host>> queryPlanHandler = null,
                Func<ICluster, Host, HostDistance> distanceHandler = null)
            {
                _queryPlanHandler = queryPlanHandler ?? ((cluster, routing) => cluster.AllHosts());
                _distanceHandler = distanceHandler ?? ((_, __) => HostDistance.Local);
            }

            public void Initialize(ICluster cluster)
            {
                _cluster = cluster;
            }

            public HostDistance Distance(Host host)
            {
                return _distanceHandler(_cluster, host);
            }

            public RoutingTarget? Pick(RoutingInfo routing, MetadataSnapshot cluster)
            {
                foreach (var target in Fallback(routing, cluster))
                {
                    return target;
                }

                return null;
            }

            public IEnumerable<RoutingTarget> Fallback(RoutingInfo routing, MetadataSnapshot cluster)
            {
                return _queryPlanHandler(_cluster, routing).Select(h => new RoutingTarget(h, null));
            }
        }
    }
}
