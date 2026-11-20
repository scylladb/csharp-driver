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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Cassandra.Collections;
using Cassandra.Metrics.Registries;
using Cassandra.Observers;
using Cassandra.Observers.Abstractions;
using Cassandra.Serialization;
using Cassandra.Tasks;

namespace Cassandra.Connections
{
    /// <summary>
    /// Represents a pool of connections to a host
    /// </summary>
    internal class HostConnectionPool : IHostConnectionPool
    {
        private static readonly Logger Logger = new Logger(typeof(HostConnectionPool));
        private Random rand = new Random();
        private const int ConnectionIndexOverflow = int.MaxValue - 1000000;
        private const long BetweenResizeDelay = 2000;

        /// <summary>
        /// Represents the possible states of the pool.
        /// Possible state transitions:
        ///  - From Init to Closing: The pool must be closed because the host is ignored or because the pool should
        ///    not attempt more reconnections (another pool is trying to reconnect to a UP host).
        ///  - From Init or Closing to Retired: The host is removed; detached connections keep draining.
        ///  - From Init, Closing or Retired to ShuttingDown: Dispose releases pool ownership,
        ///    including after host removal. Previously detached connections keep their drain deadline.
        ///  - From Closing to Init: The pool finished closing connections (is now ignored) and it resets to
        ///    initial state in case the host is marked as local/remote in the future.
        ///  - From ShuttingDown to Shutdown: Finished shutting down, the pool should not be reused.
        /// </summary>
        private static class PoolState
        {
            /// <summary>
            /// Initial state: open / opening / ready to be opened
            /// </summary>
            public const int Init = 0;
            /// <summary>
            /// When the pool is being closed as part of a distance change
            /// </summary>
            public const int Closing = 1;
            /// <summary>
            /// When the pool is being shutdown for good
            /// </summary>
            public const int ShuttingDown = 2;
            /// <summary>
            /// When the pool has being shutdown
            /// </summary>
            public const int Shutdown = 3;

            /// <summary>
            /// The host registration has retired; existing requests may still be draining.
            /// </summary>
            public const int Retired = 4;
        }

        private readonly Configuration _config;
        private readonly ISerializerManager _serializerManager;
        private readonly IObserverFactory _observerFactory;
        private readonly CopyOnWriteShardedList<IConnection> _connections = new CopyOnWriteShardedList<IConnection>();
        private readonly Lock _connectionHandoffLock = new Lock();
        private readonly Queue<(NodeStatus Status, Action<NodeStatus> Subscribers)> _statusNotifications =
            new Queue<(NodeStatus, Action<NodeStatus>)>();
        private readonly Lock _connectionOpenLock = new Lock();
        private volatile HostDistance _distance;
        private readonly HashedWheelTimer _timer;
        private readonly SemaphoreSlim _allConnectionClosedEventLock = new SemaphoreSlim(1, 1);
        private readonly Host _host;
        private volatile IReconnectionSchedule _reconnectionSchedule;
        private volatile int _expectedConnectionLength;
        private volatile int _maxInflightThresholdToConsiderResizing;
        private volatile int _maxConnectionLength;
        private volatile HashedWheelTimer.ITimeout _resizingEndTimeout;
        private volatile bool _canCreateForeground = true;
        private int _poolResizing;
        private int _state = PoolState.Init;
        private HashedWheelTimer.ITimeout _newConnectionTimeout;
        private ConnectionOpenOperation _connectionOpenOperation;
        private ShardingInfo _shardingInfo;
        private EligibleConnectionCount _eligibleConnectionCount;
        private int _connectionIndex;
        private readonly int _maxRequestsPerConnection;
        private readonly PoolingOptions _poolingOptions;
        private NodeStatus _status = new NodeStatus(NodeConnectivity.Initializing, PoolLifecycle.Running, 0, 0);
        private bool _publishingStatus;

        private sealed class EligibleConnectionCount
        {
            internal EligibleConnectionCount(ShardedList<IConnection> connections, int count)
            {
                Connections = connections;
                Count = count;
            }

            internal ShardedList<IConnection> Connections { get; }

            internal int Count { get; }
        }

        private sealed class ConnectionAttemptFailure
        {
            internal ConnectionAttemptFailure(IConnectionEndPoint endPoint, Exception exception)
            {
                EndPoint = endPoint;
                Exception = ExceptionDispatchInfo.Capture(exception);
            }

            internal IConnectionEndPoint EndPoint { get; }

            internal ExceptionDispatchInfo Exception { get; }
        }

        public event Action<Host, HostConnectionPool> AllConnectionClosed;

        public event Action<NodeStatus> StatusChanged;

        public NodeStatus Status => Volatile.Read(ref _status);

        /// <inheritdoc />
        public bool HasConnections => _connections.Count > 0;

        /// <inheritdoc />
        public int OpenConnections => _connections.Count;

        /// <inheritdoc />
        public int InFlight => _connections.Sum(c => c.InFlight);

        /// <summary>
        /// Determines whether the pool is not on the initial state.
        /// </summary>
        private bool IsClosing => Volatile.Read(ref _state) != PoolState.Init;

        /// <inheritdoc />
        public IConnection[] ConnectionsSnapshot => _connections.GetSnapshot().GetAllItems();

        private int lastAttemptedShard = 0;

        private TokenFactory _tokenFactory;

        public HostConnectionPool(Host host, Configuration config, ISerializerManager serializerManager, IObserverFactory observerFactory, TokenFactory tokenFactory)
        {
            _host = host;
            _host.Down += OnHostDown;
            _host.Up += OnHostUp;
            _host.DistanceChanged += OnDistanceChanged;
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _poolingOptions = config.GetOrCreatePoolingOptions(serializerManager.CurrentProtocolVersion);
            _maxRequestsPerConnection = _poolingOptions.GetMaxRequestsPerConnection();
            _serializerManager = serializerManager;
            _observerFactory = observerFactory;
            _timer = config.Timer;
            _reconnectionSchedule = config.Policies.ReconnectionPolicy.NewSchedule();
            _expectedConnectionLength = 1;
            _tokenFactory = tokenFactory;
        }

        public INodeMetrics NodeMetrics { get; set; }

        /// <inheritdoc />
        public async Task<IConnection> BorrowConnectionAsync(RoutingKey routingKey = null, int shardID = -1)
        {
            var connections = await EnsureCreate().ConfigureAwait(false);
            if (connections.Length == 0)
            {
                throw new DriverInternalError("No connection could be borrowed");
            }

            return BorrowLeastBusyConnection(connections, routingKey, shardID);
        }

        /// <inheritdoc />
        public IConnection BorrowExistingConnection(RoutingKey routingKey, int shardID = -1)
        {
            var connections = GetExistingConnections();
            if (connections.Length == 0)
            {
                return null;
            }

            return BorrowLeastBusyConnection(connections, routingKey, shardID);
        }

        private static void LogRecoveredRouteFailures(IEnumerable<ConnectionAttemptFailure> failures)
        {
            foreach (var failure in failures)
            {
                if (!(failure.EndPoint is ClientRouteConnectionEndPoint))
                {
                    continue;
                }

                try
                {
                    HostConnectionPool.Logger.Info(
                        "Failed to open a connection to {0}. Exception: {1}",
                        failure.EndPoint.EndpointFriendlyName,
                        failure.Exception.SourceException);
                }
                catch (Exception ex) when (!Utils.IsFatalException(ex))
                {
                    // Diagnostic handlers must not discard an already admitted connection.
                }
            }
        }

