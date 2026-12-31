using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.EntityFramework;
using Il2CppScheduleOne.Management;
using Il2CppScheduleOne.ObjectScripts;
using UnityEngine;

namespace StayInside;

/// <summary>
/// Reads what the workers are assigned to, and the state of those machines, pots and routes, for <see cref="NextJob"/>.
/// It only looks. Everything that a game update is likely to break is in here; <see cref="WaitPlaces"/> then goes on without it.
/// </summary>
internal sealed class WorkReader
{
    /// <summary>Access points and middle of a machine, pot or shelf.</summary>
    public sealed class Place
    {
        public Vector3 Middle;
        public Transform[] Access;
    }

    public NextJob.World World { get; private set; } = new();
    private readonly Dictionary<int, List<NextJob.Job>> _jobs = new();
    private readonly Dictionary<long, Place> _places = new();
    private readonly NextJob.Wear _wear = new();
    private readonly Dictionary<NextJob.Job, float> _etas = new();

    public Place Find(long place) => _places.TryGetValue(place, out var p) ? p : null;
    public IEnumerable<Place> Places => _places.Values;

    public List<NextJob.Job> JobsOf(Employee employee) => _jobs.TryGetValue(employee.GetInstanceID(), out var jobs) ? jobs : null;

    /// <summary>Seconds until this job, as of the last reading.</summary>
    public float Eta(in NextJob.Job job) => _etas.TryGetValue(job, out var eta) ? eta : NextJob.Never;

    /// <summary>"now" is in game seconds, which stand still during a pause.</summary>
    public void Read(Il2CppSystem.Collections.Generic.List<Employee> employees, float now)
    {
        World = new NextJob.World();
        _jobs.Clear();
        _places.Clear();
        for (var i = 0; i < employees.Count; i++)
        {
            var employee = employees[i];
            if (employee == null || employee.Fired) continue;
            var jobs = new List<NextJob.Job>();
            if (employee.TryCast<Packager>() is { } packager) Read(packager, jobs);
            else if (employee.TryCast<Chemist>() is { } chemist) Read(chemist, jobs);
            else if (employee.TryCast<Botanist>() is { } botanist) Read(botanist, jobs);
            _jobs[employee.GetInstanceID()] = jobs;
        }
        _etas.Clear();
        foreach (var jobs in _jobs.Values) foreach (var job in jobs) _etas[job] = _wear.Check(job, NextJob.Eta(World, job), now);
    }

    private void Read(Packager packager, List<NextJob.Job> jobs)
    {
        if (packager.configuration is not { } config) return;
        for (var i = 0; i < config.AssignedStations.Count; i++) if (Machine(config.AssignedStations[i], true)) jobs.Add(new(NextJob.Kind.Packing, Id(config.AssignedStations[i])));
        for (var i = 0; i < config.AssignedBrickPresses.Count; i++) if (Machine(config.AssignedBrickPresses[i], true)) jobs.Add(new(NextJob.Kind.Packing, Id(config.AssignedBrickPresses[i])));
        var routes = config.Routes.Routes;
        for (var i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            if (route?.Source is not { } from || route.Destination is not { } to) continue;
            Add(from);
            Add(to);
            Machine(to, false);
            var (has, room) = Cargo(route, from, to, packager);
            var read = new NextJob.Route(Id(from), Id(to), has, room);
            World.Routes.Add(read);
            jobs.Add(new(NextJob.Kind.Route, read.From, read));
        }
    }

    private void Read(Chemist chemist, List<NextJob.Job> jobs)
    {
        if (chemist.configuration is not { } config) return;
        var stations = config.Stations.SelectedObjects;
        for (var i = 0; i < stations.Count; i++) if (Machine(stations[i], true)) jobs.Add(new(NextJob.Kind.Machine, Id(stations[i])));
    }

    private void Read(Botanist botanist, List<NextJob.Job> jobs)
    {
        if (botanist.configuration is not { } config) return;
        if (config.Supplies.SelectedObject is { } supplies && supplies.TryCast<ITransitEntity>() is { } shelf) Add(shelf);
        for (var i = 0; i < config.AssignedPots.Count; i++) Grower(config.AssignedPots[i], Pot(config.AssignedPots[i]), jobs);
        for (var i = 0; i < config.AssignedBeds.Count; i++) Grower(config.AssignedBeds[i], Bed(config.AssignedBeds[i]), jobs);
        for (var i = 0; i < config.AssignedRacks.Count; i++) Grower(config.AssignedRacks[i], Rack(config.AssignedRacks[i]), jobs);
    }

