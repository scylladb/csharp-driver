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

namespace Cassandra
{
    /// <summary>
    /// Decides the distance of each node, which decides whether the driver connects to it and the size of its pool.
    /// <para>
    /// Every node is <see cref="HostDistance.Local"/>, unless the evaluator set with
    /// <see cref="Builder.WithHostDistanceEvaluator"/> returns another distance for it. The load balancing policies
    /// don't change the distances: they route requests, and the distances decide the connections.
    /// </para>
    /// </summary>
    internal sealed class HostDistances
    {
        private static readonly Logger Logger = new Logger(typeof(HostDistances));

        private readonly Func<Host, HostDistance?> _evaluator;
        private int _evaluatorFailed;

        /// <param name="evaluator">
        /// The evaluator set with <see cref="Builder.WithHostDistanceEvaluator"/>, if any.
        /// </param>
        public HostDistances(Func<Host, HostDistance?> evaluator)
        {
            _evaluator = evaluator;
        }

        /// <summary>
        /// The distance of <paramref name="host"/>.
        /// </summary>
        public HostDistance Get(Host host)
        {
            if (_evaluator != null)
            {
                try
                {
                    var distance = _evaluator(host);
                    if (distance != null)
                    {
                        return distance.Value;
                    }
                }
                catch (Exception ex) when (!Utils.IsFatalException(ex))
                {
                    // Logged once, as a warning: the driver recovers, and gets the distance of each node a request tries
                    if (Interlocked.Exchange(ref _evaluatorFailed, 1) == 0)
                    {
                        HostDistances.Logger.Warning(
                            "The host distance evaluator threw an exception for {0}, so the driver uses the local " +
                            "distance when it throws. Further exceptions aren't logged. {1}",
                            host.Address,
                            ex);
                    }
                }
            }

            return HostDistance.Local;
        }
    }
}