        private IConnection BorrowLeastBusyConnection(ShardedList<IConnection> connections, RoutingKey routingKey = null, int shardID = -1)
        {
            var shardingInfo = Volatile.Read(ref _shardingInfo);
            if (shardingInfo != null)
            {
                if (routingKey != null)
                {
                    IToken token = _tokenFactory.Hash(routingKey.RawRoutingKey);
                    if (shardID == -1)
                    {
                        shardID = shardingInfo.ShardID(token);
                    }
                }
                else if (shardID == -1)
                {
                    shardID = rand.Next(shardingInfo.ScyllaNrShards);
                }
            }

            IConnection c = null;
            if (shardingInfo != null && shardID != -1)
            {
                var minInFlight = int.MaxValue;
                foreach (var connection in _connections.GetItemsForShard(shardID))
                {
                    // Explicit tablet shards obey the same policy as token-based shard selection.
                    if (!ShouldUseShardAwareness(connection.EndPoint))
                    {
                        continue;
                    }

                    int localInFlight = connection.InFlight;
                    if (localInFlight < minInFlight)
                    {
                        minInFlight = localInFlight;
                        c = connection;
                    }
                }
            }
            int inFlight;
            if (c != null)
            {
                // if we have a connection for the shard, use it if it is not too busy
                inFlight = c.InFlight;
                if (inFlight >= _maxRequestsPerConnection)
                {
                    c = HostConnectionPool.MinInFlight(connections, ref _connectionIndex, _maxRequestsPerConnection, out inFlight);
                }
            }
            else
            {
                c = HostConnectionPool.MinInFlight(connections, ref _connectionIndex, _maxRequestsPerConnection, out inFlight);
            }

            if (inFlight >= _maxRequestsPerConnection)
            {
                throw new BusyPoolException(_host.Address, _maxRequestsPerConnection, connections.Length);
            }

            ConsiderResizingPool(inFlight);
            return c;
        }

        private void CancelNewConnectionTimeout(HashedWheelTimer.ITimeout newTimeout = null)
        {
            var previousTimeout = Interlocked.Exchange(ref _newConnectionTimeout, newTimeout);
            if (previousTimeout != null)
            {
                // Clear previous reconnection attempt timeout
                previousTimeout.Cancel();
            }
            if (newTimeout != null && IsClosing)
            {
                // It could have been the case the it was set after it was set as closed.
                Interlocked.Exchange(ref _newConnectionTimeout, null);
            }
        }

        public void CheckHealth(IConnection c)
        {
            if (IsDefunct(c, _config.SocketOptions, _host.Address))
            {
                Remove(c);
            }
        }

        /// <inheritdoc />
        public void Remove(IConnection c)
        {
            if (c == null)
            {
                return;
            }

            if (c.IsDisposed)
            {
                OnConnectionClosing(c);
            }
            else
            {
                c.Dispose();
            }
        }

        public void ConsiderResizingPool(int inFlight)
        {
            if (inFlight < _maxInflightThresholdToConsiderResizing ||
                _expectedConnectionLength >= _maxConnectionLength ||
                Volatile.Read(ref _poolResizing) != 0 ||
                _connections.Count < _expectedConnectionLength ||
                GetConnectionCountForTarget(_connections.GetSnapshot()) < _expectedConnectionLength)
            {
                return;
            }

            int expectedConnectionLength;
            lock (_connectionHandoffLock)
            {
                if (inFlight < _maxInflightThresholdToConsiderResizing)
                {
                    // Distance may change the threshold after the fast-path checks.
                    return;
                }

                if (_expectedConnectionLength >= _maxConnectionLength)
                {
                    // We can not add more connections
                    return;
                }

                if (Volatile.Read(ref _poolResizing) != 0)
                {
                    return;
                }

                if (GetConnectionCountForTarget(_connections.GetSnapshot()) < _expectedConnectionLength)
                {
                    // The pool is still trying to acquire the correct size
                    return;
                }

                var canResize = Interlocked.Exchange(ref _poolResizing, 1) == 0;
                if (!canResize)
                {
                    // There is already another thread resizing the pool
                    return;
                }

                if (IsClosing)
                {
                    return;
                }

                expectedConnectionLength = ++_expectedConnectionLength;
            }

            HostConnectionPool.Logger.Info("Increasing pool #{0} size to {1}, as in-flight requests are above threshold ({2})",
                GetHashCode(), expectedConnectionLength, _maxInflightThresholdToConsiderResizing);
            StartCreatingConnection(null);
            _resizingEndTimeout = _timer.NewTimeout(_ => Interlocked.Exchange(ref _poolResizing, 0), null,
                HostConnectionPool.BetweenResizeDelay);
        }

        /// <summary>
        /// Releases the resources associated with the pool.
        /// </summary>
        public void Dispose()
        {
            ShardedList<IConnection> connections;
            lock (_connectionHandoffLock)
            {
                if (_state == PoolState.ShuttingDown || _state == PoolState.Shutdown)
                {
                    return;
                }

                Interlocked.Exchange(ref _state, PoolState.ShuttingDown);
                connections = _connections.ClearAndGet();
                Volatile.Write(ref _eligibleConnectionCount, null);
                UpdateStatus();
            }
            (_observerFactory as PoolObserverFactory)?.CancelInitialization();
            HostConnectionPool.Logger.Info("Disposing connection pool #{0} to {1}", GetHashCode(), _host.Address);
            foreach (var c in connections)
            {
                c.Dispose();
            }
            _host.Up -= OnHostUp;
            _host.Down -= OnHostDown;
            _host.DistanceChanged -= OnDistanceChanged;
            var t = _resizingEndTimeout;
            if (t != null)
            {
                t.Cancel();
            }
            CancelNewConnectionTimeout();
            Interlocked.Exchange(ref _state, PoolState.Shutdown);
        }

        public virtual Task<IConnection> DoCreateAndOpen(bool isReconnection, int shardID = -1, int shardAwarePort = 0, int shardCount = 0)
        {
            return DoCreateAndOpenCore(isReconnection, shardID, shardAwarePort, shardCount, null);
        }

