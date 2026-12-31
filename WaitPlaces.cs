using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.NPCs.Behaviour;
using Il2CppScheduleOne.ObjectScripts;
using MelonLoader;
using UnityEngine;
using UnityEngine.AI;

namespace StayInside;

/// <summary>
/// Lets idle workers wait beside the place of their next job, or at their own locker, instead of outside. Each worker's
/// waiting behaviour points to the place to wait at; this gives it a place of its own inside, and puts the game's back when
/// that is not possible. The game still decides when a worker is idle, walks it there and turns it, and gives out the jobs.
/// Workers who cannot get to their spot, or stand too close to another, get another spot, their locker, or go outside. Those whose next job is unknown stay where they are.
/// Host only.
/// </summary>
internal sealed class WaitPlaces
{
    /// <summary>Each look only takes the workers whose turn it is: once a second each, and at once when they become idle.</summary>
    public const float LookEvery = 0.25f;

    private enum At { Outside, Locker, Job }

    private sealed class Worker
    {
        public Employee Employee;
        public IdleBehaviour Waiting;
        /// <summary>Outside is the game's own place, Own the one that this mod moves around.</summary>
        public Transform Outside, Own;
        public At Where;
        public float NextLook;
        public bool WasIdle;
        public int Home;
        public Vector3 HomeAt, HomeForward;
        public float RetryAt;
        public Vector3 LastAt;
        public int StoodStill, Nudges;
        /// <summary>Spots that the worker did not get to, at its locker or at the place it waits for.</summary>
        public readonly List<WaitRules.Spot> Failed = new();
        /// <summary>The place whose next job it waits for, and the places without a spot for it until some time.</summary>
        public readonly NextJob.Choice Choice = new();
        public long SpotFor;
        public readonly Dictionary<long, float> NoSpot = new();
        public bool Seen;

        public bool UsesOwn => Own != null && Waiting.IdlePoint == Own;
    }

    private readonly MelonLogger.Instance _log;
    private readonly Dictionary<int, Worker> _workers = new();
    private readonly List<int> _gone = new();
    private readonly List<(long Place, float Eta)> _jobs = new();
    private readonly List<(long Place, float Eta, float Away)> _places = new();
    private WorkReader _work;
    private float _readAt = -1f;
    private bool _cannotPredict, _readable, _noWays;
    private int _errors, _wayErrors;
    private NavMeshPath _way;

    public WaitPlaces(MelonLogger.Instance log) => _log = log;

    /// <summary>For the test: the place this worker waits at, or waited at until it started to work, and when it expects a job there. 0 if none.</summary>
    internal (long Place, float Eta) Predicted(Employee employee) =>
        _workers.TryGetValue(employee.GetInstanceID(), out var w) && w.Where == At.Job ? (w.Choice.Place, w.Choice.Eta) : (0, NextJob.Never);

    /// <summary>For the test.</summary>
    internal WorkReader Work => _work;
    internal bool Predicting => !_cannotPredict;

    /// <summary>Four times a second while the host is in a loaded save.</summary>
    public void Look(float now, bool nextJob)
    {
        if (!NetworkSingleton<EmployeeManager>.InstanceExists) return;
        foreach (var w in _workers.Values) w.Seen = false;
        var all = NetworkSingleton<EmployeeManager>.Instance.AllEmployees;
        for (var i = 0; i < all.Count; i++)
        {
            var employee = all[i];
            if (employee == null || employee.Fired || employee.WaitOutside == null) continue;
            var id = employee.GetInstanceID();
            if (!_workers.TryGetValue(id, out var w)) _workers[id] = w = new Worker { Employee = employee, Waiting = employee.WaitOutside, NextLook = now + i % 4 * LookEvery };
            w.Seen = true;
            var idle = w.Waiting.Active;
            if (now < w.NextLook && (idle == w.WasIdle || !idle)) continue;
            w.NextLook = now + 1f;
            if (idle && !w.WasIdle)
            {
                w.Choice.Clear();
                w.Nudges = 0;
            }
            w.WasIdle = idle;
            Look(w, now, idle, nextJob);
        }
        _gone.Clear();
        foreach (var (id, w) in _workers) if (!w.Seen) _gone.Add(id);
        foreach (var id in _gone)
        {
            Release(_workers[id]);
            _workers.Remove(id);
        }
    }

