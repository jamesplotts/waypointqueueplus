using System;
using System.Collections.Generic;
using Model;
using Track;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Switch-fight protection for Auto Engineer trains.
    ///
    /// When two AE trains need opposite positions on the same switch while both are
    /// within throwing range, vanilla Auto Engineer lets them fight: each planner
    /// re-throws the switch every tick, and whichever train is on the points gets
    /// diverted down the other train's branch ("Not on current route, rebuilding").
    ///
    /// This registry gives the first train that wants a switch (the claimant)
    /// priority: other trains are held — the AE planner waits exactly as it does for
    /// an occupied switch — until the claimant clears the area, the claim expires, or
    /// the claimant is gone. Manual switch throws are unaffected: only the AE
    /// planner's throws pass through here.
    /// </summary>
    internal static class SwitchClaimRegistry
    {
        // Vanilla AE throws switches within 150 m (Vector3 distance); release just beyond that.
        private const float ReleaseRadiusMeters = 170f;

        // Backstop for the pathological case: a claimant stopped dead on the points
        // (e.g. held at a red signal) would otherwise hold the switch forever.
        private static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(90);

        // Throttle for "held" log lines (the AE re-checks about twice a second).
        private static readonly TimeSpan BlockLogInterval = TimeSpan.FromSeconds(10);

        private sealed class Claim
        {
            // Direct reference is fine: Car is a MonoBehaviour, so a destroyed
            // locomotive compares == null (Unity overload) and the "gone" path fires.
            public readonly BaseLocomotive Loco;
            public readonly string LocoName;
            public readonly DateTime ClaimedAtUtc;

            public Claim(BaseLocomotive loco, string locoName)
            {
                Loco = loco;
                LocoName = locoName;
                ClaimedAtUtc = DateTime.UtcNow;
            }
        }

        private static readonly Dictionary<string, Claim> Claims = new Dictionary<string, Claim>();
        private static readonly Dictionary<string, DateTime> LastBlockLogUtc = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> LastReleaseLogUtc = new Dictionary<string, DateTime>();

        /// <summary>Drop all claims (new map loaded, mod unloading).</summary>
        public static void Clear()
        {
            Claims.Clear();
            LastBlockLogUtc.Clear();
            LastReleaseLogUtc.Clear();
        }

        /// <summary>
        /// True if <paramref name="loco"/> may throw <paramref name="switchId"/> now.
        /// False means another AE train claimed the switch and has not cleared it yet;
        /// the caller's planner then waits for the switch like it does for an occupied one.
        /// </summary>
        public static bool AllowSwitchThrow(string switchId, BaseLocomotive loco, Vector3 switchPosition)
        {
            if (loco == null || string.IsNullOrEmpty(switchId))
            {
                return true;
            }

            Claims.TryGetValue(switchId, out Claim claim);

            if (claim == null || ReferenceEquals(claim.Loco, loco))
            {
                // Unclaimed, or this train already holds it: (re)claim and proceed.
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            BaseLocomotive holder = claim.Loco;

            if (holder == null)
            {
                // Claimant despawned or destroyed: take over.
                Log($"Switch claim on {switchId} released: '{claim.LocoName}' is gone.");
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            if (DateTime.UtcNow - claim.ClaimedAtUtc > ClaimTtl)
            {
                // Backstop: claimant has sat on the switch far longer than any approach.
                Log($"Switch claim on {switchId} expired ({ClaimTtl.TotalSeconds:0} s): '{claim.LocoName}' has not cleared it.");
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            float holderDistance = DistanceToSwitch(holder, switchPosition);
            if (holderDistance > ReleaseRadiusMeters)
            {
                // Claimant passed the switch and left the area: the claim no longer
                // protects anything, so drop it instead of handing it to the requester.
                // Re-claiming here let two distant requesters ping-pong the claim (and
                // the release log) every tick; whoever actually needs the switch next
                // claims it fresh below.
                Claims.Remove(switchId);
                LogReleasedThrottled(switchId, claim.LocoName, holderDistance);
                return true;
            }

            LogBlockedThrottled(switchId, claim.LocoName, loco.DisplayName, holderDistance);
            return false;
        }

        private static float DistanceToSwitch(BaseLocomotive loco, Vector3 switchPosition)
        {
            try
            {
                Graph graph = Graph.Shared;
                if (graph == null)
                {
                    // Map not loaded: keep the claim rather than risk a wrong throw.
                    return 0f;
                }
                float front = Vector3.Distance(graph.GetPosition(loco.LocationF), switchPosition);
                float rear = Vector3.Distance(graph.GetPosition(loco.LocationR), switchPosition);
                return Mathf.Min(front, rear);
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private static void LogBlockedThrottled(string switchId, string holderName, string requesterName, float holderDistance)
        {
            DateTime now = DateTime.UtcNow;
            if (LastBlockLogUtc.TryGetValue(switchId, out DateTime last) && now - last < BlockLogInterval)
            {
                return;
            }
            LastBlockLogUtc[switchId] = now;
            Log($"Holding '{requesterName}' at switch {switchId}: '{holderName}' still needs it ({holderDistance:0} m away).");
        }

        private static void LogReleasedThrottled(string switchId, string holderName, float holderDistance)
        {
            DateTime now = DateTime.UtcNow;
            if (LastReleaseLogUtc.TryGetValue(switchId, out DateTime last) && now - last < BlockLogInterval)
            {
                return;
            }
            LastReleaseLogUtc[switchId] = now;
            Log($"Switch claim on {switchId} released: '{holderName}' cleared it ({holderDistance:0} m away).");
        }

        private static void Log(string message)
        {
            try
            {
                ModLocator.Loader?.Log(message);
            }
            catch (Exception)
            {
                // Logging must never break the game.
            }
        }
    }
}