        private async Task<IConnection> DoCreateAndOpenCore(
            bool isReconnection,
            int shardID,
            int shardAwarePort,
            int shardCount,
            Func<ConnectionCandidateHandoff, bool> tryAddToPool)
        {
            if (_observerFactory is PoolObserverFactory poolObservers)
            {
                try
                {
                    await poolObservers.WaitForInitializationAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Dispose();
                    throw;
                }
            }
            var resolutionPlan = await _config.EndPointResolutionPlanProvider
                .GetConnectionEndPointResolutionPlanAsync(
                    _host,
                    isReconnection,
                    shardAwarePort != 0,
                    shardAwarePort)
                .ConfigureAwait(false);

            // Surface the last failure, except that a socket error never replaces a non-socket one
            // (for example authentication or protocol version), so a backup route timing out does not hide it.
            ConnectionAttemptFailure surfacedFailure = null;
            var attemptFailures = new List<ConnectionAttemptFailure>();
            while (true)
            {
                IReadOnlyList<IConnectionEndPoint> endPoints;
                try
                {
                    endPoints = await resolutionPlan.ResolveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (Utils.IsFatalException(ex) || surfacedFailure == null)
                    {
                        throw;
                    }

                    ThrowPreferredConnectionFailure(
                        surfacedFailure,
                        attemptFailures,
                        resolutionPlan.UnresolvedResolutionErrors.Count == 0
                            ? new[] { ex }
                            : resolutionPlan.UnresolvedResolutionErrors);
                    throw;
                }
                if (endPoints == null)
                {
                    break;
                }

                foreach (var endPoint in endPoints)
                {
                    IConnection c = null;
                    ConnectionCandidateHandoff handoff = null;
                    var admissionFailed = false;
                    try
                    {
                        c = _config.ConnectionFactory.Create(
                            _serializerManager.GetCurrentSerializer(),
                            endPoint,
                            _config,
                            _observerFactory.CreateConnectionObserver(_host));
                        handoff = new ConnectionCandidateHandoff(c);
                        if (_poolingOptions.GetHeartBeatInterval() > 0)
                        {
                            c.OnIdleRequestException += ex => OnIdleRequestException(c, ex);
                        }

                        if (shardID != -1 && ShouldUseShardAwareness(endPoint))
                        {
                            await c.Open(shardID, shardCount).ConfigureAwait(false);
                        }
                        else
                        {
                            await c.Open().ConfigureAwait(false);
                        }

                        if (handoff.IsUnavailable)
                        {
                            throw new SocketException((int)SocketError.NotConnected);
                        }

                        if (tryAddToPool != null)
                        {
                            if (!tryAddToPool(handoff))
                            {
                                // A candidate that closes during handoff is an ordinary socket failure
                                // and must not prevent the remaining endpoints from being tried.
                                admissionFailed = !handoff.IsUnavailable;
                                throw new SocketException((int)SocketError.NotConnected);
                            }
                        }
                        else if (!handoff.TryTransfer(
                                     _connectionHandoffLock,
                                     connection => connection.Closing += OnConnectionClosing,
                                     connection => true,
                                     connection => connection.Closing -= OnConnectionClosing))
                        {
                            throw new SocketException((int)SocketError.NotConnected);
                        }

                        resolutionPlan.AcknowledgeConnectionSuccess();
                        LogRecoveredRouteFailures(attemptFailures);
                        return c;
                    }
                    catch (Exception ex)
                    {
                        handoff?.Dispose();
                        if (c != null)
                        {
                            // A failed candidate is local to this open operation. Do not let disposing it
                            // schedule a pool reconnection before the remaining candidates are tried.
                            c.Closing -= OnConnectionClosing;
                            lock (_connectionHandoffLock)
                            {
                                _connections.Remove(c);
                                Volatile.Write(ref _eligibleConnectionCount, null);
                                UpdateStatus();
                            }

                            try
                            {
                                if (!c.IsDisposed)
                                {
                                    c.Dispose();
                                }
                            }
                            catch (Exception cleanupFailure) when (Utils.CanSuppressException(cleanupFailure, ex))
                            {
                                Utils.LogSecondaryException(cleanupFailure, ex, HostConnectionPool.Logger,
                                    "after a connection candidate failed");
                            }
                        }

                        var attemptFailure = new ConnectionAttemptFailure(endPoint, ex);
                        attemptFailures.Add(attemptFailure);
                        if (Utils.IsFatalException(ex) || IsClosing)
                        {
                            throw;
                        }
                        if (ConnectionFailure.ShouldReplacePreferred(
                                surfacedFailure?.Exception.SourceException,
                                ex))
                        {
                            surfacedFailure = attemptFailure;
                        }
                        if (admissionFailed &&
                            !_config.EndPointResolutionPlanProvider.RetryOnPoolAdmissionFailure)
                        {
                            ThrowPreferredConnectionFailure(
                                surfacedFailure,
                                attemptFailures,
                                resolutionPlan.UnresolvedResolutionErrors);
                            throw;
                        }
                    }
                }
            }

            if (surfacedFailure != null)
            {
                ThrowPreferredConnectionFailure(
                    surfacedFailure,
                    attemptFailures,
                    resolutionPlan.UnresolvedResolutionErrors);
            }
            throw new DriverInternalError($"No connection endpoints were resolved for host {_host.Address}.");
        }

        private static void ThrowPreferredConnectionFailure(
            ConnectionAttemptFailure preferredFailure,
            IEnumerable<ConnectionAttemptFailure> failures,
            IEnumerable<Exception> unresolvedResolutionErrors)
        {
            var supersededConnectionErrors = failures
                .Where(failure => !ReferenceEquals(failure, preferredFailure))
                .Select(failure => failure.Exception.SourceException)
                .ToArray();
            var resolutionErrors = unresolvedResolutionErrors?.ToArray() ?? new Exception[0];
            if (supersededConnectionErrors.Length > 0 || resolutionErrors.Length > 0)
            {
                throw new ConnectionFailure(
                    preferredFailure.Exception.SourceException,
                    supersededConnectionErrors,
                    resolutionErrors);
            }

            preferredFailure.Exception.Throw();
            throw new DriverInternalError("The preferred connection failure did not propagate.");
        }

        private bool ShouldUseShardAwareness(IConnectionEndPoint endPoint)
        {
            return ClientRoutesOptions.ShouldUseShardAwareness(
                _poolingOptions,
                _config.ClientRoutesRuntime?.Options,
                endPoint is ClientRouteConnectionEndPoint);
        }

        private bool TryTransferConnectionToPool(
            ConnectionCandidateHandoff handoff,
            out int connectionCount)
        {
            lock (_connectionHandoffLock)
            {
                var currentConnectionCount = 0;
                var transferred = handoff.TryTransfer(
                    _connectionHandoffLock,
                    connection => connection.Closing += OnConnectionClosing,
                    connection =>
                    {
                        currentConnectionCount = _connections.Count;
                        // Recheck under the pool lock immediately before publication. The handoff
                        // performs another check afterwards and rolls the add back if close wins there.
                        if (IsClosing || handoff.IsUnavailable)
                        {
                            return false;
                        }

                        currentConnectionCount = _connections.AddNew(connection);
                        Volatile.Write(ref _eligibleConnectionCount, null);
                        return true;
                    },
                    connection =>
                    {
                        connection.Closing -= OnConnectionClosing;
                        _connections.Remove(connection);
                        Volatile.Write(ref _eligibleConnectionCount, null);
                        currentConnectionCount = _connections.Count;
                    });
                connectionCount = currentConnectionCount;
                UpdateStatus();
                return transferred;
            }
        }

        private bool TryAddConnectionToPool(
            IConnection connection,
            bool addIfMissing,
            out int connectionCount)
        {
            lock (_connectionHandoffLock)
            {
                connectionCount = _connections.Count;
                if (IsClosing ||
                    connection.IsDisposed ||
                    connection.IsClosed)
                {
                    if (!addIfMissing)
                    {
                        _connections.Remove(connection);
                        Volatile.Write(ref _eligibleConnectionCount, null);
                        connectionCount = _connections.Count;
                        UpdateStatus();
                    }
                    return false;
                }

                if (addIfMissing)
                {
                    if (IsClosing ||
                        connection.IsDisposed ||
                        connection.IsClosed)
                    {
                        return false;
                    }

                    connectionCount = _connections.AddNew(connection);
                    Volatile.Write(ref _eligibleConnectionCount, null);
                    UpdateStatus();
                    return true;
                }

                if (!_connections.Contains(connection))
                {
                    return false;
                }

                return true;
            }
        }

        public void OnHostRemoved()
        {
            if (!DrainConnections(PoolState.Retired, null))
            {
                return;
            }
            HostConnectionPool.Logger.Info("Host decommissioned. Closing pool #{0} to {1}", GetHashCode(), _host.Address);

            CancelNewConnectionTimeout();
            var t = _resizingEndTimeout;
            if (t != null)
            {
                t.Cancel();
            }
        }

        /// <summary>
        /// Gets the connection with the minimum number of InFlight requests.
        /// Only checks for index + 1 and index, to avoid a loop of all connections.
        /// </summary>
        /// <param name="connections">A snapshot of the pool of connections</param>
        /// <param name="connectionIndex">Current round-robin index</param>
        /// <param name="inFlightThreshold">
        /// The max amount of in-flight requests that cause this method to continue
        /// iterating until finding the connection with min number of in-flight requests.
        /// </param>
        /// <param name="inFlight">
        /// Out parameter containing the amount of in-flight requests of the selected connection.
        /// </param>
        public static IConnection MinInFlight(ShardedList<IConnection> connections, ref int connectionIndex, int inFlightThreshold,
                                             out int inFlight)
        {
            if (connections.Length == 1)
            {
                inFlight = connections[0].InFlight;
                return connections[0];
            }
            //It is very likely that the amount of InFlight requests per connection is the same
            //Do round robin between connections, skipping connections that have more in flight requests
            var index = Interlocked.Increment(ref connectionIndex);
            if (index > HostConnectionPool.ConnectionIndexOverflow)
            {
                // Simplified overflow protection: once the threshold is reached, reset the shared reference
                // but still use the incremented value above threshold.
                // Multiple threads can reset it to 0 (in practice it would be very few), with the assumable side
                // effect of unbalancing the load between connections for a few moments.
                Interlocked.Exchange(ref connectionIndex, 0);
            }

            var c = connections[index % connections.Length];
            inFlight = 0;

            for (var i = 1; i < connections.Length; i++)
            {
                var nextConnection = connections[(index + i) % connections.Length];
                inFlight = c.InFlight;
                var nextInFlight = nextConnection.InFlight;

                if (inFlight > nextInFlight)
                {
                    c = nextConnection;
                    inFlight = nextInFlight;
                }

                if (inFlight < inFlightThreshold)
                {
                    // We should avoid traversing all the connections
                    // We have a connection with a decent amount of in-flight requests
                    break;
                }
            }

            return c;
        }

