using System;

namespace StayInside;

/// <summary>The decisions of <see cref="WaitPlaces"/>, without the game, so that they can be tested offline.</summary>
internal static class WaitRules
{
    /// <summary>Two workers standing closer together than this touch. The game's solid body is 0.44 m wide, without the arms.</summary>
    public const float Body = 0.5f;
    /// <summary>The game's workers stop this far before the end of their path.</summary>
    public const float StopsShort = 0.4f;
    /// <summary>Spots at least this far apart leave room for a body, wherever around its spot one of the two stops.</summary>
    public const float Apart = Body + StopsShort;
    /// <summary>How far the walkable floor may be from a wanted spot. The worker then stands on that floor.</summary>
    public const float Beside = 0.5f;
    /// <summary>The game counts a worker as arrived within this distance.</summary>
    public const float Arrived = 1f;
    public const float RetrySeconds = 10f;
    /// <summary>A waiting worker that has not moved for this many looks, and is not there yet, will not get there.</summary>
    public const int StuckLooks = 5;

    public enum Step { Nothing, GoOutside, FindSpot, CheckWay }

    /// <summary>What to do for one worker, asked once a second.</summary>
    public static Step Next(bool hasHome, bool usesLocker, bool homeChanged, bool idle, bool arrived, bool mayTry, bool stuck = false, bool crowded = false)
    {
        if (!hasHome) return usesLocker ? Step.GoOutside : Step.Nothing;
        if (homeChanged) return Step.FindSpot;
        if (!usesLocker) return mayTry ? Step.FindSpot : Step.Nothing;
        if (!idle) return Step.Nothing;
        if (arrived) return crowded ? Step.FindSpot : Step.Nothing;
        // On the way there: the game teleports a worker who fails five times, so notice a blocked way before that.
        return stuck ? Step.FindSpot : Step.CheckWay;
    }

    public readonly struct Spot
    {
        public readonly float X, Y, Z;
        public Spot(float x, float y, float z) => (X, Y, Z) = (x, y, z);

        public bool Near(in Spot o, float distance) => Squared(o) < distance * distance;

        public float Squared(in Spot o)
        {
            float x = X - o.X, y = Y - o.Y, z = Z - o.Z;
            return x * x + y * y + z * z;
        }
    }

    /// <summary>A place to stand at a locker or bed, with the directions along it and away from it.</summary>
    public readonly record struct Front(Spot At, float SideX, float SideZ, float AwayX, float AwayZ);

    // Steps along the locker and away from it, in the order they are tried.
    private static readonly (float Side, float Away)[] Steps =
    {
        (0, 0), (0.55f, 0), (-0.55f, 0), (0, 0.5f), (0.55f, 0.5f), (-0.55f, 0.5f), (0.8f, 0), (-0.8f, 0), (0.8f, 0.5f), (-0.8f, 0.5f),
    };

    /// <summary>
    /// The first free spot that can be reached: in front of the locker, or else up to a step from there. Returns false if
    /// there is none. "reach" gives the walkable place that the game's own search ends at, so it is asked last.
    /// </summary>
    public static bool Pick(ReadOnlySpan<Front> points, ReadOnlySpan<Spot> taken, Func<Spot, Spot?> reach, out Spot found, out int point)
    {
        foreach (var (side, away) in Steps)
        {
            for (point = 0; point < points.Length; point++)
            {
                var p = points[point];
                var wanted = new Spot(p.At.X + p.SideX * side + p.AwayX * away, p.At.Y, p.At.Z + p.SideZ * side + p.AwayZ * away);
                if (!Free(wanted, taken) || reach(wanted) is not { } real || !real.Near(wanted, Beside) || !Free(real, taken)) continue;
                found = real;
                return true;
            }
        }
        found = default;
        point = -1;
        return false;
    }

    /// <summary>Closer than this to an access point, a worker is in the way of whoever wants to use it.</summary>
    public const float InTheWay = 0.6f;
    /// <summary>
    /// Spots beside a machine keep this far from access points, so that a worker who stops short is still not in the way.
    /// The others are for narrow aisles.
    /// </summary>
    private static readonly float[] Clear = { InTheWay + StopsShort, 0.9f, 0.75f };
    /// <summary>The longest walk from a spot to its access point that still counts as beside it.</summary>
    public const float ShortWay = 3f;
    /// <summary>An access point this much farther away than the nearest one is on the other side of a wall.</summary>
    private const float Detour = 10f;
    private const float Farthest = 2.2f;

