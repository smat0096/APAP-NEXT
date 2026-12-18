using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia.Farm;

public enum FarmStep { Running, Done, Shiny, Failed }

/// <summary>What the engine does once a mount, a landing, a fight or a recovery has finished.</summary>
internal enum Next { Line, FightOnTheWay, FightHere, RecoveryClimb }

/// <summary>
/// Runs one farm line. It starts at the first point, mounts, flies the remaining points and clears
/// each combat point, and stops at the first confirmed special kibo. One Step handles one frame;
/// routines that used to sleep are carried across steps by a script, so nothing here blocks.
/// </summary>
public sealed partial class FarmEngine : IDisposable
{
    private enum Mode { Origin, Travel, Mount, Land, Recover, Fight, Climb }
    private enum MountPhase { Check, Verify, Settled, AfterEscape, Confirm, LongHold, LongProbe }
    private enum LandPhase { Watch, Settle }

    private readonly GameSession _game;
    private readonly Positioning _position;
    private readonly Settings _bindings;
    private readonly string[] _party;
    private readonly FarmSettings _settings;
    private readonly FarmVision _vision;
    private readonly FarmKeys _keys;
    private readonly ActionScript _script = new();
    private readonly FarmSteering _steering;
    private readonly TurnCalibration _calibration;
    private int _turnDx;
    private double _turnFrom, _loggedPpd;
    private long _turnLastAt;
    private readonly AngleSmoother _smoother = new();
    private readonly StuckDetector _stuck = new();
    private readonly FarmWaypoint[] _points;
    private readonly HashSet<int> _cleared = [];

    private Mode _mode;
    private long _seen = -1;
    private bool _located, _flying, _combo, _plateSeen;
    private WorldPoint _here;
    private WorldPoint? _lastHere;
    private double? _yaw;
    private Target? _bar;
    private Target[] _plates = [];
    private PixelRect _content;

    private bool _airborne, _landed;
    private int _notFlyingStreak, _aggroStreak, _earlyStreak, _lostStreak;
    private bool _lostLogged;
    private long _lostGraceMs, _mountRetryAt, _combatCooldownUntil, _flightDashAt, _scanSwitchAt;
    private bool _slotTwo;
    private int _cruiseClimbMs;
    // Height is never measured. It is taken from the last point dealt with and compared with the
    // heights recorded ahead, which decides how long to climb before setting off.
    private double? _lastHeight, _launchHeight, _plannedPeak;
    private bool _descended;
    private readonly Queue<long> _climbDashes = new();
    private long _climbUntil, _climbStartedAt;
    private bool _climbInFlight;

    private WorldPoint? _previous;
    private double? _trusted;
    private double? _previousYaw;
    private int _glitchStreak, _cameraLockStreak, _appliedDx;
    private long _pointStartedAt, _lastTickAt;
    private double _pointStartDistance;
    private int _index = 1;

    private MountPhase _mountPhase;
    private Next _mountNext;
    private int _mountAttempt, _longAttempt, _probes;
    private bool _longDone, _fromLong;
    private long _mountAt, _mountStartedAt, _lostTickAt;

    private LandPhase _landPhase;
    private Next _landNext;
    private int _landTries, _landZone;
    private Target? _landTarget;
    private long _landAt;

    private StuckSeverity _severity;
    private bool _remount;
    private long _recoveryStartedAt;

    /// <param name="start">Where the teleport in front of the line lands. The engine waits there for a measured position.</param>
    /// <param name="departure">The route's first point. Its teleport entrance and name are used to get there.</param>
    /// <exception cref="DataError">A line needs its start and at least one point to fly to.</exception>
    public FarmEngine(GameSession game, Settings bindings, IReadOnlyList<FarmWaypoint> points, WorldPoint? start,
        Waypoint? departure = null)
    {
        if (points.Count < 2) throw new DataError("farmShiny.lineTooShort");
        _game = game;
        _vision = new FarmVision(game.Settings.GameLocale);
        _bindings = bindings;
        _party = bindings.PartyKeys.Split(',');
        _settings = new FarmSettings();
        _keys = new FarmKeys(bindings.Bindings);
        _steering = new FarmSteering(_settings);
        // The estimate is the one the host keeps for this game and input channel. Every line, and the patrol
        // before it, learn into the same one, and the next launch starts from it.
        _calibration = game.Calibration;
        _points = [.. points];
        _lastHeight = _points[1].HeightM;
        _position = new Positioning(game);
        _position.Reset(start, departure: departure);
    }