        internal void OnConnectionClosing(IConnection c = null)
        {
            int currentLength;
            if (c != null)
            {
                Tuple<bool, int> removalInfo;
                lock (_connectionHandoffLock)
                {
                    removalInfo = _connections.RemoveAndCount(c);
                    Volatile.Write(ref _eligibleConnectionCount, null);
                    UpdateStatus();
                }
                currentLength = removalInfo.Item2;
                var removed = removalInfo.Item1;
                if (!removed)
                {
                    // It was already removed, or it is still a candidate whose admission path will observe
                    // the Closing notification. There is no pool removal to process here.
                    return;
                }
                c.Dispose();
                HostConnectionPool.Logger.Info("Pool #{0} for host {1} removed a connection, new length: {2}",
                    GetHashCode(), _host.Address, currentLength);
            }
            else
            {
                currentLength = _connections.Count;
            }

            if (IsClosing || GetConnectionCountForTarget(_connections.GetSnapshot()) >= _expectedConnectionLength)
            {
                // No need to reconnect
                return;
            }
            // We are using an IO thread
            Task.Run(async () =>
            {
                // Use a lock for avoiding concurrent calls to SetNewConnectionTimeout()
                await _allConnectionClosedEventLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (currentLength == 0)
                    {
                        // All connections have been closed
                        // If the node is UP, we should stop attempting to reconnect
                        if (_host.IsUp && AllConnectionClosed != null)
                        {
                            // Raise the event and wait for a caller to decide
                            AllConnectionClosed(_host, this);
                            return;
                        }
                    }
                    SetNewConnectionTimeout(_reconnectionSchedule);
                }
                finally
                {
                    _allConnectionClosedEventLock.Release();
                }
            }).Forget();
        }

        private void OnDistanceChanged(HostDistance previousDistance, HostDistance distance)
        {
            SetDistance(distance);
            if (previousDistance == HostDistance.Ignored)
            {
                _canCreateForeground = true;
                // Start immediate reconnection
                ScheduleReconnection(true);
                return;
            }
            if (distance != HostDistance.Ignored)
            {
                return;
            }

            // Cancel the old retry before draining can schedule a new retry for a local host.
            CancelNewConnectionTimeout();

            // Host is now ignored
            if (!DrainConnections(PoolState.Closing, () =>
            {
                // A host may become local while its previous connections are draining.
                bool reconnect;
                lock (_connectionHandoffLock)
                {
                    reconnect = Interlocked.CompareExchange(ref _state, PoolState.Init, PoolState.Closing) ==
                        PoolState.Closing && _distance != HostDistance.Ignored;
                    UpdateStatus();
                }

                if (reconnect)
                {
                    ScheduleReconnection(true);
                }
            }))
            {
                return;
            }

            HostConnectionPool.Logger.Info("Host ignored. Closing pool #{0} to {1}", GetHashCode(), _host.Address);
        }

        /// <summary>
        /// Removes the connections from the pool and defers the closing of the connections until twice the
        /// readTimeout. The connection might be already selected and sending requests.
        /// </summary>
        private bool DrainConnections(int state, Action afterDrainHandler)
        {
            ShardedList<IConnection> connections;
            lock (_connectionHandoffLock)
            {
                if (_state == PoolState.Shutdown || _state == PoolState.ShuttingDown || _state == PoolState.Retired ||
                    (state == PoolState.Closing && _state != PoolState.Init))
                {
                    return false;
                }

                Interlocked.Exchange(ref _state, state);
                connections = _connections.ClearAndGet();
                Volatile.Write(ref _eligibleConnectionCount, null);
                UpdateStatus();
            }
            if (connections.Length == 0)
            {
                HostConnectionPool.Logger.Info("Pool #{0} to {1} had no connections", GetHashCode(), _host.Address);
                afterDrainHandler?.Invoke();
                return true;
            }
            // The request handler might execute up to 2 queries with a single connection:
            // Changing the keyspace + the actual query
            var delay = _config.SocketOptions.ReadTimeoutMillis * 2;
            // Use a sane maximum of 5 mins
            const int maxDelay = 5 * 60 * 1000;
            if (delay <= 0 || delay > maxDelay)
            {
                delay = maxDelay;
            }
            DrainConnectionsTimer(connections, afterDrainHandler, delay / 1000);
            return true;
        }

        private void DrainConnectionsTimer(ShardedList<IConnection> connections, Action afterDrainHandler, int steps)
        {
            _timer.NewTimeout(_ =>
            {
                Task.Run(() =>
                {
                    var drained = !connections.Any(c => c.HasPendingOperations);
                    if (!drained && --steps >= 0)
                    {
                        HostConnectionPool.Logger.Info("Pool #{0} to {1} can not be closed yet",
                            GetHashCode(), _host.Address);
                        DrainConnectionsTimer(connections, afterDrainHandler, steps);
                        return;
                    }
                    HostConnectionPool.Logger.Info("Pool #{0} to {1} closing {2} connections to after {3} draining",
                        GetHashCode(), _host.Address, connections.Length, drained ? "successful" : "unsuccessful");
                    foreach (var c in connections)
                    {
                        c.Dispose();
                    }
                    afterDrainHandler?.Invoke();
                });
            }, null, 1000);
        }

        public void OnHostUp(Host h)
        {
            // It can be awaited upon pool creation
            _canCreateForeground = true;
            if (_connections.Count > 0)
            {
                // This was the pool that was reconnecting, the pool is already getting the appropriate size
                return;
            }
            HostConnectionPool.Logger.Info("Pool #{0} for host {1} attempting to reconnect as host is UP", GetHashCode(), _host.Address);
            // Schedule an immediate reconnection
            ScheduleReconnection(true);
        }

        private void OnHostDown(Host h)
        {
            // Cancel the outstanding timeout (if any)
            // If the timeout already elapsed, a connection could be been created anyway
            CancelNewConnectionTimeout();
        }

        /// <summary>
        /// Handler that gets invoked when if there is a socket exception when making a heartbeat/idle request
        /// </summary>
        private void OnIdleRequestException(IConnection c, Exception ex)
        {
            if (c.IsDisposed)
            {
                HostConnectionPool.Logger.Info("Idle timeout exception, connection to {0} is disposed. Exception: {1}",
                    _host.Address, ex);
            }
            else
            {
                HostConnectionPool.Logger.Warning("Connection to {0} considered as unhealthy after idle timeout exception: {1}",
                    _host.Address, ex);
                c.Close();
            }
        }

        /// <inheritdoc />
        public void ScheduleReconnection(bool immediate = false)
        {
            var schedule = _config.Policies.ReconnectionPolicy.NewSchedule();
            _reconnectionSchedule = schedule;
            SetNewConnectionTimeout(immediate ? null : schedule);
        }

        private void SetNewConnectionTimeout(IReconnectionSchedule schedule)
        {
            if (schedule != null && _reconnectionSchedule != schedule)
            {
                // There's another reconnection schedule, leave it
                return;
            }
            HashedWheelTimer.ITimeout timeout = null;
            if (schedule != null)
            {
                // Schedule the creation
                var delay = schedule.NextDelayMs();
                HostConnectionPool.Logger.Info("Scheduling reconnection from #{0} to {1} in {2}ms", GetHashCode(), _host.Address, delay);
                timeout = _timer.NewTimeout(_ => Task.Run(() => StartCreatingConnection(schedule)), null, delay);
            }
            CancelNewConnectionTimeout(timeout);
            if (schedule == null)
            {
                // Start creating immediately after de-scheduling the timer
                HostConnectionPool.Logger.Info("Starting reconnection from pool #{0} to {1}", GetHashCode(), _host.Address);
                StartCreatingConnection(null);
            }
        }

