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
    /// The local datacenter of a load balancing policy, and its local rack, if any.
    /// </summary>
    internal sealed record PolicyLocation(string Datacenter, string Rack)
    {
        /// <summary>
        /// Returns the local datacenter, and rack, of <paramref name="policy"/> when it's a
        /// <see cref="DefaultLoadBalancingPolicy"/> with a local datacenter, or else null.
        /// </summary>
        internal static PolicyLocation Of(ILoadBalancingPolicy policy)
        {
            if (policy is DefaultLoadBalancingPolicy defaultPolicy && defaultPolicy.Options.LocalDatacenter != null)
            {
                var options = defaultPolicy.Options;
                return new PolicyLocation(options.LocalDatacenter, options.LocalRack);
            }

            return null;
        }
    }
}
