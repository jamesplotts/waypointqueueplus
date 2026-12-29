using Game.Messages;
using Game.State;
using Helpers;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Signals;
using UI.Common;
using UnityEngine;
using WaypointQueue.State;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Automatically passes red ABS interlocking signals at restricted speed when a WQP-driven train
    /// has been stopped at one and the interlocking, blocks ahead, and surrounding tracks are clear
    /// of other active trains. Does nothing in CTC mode.
    /// Adapted from QbanRambo's Train Orders Signals.cs (MIT License).
    /// </summary>
    internal class SmartSignalService
    {
        private const float StuckSeconds = 10f;
        private const float RetrySeconds = 15f;
        private const float CheckSeconds = 2f;
        private const float MovingReach = 1000f;
        private const float StandingReach = 400f;
        private const float HoldReach = 45f;
        private const float HeldSeconds = 2f;
        private const float MovingSpeed = 0.5f;
        private const int MaxSegments = 800;

        private readonly Dictionary<string, float> _lastPassByLocoId = [];
        private readonly Dictionary<string, float> _nextCheckByLocoId = [];
        private readonly Dictionary<string, string> _waitingReasonByKey = [];
        private Dictionary<string, CTCSignal> _signalsById;

        public void ClearAll()
        {
            _lastPassByLocoId.Clear();
            _nextCheckByLocoId.Clear();
            _waitingReasonByKey.Clear();
            _signalsById = null;
        }

        public void TryPassIfClear(LocoWaypointState state)
        {
            BaseLocomotive locomotive = state?.Locomotive;
            if (locomotive == null)
                return;

            CTCPanelController panel = CTCPanelController.Shared;
            if (panel == null || panel.SystemMode != SystemMode.ABS || !locomotive.IsStopped(StuckSeconds))
                return;

            AutoEngineerPersistence persistence = new(locomotive.KeyValueObject);
            if (!persistence.Orders.Waypoint.HasValue)
                return;

            CTCSignal signal = GetWaitingSignal(persistence);
            if (signal == null)
                return;

            float now = Time.unscaledTime;
            if (_lastPassByLocoId.TryGetValue(locomotive.id, out float passedAt) && now - passedAt < RetrySeconds)
                return;
            if (_nextCheckByLocoId.TryGetValue(locomotive.id, out float nextCheck) && now < nextCheck)
                return;
            _nextCheckByLocoId[locomotive.id] = now + CheckSeconds;

            string key = $"{locomotive.id}|{signal.id}";
            string blocker = FindBlocker(locomotive, state, signal, out bool otherTrain);
            if (blocker != null)
            {
                if (_waitingReasonByKey.TryGetValue(key, out string last) && last == blocker)
                    return;
                _waitingReasonByKey[key] = blocker;
                ModLocator.Loader.Log($"WQP Smart Signals: {locomotive.Ident} waiting at red signal {signal.DisplayName}: {blocker}");
                if (otherTrain)
                {
                    Toast.Present($"{locomotive.DisplayName} waits at red signal ({signal.DisplayName}): {blocker}", ToastPosition.Bottom);
                }
                return;
            }

            _waitingReasonByKey.Remove(key);
            _lastPassByLocoId[locomotive.id] = now;
            StateManager.ApplyLocal(new AutoEngineerContextualOrder(locomotive.id, ContextualOrder.OrderValue.PassSignal, signal.id));
            ModLocator.Loader.Log($"WQP Smart Signals: {locomotive.Ident} passing red ABS signal {signal.DisplayName} (way clear)");
            Toast.Present($"{locomotive.DisplayName} passing red signal at {signal.DisplayName} (way clear)", ToastPosition.Bottom);
        }

        private CTCSignal GetWaitingSignal(AutoEngineerPersistence persistence)
        {
            ContextualOrder order = persistence.ContextualOrders.FirstOrDefault(c => c.Order == ContextualOrder.OrderValue.PassSignal);
            if (order.Order != ContextualOrder.OrderValue.PassSignal || string.IsNullOrEmpty(order.Context))
                return null;
            return FindSignal(order.Context);
        }

        private CTCSignal FindSignal(string id)
        {
            if (_signalsById != null && _signalsById.TryGetValue(id, out CTCSignal signal) && signal != null)
                return signal;

            _signalsById = UnityEngine.Object.FindObjectsByType<CTCSignal>(FindObjectsSortMode.None)
                .Where(s => !string.IsNullOrEmpty(s.id))
                .GroupBy(s => s.id)
                .ToDictionary(g => g.Key, g => g.First());

            return _signalsById.TryGetValue(id, out signal) ? signal : null;
        }

        private string FindBlocker(BaseLocomotive locomotive, LocoWaypointState state, CTCSignal signal, out bool otherTrain)
        {
            otherTrain = false;
            CTCInterlocking interlocking = signal.Interlocking;
            if (interlocking == null)
                return "not an interlocking signal";

            try
            {
                HashSet<Car> train = BuildTrainAndCouplingTarget(locomotive, state);
                if (!AreBlocksClear(signal, train))
                    return "another train is in the blocks ahead";

                Graph graph = Graph.Shared;
                TrainController controller = TrainController.Shared;
                if (graph == null || controller == null)
                    return "track not loaded";

                Dictionary<TrackSegment, float> area = BuildInterlockingArea(graph, interlocking, train);
                HashSet<Car> farSide = [.. interlocking.outlets
                    .Where(outlet => outlet.direction == signal.direction)
                    .SelectMany(outlet => outlet.Blocks)
                    .Where(block => block != null)
                    .SelectMany(block => block.CarsInBlock())];

                HashSet<Car> seen = [.. train];
                foreach (BaseLocomotive engine in controller.Cars.OfType<BaseLocomotive>().ToList())
                {
                    if (engine == null || engine.set == null || seen.Contains(engine))
                        continue;

                    List<Car> cars = [.. engine.EnumerateCoupled()];
                    seen.UnionWith(cars);
                    List<BaseLocomotive> engines = [.. cars.OfType<BaseLocomotive>()];
                    bool moving = cars.Any(car => Mathf.Abs(car.velocity) > MovingSpeed);
                    if (!moving && !engines.Any(IsLocoActive))
                        continue;

                    float reach = moving ? MovingReach : StandingReach;
                    if (!cars.Any(car => farSide.Contains(car) || IsNear(area, car, reach)))
                        continue;

                    if (!moving && IsHeldAtInterlocking(engines, cars, interlocking, out BaseLocomotive held, out CTCSignal heldSignal))
                    {
                        if (!OtherGoesFirst(held, heldSignal, cars, locomotive))
                            continue;
                        otherTrain = true;
                        return $"{held.DisplayName} goes first";
                    }

                    otherTrain = true;
                    return $"{engine.DisplayName} is {(moving ? "moving" : "working")} near the interlocking";
                }

                return null;
            }
            catch (Exception e)
            {
                return $"could not verify interlocking ({e.Message})";
            }
        }

        private static HashSet<Car> BuildTrainAndCouplingTarget(BaseLocomotive locomotive, LocoWaypointState state)
        {
            HashSet<Car> train = [.. locomotive.EnumerateCoupled()];
            ManagedWaypoint wp = state?.UnresolvedWaypoint ?? state?.Waypoints?.FirstOrDefault();
            string targetId = wp?.CoupleToCarId;
            if (string.IsNullOrEmpty(targetId))
                targetId = wp?.CouplingSearchResultCarId;

            TrainController controller = TrainController.Shared;
            if (string.IsNullOrEmpty(targetId) || controller == null
                || !controller.TryGetCarForId(targetId, out Car targetCar)
                || targetCar == null || targetCar.IsInBardo || targetCar.set == null || train.Contains(targetCar))
            {
                return train;
            }

            List<Car> group = [.. targetCar.EnumerateCoupled()];
            if (group.Any(c => c is BaseLocomotive || Mathf.Abs(c.velocity) > MovingSpeed))
                return train;

            train.UnionWith(group);
            return train;
        }

        private static bool AreBlocksClear(CTCSignal signal, HashSet<Car> train)
        {
            CTCInterlocking interlocking = signal.Interlocking;
            if (interlocking == null)
                return false;

            HashSet<CTCBlock> blocks = [.. interlocking.Blocks];
            bool lined = false;
            for (int i = 0; i < interlocking.routes.Count; i++)
            {
                var (outlet, _, isLined) = interlocking.BlockAndNexSignal(i, signal.direction);
                if (!isLined)
                    continue;
                lined = true;
                blocks.UnionWith(outlet);
            }

            return lined && blocks.Where(b => b != null).All(b => b.CarsInBlock().All(train.Contains));
        }

        private static Dictionary<TrackSegment, float> BuildInterlockingArea(Graph graph, CTCInterlocking interlocking, HashSet<Car> train)
        {
            HashSet<TrackSegment> own = [];
            foreach (Car car in train)
            {
                if (car.LocationA.segment != null) own.Add(car.LocationA.segment);
                if (car.LocationB.segment != null) own.Add(car.LocationB.segment);
            }

            Dictionary<TrackSegment, float> area = [];
            Queue<(TrackSegment Segment, TrackNode From, float Distance)> queue = new();
            foreach (TrackNode node in interlocking.SwitchNodes.Where(n => n != null))
            {
                foreach (TrackSegment seg in graph.SegmentsConnectedTo(node))
                    queue.Enqueue((seg, node, 0f));
            }

            while (queue.Count > 0 && area.Count < MaxSegments)
            {
                var (segment, from, distance) = queue.Dequeue();
                if (segment == null || own.Contains(segment))
                    continue;
                if (area.TryGetValue(segment, out float known) && known <= distance)
                    continue;

                area[segment] = distance;
                float reach = distance + segment.GetLength();
                if (reach >= MovingReach)
                    continue;

                TrackNode node = segment.GetOtherNode(from);
                if (node == null)
                    continue;

                foreach (TrackSegment next in graph.SegmentsConnectedTo(node))
                {
                    if (next != segment)
                        queue.Enqueue((next, node, reach));
                }
            }

            return area;
        }

        private static bool IsNear(Dictionary<TrackSegment, float> area, Car car, float reach)
        {
            if (car.IsInBardo)
                return false;
            return IsWithin(area, car.LocationA.segment, reach) || IsWithin(area, car.LocationB.segment, reach);
        }

        private static bool IsWithin(Dictionary<TrackSegment, float> area, TrackSegment segment, float reach)
        {
            return segment != null && area.TryGetValue(segment, out float dist) && dist < reach;
        }

        private static bool IsLocoActive(BaseLocomotive engine)
        {
            if (ConductorBridge.IsActivelyConducted(engine))
                return true;

            var orders = new AutoEngineerPersistence(engine.KeyValueObject).Orders;
            if (orders.Mode == AutoEngineerMode.Road && orders.MaxSpeedMph > 0)
                return true;
            if (orders.Mode == AutoEngineerMode.Waypoint && orders.Waypoint.HasValue)
                return true;

            if (ModStateManager.Shared != null && ModStateManager.Shared.LocoWaypointStates.TryGetValue(engine.id, out LocoWaypointState otherState))
            {
                if (!otherState.IsPaused && otherState.Waypoints.Count > 0)
                {
                    ManagedWaypoint wp = otherState.Waypoints[0];
                    if (!wp.CurrentlyWaiting)
                        return true;
                }
            }
            return false;
        }

        private bool IsHeldAtInterlocking(List<BaseLocomotive> engines, List<Car> cars, CTCInterlocking interlocking, out BaseLocomotive held, out CTCSignal signal)
        {
            foreach (BaseLocomotive engine in engines)
            {
                if (!engine.IsStopped(HeldSeconds))
                    continue;
                CTCSignal waiting = GetWaitingSignal(new AutoEngineerPersistence(engine.KeyValueObject));
                if (waiting == null || waiting.Interlocking != interlocking)
                    continue;
                Vector3 at = waiting.transform.GamePosition();
                if (!cars.Any(car => Vector3.Distance(car.GetCenterPosition(), at) <= car.carLength / 2f + HoldReach))
                    continue;

                held = engine;
                signal = waiting;
                return true;
            }

            held = null;
            signal = null;
            return false;
        }

        private static bool OtherGoesFirst(BaseLocomotive held, CTCSignal heldSignal, List<Car> cars, BaseLocomotive locomotive)
        {
            if (string.CompareOrdinal(held.id, locomotive.id) >= 0)
                return false;

            if (ModStateManager.Shared == null || !ModStateManager.Shared.LocoWaypointStates.TryGetValue(held.id, out LocoWaypointState otherState))
                return false;

            bool otherSmart = otherState.SmartSignals ?? ModLocator.Settings.SmartSignalsByDefault;
            if (otherState.IsPaused || !otherSmart || otherState.Waypoints.Count == 0)
                return false;

            return AreBlocksClear(heldSignal, [.. cars]);
        }
    }
}