        /// <summary>
        /// Asynchronously starts to create a new connection (if its not already being created).
        /// A <c>null</c> schedule signals that the pool is not reconnecting but growing to the expected size.
        /// </summary>
        /// <param name="schedule"></param>
        private void StartCreatingConnection(IReconnectionSchedule schedule)
        {
            var count = GetConnectionCountForTarget(_connections.GetSnapshot());
            if (count >= _expectedConnectionLength)
            {
                return;
            }
            if (schedule != null && schedule != _reconnectionSchedule)
            {
                // There's another reconnection schedule, leave it
                return;
            }

            CreateOrScheduleReconnectAsync(schedule).Forget();
        }

        private async Task CreateOrScheduleReconnectAsync(IReconnectionSchedule schedule)
        {
            if (IsClosing)
            {
                return;
            }

            ConnectionOpenOperation openOperation = null;
            var notifyingHostUp = false;
            try
            {
                await CreateOpenConnectionCore(
                        false,
                        schedule != null,
                        false,
                        operation => openOperation = operation)
                    .ConfigureAwait(false);
                StartCreatingConnection(null);
                notifyingHostUp = true;
                _host.BringUpIfDown();
            }
            catch (Exception ex) when (Utils.IsFatalException(ex))
            {
                if (openOperation == null || !openOperation.Completion.Task.IsFaulted || openOperation.TryObserveConsumedFailure())
                {
                    ReportFatalBackgroundFailure(ex);
                }

                // Background tasks are fire-and-forget; record consumed fatal failures without retrying them.
                throw;
            }
            catch (Exception ex) when (!Utils.IsFatalException(ex))
            {
                // A shared background failure is consumed once, including during teardown.
                if (openOperation != null && openOperation.TryObserveConsumedFailure())
                {
                    try
                    {
                        HostConnectionPool.Logger.Info(
                            IsClosing
                                ? "Connection to {0} could not be created while the pool was closing: {1}"
                                : "Connection to {0} could not be created and will be retried: {1}",
                            _host.Address,
                            ex);
                    }
                    catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                    {
                        // Failed diagnostics must not prevent the consumed failure from being retried.
                    }
                    catch (Exception fatalDiagnosticFailure)
                    {
                        // A fatal callback from this catch body cannot reach the sibling fatal catch.
                        ReportFatalBackgroundFailure(fatalDiagnosticFailure);
                        throw;
                    }
                }
                else if (openOperation != null && openOperation.Completion.Task.IsCompletedSuccessfully)
                {
                    try
                    {
                        HostConnectionPool.Logger.Warning(
                            notifyingHostUp
                                ? "Host-up notification for {0} failed during background connection maintenance: {1}"
                                : "Background connection maintenance for {0} failed: {1}",
                            _host.Address, ex);
                    }
                    catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                    {
                        // Keep ordinary diagnostic failures from interrupting connection maintenance.
                    }
                    catch (Exception fatalDiagnosticFailure)
                    {
                        // A fatal callback from this catch body cannot reach the sibling fatal catch.
                        ReportFatalBackgroundFailure(fatalDiagnosticFailure);
                        throw;
                    }
                }

                if (IsClosing)
                {
                    return;
                }

                if (schedule == null)
                {
                    // As it failed, we need a new schedule for the following attempts
                    schedule = _config.Policies.ReconnectionPolicy.NewSchedule();
                    _reconnectionSchedule = schedule;
                }

                if (schedule != _reconnectionSchedule)
                {
                    // There's another reconnection schedule, leave it
                    return;
                }

                OnConnectionClosing();
            }
        }

        private void ReportFatalBackgroundFailure(Exception failure)
        {
            try
            {
                HostConnectionPool.Logger.Error(
                    "Fatal background connection maintenance failure for {0}; this attempt will not be retried: {1}",
                    _host.Address, failure);
            }
            catch (Exception)
            {
                // Preserve the already-selected fatal failure if its diagnostic sink also fails.
            }
        }

        /// <summary>
        /// Opens one connection.
        /// If a connection is being opened it yields the same task, preventing creation in parallel.
        /// </summary>
        /// <param name="satisfyWithAnOpenConnection">
        /// Determines whether the Task should be marked as completed when there is a connection already opened.
        /// </param>
        /// <param name="isReconnection">Determines whether this is a reconnection</param>
        /// <exception cref="SocketException">Throws a SocketException when the connection could not be established with the host</exception>
        /// <exception cref="AuthenticationException" />
        /// <exception cref="UnsupportedProtocolVersionException" />
        private async Task<IConnection> CreateOpenConnection(bool satisfyWithAnOpenConnection, bool isReconnection)
        {
            return await CreateOpenConnectionCore(
                    satisfyWithAnOpenConnection,
                    isReconnection,
                    true,
                    null)
                .ConfigureAwait(false);
        }

