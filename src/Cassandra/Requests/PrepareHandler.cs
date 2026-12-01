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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Cassandra.Connections;
using Cassandra.Observers.Abstractions;
using Cassandra.Responses;
using Cassandra.Serialization;
using Cassandra.SessionManagement;

namespace Cassandra.Requests
{
    internal class PrepareHandler : IPrepareHandler
    {
        internal static readonly Logger Logger = new Logger(typeof(PrepareHandler));

        private readonly ISerializerManager _serializerManager;
        private readonly IInternalCluster _cluster;
        private readonly IReprepareHandler _reprepareHandler;
        private readonly Func<PreparedStatement, PreparedStatement> _acceptPreparedStatement;

        public PrepareHandler(
            ISerializerManager serializerManager,
            IInternalCluster cluster,
            IReprepareHandler reprepareHandler,
            Func<PreparedStatement, PreparedStatement> acceptPreparedStatement = null)
        {
            _serializerManager = serializerManager;
            _cluster = cluster;
            _reprepareHandler = reprepareHandler;
            _acceptPreparedStatement = acceptPreparedStatement;
        }

        public async Task<PreparedStatement> Prepare(
            InternalPrepareRequest request,
            IInternalSession session,
            IEnumerator<RoutingTarget> queryPlan,
            string sessionKeyspace,
            string effectiveKeyspace)
        {
            var infoAndObs = await CreateRequestObserverAsync(session, request, sessionKeyspace).ConfigureAwait(false);
            var observer = infoAndObs.Item2;
            var requestTrackingInfo = infoAndObs.Item1;
            var connectionFailures = new ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>>();
            try
            {
                var prepareResult = await SendRequestToOneNode(
                    session,
                    queryPlan,
                    request,
                    observer,
                    requestTrackingInfo,
                    sessionKeyspace,
                    effectiveKeyspace,
                    connectionFailures).ConfigureAwait(false);

                if (session.Cluster.Configuration.QueryOptions.IsPrepareOnAllHosts())
                {
                    await _reprepareHandler.ReprepareOnAllNodesWithExistingConnections(session, request, prepareResult, observer, requestTrackingInfo).ConfigureAwait(false);
                }

                var preparedStatement = _acceptPreparedStatement == null
                    ? prepareResult.PreparedStatement
                    : _acceptPreparedStatement(prepareResult.PreparedStatement);
                ConsumedConnectionFailures.Report(connectionFailures, null);
                await observer.OnRequestSuccessAsync(requestTrackingInfo).ConfigureAwait(false);
                return preparedStatement;
            }
            catch (Exception ex)
            {
                ExceptionDispatchInfo diagnosticFailure = null;
                try
                {
                    ConsumedConnectionFailures.Report(connectionFailures, ex);
                }
                catch (Exception failure) when (Utils.IsFatalException(failure))
                {
                    diagnosticFailure = ExceptionDispatchInfo.Capture(failure);
                }

                var selectedFailure = diagnosticFailure?.SourceException ?? ex;
                try
                {
                    await observer.OnRequestFailureAsync(selectedFailure, requestTrackingInfo).ConfigureAwait(false);
                }
                catch (Exception observerFailure) when (Utils.IsFatalException(selectedFailure))
                {
                    Utils.LogSecondaryException(observerFailure, selectedFailure, Logger, "while completing prepare");
                }

                diagnosticFailure?.Throw();
                throw;
            }
        }

        internal static void ValidatePreparedStatementKeyspace(
            PreparedStatement preparedStatement, string expectedKeyspace)
        {
            if (string.Equals(preparedStatement.Keyspace, expectedKeyspace, StringComparison.Ordinal))
            {
                return;
            }

            throw new PreparedStatementKeyspaceMismatchException(
                "The connection keyspace does not match the keyspace this prepare was issued for. " +
                $"Expected '{expectedKeyspace}', " +
                $"but the statement was prepared with '{preparedStatement.Keyspace}'. Retry the prepare operation.");
        }