    private void Grower(BuildableItem item, NextJob.Grower read, List<NextJob.Job> jobs)
    {
        if (item == null || item.TryCast<ITransitEntity>() is not { } entity) return;
        Add(entity);
        World.Growers[Id(item)] = read;
        jobs.Add(new(NextJob.Kind.Grower, Id(item)));
    }

    private static NextJob.Grower Pot(Pot pot)
    {
        var plant = pot.Plant;
        if (plant == null) return new(NextJob.Never, NextJob.Never, 0);
        var grown = plant.NormalizedGrowthProgress;
        var light = pot.GetAverageLightExposure(out var speed);
        var wet = pot.NormalizedMoistureAmount > 0f;
        // The same sum as the game's, per minute. Plants stand still when dry.
        var perMinute = wet && plant.GrowthTime > 0 ? 1f / (plant.GrowthTime * 60f) * pot.GetTemperatureGrowthMultiplier() * light * speed * pot.GrowSpeedMultiplier : 0f;
        return new(Until(grown, 1f, perMinute), grown < 1f && pot.IsFullyFilledWithSoil ? Dry(pot) : NextJob.Never, To(pot.potConfiguration?.DestinationRoute));
    }

    private static NextJob.Grower Bed(MushroomBed bed)
    {
        var colony = bed.CurrentColony;
        if (colony == null) return new(NextJob.Never, NextJob.Never, 0);
        var perMinute = colony._growTime > 0 ? colony.GetCurrentGrowthRate() / (colony._growTime * 60f) : 0f;
        return new(Until(colony.GrowthProgress, 1f, perMinute), colony.GrowthProgress < 1f ? Dry(bed) : NextJob.Never, To(bed.Configuration?.TryCast<MushroomBedConfiguration>()?.DestinationRoute));
    }

    private static NextJob.Grower Rack(DryingRack rack)
    {
        var config = rack.stationConfiguration;
        var ready = NextJob.Never;
        var speed = rack.GetDryMultiplier();
        for (var i = 0; i < rack.DryingOperations.Count; i++)
        {
            var drying = rack.DryingOperations[i];
            ready = Math.Min(ready, Until(drying.Time, ((int)config.TargetQuality.Value - (int)drying.StartQuality) * DryingRack.DRY_MINS_PER_TIER, speed));
        }
        // Its botanist also takes finished leaves off a rack that leads nowhere.
        return new(ready, NextJob.Never, To(config.DestinationRoute) is var to && to != 0 ? to : Id(rack));
    }

    private static float Dry(Il2CppScheduleOne.Growing.GrowContainer container) =>
        Until(-container.NormalizedMoistureAmount * container.MoistureCapacity, -Botanist.WateringThreshold * container.MoistureCapacity, container._moistureDrainPerHour / 60f);

    private static float Until(float now, float end, float perMinute) => now >= end ? 0f : perMinute > 0f ? Math.Min((end - now) / perMinute, NextJob.Never) : NextJob.Never;

    /// <summary>Reads a machine once per look. False if it is not one that a worker runs.</summary>
    private bool Machine(Il2CppObjectBase item, bool attended)
    {
        if (item == null) return false;
        var id = Id(item);
        if (!World.Machines.TryGetValue(id, out var m))
        {
            m = item.TryCast<MixingStation>() is { } mixer ? Mixer(mixer)
                : item.TryCast<LabOven>() is { } oven ? Oven(oven)
                : item.TryCast<Cauldron>() is { } cauldron ? Cauldron(cauldron)
                : item.TryCast<ChemistryStation>() is { } chemistry ? Chemistry(chemistry)
                : item.TryCast<BrickPress>() is { } press ? new() { HasProduct = press.HasSufficientProduct(out _), To = To(press.stationConfiguration?.DestinationRoute) }
                : item.TryCast<PackagingStation>() is { } packing ? new() { HasProduct = packing.ProductSlot.Quantity > 0, HasRest = packing.PackagingSlot.Quantity > 0, To = To(packing.stationConfiguration?.DestinationRoute) }
                : null;
            if (m == null) return false;
            World.Machines[id] = m;
            if (item.TryCast<ITransitEntity>() is { } entity) Add(entity);
        }
        m.Attended |= attended;
        return true;
    }