        private async Task<IConnection> CreateOpenConnectionCore(
            bool satisfyWithAnOpenConnection,
            bool isReconnection,
            bool failureObservedByCaller,
            Action<ConnectionOpenOperation> operationSelected)
        {
            ConnectionOpenOperation openOperation;
            var ownsOpenOperation = false;
            lock (_connectionOpenLock)
            {
                openOperation = _connectionOpenOperation;
                if (openOperation == null)
                {
                    openOperation = new ConnectionOpenOperation();
                    _connectionOpenOperation = openOperation;
                    ownsOpenOperation = true;
                }

                if (failureObservedByCaller)
                {
                    openOperation.MarkFailureObservedByCaller();
                }

                operationSelected?.Invoke(openOperation);
            }

            if (!ownsOpenOperation)
            {
                // There is another thread opening a new connection
                return await openOperation.Completion.Task.ConfigureAwait(false);
            }

            if (IsClosing)
            {
                return await FinishOpen(
                        openOperation,
                        false,
                        HostConnectionPool.GetNotConnectedException())
                    .ConfigureAwait(false);
            }

            // Before creating, make sure that its still needed
            // This method is the only one that adds new connections
            // But we don't control the removal, use snapshot
            var connectionsSnapshot = _connections.GetSnapshot();
            if (GetConnectionCountForTarget(connectionsSnapshot) >= _expectedConnectionLength)
            {
                if (connectionsSnapshot.Length == 0)
                {
                    // A zero-sized pool has completed initialization without a usable connection.
                    lock (_connectionHandoffLock)
                    {
                        UpdateStatus(initializationCompleted: true);
                    }

                    return await FinishOpen(openOperation, false, HostConnectionPool.GetNotConnectedException()).ConfigureAwait(false);
                }

                return await FinishOpen(openOperation, true, null, connectionsSnapshot[0]).ConfigureAwait(false);
            }

            if (satisfyWithAnOpenConnection && !_canCreateForeground)
            {
                // We only care about a single connection, if its already there, yield it
                connectionsSnapshot = _connections.GetSnapshot();
                if (connectionsSnapshot.Length == 0)
                {
                    // When creating in foreground, it failed
                    return await FinishOpen(
                            openOperation,
                            false,
                            HostConnectionPool.GetNotConnectedException())
                        .ConfigureAwait(false);
                }

                return await FinishOpen(openOperation, false, null, connectionsSnapshot[0]).ConfigureAwait(false);
            }

            HostConnectionPool.Logger.Info("Creating a new connection to {0}", _host.Address);
            IConnection c;
            var addedDuringOpen = false;
            var newLength = 0;
            try
            {
                // Find out to which shard should we connect to
                var shardID = -1;
                var shardAwarePort = 0;
                var shardCount = 0;
                var shardingInfo = Volatile.Read(ref _shardingInfo);
                if (shardingInfo != null)
                {
                    shardAwarePort = _config.ProtocolOptions.SslOptions != null ? shardingInfo.ScyllaShardAwarePortSSL : shardingInfo.ScyllaShardAwarePort;
                    shardCount = shardingInfo.ScyllaNrShards;
                    shardID = GetLeastRepresentedShard(shardCount);
                    if (shardID != -1)
                    {
                        lastAttemptedShard = shardID;
                    }
                }
                // Subclasses can override DoCreateAndOpen, so only the concrete production pool moves
                // admission under the candidate handoff without changing the virtual completion contract.
                // The provider still decides whether a failed admission may try another endpoint.
                if (GetType() == typeof(HostConnectionPool))
                {
                    c = await DoCreateAndOpenCore(
                            isReconnection,
                            shardID,
                            shardAwarePort,
                            shardCount,
                            handoff =>
                                addedDuringOpen = TryTransferConnectionToPool(
                                    handoff,
                                    out newLength))
                        .ConfigureAwait(false);
                }
                else
                {
                    c = await DoCreateAndOpen(isReconnection, shardID, shardAwarePort, shardCount).ConfigureAwait(false);
                }
                if (c != null && c.ShardID != -1)
                {
                    lastAttemptedShard = c.ShardID;
                }
            }
            catch (Exception ex)
            {
                lock (_connectionHandoffLock)
                {
                    UpdateStatus(initializationCompleted: true);
                }

                return await FinishOpen(openOperation, true, ex).ConfigureAwait(false);
            }

            if (!TryAddConnectionToPool(c, !addedDuringOpen, out newLength))
            {
                lock (_connectionHandoffLock)
                {
                    UpdateStatus(initializationCompleted: true);
                }

                Exception failure = HostConnectionPool.GetNotConnectedException();
                try
                {
                    HostConnectionPool.Logger.Info(
                        "Connection to {0} opened successfully but could not be added to pool #{1}",
                        _host.Address,
                        GetHashCode());
                }
                catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                {
                    // Rejected admission must release the shared operation even if diagnostics fail.
                }
                catch (Exception diagnosticFailure)
                {
                    failure = diagnosticFailure;
                }

                c.Closing -= OnConnectionClosing;
                failure = DisposeRejectedConnection(
                    c, failure, "pool admission failed", "after pool admission failed");

                return await FinishOpen(openOperation, !IsClosing, failure).ConfigureAwait(false);
            }

            // Publish shard state before releasing _connectionOpenOperation. Connection creation is
            // serialized by that field, so an older connection cannot overwrite a newer route
            // transition after the next open has already updated the pool.
            var shardStatePublished = false;
            try
            {
                shardStatePublished = UpdateShardingInfo(c);
            }
            catch (Exception ex)
            {
                // Roll back admission without firing the normal reconnection callback, and always
                // release the shared open. The concrete metadata accessor is nonthrowing, but
                // alternate IConnection implementations can fail during publication.
                lock (_connectionHandoffLock)
                {
                    c.Closing -= OnConnectionClosing;
                    _connections.Remove(c);
                    Volatile.Write(ref _eligibleConnectionCount, null);
                    UpdateStatus();
                }

                ex = DisposeRejectedConnection(
                    c, ex, "shard-state publication failed", "after shard-state publication failed");

                return await FinishOpen(openOperation, true, ex).ConfigureAwait(false);
            }

            if (!shardStatePublished)
            {
                Exception failure = HostConnectionPool.GetNotConnectedException();
                try
                {
                    HostConnectionPool.Logger.Info(
                        "Connection to {0} was removed or closed while publishing shard state for pool #{1}",
                        _host.Address,
                        GetHashCode());
                }
                catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                {
                    // Failed diagnostics must not prevent cleanup or completion of a rejected open.
                }
                catch (Exception diagnosticFailure)
                {
                    failure = diagnosticFailure;
                }

                c.Closing -= OnConnectionClosing;
                failure = DisposeRejectedConnection(
                    c, failure, "post-publication validation failed", "after post-publication validation failed");

                return await FinishOpen(openOperation, !IsClosing, failure).ConfigureAwait(false);
            }

            var opened = await FinishOpen(openOperation, true, null, c).ConfigureAwait(false);
            try
            {
                HostConnectionPool.Logger.Info("Connection to {0} opened successfully, pool #{1} length: {2}",
                    _host.Address, GetHashCode(), newLength);
            }
            catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
            {
                // A diagnostic sink must not invalidate an already published connection.
            }

            return opened;
        }

        private Exception DisposeRejectedConnection(
            IConnection connection, Exception failure, string disposalContext, string diagnosticContext)
        {
            try
            {
                TryDisposeRejectedConnection(connection, disposalContext);
            }
            catch (Exception cleanupFailure) when (Utils.CanSuppressException(cleanupFailure, failure))
            {
                Utils.LogSecondaryException(cleanupFailure, failure, HostConnectionPool.Logger, diagnosticContext);
            }
            catch (Exception cleanupFailure)
            {
                // A fatal cleanup failure takes priority over an ordinary selected failure.
                return cleanupFailure;
            }

            return failure;
        }

        private void TryDisposeRejectedConnection(IConnection connection, string failureContext)
        {
            try
            {
                if (!connection.IsDisposed)
                {
                    connection.Dispose();
                }
            }
            catch (Exception disposeException) when (!Utils.IsFatalException(disposeException))
            {
                try
                {
                    HostConnectionPool.Logger.Warning(
                        "Could not dispose connection to {0} after {1}: {2}",
                        _host.Address,
                        failureContext,
                        disposeException);
                }
                catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                {
                    // Failed diagnostics must not prevent the rejected open from completing.
                }
            }
        }

        private int GetConnectionCountForTarget(ShardedList<IConnection> connections)
        {
            if (Volatile.Read(ref _shardingInfo) == null)
            {
                return connections.Length;
            }

            if (_poolingOptions.GetDisableShardAwareness())
            {
                return 0;
            }

            if (_config.ClientRoutesRuntime?.Options.ShardAwarenessEnabled != false)
            {
                return connections.Length;
            }

            // Membership changes publish a new snapshot, and an established connection keeps
            // its endpoint type. Cache only that count; evaluate mutable policy above each time.
            var cached = Volatile.Read(ref _eligibleConnectionCount);
            if (cached != null && ReferenceEquals(cached.Connections, connections))
            {
                return cached.Count;
            }

            // Older opted-out routed transports remain usable for ordinary borrowing, but
            // cannot fill the direct shard target after a route-to-direct transition.
            var count = connections.Count(connection => !(connection.EndPoint is ClientRouteConnectionEndPoint));
            lock (_connectionHandoffLock)
            {
                // A scan can finish after removal or draining. Do not retain its old connections.
                if (!IsClosing && ReferenceEquals(connections, _connections.GetSnapshot()))
                {
                    Volatile.Write(ref _eligibleConnectionCount, new EligibleConnectionCount(connections, count));
                }
            }

            return count;
        }

        private int GetLeastRepresentedShard(int shardCount)
        {
            var selectedShardId = -1;
            var selectedShardConnectionCount = int.MaxValue;
            var connectionsPerShard = GetConnectionsPerShardTarget(shardCount);
            var connectionsSnapshot = _connections.GetSnapshot();

            // Start after the previously attempted shard to preserve round-robin
            // behavior when multiple below-target shards have the same count.
            for (var i = 1; i <= shardCount; i++)
            {
                var shardId = (lastAttemptedShard + i) % shardCount;
                var connectionCount = connectionsSnapshot.GetItemsForShard(shardId)
                    .Count(connection => ShouldUseShardAwareness(connection.EndPoint));
                if (connectionCount >= connectionsPerShard || connectionCount >= selectedShardConnectionCount)
                {
                    continue;
                }

                selectedShardId = shardId;
                selectedShardConnectionCount = connectionCount;
                if (connectionCount == 0)
                {
                    break;
                }
            }

            return selectedShardId;
        }

        private Task<IConnection> FinishOpen(
            ConnectionOpenOperation openOperation,
            bool preventForeground,
            Exception ex,
            IConnection c = null)
        {
            // Instruction ordering: canCreateForeground flag must be set before resetting of the tcs
            if (preventForeground)
            {
                _canCreateForeground = false;
            }

            lock (_connectionOpenLock)
            {
                if (ReferenceEquals(_connectionOpenOperation, openOperation))
                {
                    _connectionOpenOperation = null;
                }
            }

            openOperation.Completion.TrySet(ex, c);
            return openOperation.Completion.Task;
        }

