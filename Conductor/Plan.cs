using System.Collections.Generic;
using System.Linq;
using Helpers;
using KeyValue.Runtime;
using Model;

namespace Conductor
{
    // Where a run is.
    internal enum Phase
    {
        Idle,
        // Heading for the next station.
        ToStation,
        // Stopped at a station while passengers get off and on.
        AtStation,
        // Heading for a fuel stop, or lining the tender up under it.
        ToFuel,
        // Stopped under a spout, filling.
        Fueling,
        // Turning end for end on a wye at an end of the line.
        Turning,
        // Pulling into a passing siding, or waiting there, for a train coming the other way.
        Meeting,
        // Done for the night: going to where it parks, or parked there until morning.
        Layover,
    }

    // A fuel stop: one water spout, coal chute or diesel stand.
    internal struct FuelStop
    {
        // The loader's registered id, which the game keeps from save to save.
        public string LoaderId;
        public string LoadId;
    }

    // An engine's Conductor settings and run, kept in the engine's own properties ("conductor"),
    // so they're saved with the game and shared with everyone in multiplayer.
    internal readonly struct Plan
    {
        private const string Key = "conductor";
        private readonly KeyValueProperties _p;

        public Plan(Car loco)
        {
            _p = new KeyValueProperties(loco.KeyValueObject, Key);
        }

        public bool AuthorizedToWrite => _p.AuthorizedToWrite;

        // The stations the train calls at, by id.
        public HashSet<string> Stops
        {
            get => new HashSet<string>(Split(_p["stops"].StringValue, ','));
            set => _p["stops"] = Value.String(string.Join(",", value ?? new HashSet<string>()));
        }

        public List<FuelStop> FuelStops
        {
            get => Split(_p["fuel"].StringValue, ';').Select(s => s.Split('|')).Where(p => p.Length == 2)
                .Select(p => new FuelStop { LoaderId = p[0], LoadId = p[1] }).ToList();
            set => _p["fuel"] = Value.String(string.Join(";", (value ?? new List<FuelStop>()).Select(f => f.LoaderId + "|" + f.LoadId)));
        }

        // Use any open fuel stop on the railroad, rather than only the ones on the list.
        public bool AnyFuelStop { get => _p["anyFuel"].BoolValueOrDefault(true); set => _p["anyFuel"] = Value.Bool(value); }
        // Fuel stops this engine should skip when Use Any Open Stop is on (by loader RegisteredId).
        public HashSet<string> BannedFuelStops
        {
            get => new HashSet<string>(Split(_p["bannedFuel"].StringValue, ';'));
            set => _p["bannedFuel"] = Value.String(string.Join(";", value ?? new HashSet<string>()));
        }

        // At a station with a siding beside the main line, stop on the siding.
        public bool PreferSidings { get => _p["sidings"].BoolValueOrDefault(true); set => _p["sidings"] = Value.Bool(value); }

        // Look ahead for trains coming the other way and wait for them in a passing siding.
        public bool MeetTrains { get => _p["meets"].BoolValueOrDefault(true); set => _p["meets"] = Value.Bool(value); }

        // Post an in-game console message when departing each station (with on-time / late timing in Timetable Mode).
        public bool AnnounceDepartures { get => _p["announceDep"].BoolValueOrDefault(true); set => _p["announceDep"] = Value.Bool(value); }

        // Opposing train (another locomotive's Car.id, empty for none): paired trains wait at an end
        // of the line until the partner is also ready at the far end before leaving.
        public string OpposeId { get => _p["oppose"].StringValue ?? ""; set => _p["oppose"] = Value.String(value ?? ""); }
        public bool OpposeReady { get => _p["opposeReady"].BoolValue; set => _p["opposeReady"] = Value.Bool(value); }
        public string OpposeClearedAt { get => _p["opposeCleared"].StringValue ?? ""; set => _p["opposeCleared"] = Value.String(value ?? ""); }

        // Turn the train on a wye at the ends of the line, so the engine leads.
        public bool TurnOnWyes { get => _p["wyes"].BoolValueOrDefault(true); set => _p["wyes"] = Value.Bool(value); }

        // Lay up overnight: at an end of the line after the last run's start time, everyone gets off,
        // nobody boards, and the train parks until the resume time. Times are minutes after midnight.
        public bool LayUp { get => _p["night"].BoolValue; set => _p["night"] = Value.Bool(value); }
        public int LastRunMinutes { get => _p["lastRun"].IntValueOrDefault(20 * 60 + 30); set => _p["lastRun"] = Value.Int(value); }
        public int ResumeMinutes { get => _p["resumeAt"].IntValueOrDefault(6 * 60); set => _p["resumeAt"] = Value.Int(value); }
        // Top up fuel/water before heading to the overnight layup spot.
        public bool RefuelBeforeLayup { get => _p["refuelLayup"].BoolValue; set => _p["refuelLayup"] = Value.Bool(value); }
        // Optional Waypoint Queue Plus route ids to run when laying up / starting morning service.
        public string LayupRouteId { get => _p["layupRoute"].StringValue ?? ""; set => _p["layupRoute"] = Value.String(value ?? ""); }
        public string StartupRouteId { get => _p["startupRoute"].StringValue ?? ""; set => _p["startupRoute"] = Value.String(value ?? ""); }

        // Refuel when coal, water or diesel falls below this at any stop, in percent.
        public int RefuelBelow { get => _p["refuelBelow"].IntValueOrDefault(35); set => _p["refuelBelow"] = Value.Int(value); }
        // Optional higher refuel threshold checked at line ends after unloading (0 = off), so trains
        // can top up while empty and avoid refueling mid-run unless fuel hits the critical level.
        public int RefuelAtEndBelow { get => _p["refuelEnd"].IntValueOrDefault(0); set => _p["refuelEnd"] = Value.Int(value); }
        public int SpeedMph { get => _p["speed"].IntValueOrDefault(35); set => _p["speed"] = Value.Int(value); }
        // Timetable mode: run the game's timetable trains ticked here, one after another.
        public bool Timetable { get => _p["tt"].BoolValue; set => _p["tt"] = Value.Bool(value); }
        public HashSet<string> TimetableTrains
        {
            get => new HashSet<string>(Split(_p["ttTrains"].StringValue, ','));
            set => _p["ttTrains"] = Value.String(string.Join(",", value ?? new HashSet<string>()));
        }
        // The last end-to-end run each way, as RunClock writes it.
        public string RunTimes { get => _p["runTimes"].StringValue ?? ""; set => _p["runTimes"] = Value.String(value ?? ""); }
        // The timetable train being run now, by symbol.
        public string TimetableTrain { get => _p["ttCur"].StringValue ?? ""; set => _p["ttCur"] = Value.String(value ?? ""); }
        // Game seconds the timetable train being run was taken up from: its times are the first ones
        // at or after this, so a train run earlier today isn't taken for one still to come.
        public double TimetableFrom { get => _p["ttFrom"].IntValueOrDefault(0); set => _p["ttFrom"] = Value.Int((int)value); }

        // Through wyes and run-arounds, in mph (coupling stays at 10).
        public int TurnSpeedMph { get => _p["turnSpeed"].IntValueOrDefault(15); set => _p["turnSpeed"] = Value.Int(value); }
        // The least a station stop lasts, in game seconds (time for other mods' baggage and mail, say).
        public int MinStopSeconds { get => _p["minStop"].IntValueOrDefault(30); set => _p["minStop"] = Value.Int(value); }

        // Per station: don't leave until the coaches are this full, in percent (0: don't wait).
        public Dictionary<string, int> HoldPercent
        {
            get
            {
                var d = new Dictionary<string, int>();
                foreach (string[] kv in Split(_p["hold"].StringValue, ',').Select(e => e.Split(':')))
                    if (kv.Length == 2 && int.TryParse(kv[1], out int pct) && pct > 0)
                        d[kv[0]] = pct;
                return d;
            }
            set => _p["hold"] = Value.String(string.Join(",", (value ?? new Dictionary<string, int>()).Where(kv => kv.Value > 0).Select(kv => kv.Key + ":" + kv.Value)));
        }
        public int HoldFor(string stationId) => HoldPercent.TryGetValue(stationId ?? "", out int pct) ? pct : 0;
        // Waiting to fill up gives up after this long, in game minutes.
        public int HoldMaxMinutes { get => _p["holdMax"].IntValueOrDefault(60); set => _p["holdMax"] = Value.Int(value); }

        // Per station: chosen TrackSpan id (empty/missing = Auto, follows Use Station Sidings).
        // Uses '=' between station id and span id because Railroader's TrackSpan.id contains ':'
        // (e.g. "station:alarkajct.alarkajct-1"). Also reads legacy "stationId:spanId" entries.
        public Dictionary<string, string> StationTracks
        {
            get
            {
                var d = new Dictionary<string, string>();
                foreach (string e in Split(_p["tracks"].StringValue, ','))
                {
                    int sep = e.IndexOf('=');
                    if (sep < 0)
                        sep = e.IndexOf(':');
                    if (sep > 0 && sep + 1 < e.Length)
                        d[e.Substring(0, sep)] = e.Substring(sep + 1);
                }
                return d;
            }
            set => _p["tracks"] = Value.String(string.Join(",", (value ?? new Dictionary<string, string>())
                .Where(kv => !string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                .Select(kv => kv.Key + "=" + kv.Value)));
        }
        public string TrackFor(string stationId) => StationTracks.TryGetValue(stationId ?? "", out string id) ? id : "";

        // Which way a run started partway along the line goes first: +1 down the list of stations,
        // -1 up it, 0 the way the train is moving or the engine faces.
        public int FirstWay { get => _p["firstWay"].IntValueOrDefault(0); set => _p["firstWay"] = Value.Int(value); }

        public bool Running { get => _p["running"].BoolValue; set => _p["running"] = Value.Bool(value); }
        // Whether Conductor runs this engine at all: on for passenger engines, off for freight and work
        // trains. Turned off mid-run, the engine holds and keeps its place until it's back on. Engines
        // set up before there was a switch count as on.
        public bool Enabled
        {
            get
            {
                Value v = _p["enabled"];
                return v.IsNull ? Running || !string.IsNullOrEmpty(_p["stops"].StringValue) : v.BoolValue;
            }
            set => _p["enabled"] = Value.Bool(value);
        }
        // Whether the runner has stood the train down for being disabled.
        public bool Held { get => _p["held"].BoolValue; set => _p["held"] = Value.Bool(value); }
        public Phase Phase { get => (Phase)_p["phase"].IntValueOrDefault(0); set => _p["phase"] = Value.Int((int)value); }
        // The station being headed for or stopped at.
        public string Station { get => _p["station"].StringValue ?? ""; set => _p["station"] = Value.String(value ?? ""); }
        // +1 down the list of stations, -1 up it.
        public int Direction { get => _p["dir"].IntValueOrDefault(1) >= 0 ? 1 : -1; set => _p["dir"] = Value.Int(value >= 0 ? 1 : -1); }
        // The fuel stop being headed for or used, and what to do after refueling (0 = mid-run, 1 = end of line, 2 = before layup).
        public string Loader { get => _p["loader"].StringValue ?? ""; set => _p["loader"] = Value.String(value ?? ""); }
        public int FuelPurpose { get => _p["fuelWhy"].IntValueOrDefault(0); set => _p["fuelWhy"] = Value.Int(value); }
        // Refueling at an end station before boarding: unload, refuel empty, then turn/board.
        public bool RefuelBeforeBoard { get => _p["fuelBeforeBoard"].BoolValue; set => _p["fuelBeforeBoard"] = Value.Bool(value); }
        // Whether the station stop has been aimed again from close by.
        public bool Aimed { get => _p["aimed"].BoolValue; set => _p["aimed"] = Value.Bool(value); }
        // Lining-up attempts at the current fuel stop.
        public int Tries { get => _p["tries"].IntValueOrDefault(0); set => _p["tries"] = Value.Int(value); }
        // A turn: its steps in order (see Turns), and which one the train is on.
        public string[] TurnMoves { get => Split(_p["turnMoves"].StringValue, ';').ToArray(); set => _p["turnMoves"] = Value.String(string.Join(";", value ?? new string[0])); }
        public int TurnStep { get => _p["turnStep"].IntValueOrDefault(0); set => _p["turnStep"] = Value.Int(value); }
        // A turn move held back until its way is clear (see Runner.StraightRoute).
        public bool TurnHold { get => _p["turnHold"].BoolValue; set => _p["turnHold"] = Value.Bool(value); }
        // When the move under way was last checked for a detour, in game seconds.
        public double TurnChecked { get => _p["turnChecked"].FloatValue; set => _p["turnChecked"] = Value.Float((float)value); }
        // An end of the line had no wye: turn at the next station that has one.
        public bool TurnPending { get => _p["turnPending"].BoolValue; set => _p["turnPending"] = Value.Bool(value); }
        // Whether the train has already pulled into a passing siding to turn at this station.
        public bool Parked { get => _p["parked"].BoolValue; set => _p["parked"] = Value.Bool(value); }
        // Whether the train has turned at the station it's at.
        public bool Turned { get => _p["turned"].BoolValue; set => _p["turned"] = Value.Bool(value); }
        // Turning at an end station before boarding: unload, turn empty, then pull back in to board.
        public bool TurnBeforeBoard { get => _p["turnBeforeBoard"].BoolValue; set => _p["turnBeforeBoard"] = Value.Bool(value); }

        // A meet: the train waited for, the passing siding's segments, where to stop (empty to stop
        // where it is), whether it's stopped and waiting, and the last train it couldn't meet.
        public string MeetWith { get => _p["meetWith"].StringValue ?? ""; set => _p["meetWith"] = Value.String(value ?? ""); }
        public string MeetSiding { get => _p["meetSiding"].StringValue ?? ""; set => _p["meetSiding"] = Value.String(value ?? ""); }
        public string MeetSpot { get => _p["meetSpot"].StringValue ?? ""; set => _p["meetSpot"] = Value.String(value ?? ""); }
        public bool MeetWaiting { get => _p["meetWaiting"].BoolValue; set => _p["meetWaiting"] = Value.Bool(value); }
        public string MeetWarned { get => _p["meetWarned"].StringValue ?? ""; set => _p["meetWarned"] = Value.String(value ?? ""); }

        // Laying up: decided on arriving at the end of the line; where it parks (empty to stay at the
        // station), and whether it's there.
        public bool LayingUp { get => _p["layingUp"].BoolValue; set => _p["layingUp"] = Value.Bool(value); }
        public string ParkSpot { get => _p["parkSpot"].StringValue ?? ""; set => _p["parkSpot"] = Value.String(value ?? ""); }
        public bool ParkedUp { get => _p["parkedUp"].BoolValue; set => _p["parkedUp"] = Value.Bool(value); }
        public string ParkedAt { get => _p["parkedAt"].StringValue ?? ""; set => _p["parkedAt"] = Value.String(value ?? ""); }

        // The last waypoint Conductor gave the Auto Engineer, to tell if something else changes it.
        public string Sent { get => _p["sent"].StringValue ?? ""; set => _p["sent"] = Value.String(value ?? ""); }

        // When the current phase began, in game seconds.
        public double Since { get => _p["since"].FloatValue; set => _p["since"] = Value.Float((float)value); }

        // What the train is doing, for the window and the Car tab.
        public string Status { get => _p["status"].StringValue ?? ""; set => _p["status"] = Value.String(value ?? ""); }

        private static IEnumerable<string> Split(string s, char by) =>
            string.IsNullOrEmpty(s) ? Enumerable.Empty<string>() : s.Split(by).Where(x => x.Length > 0);
    }
}
