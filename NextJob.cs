using System;
using System.Collections.Generic;

namespace StayInside;

/// <summary>
/// Guesses where an idle worker's next job will come up, from the time left on machines and plants. It only decides where
/// the worker waits; the game still gives out the jobs. Without the game's types, so that it can be tested offline.
/// Times are seconds, which are the game's minutes.
/// </summary>
internal static class NextJob
{
    public const float Never = 1e9f;
    /// <summary>Something else has to be carried there first, so a job at a running machine itself comes up sooner.</summary>
    private const float AfterDelivery = 25f, AfterUse = 40f, Handover = 10f;
    /// <summary>Everything is there, and it only waits for another worker who is about to start that machine.</summary>
    public const float Soon = 15f;

    /// <summary>Another place has to be this much sooner before a waiting worker walks there.</summary>
    public const float ClearlySooner = 20f;
    public const float StaysAtLeast = 10f;
    /// <summary>It does not go back to the place it has just left for this long: 15 s and one look.</summary>
    public const float NotBackFor = 16f;
    /// <summary>A job that is ready but not given for this many looks will not be given: something keeps the worker from it.</summary>
    public const int LostLooks = 5;

    public sealed class Machine
    {
        /// <summary>Dead: it cannot start as it is set up. Attended: a worker is assigned to it.</summary>
        public bool Attended, Dead, Running;
        public float Left;
        public bool HasProduct = true, HasRest = true;
        /// <summary>Finished goods are in it, and it cannot start before they are gone.</summary>
        public bool Blocked;
        /// <summary>A worker has to take the finished goods out by hand, whether or not they go anywhere (lab oven).</summary>
        public bool FinishedByHand;
        /// <summary>Where its own worker takes the finished goods, or 0.</summary>
        public long To;
    }

    /// <summary>A pot, mushroom bed or drying rack: the time until it can be emptied and until it needs water.</summary>
    public readonly record struct Grower(float Ready, float Water, long To);

    /// <summary>HasItem: the source holds something that the destination takes. Room: and there is room for it now.</summary>
    public readonly record struct Route(long From, long To, bool HasItem, bool Room);

    public enum Kind { Machine, Packing, Grower, Route }

    /// <summary>One thing a worker is assigned to. Place is where the worker has to be first: for a route, its source.</summary>
    public readonly record struct Job(Kind Kind, long Place, Route Route = default);

    public sealed class World
    {
        public readonly Dictionary<long, Machine> Machines = new();
        public readonly Dictionary<long, Grower> Growers = new();
        public readonly List<Route> Routes = new();
    }

    /// <summary>Seconds until this job can be done. 0 is now; Never when nothing is running that would lead to it.</summary>
    public static float Eta(World world, in Job job)
    {
        switch (job.Kind)
        {
            case Kind.Grower:
                return world.Growers.TryGetValue(job.Place, out var g) ? Math.Min(g.To != 0 ? g.Ready : Never, g.Water) : Never;
            case Kind.Route:
                var r = job.Route;
                if (r.HasItem && r.Room) return 0f;
                var room = world.Machines.ContainsKey(r.To) ? r.HasItem ? Start(world, r.To) : 0f : r.HasItem ? Never : 0f;
                return Later(Math.Max(Supply(world, r), room), AfterUse);
        }
        if (!world.Machines.TryGetValue(job.Place, out var m)) return Never;
        // Full of finished goods, it is not ready yet: the next machine has to make room first.
        var start = Start(world, job.Place) is var wait && wait <= 0f && !m.Running && !m.Blocked ? 0f : Later(wait, AfterDelivery);
        // When it is done, the worker takes the goods out, or carries them on.
        return job.Kind == Kind.Machine && m.Running && (m.FinishedByHand || m.To != 0) ? Math.Min(m.Left, start) : start;
    }

    /// <summary>For a job that cannot be done yet, so never 0: that would mean ready, and the worker would give up waiting.</summary>
    private static float Later(float time, float extra) => time >= Never ? Never : time <= 0f ? Soon : time + extra;

    /// <summary>Seconds until the machine can be started again.</summary>
    private static float Start(World world, long id, int depth = 0)
    {
        var m = world.Machines[id];
        if (m.Dead || !m.Attended) return Never;
        var wait = m.Running ? m.Left : 0f;
        if (m.To == 0)
        {
            // Only a route takes the goods away, if there is one.
            if ((m.Blocked || m.Running) && !world.Routes.Exists(r => r.From == id)) return Never;
        }
        else if (m.Blocked && !m.Running) wait = depth < 3 && world.Machines.ContainsKey(m.To) ? Start(world, m.To, depth + 1) : Never;
        if (!m.HasProduct) wait = Math.Max(wait, Delivery(world, id, true));
        if (!m.HasRest) wait = Math.Max(wait, Delivery(world, id, false));
        return Math.Min(wait, Never);
    }