    /// <summary>Everybody back to the game's own places.</summary>
    public void Stop()
    {
        foreach (var w in _workers.Values) Release(w);
        _workers.Clear();
        _work = null;
    }

    private void Look(Worker w, float now, bool idle, bool nextJob)
    {
        // The game sets this again when a worker is moved to another property.
        if (!w.UsesOwn) (w.Outside, w.Where) = (w.Waiting.IdlePoint, At.Outside);

        var home = HomeOf(w.Employee);
        var changed = false;
        if (home != null)
        {
            var at = home.transform.position;
            var forward = home.transform.forward;
            changed = w.Home != home.GetInstanceID() || w.HomeAt != at || w.HomeForward != forward;
            (w.Home, w.HomeAt, w.HomeForward) = (home.GetInstanceID(), at, forward);
            if (changed) w.Failed.Clear();
        }
        else w.Home = 0;

        var arrived = Arrived(w);
        var stuck = false;
        if (w.UsesOwn && idle && !arrived && w.Employee.Movement.CanMove)
        {
            var at = w.Employee.Movement.FootPosition;
            w.StoodStill = (at - w.LastAt).sqrMagnitude < 0.04f ? w.StoodStill + 1 : 0;
            w.LastAt = at;
            stuck = w.StoodStill >= WaitRules.StuckLooks;
        }
        else w.StoodStill = 0;
        var crowded = arrived && Crowded(w);

        // Places for the next job are only chosen while idle, so a working worker keeps its last one.
        if (nextJob && !idle && w.Where == At.Job) return;
        if (nextJob && idle && home != null && AtNextJob(w, now, arrived, stuck, crowded)) return;

        // Coming from a job's place, it needs a spot at the locker now.
        var fromJob = w.Where == At.Job;
        switch (WaitRules.Next(home != null, w.UsesOwn, changed || fromJob, idle, arrived, now >= w.RetryAt, stuck, crowded))
        {
            case WaitRules.Step.GoOutside:
                GoOutside(w);
                break;
            case WaitRules.Step.FindSpot:
                if (fromJob) (w.Choice.Place, w.SpotFor) = (0, 0);
                if (fromJob) w.Failed.Clear();
                else if (stuck && !changed) w.Failed.Add(Spot(w.Own.position));
                FindSpot(w, home, now);
                break;
            case WaitRules.Step.CheckWay:
                if (Reach(w, Spot(w.Own.position)) is not { } end || !end.Near(Spot(w.Own.position), WaitRules.Beside)) FindSpot(w, home, now);
                break;
        }
    }

    private static WaitRules.Spot Spot(Vector3 v) => new(v.x, v.y, v.z);

    private static bool Arrived(Worker w) =>
        w.UsesOwn && (w.Employee.Movement.FootPosition - w.Own.position).sqrMagnitude < WaitRules.Arrived * WaitRules.Arrived;

    private static bool Stands(Worker w) => w.Waiting != null && w.Waiting.Active && Arrived(w) && !w.Employee.Movement.IsMoving;

    /// <summary>
    /// Whether it stands so close to another waiting worker that they touch. That can happen because the game counts a
    /// worker as arrived within 1 m, and does not walk one that became idle that close to its spot.
    /// </summary>
    private bool Crowded(Worker w)
    {
        if (!Stands(w)) return false;
        var at = Spot(w.Employee.Movement.FootPosition);
        foreach (var other in _workers.Values)
            if (other != w && other.Seen && Stands(other) && at.Near(Spot(other.Employee.Movement.FootPosition), WaitRules.Body)) return true;
        return false;
    }

    /// <summary>
    /// Where the worker's path to this place would end. Asking CanGetTo is not enough: it also says yes to places that are
    /// up to 1 m from the walkable floor, and there the worker never counts as arrived.
    /// </summary>
    private static WaitRules.Spot? Reach(Worker w, WaitRules.Spot to) =>
        w.Employee.Movement.GetClosestReachablePoint(new Vector3(to.X, to.Y, to.Z), out var end) ? Spot(end) : null;