        private static SocketException GetNotConnectedException()
        {
            return new SocketException((int)SocketError.NotConnected);
        }

        /// <summary>
        /// Ensures that the pool has at least contains 1 connection to the host.
        /// </summary>
        /// <returns>An Array of connections with 1 or more elements or throws an exception.</returns>
        /// <exception cref="SocketException" />
        /// <exception cref="AuthenticationException" />
        /// <exception cref="UnsupportedProtocolVersionException" />
        public async Task<ShardedList<IConnection>> EnsureCreate()
        {
            var connections = GetExistingConnections();
            if (connections.Length > 0)
            {
                // Use snapshot to return as early as possible
                return connections;
            }

            if (!_canCreateForeground)
            {
                // Take a new snapshot
                connections = _connections.GetSnapshot();
                if (connections.Length > 0)
                {
                    return connections;
                }
                // It's not considered as connected
                throw HostConnectionPool.GetNotConnectedException();
            }
            IConnection c;
            try
            {
                // It should only await for the creation of the connection in few selected occasions:
                // It's the first time accessing or it has been recently set as UP
                // CreateOpenConnection() supports concurrent calls
                c = await CreateOpenConnection(true, false).ConfigureAwait(false);
            }
            catch (Exception)
            {
                OnConnectionClosing();
                throw;
            }
            StartCreatingConnection(null);
            return new ShardedList<IConnection>(new[] { c });
        }

        /// <summary>
        /// Gets existing connections snapshot.
        /// If it's empty then it validates whether the pool is shutting down or the is down (in which case an exception is thrown).
        /// </summary>
        /// <exception cref="SocketException">Not connected.</exception>
        private ShardedList<IConnection> GetExistingConnections()
        {
            var connections = _connections.GetSnapshot();
            if (connections.Count > 0)
            {
                return connections;
            }

            if (IsClosing || !_host.IsUp)
            {
                // Should have not been considered as UP
                throw HostConnectionPool.GetNotConnectedException();
            }

            return connections;
        }

        public void SetDistance(HostDistance distance)
        {
            lock (_connectionHandoffLock)
            {
                _distance = distance;
                _expectedConnectionLength = GetCoreConnectionTarget(Volatile.Read(ref _shardingInfo));
                _maxInflightThresholdToConsiderResizing = _poolingOptions.GetMaxSimultaneousRequestsPerConnectionTreshold(distance);
                _maxConnectionLength = _poolingOptions.GetMaxConnectionPerHost(distance);
            }
        }

        /// <inheritdoc />
        public void MarkAsDownAndScheduleReconnection()
        {
            // By setting the host as down, all pools should cancel any outstanding reconnection attempt
            if (_host.SetDown())
            {
                // Only attempt reconnection with 1 connection pool
                ScheduleReconnection();
            }
        }

        /// <inheritdoc />
        public Task<IConnection> GetConnectionFromHostAsync(
            IDictionary<IPEndPoint, Exception> triedHosts, Func<string> getKeyspaceFunc, RoutingKey routingKey, int shardID = -1)
        {
            return GetConnectionFromHostAsync(triedHosts, getKeyspaceFunc, true, routingKey, shardID);
        }

        /// <inheritdoc />
        public Task<IConnection> GetExistingConnectionFromHostAsync(
            IDictionary<IPEndPoint, Exception> triedHosts, Func<string> getKeyspaceFunc, RoutingKey routingKey, int shardID = -1)
        {
            return GetConnectionFromHostAsync(triedHosts, getKeyspaceFunc, false, routingKey, shardID);
        }

        private async Task<IConnection> GetConnectionFromHostAsync(
            IDictionary<IPEndPoint, Exception> triedHosts, Func<string> getKeyspaceFunc, bool createIfNeeded, RoutingKey routingKey, int shardID = -1)
        {
            IConnection c = null;
            try
            {
                if (createIfNeeded)
                {
                    c = await BorrowConnectionAsync(routingKey, shardID).ConfigureAwait(false);
                }
                else
                {
                    c = BorrowExistingConnection(routingKey, shardID);
                }
            }
            catch (ConnectionFailure failure)
                when (failure.PreferredError is UnsupportedProtocolVersionException)
            {
                // Preserve the supplemental candidate failures for NoHostAvailableException while
                // retaining the existing unsupported-protocol host handling.
                LogUnsupportedProtocolVersion((UnsupportedProtocolVersionException)failure.PreferredError);
                triedHosts[_host.Address] = failure;
                MarkAsDownAndScheduleReconnection();
            }
            catch (UnsupportedProtocolVersionException ex)
            {
                // The version of the protocol is not supported on this host
                // Most likely, we are using a higher protocol version than the host supports
                LogUnsupportedProtocolVersion(ex);
                triedHosts[_host.Address] = ex;
                MarkAsDownAndScheduleReconnection();
            }
            catch (BusyPoolException ex)
            {
                HostConnectionPool.Logger.Warning(
                    "All connections to host {0} are busy ({1} requests are in-flight on {2} connection(s))," +
                    " consider lowering the pressure or make more nodes available to the client", _host.Address,
                    ex.MaxRequestsPerConnection, ex.ConnectionLength);
                triedHosts[_host.Address] = ex;
            }
            catch (Exception ex) when (!Utils.IsFatalException(ex))
            {
                // Probably a SocketException/AuthenticationException, move along
                if (!_canCreateForeground && createIfNeeded)
                {
                    HostConnectionPool.Logger.Verbose("Could not open a connection to {0}: {1}. " +
                                                      "Further foreground connection creation is disabled for this pool.",
                                                      _host.Address, ex);
                }
                else
                {
                    HostConnectionPool.Logger.Warning("Exception while trying borrow a connection from a pool: {0}", ex);
                }
                triedHosts[_host.Address] = ex;
            }

            if (c == null)
            {
                return null;
            }

            try
            {
                await c.SetKeyspace(getKeyspaceFunc()).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                Remove(c);
                throw;
            }

            return c;
        }

        private void LogUnsupportedProtocolVersion(UnsupportedProtocolVersionException ex)
        {
            if (ex.ResponseProtocolVersion < ProtocolVersion.MinSupported)
            {
                // A fixed protocol version doesn't help: the host only supports versions the driver no longer implements
                HostConnectionPool.Logger.Error("Host {0} replied with protocol version {1}, but the driver requires " +
                             "protocol version {2} or above (Apache Cassandra 2.1+ or any ScyllaDB version). Setting the " +
                             "host as DOWN to avoid hitting this node as part of the query plan for a while",
                             _host.Address, (byte)ex.ResponseProtocolVersion, (byte)ProtocolVersion.MinSupported);
                return;
            }

            HostConnectionPool.Logger.Error("Host {0} does not support protocol version {1}. You should use a fixed protocol " +
                         "version during rolling upgrades of the cluster. Setting the host as DOWN to " +
                         "avoid hitting this node as part of the query plan for a while", _host.Address, ex.ProtocolVersion);
        }