    // Around an access point: to the sides first, then backwards. Never nearer than 1 m, because the game treats places
    // that are less than 1 m apart as the same place to walk to. 20 degrees is the middle of an aisle between four machines.
    private static readonly (float Side, float Away)[] Around = Ring();

    private static (float, float)[] Ring()
    {
        var steps = new System.Collections.Generic.List<(float, float)>();
        foreach (var far in new[] { 1.05f, 1.35f, 1.7f })
            foreach (var degrees in new[] { 0, 180, 20, 160, 30, 150, 60, 120, 90, -30, 210 })
            {
                var angle = degrees * MathF.PI / 180f;
                steps.Add((far * MathF.Cos(angle), far * MathF.Sin(angle)));
            }
        return steps.ToArray();
    }

    /// <summary>
    /// The first free spot beside one of these access points, but on none of "access", so that others can use what is there.
    /// "way" is the walk from a spot to the access point, null if unknown: a spot can be 1 m away and still behind the machine
    /// or a wall. Without a spot that has a short way, also closer to other access points, the one with the shortest is used.
    /// </summary>
    public static bool PickBeside(ReadOnlySpan<Front> points, ReadOnlySpan<Spot> taken, ReadOnlySpan<Spot> access, Func<Spot, Spot?> reach, Func<Spot, Front, float?> way, out Spot found, out int point)
    {
        var judged = new System.Collections.Generic.HashSet<(Spot, int)>();
        var shortest = float.PositiveInfinity;
        (found, point) = (default, -1);
        foreach (var clear in Clear)
            foreach (var (side, away) in Around)
                for (var i = 0; i < points.Length; i++)
                {
                    var p = points[i];
                    var wanted = new Spot(p.At.X + p.SideX * side + p.AwayX * away, p.At.Y, p.At.Z + p.SideZ * side + p.AwayZ * away);
                    if (!Free(wanted, taken) || !Free(wanted, access, clear) || reach(wanted) is not { } real) continue;
                    if (!real.Near(p.At, Farthest) || Math.Abs(real.Y - p.At.Y) > Beside || !Free(real, taken) || !Free(real, access, clear)) continue;
                    if (!judged.Add((real, i))) continue;
                    // Unknown is worse than short, but better than known to be long.
                    var length = way(real, p) ?? ShortWay + 0.01f;
                    if (length < shortest) (shortest, found, point) = (length, real, i);
                    if (length <= ShortWay) return true;
                }
        return point >= 0;
    }

    /// <summary>
    /// The access points on the worker's side. A closet at a wall can have one behind it, where the worker would only get
    /// by walking around the building. "way" is the walk from the worker, null if unknown.
    /// </summary>
    public static Front[] OnThisSide(Front[] points, Func<Front, float?> way)
    {
        var ways = Array.ConvertAll(points, p => way(p));
        var shortest = float.PositiveInfinity;
        foreach (var one in ways) if (one < shortest) shortest = one.Value;
        var here = new System.Collections.Generic.List<Front>();
        for (var i = 0; i < points.Length; i++) if (ways[i] is not { } length || length <= shortest + Detour) here.Add(points[i]);
        return here.ToArray();
    }

    public enum Aside { Stay, WalkToSpot, AnotherSpot }

    /// <summary>
    /// For a worker who stands at its spot beside a machine. It may have become idle on an access point less than 1 m from its
    /// spot, where the game would leave it: then it is sent to its spot. But the game does not walk the last 0.4 m, so if that
    /// does not help, it needs another spot.
    /// </summary>
    public static Aside StepAside(in Spot feet, ReadOnlySpan<Spot> access, int sent) =>
        Free(feet, access, InTheWay) ? Aside.Stay : sent < 3 ? Aside.WalkToSpot : Aside.AnotherSpot;

    public static bool Free(in Spot spot, ReadOnlySpan<Spot> taken, float distance = Apart)
    {
        foreach (var other in taken) if (spot.Near(other, distance)) return false;
        return true;
    }
}