        public static async Task<Tuple<SessionRequestInfo, IRequestObserver>> CreateRequestObserverAsync(
            IInternalSession session, InternalPrepareRequest request, string sessionKeyspace)
        {
            var requestTrackingInfo = new SessionRequestInfo(request, sessionKeyspace);
            var observer = session.ObserverFactory.CreateRequestObserver();
            await observer.OnRequestStartAsync(requestTrackingInfo).ConfigureAwait(false);
            return new Tuple<SessionRequestInfo, IRequestObserver>(requestTrackingInfo, observer);
        }

        private async Task<PrepareResult> SendRequestToOneNode(
            IInternalSession session,
            IEnumerator<RoutingTarget> queryPlan,
            InternalPrepareRequest request,
            IRequestObserver observer,
            SessionRequestInfo info,
            string connectionKeyspace,
            string effectiveKeyspace,
            ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> connectionFailures)
        {
            var triedHosts = new Dictionary<IPEndPoint, Exception>();
            var failedHosts = new Dictionary<Host, Exception>();

            while (true)
            {
                // It may throw a NoHostAvailableException which we should yield to the caller
                var hostConnectionTuple = await GetNextConnection(
                    session, queryPlan, triedHosts, failedHosts, connectionKeyspace, connectionFailures).ConfigureAwait(false);
                var connection = hostConnectionTuple.Item2;
                var host = hostConnectionTuple.Item1;
                var nodeRequestInfo = new NodeRequestInfo(host, info.PrepareRequest ?? new PrepareRequest(request.Query, request.Keyspace));
                var responseReceived = false;
                try
                {
                    await observer.OnNodeStartAsync(info, nodeRequestInfo).ConfigureAwait(false);
                    var result = await connection.SendWithKeyspace(request, connectionKeyspace).ConfigureAwait(false);
                    responseReceived = true;
                    var preparedStatement = await GetPreparedStatement(
                        result,
                        request,
                        request.Keyspace ?? connection.Keyspace,
                        session.Cluster,
                        connection.LwtInfo()).ConfigureAwait(false);
                    PrepareHandler.ValidatePreparedStatementKeyspace(
                        preparedStatement, effectiveKeyspace);
                    var prepareResult = new PrepareResult
                    {
                        PreparedStatement = preparedStatement,
                        FailedHosts = failedHosts,
                        Host = host
                    };
                    await observer.OnNodeSuccessAsync(info, nodeRequestInfo).ConfigureAwait(false);
                    return prepareResult;
                }
                catch (Exception ex)
                {
                    await observer.OnNodeRequestErrorAsync(
                        responseReceived ? RequestError.CreateClientError(ex, false) : RequestError.CreateServerError(ex),
                        info,
                        nodeRequestInfo).ConfigureAwait(false);

                    if (PrepareHandler.CanBeRetried(ex))
                    {
                        triedHosts[host.Address] = ex;
                        failedHosts[host] = ex;
                    }
                    else
                    {
                        throw;
                    }
                }
            }
        }

        /// <summary>
        /// Determines if the request can be retried on the next node, based on the exception information.
        /// </summary>
        private static bool CanBeRetried(Exception ex)
        {
            return ex is SocketException || ex is OperationTimedOutException || ex is IsBootstrappingException ||
                   ex is OverloadedException || ex is QueryExecutionException ||
                   ex is PreparedStatementKeyspaceMismatchException;
        }

        private async Task<Tuple<Host, IConnection>> GetNextConnection(
            IInternalSession session,
            IEnumerator<RoutingTarget> queryPlan,
            Dictionary<IPEndPoint, Exception> triedHosts,
            IDictionary<Host, Exception> failedHosts,
            string connectionKeyspace,
            ConcurrentQueue<KeyValuePair<IPEndPoint, Exception>> connectionFailures)
        {
            Host host;
            while ((host = GetNextHost(queryPlan, out HostDistance distance)) != null)
            {
                var attemptErrors = new Dictionary<IPEndPoint, Exception>();
                var connection = await RequestHandler.GetConnectionFromHostWithKeyspaceAsync(
                    host, distance, session, attemptErrors, connectionKeyspace).ConfigureAwait(false);
                foreach (var error in attemptErrors)
                {
                    triedHosts[error.Key] = error.Value;
                }
                if (connection != null)
                {
                    return Tuple.Create(host, connection);
                }
                failedHosts[host] = attemptErrors.Values.FirstOrDefault();
                if (triedHosts.TryGetValue(host.Address, out var failure) && failure != null)
                {
                    connectionFailures.Enqueue(new KeyValuePair<IPEndPoint, Exception>(host.Address, failure));
                }
            }
            throw new NoHostAvailableException(triedHosts);
        }

