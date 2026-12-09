using System;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Fixed, scenario-owned cleanup budget. Cancellation is the only termination
    /// path; this timeout only bounds the best-effort wait for transport callbacks
    /// after the scenario has decided to stop.
    /// </summary>
    internal static class ScenarioCleanup
    {
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static long Deadline(TimeProvider clock)
        {
            return clock.AddDuration(clock.GetTimestamp(), Timeout);
        }
    }
}