    /// <summary>Points already dealt with. The first point is the start, so the count begins with the first flight.</summary>
    public int Index => _index - 1;
    // Where this line's goals start counting when it is one of several run one after another.
    public int GoalOffset { get; init; }
    public int Count => Math.Max(0, _points.Length - 1);
    public int SpotsCleared { get; private set; }
    public int SpotsSkipped { get; private set; }

    /// <summary>Set when the line stopped on a confirmed special kibo, with the last measured position.</summary>
    public SpecialHit? Shiny { get; private set; }
    public WorldPoint? ShinyAt { get; private set; }

    /// <summary>A confirmed special kibo: the frame it was seen on, the hit and the measured position.</summary>
    public event Action<Frame, SpecialHit, WorldPoint?>? SpecialFound;
    /// <summary>A mount that was given up, with the frame the failure was seen on.</summary>
    public event Action<Frame>? MountFailure;
    /// <summary>The position of a combat point that has been cleared of mobs.</summary>
    public event Action<WorldPoint>? SpotCleared;
    private Frame? _picture;

    public async ValueTask<FarmStep> Step(Frame? frame, RunContext run, CancellationToken token)
    {
        var scene = await _game.ObserveAsync(frame, run, token, seekMap: _position.InMap,
            inTransit: _position.InTransit(run.NowMs), bossDetail: _position.ReadingBoss).ConfigureAwait(false);
        if (frame is null || scene is null)
        {
            // The session is handling a menu, a popup, a lost window or a loading screen, and has released the keys.
            _script.Clear();
            _keys.Forget();
            _vision.ResetConfirm();
            return FarmStep.Running;
        }
        _picture = frame;
        long now = run.NowMs;
        _content = frame.Content;
        if (frame.Sequence != _seen)
        {
            _seen = frame.Sequence;
            _plateSeen = false;
            if (_vision.Prepare(frame) && _vision.Watch() is { Detected: true } hit) return Found(run, hit);
        }
        _flying = scene.Flying;
        _yaw = scene.CameraDeg ?? scene.HeadingDeg;
        if (_mode is Mode.Travel or Mode.Fight)
        {
            var picture = _vision.Frame1080;
            _combo = picture is not null && ComboLabel.Visible(picture, _vision.Templates);
            Target[] bars = picture is null ? [] : EnemyBars.Detect(picture);
            _bar = bars.Length > 0 ? bars[0] : null;
        }
        var state = _position.Observe(frame, scene, run, token);
        if (state == LocationState.Unavailable) return Failed(run, "nav.locationFailed");
        _located = state == LocationState.Measured;
        if (_located) _lastHere = _here = _position.Position;
        run.Update(run.Live with { GoalIndex = GoalOffset + Math.Min(Index, Count),
            Target = _index < _points.Length ? _points[_index].Position : null });
        return _mode switch
        {
            Mode.Origin => Origin(run, scene, now),
            Mode.Travel => Travel(run, now),
            Mode.Mount => Mount(run, now),
            Mode.Land => Land(run, now),
            Mode.Recover => Recover(run, now),
            Mode.Climb => Climb(run, now),
            _ => Fight(run, now),
        };
    }

    private FarmStep Origin(RunContext run, Scene scene, long now)
    {
        if (!_located || scene.Page != "ap.world" || _position.InMap || _position.InTransit(now)) return FarmStep.Running;
        if (_here.DistanceTo(_points[0].Position) > _points[0].ToleranceM) return Failed(run, "nav.originFar");
        // The line opens on the first party slot.
        _script.Add(Tap(_party[0], 45), 150);
        StartMount(run, now, Next.Line);
        return FarmStep.Running;
    }