        private Host GetNextHost(IEnumerator<RoutingTarget> queryPlan, out HostDistance distance)
        {
            distance = HostDistance.Ignored;
            while (queryPlan.MoveNext())
            {
                var host = queryPlan.Current.Host;
                if (!host.IsUp)
                {
                    continue;
                }
                distance = _cluster.RetrieveAndSetDistance(host);
                if (distance == HostDistance.Ignored)
                {
                    continue;
                }
                return host;
            }
            return null;
        }

        private async Task<PreparedStatement> GetPreparedStatement(
            Response response, InternalPrepareRequest request, string keyspace, ICluster cluster, LwtInfo lwtInfo)
        {
            if (response == null)
            {
                throw new DriverInternalError("Response can not be null");
            }
            var resultResponse = response as ResultResponse;
            if (resultResponse == null)
            {
                throw new DriverInternalError("Excepted ResultResponse, obtained " + response.GetType().FullName);
            }
            var output = resultResponse.Output;
            if (!(output is OutputPrepared))
            {
                throw new DriverInternalError("Expected prepared response, obtained " + output.GetType().FullName);
            }
            var prepared = (OutputPrepared)output;
            var ps = new PreparedStatement(
                // The variables metadata is kept whole: its flags carry the LWT mark read below. Only the
                // result metadata outlives this response as the statement's cache, so only it is copied.
                prepared.VariablesRowsMetadata,
                prepared.QueryId,
                new ResultMetadata(
                    prepared.ResultMetadataId,
                    RowSetMetadata.CopyForCachedResultMetadata(prepared.ResultRowsMetadata)),
                request.Query,
                keyspace,
                _serializerManager,
                lwtInfo != null && lwtInfo.IsLwt(prepared.VariablesRowsMetadata.Flags))
            {
                IncomingPayload = resultResponse.CustomPayload
            };
            await FillRoutingInfo(ps, cluster).ConfigureAwait(false);
            return ps;
        }

        private static async Task FillRoutingInfo(PreparedStatement ps, ICluster cluster)
        {
            var column = ps.Variables.Columns.FirstOrDefault();
            if (column?.Keyspace == null)
            {
                // The prepared statement does not contain parameters
                return;
            }
            if (ps.Variables.PartitionKeys != null)
            {
                // The routing indexes where parsed in the prepared response
                if (ps.Variables.PartitionKeys.Length == 0)
                {
                    // zero-length partition keys means that none of the parameters are partition keys
                    // the partition key is hard-coded.
                    return;
                }
                ps.RoutingIndexes = ps.Variables.PartitionKeys;
                return;
            }
            try
            {
                const string msgRoutingNotSet = "Routing information could not be set for query \"{0}\"";
                var table = await cluster.Metadata.GetTableAsync(column.Keyspace, column.Table).ConfigureAwait(false);
                if (table == null)
                {
                    Logger.Info(msgRoutingNotSet, ps.Cql);
                    return;
                }
                var routingSet = ps.SetPartitionKeys(table.PartitionKeys);
                if (!routingSet)
                {
                    Logger.Info(msgRoutingNotSet, ps.Cql);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("There was an error while trying to retrieve table metadata for {0}.{1}. {2}",
                    column.Keyspace, column.Table, ex.InnerException);
            }
        }

        private sealed class PreparedStatementKeyspaceMismatchException : InvalidOperationException
        {
            public PreparedStatementKeyspaceMismatchException(string message)
                : base(message)
            {
            }
        }
    }
}
