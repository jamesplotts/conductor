using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Messages;
using Game.State;
using Helpers;
using Model;
using Model.AI;
using Model.Ops;
using Model.Definition.Data;
using Model.Ops.Definition;
using RollingStock;
using Track;
using UnityEngine;

namespace Conductor
{
    // Water spouts, coal chutes and diesel stands, and getting an engine filled at one. A loader
    // only fills a car whose filler is within a hand's width of it, and only while its sequencer
    // has been asked to load, as when a player pulls the spout down.
    internal static class Fuel
    {
        public const string Water = "rr/water";
        public const string Coal = "rr/coal";
        public const string Diesel = "rr/diesel-fuel";

        private static List<CarLoadTargetLoader> _loaders;
        private static List<CarLoaderSequencer> _sequencers;
        private static float _foundAt;
        // The Auto Engineer stops within about a metre of a waypoint, but a water spout fills only
        // within half a metre. Each pull-up that misses is measured, and the next one at that spout
        // aims short (or long) by what the engine has overshot there so far.
        private static readonly Dictionary<string, float> Overshoot = new Dictionary<string, float>();
        // Which end of the train led the last pull-up (true: the first car's A end), by engine.
        private static readonly Dictionary<string, bool> LedByA = new Dictionary<string, bool>();
        private const float MaxOvershoot = 5f;
        private static readonly FieldInfo SourceIndustryId = typeof(CarLoadTargetLoader).GetField("sourceIndustryId", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static void Forget()
        {
            _loaders = null;
            _sequencers = null;
            Overshoot.Clear();
            LedByA.Clear();
        }

        // Whether the last move toward the spout was a pull-up rather than backing clear of it.
        public static bool PulledUp(BaseLocomotive loco) => LedByA.ContainsKey(loco.id);

        private static string Key(BaseLocomotive loco, CarLoadTargetLoader loader) => loco.id + "|" + loader.keyValueObject?.RegisteredId;

        // After a pull-up that stopped short of filling: how far the filler went past the spout in
        // the direction the train was moving (negative: it stopped short), learnt for the next try.
        public static void NoteMiss(BaseLocomotive loco, CarLoadTargetLoader loader)
        {
            if (!LedByA.TryGetValue(loco.id, out bool ledByA))
                return;
            Car car = FuelCar(loco, loader.load.id, out int slot);
            if (car == null || !TryFillerPoint(car, slot, Point(loader), out Vector3 filler, out _))
                return;
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            Vector3 aAt = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 bAt = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            Vector3 way = ledByA ? aAt - bAt : bAt - aAt;
            var travel = new Vector2(way.x, way.z).normalized;
            Vector3 off = filler - Point(loader);
            float past = Vector2.Dot(new Vector2(off.x, off.z), travel);
            if (Mathf.Abs(past) > MaxOvershoot)
                return;
            string key = Key(loco, loader);
            Overshoot.TryGetValue(key, out float before);
            Overshoot[key] = Mathf.Clamp(before + past, -MaxOvershoot, MaxOvershoot);
            string what = Describe(loader.load.id).ToLowerInvariant();
            float aim = Overshoot[key];
            Journal.Info($"Conductor: {loco.DisplayName} stopped {Mathf.Abs(past):0.00} m {(past >= 0f ? "past" : "short of")} the {what} spout; next time it aims {Mathf.Abs(aim):0.00} m {(aim >= 0f ? "short" : "further")}.");
        }

        // Found again every half minute: loaders in an area come to life when the area opens.
        private static List<CarLoadTargetLoader> Loaders()
        {
            if (_loaders == null || _loaders.Any(l => l == null) || Time.realtimeSinceStartup - _foundAt > 30f)
            {
                _foundAt = Time.realtimeSinceStartup;
                _loaders = Object.FindObjectsByType<CarLoadTargetLoader>(FindObjectsSortMode.None).ToList();
                _sequencers = Object.FindObjectsByType<CarLoaderSequencer>(FindObjectsSortMode.None).ToList();
            }
            return _loaders;
        }

        public static CarLoadTargetLoader Find(string loaderId) =>
            Loaders().FirstOrDefault(l => l.keyValueObject != null && l.keyValueObject.RegisteredId == loaderId);

        // Every fuel stop for these loads that a train can use now: in an opened area, on built track.
        public static List<CarLoadTargetLoader> Open(IEnumerable<string> loads)
        {
            var wanted = new HashSet<string>(loads);
            Loaders();
            return _loaders.Where(l => l != null && l.isActiveAndEnabled && l.load != null && wanted.Contains(l.load.id) && l.keyValueObject != null
                    && _sequencers.Any(s => s != null && s.keyValueObject != null && s.keyValueObject.RegisteredId == l.keyValueObject.RegisteredId)
                    && IsOpen(l))
                .ToList();
        }

        private static bool IsOpen(CarLoadTargetLoader loader)
        {
            string industryId = SourceIndustryId?.GetValue(loader) as string;
            Industry industry = string.IsNullOrEmpty(industryId) ? null : OpsController.Shared?.IndustryForId(industryId);
            if (industry != null)
                return industry.IsProgressionEnabled && industry.IsTrackReachable;
            // A water column of no industry's: open when the station it stands at is (bought, track built).
            PassengerStop near = Wyes.NearestStop(Point(loader));
            if (near != null && (!near.IsProgressionEnabled || !near.IsTrackReachable))
                return false;
            return Graph.Shared.TryGetLocationFromWorldPoint(loader.transform.position, 10f, out _);
        }

        // The industry or map area a fuel stop belongs to, falling back to the nearest passenger stop.
        public static string PlaceName(CarLoadTargetLoader loader)
        {
            if (loader == null)
                return "an unnamed spot";
            string industryId = SourceIndustryId?.GetValue(loader) as string;
            Industry industry = string.IsNullOrEmpty(industryId) ? null : OpsController.Shared?.IndustryForId(industryId);
            if (industry != null && !string.IsNullOrEmpty(industry.DisplayName))
                return industry.DisplayName;
            Vector3 at = Point(loader);
            if (OpsController.Shared != null && OpsController.Shared.Areas != null)
            {
                Area area = OpsController.Shared.Areas
                    .Where(a => a != null && !string.IsNullOrEmpty(a.name))
                    .OrderBy(a => Flat(a.Position, at))
                    .FirstOrDefault();
                if (area != null)
                    return area.name;
            }
            PassengerStop near = Wyes.NearestStop(at);
            return near != null ? near.DisplayName : "an unnamed spot";
        }

        // What this engine burns and drinks.
        public static List<string> LoadsFor(BaseLocomotive loco)
        {
            if (loco.CarType.IsLocomotiveSteam)
                return new List<string> { Water, Coal };
            if (loco.CarType.IsLocomotiveDiesel)
                return new List<string> { Diesel };
            return new List<string>();
        }

        public static string Describe(string loadId)
        {
            Load load = CarLoadLibrary.GetLoad(loadId);
            return load != null ? load.description : loadId;
        }

        // The loader nearest a point on the track that serves one of these loads, within reach.
        public static CarLoadTargetLoader Nearest(Location location, IEnumerable<string> loads, float within = 25f)
        {
            var wanted = new HashSet<string>(loads);
            Vector3 at = Graph.Shared.GetPosition(location);
            return Loaders().Where(l => l != null && l.load != null && wanted.Contains(l.load.id) && l.keyValueObject != null)
                .Select(l => (loader: l, d: Flat(Point(l), at)))
                .Where(x => x.d <= within).OrderBy(x => x.d).Select(x => x.loader).FirstOrDefault();
        }

        // The loader's spout, in game coordinates (as the track graph uses).
        public static Vector3 Point(CarLoadTargetLoader loader) => WorldTransformer.WorldToGame(loader.transform.position);

        // The car carrying an engine's water, coal or diesel: a steam engine's tender, or the engine itself.
        public static Car FuelCar(BaseLocomotive loco, string loadId, out int slotIndex)
        {
            var candidates = new List<Car> { loco };
            if (loco.TryGetAdjacentCar(Car.LogicalEnd.A, out Car a))
                candidates.Add(a);
            if (loco.TryGetAdjacentCar(Car.LogicalEnd.B, out Car b))
                candidates.Add(b);
            foreach (Car car in candidates)
            {
                List<LoadSlot> slots = car.Definition.LoadSlots;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i].RequiredLoadIdentifier == loadId)
                    {
                        slotIndex = i;
                        return car;
                    }
                }
            }
            slotIndex = -1;
            return null;
        }

        // How full the engine is of this load, 0 to 1, or -1 if it doesn't carry it.
        public static float Level(BaseLocomotive loco, string loadId)
        {
            Car car = FuelCar(loco, loadId, out int slot);
            if (car == null)
                return -1f;
            float capacity = car.Definition.LoadSlots[slot].MaximumCapacity;
            if (capacity <= 0f)
                return -1f;
            CarLoadInfo? info = car.GetLoadInfo(slot);
            return Mathf.Clamp01((info?.Quantity ?? 0f) / capacity);
        }

        // Where the car's filler for this load is, in game coordinates: of all its fillers for the load
        // (a tender may have more than one), the one nearest a point, as the game checks them all.
        public static bool TryFillerPoint(Car car, int slotIndex, Vector3 near, out Vector3 point, out float radius)
        {
            point = default;
            radius = 0f;
            float best = float.MaxValue;
            Matrix4x4 matrix = car.GetTransformMatrix(Graph.Shared);
            foreach (CarLoadTarget target in car.GetComponentsInChildren<CarLoadTarget>().Where(t => t.slotIndex == slotIndex))
            {
                Vector3 p = matrix.MultiplyPoint3x4(car.transform.InverseTransformPoint(target.transform.position));
                float d = Flat(p, near);
                if (d < best)
                {
                    best = d;
                    point = p;
                    radius = target.radius;
                }
            }
            return best < float.MaxValue;
        }

        // How far the filler is from the spout, flat; float.MaxValue when it can't tell.
        public static float Miss(BaseLocomotive loco, CarLoadTargetLoader loader)
        {
            Car car = FuelCar(loco, loader.load.id, out int slot);
            if (car == null || !TryFillerPoint(car, slot, Point(loader), out Vector3 filler, out _))
                return float.MaxValue;
            return Flat(filler, Point(loader));
        }

        public static bool LinedUp(BaseLocomotive loco, CarLoadTargetLoader loader)
        {
            Car car = FuelCar(loco, loader.load.id, out int slot);
            if (car == null || !TryFillerPoint(car, slot, Point(loader), out Vector3 filler, out float radius))
                return false;
            float miss = Flat(filler, Point(loader));
            Journal.Info($"Conductor: {loco.DisplayName} at {Describe(loader.load.id)}: filler {miss:0.00} m from the spout, needs {radius + loader.radius:0.00} m or less.");
            return miss <= radius + loader.radius;
        }

        // Where to send the train so the filler stops under the spout: the end of the train nearest
        // the spout leads, so it goes past the spout by the distance from that end to the filler.
        // When the spout is under the train already, it first backs the train clear (clearing = true).
        public static bool TryApproach(BaseLocomotive loco, CarLoadTargetLoader loader, out Location target, out bool clearing, out string why)
        {
            target = default;
            clearing = false;
            why = null;
            Graph graph = Graph.Shared;
            Car car = FuelCar(loco, loader.load.id, out int slot);
            if (car == null || !TryFillerPoint(car, slot, Point(loader), out Vector3 filler, out _))
            {
                why = $"{loco.DisplayName} doesn't take {Describe(loader.load.id)}";
                return false;
            }
            if (!graph.TryGetLocationFromWorldPoint(loader.transform.position, 10f, out Location spout))
            {
                why = "the fuel stop isn't beside any track";
                return false;
            }
            List<Car> train = loco.EnumerateCoupled().ToList();
            Location endA = train[0].LocationFor(Car.LogicalEnd.A);
            Location endB = train[train.Count - 1].LocationFor(Car.LogicalEnd.B);
            Vector3 spoutAt = graph.GetPosition(spout);
            Vector3 aAt = graph.GetPosition(endA), bAt = graph.GetPosition(endB);
            float toA = Flat(aAt, spoutAt), toB = Flat(bAt, spoutAt), length = Flat(aAt, bAt);
            bool nearA = toA <= toB;
            Location near = nearA ? endA : endB, far = nearA ? endB : endA;
            if (toA < length && toB < length)
            {
                // Under the train: pull the far end away until the near end is a little past the spout.
                clearing = true;
                LedByA.Remove(loco.id);
                target = graph.LocationByMoving(graph.LocationOrientedToward(far, spout), -(Mathf.Min(toA, toB) + 15f), false, true);
                return true;
            }
            // Cars from the leading end up to and including the fuel car, then back off by the
            // part of the fuel car beyond its filler.
            List<Car> leading = nearA ? train : Enumerable.Reverse(train).ToList();
            int index = leading.IndexOf(car);
            float toFuelCarEnd = AutoEngineerPlanner.CalculateTotalLength(leading.Take(index + 1).ToList());
            Car.LogicalEnd fuelCarFarEnd = car.ClosestLogicalEndTo(far, graph) ;
            float beyondFiller = Flat(graph.GetPosition(car.LocationFor(fuelCarFarEnd)), filler);
            float past = toFuelCarEnd - beyondFiller;
            if (Overshoot.TryGetValue(Key(loco, loader), out float overshoot))
                past -= overshoot;
            LedByA[loco.id] = nearA;
            target = graph.LocationByMoving(graph.LocationOrientedToward(spout, near), -past, false, true);
            return true;
        }

        // Pulls the spout down (or lets it go) as a player would.
        public static bool SetLoading(CarLoadTargetLoader loader, bool on)
        {
            Loaders();
            string id = loader.keyValueObject.RegisteredId;
            CarLoaderSequencer sequencer = _sequencers?.FirstOrDefault(s => s != null && s.keyValueObject != null && s.keyValueObject.RegisteredId == id);
            if (sequencer == null)
                return false;
            StateManager.ApplyLocal(new PropertyChange(id, sequencer.readWantsLoadingKey, new BoolPropertyValue(on)));
            return true;
        }

        public static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
    }
}