    private static EmployeeHome HomeOf(Employee employee)
    {
        try
        {
            return employee.GetHome();
        }
        catch (Exception)
        {
            return null; // the worker's settings do not exist yet, just after it appears
        }
    }

    // ---- The next job

    /// <summary>
    /// Sends the worker to the place of its next job, or keeps it where it is while the next job is unknown. False if it
    /// should go to its locker: unpaid, the day is over, nothing assigned, or no room at any of its places.
    /// </summary>
    private bool AtNextJob(Worker w, float now, bool arrived, bool stuck, bool crowded)
    {
        if (_cannotPredict || !w.Employee.CanWork()) return false;
        // The machines could not be read this time.
        if (MayPredict(w, now) is not { } hasPlace) return w.Where == At.Job && !_cannotPredict;
        if (!hasPlace) return false;
        for (var tries = 0; tries < 3; tries++)
        {
            var place = w.Choice.Place;
            if (w.Where == At.Job && w.SpotFor == place)
            {
                if (MayKeepSpot(w, arrived, stuck, crowded))
                {
                    w.Choice.Settle(now);
                    return true;
                }
            }
            else w.Failed.Clear();
            if (TryUseBeside(w, place))
            {
                w.Choice.Settle(now);
                return true;
            }
            // No room beside it: the next best place.
            w.NoSpot[place] = now + 3 * WaitRules.RetrySeconds;
            w.Failed.Clear();
            w.Choice.Place = 0;
            if (MayPredict(w, now) != true) return false;
        }
        return true; // the other places at the next look
    }

    /// <summary>Whether its spot beside its place is still good. One that is in the way there is sent to its spot first.</summary>
    private bool MayKeepSpot(Worker w, bool arrived, bool stuck, bool crowded)
    {
        // On the way there: the game teleports a worker who fails five times, so notice a blocked way before that.
        var blocked = !arrived && (Reach(w, Spot(w.Own.position)) is not { } end || !end.Near(Spot(w.Own.position), WaitRules.Beside));
        if (stuck) w.Failed.Add(Spot(w.Own.position));
        if (stuck || crowded || blocked) return false;
        var aside = arrived && Stands(w) ? WaitRules.StepAside(Spot(w.Employee.Movement.FootPosition), AccessNear(w.Own.position), w.Nudges) : WaitRules.Aside.Stay;
        if (aside == WaitRules.Aside.WalkToSpot)
        {
            w.Nudges++;
            Walk(w);
        }
        if (aside != WaitRules.Aside.AnotherSpot) return true;
        w.Failed.Add(Spot(w.Own.position));
        return false;
    }

    /// <summary>Whether it has a place to wait at. Null if that could not be found out.</summary>
    private bool? MayPredict(Worker w, float now)
    {
        try
        {
            return Predict(w, now);
        }
        catch (Exception e)
        {
            // Something is missing after a game update, or has gone wrong for 10 seconds. Something just built may only need a moment.
            if (e is not (MissingMemberException or TypeLoadException) && ++_errors < 10) return null;
            _cannotPredict = true;
            _log.Warning($"Predicting the next job: turned off until the next launch because of an error. Idle workers wait at their lockers. {e}");
            return null;
        }
    }

    /// <summary>In a method of its own, so that something missing after a game update is noticed here and not while the mod loads.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool? Predict(Worker w, float now)
    {
        if (_work == null || now >= _readAt + 0.9f || now < _readAt)
        {
            (_work, _readAt, _readable) = (_work ?? new WorkReader(), now, false);
            _work.Read(NetworkSingleton<EmployeeManager>.Instance.AllEmployees, Time.time);
            (_readable, _errors) = (true, 0);
        }
        if (!_readable || _work.JobsOf(w.Employee) is not { } jobs) return null;
        _jobs.Clear();
        foreach (var job in jobs)
            if (_work.Find(job.Place) != null && !(w.NoSpot.TryGetValue(job.Place, out var until) && now < until)) _jobs.Add((job.Place, _work.Eta(job)));
        NextJob.Choose(w.Choice, _jobs, now);
        if (w.Choice.Place != 0) return true;
        _places.Clear();
        var at = w.Employee.Movement.FootPosition;
        foreach (var (place, eta) in _jobs) _places.Add((place, eta, (_work.Find(place).Middle - at).magnitude));
        NextJob.ChooseWithoutPrediction(w.Choice, _places, now);
        return w.Choice.Place != 0;
    }

