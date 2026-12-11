using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Game;
using Model;
using Model.Ops;

namespace Conductor
{
    // Times the train from one end of the line to the other, with when it got to and left each
    // station on the way, so a timetable can be worked up from a real run. It watches the run's
    // phases: a stop starts when the train is at a station and ends when it moves on; a trip ends
    // at the station where the train turns back the way it came. The last trip each way is kept in
    // the engine's Conductor settings ("runTimes"), so it's saved and seen by everyone.
    internal static class RunClock
    {
        internal sealed class Call
        {
            public string Id;
            public double Arr;      // game seconds; for the first station, when it left
            public double? Dep;
        }

        private sealed class Trip
        {
            public readonly List<Call> Calls = new List<Call>();
            public bool FromEnd;    // started at an end of the line, so it's a whole run
        }

        // What's being timed now, by engine id. Not saved: a reload starts the next trip afresh.
        private static readonly Dictionary<string, Trip> Trips = new Dictionary<string, Trip>();
        private static readonly Dictionary<string, Phase> LastPhase = new Dictionary<string, Phase>();

        // Called each runner tick for a running engine (host only).
        public static void Observe(BaseLocomotive loco, Plan plan)
        {
            double now = TimeWeather.Now.TotalSeconds;
            Phase phase = plan.Phase;
            string station = plan.Station;
            LastPhase.TryGetValue(loco.id, out Phase was);
            LastPhase[loco.id] = phase;
            if (!Trips.TryGetValue(loco.id, out Trip trip))
                Trips[loco.id] = trip = new Trip();

            if (phase == Phase.AtStation && !string.IsNullOrEmpty(station))
            {
                Call last = trip.Calls.Count > 0 ? trip.Calls[trip.Calls.Count - 1] : null;
                if (last == null || last.Id != station)
                {
                    if (trip.Calls.Count == 0)
                        trip.FromEnd = IsEnd(plan, station);
                    trip.Calls.Add(new Call { Id = station, Arr = now });
                }
                else
                    last.Dep = null; // back at the same platform (after turning, say): still the same stop
                return;
            }

            if (was == Phase.AtStation && trip.Calls.Count > 0)
            {
                Call last = trip.Calls[trip.Calls.Count - 1];
                if (!last.Dep.HasValue)
                    last.Dep = now;
            }

            // Away from a station and heading back to the one before it: that station was an end.
            if (phase == Phase.ToStation && trip.Calls.Count >= 2)
            {
                Call end = trip.Calls[trip.Calls.Count - 1];
                if (end.Dep.HasValue && station == trip.Calls[trip.Calls.Count - 2].Id)
                {
                    if (trip.FromEnd && trip.Calls[0].Dep.HasValue)
                        Save(plan, trip.Calls);
                    var next = new Trip { FromEnd = true };
                    next.Calls.Add(new Call { Id = end.Id, Arr = end.Arr, Dep = end.Dep });
                    Trips[loco.id] = next;
                }
            }
        }

        // The run's stopped: whatever was being timed is dropped.
        public static void Forget(BaseLocomotive loco)
        {
            Trips.Remove(loco.id);
            LastPhase.Remove(loco.id);
        }

