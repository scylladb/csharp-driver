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

namespace Cassandra
{
    /// <summary>
    /// The options of a <see cref="DefaultLoadBalancingPolicy"/>.
    /// </summary>
    public sealed class DefaultLoadBalancingPolicyOptions
    {
        /// <summary>
        /// The local datacenter, as known by the cluster. The query plans contain the nodes of the local datacenter,
        /// and the nodes whose datacenter is unknown, which are treated as local. They only contain the nodes of the
        /// other datacenters with <see cref="DatacenterFailover"/>. When null or empty, the default, every node is
        /// local.
        /// </summary>
        public string LocalDatacenter { get; init; }

        /// <summary>
        /// The local rack, within <see cref="LocalDatacenter"/>, which it requires. The query plans contain the nodes
        /// of the local rack before the other nodes of the local datacenter, the replicas of the request first, except
        /// for a request routed as a lightweight transaction: its plan tries the local replicas in the order of the
        /// replica set, so that clients in different racks send it to the same replica first, which limits Paxos
        /// contention. When null or empty, the default, no rack is preferred.
        /// </summary>
        public string LocalRack { get; init; }

        /// <summary>
        /// Whether the query plans start with the replicas of the request, when its routing key is known. True by
        /// default.
        /// </summary>
        public bool TokenAware { get; init; } = true;

        /// <summary>
        /// Whether the query plans contain the nodes of the other datacenters, when there is a
        /// <see cref="LocalDatacenter"/>: their replicas after the local replicas, and their other nodes after the
        /// local ones. This applies to every consistency level: a local consistency level, such as
        /// <see cref="ConsistencyLevel.LocalQuorum"/>, then applies to the datacenter of the node that coordinates the
        /// request, which can be another one. False by default.
        /// </summary>
        public bool DatacenterFailover { get; init; }

        /// <summary>
        /// Whether the replicas of a request are tried from a random one, so that requests are spread across
        /// them. When false, they are tried in the order of the cluster's replica set within each location group:
        /// the replicas of the local rack, then the other local replicas, then, with <see cref="DatacenterFailover"/>,
        /// the remote ones. The first replica of a group then gets most of its requests. A request routed as a
        /// lightweight transaction always tries them in that order. True by default.
        /// </summary>
        public bool ShuffleReplicas { get; init; } = true;
    }
}