    private WaitRules.Spot[] AccessNear(Vector3 at)
    {
        var near = new List<WaitRules.Spot>();
        foreach (var place in _work.Places)
            foreach (var point in place.Access)
                if (point != null && (point.position - at).sqrMagnitude < 25f) near.Add(Spot(point.position));
        return near.ToArray();
    }

    private bool TryUseBeside(Worker w, long place)
    {
        var target = _work.Find(place);
        var property = w.Employee.AssignedProperty;
        if (target == null || property == null) return false;
        var feet = Spot(w.Employee.Movement.FootPosition);
        var points = WaitRules.OnThisSide(Fronts(target.Access, target.Middle), p => WayLength(w, feet, p.At));
        // The game sends the worker to the nearest access point that it can get to, which may be another one.
        float? Way(WaitRules.Spot s, WaitRules.Front p) =>
            WayLength(w, s, p.At) is { } a && WayToWork(w, s, target) is { } b ? Math.Max(a, b) : null;
        // Settled for good only if the walk to the spot really ends there: the game treats places within 1 m as the same.
        WaitRules.Spot? Inside(WaitRules.Spot s) =>
            Reach(w, s) is { } end && property.DoBoundsContainPoint(new Vector3(end.X, end.Y, end.Z)) && Reach(w, end) is { } again && again.Near(end, 0.3f) ? end : null;
        if (!WaitRules.PickBeside(points, Taken(w), AccessNear(target.Middle), Inside, Way, out var spot, out _)) return false;
        w.SpotFor = place;
        w.Nudges = 0;
        Use(w, At.Job, spot, new Vector3(target.Middle.x - spot.X, 0f, target.Middle.z - spot.Z));
        return true;
    }

    /// <summary>For the test: the walk from here to where the game sends this worker for a job at this place. Null if unknown.</summary>
    internal float? WayToWork(Employee employee, Vector3 from, long place) =>
        _workers.TryGetValue(employee.GetInstanceID(), out var w) && _work?.Find(place) is { } target ? WayToWork(w, Spot(from), target) : null;

    private float? WayToWork(Worker w, WaitRules.Spot from, WorkReader.Place target)
    {
        var points = new List<WaitRules.Spot>();
        foreach (var point in target.Access)
            if (point != null && (w.Employee.AssignedProperty == null || w.Employee.AssignedProperty.DoBoundsContainPoint(point.position))) points.Add(Spot(point.position));
        points.Sort((a, b) => a.Squared(from).CompareTo(b.Squared(from)));
        foreach (var point in points)
        {
            var length = WayLength(w, from, point);
            if (length != float.PositiveInfinity) return length;
        }
        return null;
    }