        private static bool IsEnd(Plan plan, string station)
        {
            try
            {
                List<Station> route = Runner.Route(plan);
                return route.Count > 1 && (route[0].Id == station || route[route.Count - 1].Id == station);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Saved as up to two trips (the last each way), newest first:
        //   fromId>toId@leftGameSeconds|id,arrOffset,depOffset;id,arrOffset,depOffset;...
        // Offsets are seconds after leaving the first station; the last station has no departure.
        private static void Save(Plan plan, List<Call> calls)
        {
            double t0 = calls[0].Dep.Value;
            string key = calls[0].Id + ">" + calls[calls.Count - 1].Id;
            var parts = new List<string>();
            for (int i = 1; i < calls.Count; i++)
            {
                Call c = calls[i];
                bool last = i == calls.Count - 1;
                int arr = (int)Math.Round(c.Arr - t0);
                int dep = !last && c.Dep.HasValue ? (int)Math.Round(c.Dep.Value - t0) : -1;
                parts.Add(c.Id + "," + arr.ToString(CultureInfo.InvariantCulture) + "," + dep.ToString(CultureInfo.InvariantCulture));
            }
            string entry = key + "@" + ((long)t0).ToString(CultureInfo.InvariantCulture) + "|" + string.Join(";", parts);
            var kept = new List<string> { entry };
            kept.AddRange(SplitTrips(plan.RunTimes).Where(e => !e.StartsWith(key + "@", StringComparison.Ordinal)).Take(1));
            plan.RunTimes = string.Join("\n", kept);
            Journal.Info($"Conductor: run {Name(calls[0].Id)} to {Name(calls[calls.Count - 1].Id)} took {Span(calls[calls.Count - 1].Arr - t0)}.");
        }

        private static IEnumerable<string> SplitTrips(string s) =>
            string.IsNullOrEmpty(s) ? Enumerable.Empty<string>() : s.Split('\n').Where(x => x.Contains("@") && x.Contains("|"));

        // ---- For the window ----

        // The last trip each way, written out: total time, time moving, and each station's times.
        public static string Describe(BaseLocomotive loco)
        {
            var plan = new Plan(loco);
            var lines = new List<string>();
            foreach (string entry in SplitTrips(plan.RunTimes))
            {
                try
                {
                    lines.Add(DescribeTrip(entry));
                }
                catch (Exception)
                {
                    // A damaged entry: skip it.
                }
            }
            if (plan.Running && Trips.TryGetValue(loco.id, out Trip trip) && trip.FromEnd && trip.Calls.Count > 0 && trip.Calls[0].Dep.HasValue)
                lines.Add($"<size=85%><color=#A0A0A0>Timing now: left {Name(trip.Calls[0].Id)} {Span(TimeWeather.Now.TotalSeconds - trip.Calls[0].Dep.Value)} ago.</color></size>");
            if (lines.Count == 0)
                return "<size=85%>No full run timed yet. Once the train runs from one end of the line to the other, the time it took shows here, with when it reached and left each station.</size>";
            return string.Join("\n", lines);
        }

        private static string DescribeTrip(string entry)
        {
            int at = entry.IndexOf('@'), bar = entry.IndexOf('|');
            string[] ends = entry.Substring(0, at).Split('>');
            double left = double.Parse(entry.Substring(at + 1, bar - at - 1), CultureInfo.InvariantCulture);
            var calls = entry.Substring(bar + 1).Split(';').Select(p => p.Split(',')).Where(p => p.Length == 3)
                .Select(p => (Id: p[0], Arr: int.Parse(p[1], CultureInfo.InvariantCulture), Dep: int.Parse(p[2], CultureInfo.InvariantCulture))).ToList();
            if (calls.Count == 0)
                throw new FormatException();
            int total = calls[calls.Count - 1].Arr;
            int stopped = calls.Where(c => c.Dep >= 0).Sum(c => c.Dep - c.Arr);
            string head = $"<b>{Name(ends[0])} to {Name(ends[1])}: {Span(total)}</b>"
                + (stopped > 30 ? $"  ({Span(total - stopped)} moving, {Span(stopped)} at stations)" : "");
            var stops = new List<string> { $"{Name(ends[0])} dep 0:00" };
            foreach (var c in calls)
                stops.Add(c.Dep >= 0 && c.Dep - c.Arr >= 30
                    ? $"{Name(c.Id)} arr {Offset(c.Arr)} dep {Offset(c.Dep)}"
                    : c.Dep >= 0 ? $"{Name(c.Id)} {Offset(c.Arr)}" : $"{Name(c.Id)} arr {Offset(c.Arr)}");
            string when = $"Left {Timetables.Clock(left)}, day {(int)(left / 86400.0) + 1}.";
            return head + "\n<size=85%>" + string.Join("  ·  ", stops) + "\n<color=#A0A0A0>" + when + "</color></size>";
        }

        // "1 h 12 min", "14 min", "40 s".
        private static string Span(double seconds)
        {
            int s = (int)Math.Round(Math.Max(0, seconds));
            if (s < 60)
                return $"{s} s";
            int m = (int)Math.Round(s / 60.0);
            return m < 60 ? $"{m} min" : $"{m / 60} h {m % 60:00} min";
        }

        // Elapsed time as h:mm, rounded to the minute.
        private static string Offset(int seconds)
        {
            int m = (int)Math.Round(seconds / 60.0);
            return $"{m / 60}:{m % 60:00}";
        }

        private static string Name(string id)
        {
            PassengerStop stop = PassengerStop.FindAll().FirstOrDefault(s => s.identifier == id);
            return stop != null ? stop.DisplayName : id;
        }
    }
}