        private bool UpdateShardingInfo(IConnection c)
        {
            var previousShardingInfo = Volatile.Read(ref _shardingInfo);
            var nextShardingInfo = previousShardingInfo;
            if (!ShouldUseShardAwareness(c.EndPoint))
            {
                nextShardingInfo = null;
            }
            else
            {
                var usesClientRoutes = c.EndPoint is ClientRouteConnectionEndPoint;
                var connectionShardingInfo = usesClientRoutes || previousShardingInfo == null
                    ? c.ShardingInfo()
                    : previousShardingInfo;
                if (connectionShardingInfo != null && connectionShardingInfo.ScyllaNrShards <= 0)
                {
                    // Invalid shard counts cannot guide routing. Keep the transport usable
                    // without shard metadata rather than discarding every reconnect attempt.
                    connectionShardingInfo = null;
                }

                if (usesClientRoutes)
                {
                    nextShardingInfo = connectionShardingInfo;
                }
                else if (previousShardingInfo == null && connectionShardingInfo != null)
                {
                    nextShardingInfo = connectionShardingInfo;
                }
            }

            // Reading a candidate's metadata can race with its Closing callback. Compute the
            // prospective state first, then validate membership and publish under the same lock
            // used by admission and removal. A rejected candidate must not change either field.
            lock (_connectionHandoffLock)
            {
                if (!TryAddConnectionToPool(c, false, out _))
                {
                    return false;
                }

                if (!ReferenceEquals(previousShardingInfo, nextShardingInfo))
                {
                    // Distance changes share this lock. Derive the target only after
                    // validation so a newer distance cannot be overwritten by a saved target.
                    Interlocked.Exchange(ref _shardingInfo, nextShardingInfo);
                    // Each open can parse a fresh metadata object for the same layout.
                    // Preserve adaptive growth when the shard count is unchanged.
                    if (previousShardingInfo?.ScyllaNrShards != nextShardingInfo?.ScyllaNrShards)
                    {
                        _expectedConnectionLength = GetCoreConnectionTarget(nextShardingInfo);
                    }
                }

                return true;
            }
        }

        private int GetCoreConnectionTarget(ShardingInfo shardingInfo)
        {
            var coreSize = _poolingOptions.GetCoreConnectionsPerHost(_distance);
            return shardingInfo == null
                ? coreSize
                : shardingInfo.ScyllaNrShards * HostConnectionPool.CeilingDivide(coreSize, shardingInfo.ScyllaNrShards);
        }

        private int GetConnectionsPerShardTarget(int shardCount)
        {
            return shardCount <= 0 ? 0 : HostConnectionPool.CeilingDivide(_expectedConnectionLength, shardCount);
        }

        private static int CeilingDivide(int value, int divisor)
        {
            return value / divisor + (value % divisor > 0 ? 1 : 0);
        }

        /// <summary>
        /// Creates the required connections to the hosts and awaits for all connections to be open.
        /// The task is completed when at least 1 of the connections is opened successfully.
        /// Until the task is completed, no other thread is expected to be using this instance.
        /// </summary>
        public async Task Warmup()
        {
            try
            {
                await CreateOpenConnection(false, false).ConfigureAwait(false);
            }
            catch
            {
                OnConnectionClosing();
                throw;
            }

            // A route-to-direct transition can retain opted-out routed transports. They do
            // not fill the new shard target, so allow warmup to acquire its direct connections.
            for (var i = 1; i < _expectedConnectionLength +
                (_connections.Count - GetConnectionCountForTarget(_connections.GetSnapshot())); i++)
            {
                try
                {
                    await CreateOpenConnection(false, false).ConfigureAwait(false);
                }
                catch (Exception ex) when (!Utils.IsFatalException(ex))
                {
                    if (!IsClosing)
                    {
                        try
                        {
                            var shardingInfo = Volatile.Read(ref _shardingInfo);
                            HostConnectionPool.Logger.Warning(
                                "Pool #{0} for host {1} failed to open a warmup connection: {2} of {3} open, " +
                                "attempted shard: {4}, shard count: {5}, error: {6}",
                                GetHashCode(), _host.Address, _connections.Count, _expectedConnectionLength,
                                shardingInfo == null ? "unknown" : lastAttemptedShard.ToString(),
                                shardingInfo == null ? "unknown" : shardingInfo.ScyllaNrShards.ToString(), ex);
                        }
                        catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                        {
                            // A diagnostic sink must not prevent recovery of the retained connections.
                        }
                    }

                    OnConnectionClosing();
                    break;
                }
            }
            if (!IsClosing && _connections.Count > 0)
            {
                try
                {
                    _host.BringUpIfDown();
                }
                catch (Exception notificationFailure) when (!Utils.IsFatalException(notificationFailure))
                {
                    try
                    {
                        HostConnectionPool.Logger.Warning("Host-up notification for {0} failed after successful pool warmup: {1}",
                            _host.Address, notificationFailure);
                    }
                    catch (Exception diagnosticFailure) when (!Utils.IsFatalException(diagnosticFailure))
                    {
                        // Ordinary notification diagnostics must not invalidate the open pool.
                    }
                }
            }
        }

        private sealed class ConnectionOpenOperation
        {
            private int _failureObserved;

            internal TaskCompletionSource<IConnection> Completion { get; } =
                new TaskCompletionSource<IConnection>();

            internal bool TryObserveConsumedFailure()
            {
                return Completion.Task.IsFaulted &&
                       Interlocked.CompareExchange(ref _failureObserved, 1, 0) == 0;
            }

            internal void MarkFailureObservedByCaller()
            {
                Interlocked.Exchange(ref _failureObserved, 1);
            }
        }

        internal static bool IsDefunct(IConnection connection, SocketOptions socketOptions, IPEndPoint address)
        {
            var timedOutOperations = connection.TimedOutOperations;
            if (timedOutOperations < socketOptions.DefunctReadTimeoutThreshold)
            {
                return false;
            }

            HostConnectionPool.Logger.Warning("Connection to {0} considered as unhealthy after {1} timed out operations",
                address, timedOutOperations);
            return true;
        }

        // The caller holds _connectionHandoffLock. Connection admission, rollback, removal and
        // lifecycle changes therefore share one observation boundary, with no independent state machine.
        private void UpdateStatus(bool initializationCompleted = false)
        {
            var lifecycle = _state switch
            {
                PoolState.Init => PoolLifecycle.Running,
                PoolState.Closing => PoolLifecycle.Draining,
                PoolState.Retired => PoolLifecycle.Retired,
                _ => PoolLifecycle.Disposed
            };
            var count = _connections.Count;
            var previous = _status;
            var connectivity = count > 0
                ? NodeConnectivity.Connected
                : previous.Connectivity == NodeConnectivity.Initializing && !initializationCompleted &&
                  lifecycle == PoolLifecycle.Running
                    ? NodeConnectivity.Initializing
                    : NodeConnectivity.Disconnected;
            if (previous.Connectivity == connectivity && previous.Lifecycle == lifecycle &&
                previous.AvailableConnections == count)
            {
                return;
            }

            var status = new NodeStatus(connectivity, lifecycle, count, previous.Revision + 1);
            Volatile.Write(ref _status, status);
            var subscribers = StatusChanged;
            if (subscribers == null)
            {
                return;
            }

            _statusNotifications.Enqueue((status, subscribers));
            StartPublishingStatusChanges();
        }

        // The caller holds _connectionHandoffLock.
        private void StartPublishingStatusChanges()
        {
            if (_publishingStatus || _statusNotifications.Count == 0)
            {
                return;
            }

            _publishingStatus = true;

            // Asynchronous delivery also covers reentrant Closing callbacks during handoff.
            // The dispatcher takes the ownership lock before releasing each queued observation.
            Task.Run(PublishStatusChanges).Forget();
        }

        private void PublishStatusChanges()
        {
            try
            {
                while (true)
                {
                    (NodeStatus Status, Action<NodeStatus> Subscribers) notification;
                    lock (_connectionHandoffLock)
                    {
                        if (_statusNotifications.Count == 0)
                        {
                            return;
                        }

                        notification = _statusNotifications.Dequeue();
                    }

                    foreach (Action<NodeStatus> subscriber in notification.Subscribers.GetInvocationList())
                    {
                        try
                        {
                            subscriber(notification.Status);
                        }
                        catch (Exception ex) when (!Utils.IsFatalException(ex))
                        {
                            try
                            {
                                Logger.Warning("Pool status subscriber failed: {0}", ex);
                            }
                            catch (Exception loggingException) when (!Utils.IsFatalException(loggingException))
                            {
                                // Diagnostic sink failures must not prevent later subscribers or revisions.
                            }
                        }
                    }
                }
            }
            finally
            {
                lock (_connectionHandoffLock)
                {
                    _publishingStatus = false;
                    StartPublishingStatusChanges();
                }
            }
        }
    }
}