    /// <summary>Seconds until somebody can bring what the machine lacks. Only product comes from another machine.</summary>
    private static float Delivery(World world, long id, bool product)
    {
        var best = Never;
        if (product)
            foreach (var m in world.Machines.Values)
                if (m.To == id && m.Attended) best = Math.Min(best, m.Running ? Math.Max(m.Left, 1f) : m.Blocked ? Handover : Never);
        foreach (var r in world.Routes)
            // What lies in the shelf now and finds no room is not what the machine lacks, such as the ingredient for a mixer without product.
            if (r.To == id) best = Math.Min(best, Math.Max(Handover, r.HasItem && !r.Room ? NextSupply(world, r) : Supply(world, r)));
        return best;
    }

    /// <summary>Seconds until the source of a route holds something to carry.</summary>
    private static float Supply(World world, in Route route) => route.HasItem ? 0f : NextSupply(world, route);

    /// <summary>Seconds until something new gets to the source of a route.</summary>
    private static float NextSupply(World world, in Route route)
    {
        var best = world.Machines.TryGetValue(route.From, out var source) && source.Running ? Math.Max(source.Left, 1f) : Never;
        foreach (var m in world.Machines.Values) if (m.To == route.From && m.Running && m.Attended) best = Math.Min(best, Math.Max(m.Left, 1f));
        foreach (var g in world.Growers.Values) if (g.To == route.From) best = Math.Min(best, Math.Max(g.Ready, 1f));
        return best;
    }

    /// <summary>
    /// Lets estimates wear off that no running timer stands behind: they stay the same instead of counting down, so they would
    /// always win against a place with a timer. Such a job is unknown once it is well past due, until its estimate changes,
    /// which it does as soon as something happens at the machines it depends on. Told about all jobs at every reading.
    /// </summary>
    public sealed class Wear
    {
        /// <summary>This much later than expected is well past due.</summary>
        public const float Grace = 15f;

        private readonly Dictionary<(Kind, long, long), (float Eta, float Since)> _same = new();

        /// <summary>"now" has to stand still while the game is paused, because its timers do too.</summary>
        public float Check(in Job job, float eta, float now)
        {
            var key = (job.Kind, job.Place, job.Route.To);
            if (!_same.TryGetValue(key, out var last) || Math.Abs(last.Eta - eta) > 0.01f || now < last.Since)
            {
                _same[key] = (eta, now);
                return eta;
            }
            return eta > 0f && now - last.Since > eta + Grace ? Never : eta;
        }
    }

    /// <summary>What one worker waits for. Place 0 is nothing.</summary>
    public sealed class Choice
    {
        public long Place;
        public float Eta, Since;
        public int Lost;
        /// <summary>Where it last got a spot, also before its last jobs, and the place it left for that while idle.</summary>
        public long Last, Left;
        public float LeftAt;
        private bool _settled;

        /// <summary>It has become idle: everything is open again, except where it last waited.</summary>
        public void Clear() => (Place, Eta, Lost, Left, _settled) = (0, Never, 0, 0, false);

        /// <summary>It has a spot beside its place now.</summary>
        public void Settle(float now)
        {
            if (_settled && Last != Place) (Left, LeftAt) = (Last, now);
            (Last, _settled) = (Place, true);
        }
    }

    /// <summary>
    /// Picks the place whose job comes up soonest. A worker who already waits somewhere stays unless another place is clearly
    /// sooner. When its own job is gone or unknown, it also stays, until there is a prediction for another place: walking to
    /// the locker and back would only make the way to work longer. Asked once a second while the worker is idle.
    /// </summary>
    public static void Choose(Choice choice, List<(long Place, float Eta)> jobs, float now)
    {
        long soonest = 0;
        float best = Never, own = Never;
        var assigned = false;
        foreach (var (place, eta) in jobs)
        {
            if (place == choice.Place) (own, assigned) = (Math.Min(own, eta), true);
            // Ready now: the game either gives this job within a second, or has already turned it down.
            else if (eta > 0f && eta < best && !(place == choice.Left && now - choice.LeftAt < NotBackFor)) (soonest, best) = (place, eta);
        }
        if (choice.Place != 0)
        {
            choice.Eta = own;
            if (own <= 0f || own >= Never)
            {
                if (++choice.Lost < LostLooks) return;
                if (assigned && (soonest == 0 || now - choice.Since < StaysAtLeast)) return;
            }
            else
            {
                choice.Lost = 0;
                if (best + ClearlySooner >= own || now - choice.Since < StaysAtLeast) return;
            }
        }
        (choice.Place, choice.Eta, choice.Since, choice.Lost) = (soonest, best, now, 0);
    }

    /// <summary>
    /// For a worker without any prediction and without a place: where it last waited, or else the nearest of its places. That
    /// is where it had its last job. A place that is ready but gets no job comes last, because something is wrong there.
    /// </summary>
    public static void ChooseWithoutPrediction(Choice choice, List<(long Place, float Eta, float Away)> places, float now)
    {
        (long Place, float Eta, float Away) best = (0, Never, 0f);
        foreach (var one in places)
        {
            if (one.Place == choice.Last)
            {
                best = one;
                break;
            }
            if (best.Place == 0 || (one.Eta > 0f, -one.Away).CompareTo((best.Eta > 0f, -best.Away)) > 0) best = one;
        }
        (choice.Place, choice.Eta, choice.Since, choice.Lost) = (best.Place, best.Eta, now, 0);
    }
}