    private static NextJob.Machine Mixer(MixingStation mixer)
    {
        var least = Math.Max(1, (int)mixer.stationConfiguration.StartThrehold.Value);
        return new()
        {
            Running = mixer.CurrentMixOperation != null, Left = Math.Max(0, mixer.GetMixTimeForCurrentOperation() - mixer.CurrentMixTime),
            HasProduct = mixer.ProductSlot.Quantity >= least, HasRest = mixer.MixerSlot.Quantity >= least,
            Blocked = mixer.OutputSlot.Quantity > 0, To = To(mixer.stationConfiguration.DestinationRoute),
        };
    }

    private static NextJob.Machine Oven(LabOven oven)
    {
        var cooking = oven.CurrentOperation;
        return new()
        {
            Running = cooking != null, Left = cooking != null ? Math.Max(0, cooking.GetCookDuration() - cooking.CookProgress) : 0,
            HasProduct = oven.IngredientSlot.Quantity > 0, FinishedByHand = true, Blocked = oven.OutputSlot.Quantity > 0, To = To(oven.ovenConfiguration?.DestinationRoute),
        };
    }

    private static NextJob.Machine Cauldron(Cauldron cauldron)
    {
        var leaves = 0;
        foreach (var slot in cauldron.IngredientSlots) leaves += slot.Quantity;
        return new()
        {
            Running = cauldron.RemainingCookTime > 0, Left = cauldron.RemainingCookTime,
            HasProduct = leaves >= Il2CppScheduleOne.ObjectScripts.Cauldron.COCA_LEAF_REQUIRED, HasRest = cauldron.LiquidSlot.Quantity > 0,
            Blocked = cauldron.OutputSlot.Quantity > 0, To = To(cauldron.cauldronConfiguration?.DestinationRoute),
        };
    }

    private static NextJob.Machine Chemistry(ChemistryStation station)
    {
        var cooking = station.CurrentCookOperation;
        var recipe = station.stationConfiguration?.Recipe?.SelectedRecipe;
        return new()
        {
            Running = cooking != null, Left = cooking != null ? Math.Max(0, cooking.Recipe.CookTime_Mins - cooking.CurrentTime) : 0,
            Dead = recipe == null, HasRest = recipe != null && recipe.DoIngredientsSuffice(station.GetIngredients()),
            Blocked = station.OutputSlot.Quantity > 0, To = To(station.stationConfiguration?.DestinationRoute),
        };
    }

    /// <summary>Whether the source holds something that the route may carry and the destination takes, and has room for now.</summary>
    private static (bool Has, bool Room) Cargo(AdvancedTransitRoute route, ITransitEntity from, ITransitEntity to, Packager packager)
    {
        var has = false;
        var slots = from.OutputSlots;
        for (var i = 0; i < slots.Count; i++)
        {
            var item = slots[i].ItemInstance;
            if (item == null || slots[i].Quantity <= 0 || (route.Filter != null && !route.Filter.DoesItemMeetFilter(item))) continue;
            if (to.GetInputCapacityForItem(item, packager) > 0) return (true, true);
            // Full, or not something it takes at all: it is the former if the same thing lies in it.
            has = has || to.GetFirstSlotContainingItem(item.ID, ITransitEntity.ESlotType.Input) != null;
        }
        return (has, false);
    }

    private void Add(ITransitEntity entity)
    {
        var id = Id(entity);
        if (_places.ContainsKey(id)) return;
        var access = new List<Transform>();
        if (entity.AccessPoints is { } points) foreach (var point in points) if (point != null) access.Add(point);
        if (entity.TryCast<Component>() is { } component && access.Count > 0) _places[id] = new Place { Middle = component.transform.position, Access = access.ToArray() };
    }

    private static long To(TransitRoute route) => route?.Destination is { } to ? Id(to) : 0;
    private static long Id(Il2CppObjectBase item) => item.Pointer.ToInt64();
}