    /// <summary>
    /// How far the worker walks from here to there: infinite if it cannot get there, null if that could not be found out.
    /// Only asked while a spot is chosen.
    /// </summary>
    private float? WayLength(Worker w, WaitRules.Spot from, WaitRules.Spot to)
    {
        if (_noWays) return null;
        try
        {
            return MeasureWay(w, from, to);
        }
        catch (Exception e)
        {
            // Without this the spots are only checked in a straight line.
            if (e is MissingMemberException or TypeLoadException || ++_wayErrors >= 10) _noWays = true;
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float? MeasureWay(Worker w, WaitRules.Spot from, WaitRules.Spot to)
    {
        var agent = w.Employee.Movement._agent;
        if (agent == null) return null;
        if (Reach(w, to) is not { } end || !end.Near(to, WaitRules.Arrived)) return float.PositiveInfinity;
        _way ??= new NavMeshPath();
        var filter = new NavMeshQueryFilter { agentTypeID = agent.agentTypeID, areaMask = agent.areaMask };
        if (!NavMesh.CalculatePath(new Vector3(from.X, from.Y, from.Z), new Vector3(end.X, end.Y, end.Z), filter, _way)) return null;
        if (_way.status != NavMeshPathStatus.PathComplete) return float.PositiveInfinity;
        var corners = _way.corners;
        var length = 0f;
        for (var i = 1; i < corners.Length; i++) length += (corners[i] - corners[i - 1]).magnitude;
        return length;
    }

    // ---- The locker

    private void FindSpot(Worker w, EmployeeHome home, float now)
    {
        if (TryUseLocker(w, home)) return;
        w.RetryAt = now + WaitRules.RetrySeconds;
        GoOutside(w);
    }

    private bool TryUseLocker(Worker w, EmployeeHome home)
    {
        var item = home.GetComponent<PlaceableStorageEntity>(); // lockers, and the beds of older saves
        var property = w.Employee.AssignedProperty;
        if (item == null || property == null) return false;
        var access = item.AccessPoints;
        if (access == null || access.Length == 0) return false;

        var points = Fronts(access, home.transform.position);
        // Asked again, because the game may take the place it found for another one within 1 m. The worker would be sent to a new spot every second.
        WaitRules.Spot? Inside(WaitRules.Spot s) =>
            Reach(w, s) is { } end && property.DoBoundsContainPoint(new Vector3(end.X, end.Y, end.Z)) && Reach(w, end) is { } again && again.Near(end, WaitRules.Beside) ? end : null;
        if (!WaitRules.Pick(points, Taken(w), Inside, out var spot, out var point)) return false;
        // With the back to the locker, looking into the room.
        Use(w, At.Locker, spot, new Vector3(points[point].AwayX, 0f, points[point].AwayZ));
        return true;
    }

    // ---- Both

    private static WaitRules.Front[] Fronts(IReadOnlyList<Transform> access, Vector3 middle)
    {
        var points = new List<WaitRules.Front>();
        foreach (var place in access)
        {
            if (place == null) continue;
            var away = Vector3.ProjectOnPlane(place.position - middle, Vector3.up).normalized;
            var side = Vector3.Cross(Vector3.up, away);
            points.Add(new WaitRules.Front(Spot(place.position), side.x, side.z, away.x, away.z));
        }
        return points.ToArray();
    }

    private WaitRules.Spot[] Taken(Worker w)
    {
        var taken = new List<WaitRules.Spot>(w.Failed);
        foreach (var other in _workers.Values)
        {
            // One that is working will choose again when it is done.
            if (other == w || !other.UsesOwn || (other.Where == At.Job && !other.Waiting.Active)) continue;
            taken.Add(Spot(other.Own.position));
            if (Stands(other)) taken.Add(Spot(other.Employee.Movement.FootPosition)); // up to 1 m from its spot
        }
        return taken.ToArray();
    }

    private static void Use(Worker w, At where, WaitRules.Spot spot, Vector3 facing)
    {
        // Sent to the same spot again, it still counts as standing still.
        if (!w.UsesOwn || !Spot(w.Own.position).Near(spot, 0.1f)) w.StoodStill = 0;
        if (w.Own == null) w.Own = new GameObject(ModInfo.Name + " waiting spot").transform;
        w.Own.position = new Vector3(spot.X, spot.Y, spot.Z);
        if (facing.sqrMagnitude > 0.01f) w.Own.rotation = Quaternion.LookRotation(facing, Vector3.up);
        w.Where = where;
        PointTo(w, w.Own);
        Walk(w);
    }

    private static void GoOutside(Worker w)
    {
        w.StoodStill = 0;
        w.Where = At.Outside;
        if (!w.UsesOwn) return;
        PointTo(w, w.Outside);
        Walk(w);
    }

    private static void PointTo(Worker w, Transform place)
    {
        w.Waiting.IdlePoint = place;
        w.Waiting.facingDir = false; // turn again on arrival
    }

    /// <summary>
    /// Sends an idle worker there now. The game would first finish the walk to the old place, and does not walk less than 1 m.
    /// The last value keeps it from reusing an older path that ends somewhere near.
    /// </summary>
    private static void Walk(Worker w)
    {
        if (w.Waiting.Active && w.Waiting.IdlePoint != null && w.Employee.Movement.CanMove) w.Employee.Movement.SetDestination(w.Waiting.IdlePoint.position, null, true, 1f, 0f);
    }

    private static void Release(Worker w)
    {
        // The worker may have left the game by now; its own place still has to go.
        if (w.Waiting != null && w.UsesOwn) PointTo(w, w.Outside);
        if (w.Own != null) UnityEngine.Object.Destroy(w.Own.gameObject);
    }
}