    private FarmStep Travel(RunContext run, long now)
    {
        if (_script.Tick(now, run)) return FarmStep.Running;
        // Fighting blocks a takeoff; the line then continues on foot until the fight is over.
        if (!_landed && !_airborne && now >= _mountRetryAt && !_combo && _aggroStreak < 2)
        {
            StartMount(run, now, Next.Line);
            return FarmStep.Running;
        }
        var point = _points[_index];
        var (peak, along, _) = FarmPath.FlightProfile(_points, _index, _lastHere);
        if (_airborne && peak is { } high && _plannedPeak is { } planned && high - planned >= 3)
        {
            double rise = high - planned, reach = along > 1 ? along : 60;
            if (rise >= 18 && rise / Math.Max(18, reach) >= 0.35)
            {
                // A steep step of 18 m or more is climbed on the spot before the line goes on.
                run.Status("farmShiny.climb");
                var climb = FarmPath.PlanClimb(_settings, planned, high, 0.35, reach);
                _cruiseClimbMs = Math.Max(_cruiseClimbMs, (int)Math.Round(climb.CruiseS * 1000));
                _plannedPeak = high;
                _climbInFlight = true;
                _keys.Stop(run);
                return StartClimb(run, now, climb);
            }
            // A lower step is climbed while flying on.
            _cruiseClimbMs = Math.Min(5000, _cruiseClimbMs + (int)Math.Round(
                Math.Clamp((rise + 4) / Math.Max(2.5, _settings.CruiseClimbMps), 0.5, 4.5) * 1000));
            _plannedPeak = high;
        }
        if (!_located) return Lost(run, now);
        _lostStreak = 0;
        _lostTickAt = now;
        // Four frames without the flight keys mean the mount is gone: continue on the ground.
        if (_airborne && !_flying && ++_notFlyingStreak >= 4)
        {
            run.Log.Add("farmShiny.mountLost");
            FirstSlot(now, 0);
            _airborne = false;
            _cruiseClimbMs = 0;
            _notFlyingStreak = 0;
        }
        else if (_flying) _notFlyingStreak = 0;
        bool uncleared = point.Combat && !_cleared.Contains(_index);
        var target = point.Position;
        double distance = _here.DistanceTo(target);

        // A fight on the way: the combo counter shows one, or a nameplate stands close to a combat point.
        if (now >= _combatCooldownUntil)
        {
            int zone = FarmPath.NearestCombatZone(_points, _index, _here, _settings.EarlyEngageRadiusM);
            _aggroStreak = _bar is not null ? _aggroStreak + 1 : 0;
            bool aggro = _combo, early = false;
            var engage = _bar;
            // Nameplates are the costliest check: they are only read on the ground, near a combat point.
            // The first plate is the one nearest to the screen centre, so it alone tells whether any lies in the band.
            if (!aggro && !_airborne && zone >= 0 && Plates() is [{ } mob, ..] && mob.CenterX is >= 300 and <= 1620)
            {
                _earlyStreak++;
                if ((mob.Scale >= 0.72 && mob.Score >= 0.7) || _earlyStreak >= 2)
                {
                    early = true;
                    engage = mob;
                }
            }
            else _earlyStreak = 0;
            if (aggro || early)
            {
                _earlyStreak = _aggroStreak = 0;
                run.Status(aggro ? "farmShiny.aggro" : "farmShiny.engage");
                if (_airborne) StartLand(run, now, Next.FightOnTheWay, engage, zone);
                else StartFight(run, now, zone >= 0 ? _points[zone].Position : _here, engage, true);
                return FarmStep.Running;
            }
        }

        double arrival = FarmPath.ArrivalRadius(point, _airborne, _landed, _settings);
        bool transit = !point.Combat && _index + 1 < _points.Length;
        bool reached = transit ? FarmPath.ShouldAdvanceTransit(_here, point, _points[_index + 1], _airborne) : distance <= arrival;
        if (reached)
        {
            if (!uncleared)
            {
                if (transit) run.Status("farmShiny.pass");
                return Advance(run, now);
            }
            if (_airborne)
            {
                run.Status("farmShiny.landing");
                StartLand(run, now, Next.FightHere, null, _index);
            }
            else
            {
                run.Status("farmShiny.spot");
                StartFight(run, now, target, null, false);
            }
            return FarmStep.Running;
        }
        double timeout = FarmPath.EffectiveTimeout(point.TimeoutS, Math.Max(_pointStartDistance, distance));
        if (now - _pointStartedAt > timeout * 1000)
        {
            if (uncleared) SpotsSkipped++;
            run.Log.Add("farmShiny.pointTimeout", $"{distance:F0}");
            run.Status("farmShiny.pointTimeout");
            return Advance(run, now, false);
        }

        // Steering. A camera that ignored a large turn for four frames is locked; a middle click frees it.
        double dt = Math.Max(0.02, (now - _lastTickAt) / 1000.0);
        _lastTickAt = now;
        if (!_airborne && _yaw is { } raw && _previousYaw is { } before && Math.Abs(_appliedDx) >= 180)
        {
            if (Math.Abs(Geometry.Turn(before, raw)) >= 1.5) _cameraLockStreak = 0;
            else if (++_cameraLockStreak >= 4)
            {
                _cameraLockStreak = 0;
                run.Log.Add("farmShiny.cameraLocked", _appliedDx.ToString());
                run.Send(new(InputKind.Press, "middle", 55));
                _script.Wait(80);
                return FarmStep.Running;
            }
        }
        else _cameraLockStreak = 0;
        _previousYaw = _yaw;
        bool holdingForward = true;
        double yawError = 0;
        double? fused = FarmPath.FuseYaw(_yaw, _trusted, _previous, _here, _keys.Forward, _airborne, _appliedDx,
            _glitchStreak, out bool glitch);
        _glitchStreak = glitch ? _glitchStreak + 1 : 0;
        if (fused is { } trusted) _trusted = trusted;
        _previous = _here;
        // Pixels per degree are not assumed. Turns of one direction are summed until they pause, then
        // compared with the rotation the compass shows for them, once the camera has had time to follow.
        if (_turnDx != 0 && now - _turnLastAt >= 200)
        {
            if (fused is { } turned && _calibration.Observe(_turnDx, Geometry.Turn(_turnFrom, turned)) &&
                Math.Abs(_calibration.PixelsPerDegree - _loggedPpd) >= 0.5)
                run.Log.Add("farmShiny.yawCalibrated", (_loggedPpd = _calibration.PixelsPerDegree).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            _turnDx = 0;
        }
        _appliedDx = 0;
        if (fused is { } smooth)
        {
            var command = _steering.Compute(_here, target, _smoother.Update(smooth), dt, _calibration.PixelsPerDegree);
            yawError = command.YawErrorDeg;
            if (command.MouseDx != 0)
            {
                _appliedDx = Math.Clamp(command.MouseDx, -420, 420);
                run.Send(new(InputKind.Turn, Value: _appliedDx));
            }
            holdingForward = command.Forward;
            if (_turnDx == 0 && fused is { } start) _turnFrom = start;
            _turnDx += _appliedDx;
            _turnLastAt = now;
        }
        _keys.Move(run, holdingForward, !_airborne && !_landed && _settings.AlwaysSprint);
        bool climbing = _airborne && holdingForward && _cruiseClimbMs > 0;
        _keys.SetClimb(run, climbing);
        if (climbing) _cruiseClimbMs = Math.Max(0, _cruiseClimbMs - (int)(dt * 1000));

        // Far from the flight target the party slot alternates to trigger the mount radar.
        if (_airborne && !_keys.Climb && now - _scanSwitchAt >= (long)(_settings.FlightScanSwitchIntervalS * 1000))
        {
            double toTarget = Math.Max(distance, _here.DistanceTo(_points[FarmPath.ChainEnd(_points, _index)].Position));
            switch (FarmPath.FlightScanSlot(_slotTwo, toTarget, _settings.FlightScanStopDistanceM))
            {
                case 1:
                    run.Send(Tap(_party[0], 45));
                    _slotTwo = false;
                    _scanSwitchAt = now;
                    break;
                case 2:
                    run.Send(Tap(_party[Math.Min(1, _party.Length - 1)], 45));
                    _slotTwo = true;
                    _scanSwitchAt = now;
                    break;
            }
        }
        // A dash is spent once the turn is settled and the flight has lasted over a second.
        if (_airborne && holdingForward && !_keys.Climb && Math.Abs(yawError) <= 18 && distance > arrival + 28 &&
            _stuck.ConsecutiveRecoveries == 0 && _keys.ForwardHeldMs(run) >= 1200 &&
            now - _flightDashAt >= (long)(_settings.FlightDashCooldownS * 1000))
        {
            run.Send(Tap("sprint", 65));
            _flightDashAt = now;
        }
        // A combat point well below the takeoff height: lose height first, so the landing is short.
        if (_airborne && uncleared && !_descended && distance <= 26 && distance > arrival + 2 &&
            _launchHeight is { } from && point.HeightM is { } to && from - to >= 8)
        {
            _descended = true;
            _keys.SetClimb(run, false);
            _cruiseClimbMs = 0;
            run.Status("farmShiny.approachDescend");
            run.Send(Hold("descend", (int)Math.Round(FarmPath.Descent(from - to) * 1000)));
            _lastTickAt = now;
            return FarmStep.Running;
        }
        var severity = _stuck.Update(_here, holdingForward, now / 1000.0, distance);
        if (severity != StuckSeverity.None)
        {
            StartRecovery(run, now, severity, holdingForward);
            return FarmStep.Running;
        }
        run.Status(_airborne ? "farmShiny.fly" : "farmShiny.run");
        return FarmStep.Running;
    }

    private FarmStep Lost(RunContext run, long now)
    {
        _lostStreak++;
        if (_lostStreak >= 12 && !_lostLogged)
        {
            _lostLogged = true;
            run.Log.Add("farmShiny.locationLost", _lostStreak.ToString());
        }
        _keys.Stop(run);
        // Eight frames may clear by themselves; after that a short step forward brings the minimap back.
        if (_lostStreak >= 8)
        {
            run.Status("farmShiny.locationNudge");
            _script.Add(Hold("forward", 340), 340);
            _lostStreak = 0;
        }
        // The first twelve seconds of a loss do not count against the point's time limit.
        if (_lostGraceMs < 12000)
        {
            long credit = Math.Min(Math.Max(0, now - _lostTickAt), 12000 - _lostGraceMs);
            _pointStartedAt += credit;
            _lostGraceMs += credit;
        }
        _lostTickAt = now;
        return FarmStep.Running;
    }

    private FarmStep Advance(RunContext run, long now, bool passed = true)
    {
        // A point that was dealt with is where the line's height is now assumed to be.
        if (passed && _points[_index].HeightM is { } height) _lastHeight = height;
        _index++;
        if (_index >= _points.Length)
        {
            run.Release();
            _keys.Forget();
            run.Status("farmShiny.lineDone");
            return FarmStep.Done;
        }
        ResetPoint(now);
        return FarmStep.Running;
    }

    private void ResetPoint(long now)
    {
        _pointStartedAt = now;
        _pointStartDistance = _lastHere is { } here ? here.DistanceTo(_points[_index].Position) : 0;
        _stuck.Reset();
        _landed = _descended = false;
        if (!_airborne) _cruiseClimbMs = 0;
        ResetSteering();
        _lostGraceMs = 0;
        _lostLogged = false;
        _mountRetryAt = 0;
    }

    private void ResetSteering()
    {
        _steering.Reset();
        _smoother.Reset();
        _glitchStreak = 0;
        _cameraLockStreak = 0;
        _previousYaw = null;
        _appliedDx = 0;
        _previous = null;
        _trusted = null;
    }

    // ---- Recovery ----

    private void StartRecovery(RunContext run, long now, StuckSeverity severity, bool holdingForward)
    {
        (_mode, _severity, _recoveryStartedAt) = (Mode.Recover, severity, now);
        _script.Clear();
        if (_airborne)
        {
            run.Release();
            _keys.Forget();
            _cruiseClimbMs = 0;
            _flightDashAt = now;
            int attempt = _stuck.ConsecutiveRecoveries;
            run.Status(!holdingForward ? "farmShiny.stuckTurn" : attempt <= 2 ? "farmShiny.stuckFlight" : "farmShiny.stuckFlightSide");
            // From the third blocked flight on the escape sidesteps, to the left on every second point of the line.
            // Point 0 is the start, so the line's points are the even indices here.
            var routine = holdingForward ? RecoveryLadder.Flight(attempt, _index % 2 == 0) : RecoveryLadder.TurnStall();
            Play(routine);
            return;
        }
        if (severity == StuckSeverity.Mild)
        {
            run.Status("farmShiny.stuckGround");
            _keys.Move(run, true, false);
            Play(RecoveryLadder.Ground(severity));
            return;
        }
        _keys.Stop(run);
        if (!_landed)
        {
            // The jump did not get through: back off and take to the air instead.
            run.Status("farmShiny.stuckRemount");
            _script.Add(Hold("backward", (int)(RecoveryLadder.MountRetryBackS * 1000)), (int)(RecoveryLadder.MountRetryBackS * 1000));
            _remount = true;
            return;
        }
        run.Status("farmShiny.stuckGroundHard");
        _keys.Move(run, true, false);
        Play(RecoveryLadder.Ground(severity));
    }

    private void Play(RecoveryRoutine routine) => _script.Play(routine, new(Hold, Tap, Drop));

    private FarmStep Recover(RunContext run, long now)
    {
        _keys.Refresh(run);
        if (_script.Tick(now, run)) return FarmStep.Running;
        if (_remount)
        {
            _remount = false;
            StartMount(run, now, Next.RecoveryClimb);
            return FarmStep.Running;
        }
        _mode = Mode.Travel;
        _lastTickAt = now;
        // Four blocked recoveries in the air, or a severe one on the ground, give the point up.
        if (RecoveryLadder.SkipsWaypoint(_airborne, _severity, _stuck.ConsecutiveRecoveries))
        {
            SpotsSkipped++;
            run.Log.Add("farmShiny.stuckSkip", (_index + 1).ToString());
            return Advance(run, now);
        }
        _stuck.RecoveryCompleted();
        ResetSteering();
        _pointStartedAt += now - _recoveryStartedAt;
        return FarmStep.Running;
    }

    // ---- Shared ----

    /// <summary>The nameplates of the current frame, the one nearest to the screen centre first.</summary>
    private Target[] Plates()
    {
        if (!_plateSeen)
        {
            _plateSeen = true;
            var picture = _vision.Frame1080;
            _plates = picture is null || !_vision.NameplatesAvailable ? [] : Nameplates.Detect(picture, _vision.Templates);
        }
        return _plates;
    }

    private FarmStep Found(RunContext run, SpecialHit hit)
    {
        run.Release();
        _script.Clear();
        _keys.Forget();
        Shiny = hit;
        ShinyAt = _lastHere;
        run.Log.Add(hit.Channel, hit.Confidence.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        run.Status(hit.Channel);
        if (_picture is { } picture) SpecialFound?.Invoke(picture, hit, _lastHere);
        return FarmStep.Shiny;
    }

    private FarmStep Failed(RunContext run, string key)
    {
        run.Release();
        _script.Clear();
        _keys.Forget();
        run.Fail(key);
        return FarmStep.Failed;
    }

    private InputAction Tap(string key, int holdMs) => new(InputKind.Tap, _bindings.Bindings[key], holdMs);
    private InputAction Hold(string key, int holdMs) => new(InputKind.Hold, _bindings.Bindings[key], holdMs);
    private InputAction Drop(string key) => new(InputKind.Release, _bindings.Bindings[key]);

    public void Dispose() => _vision.Dispose();
}
