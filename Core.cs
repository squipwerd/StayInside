using System;
using Il2CppFishNet;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.Persistence;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(StayInside.Core), StayInside.Core.Title, ModInfo.Version, ModInfo.Author)]
[assembly: MelonGame("TVGS", "Schedule I")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("StayInsideGameTest")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("StayInsideJobsTest")]

namespace StayInside;

/// <summary>Where idle workers wait. The next job falls back to the locker, and the locker to the game's place outside.</summary>
public enum WaitAt { NextJob, Locker, Outside }

/// <summary>Runs <see cref="WaitPlaces"/> for the host while a save is loaded. The mod changes no game code.</summary>
public sealed class Core : MelonMod
{
    /// <summary>The name that players see. Files and folders leave out the "!", which Thunderstore does not allow.</summary>
    internal const string Title = "StayInside!";

    internal static MelonPreferences_Entry<WaitAt> Setting;
    internal static WaitPlaces Places;

    private bool _failed;
    private float _nextLook;

    public override void OnInitializeMelon()
    {
        // Saved to UserData/MelonPreferences.cfg in the r2modman profile. Can be changed while playing.
        Setting = MelonPreferences.CreateCategory(ModInfo.Name, Title).CreateEntry("WaitAt", WaitAt.NextJob,
            description: "Where idle workers wait: NextJob (beside the place where their next job will come up), Locker or Outside (as in the game without this mod).");
        Places = new WaitPlaces(LoggerInstance);
        LoggerInstance.Msg($"Loaded. Idle workers wait at: {Setting.Value}.");
    }

    public override void OnSceneWasLoaded(int buildIndex, string sceneName) => Look(false);
    public override void OnSceneWasUnloaded(int buildIndex, string sceneName) => Look(false);

    public override void OnUpdate()
    {
        if (Time.unscaledTime < _nextLook) return;
        _nextLook = Time.unscaledTime + WaitPlaces.LookEvery;
        Look(true);
    }

    private void Look(bool mayWait)
    {
        if (_failed) return;
        try
        {
            if (mayWait && Setting.Value != WaitAt.Outside && Playing()) Places.Look(Time.unscaledTime, Setting.Value == WaitAt.NextJob);
            else Places.Stop();
        }
        catch (Exception e)
        {
            // For example after a game update.
            _failed = true;
            LoggerInstance.Error("Waiting inside: turned off until the next launch because of an error:", e);
            try { Places.Stop(); }
            catch { /* the workers are already gone */ }
        }
    }

    private static bool Playing() =>
        PersistentSingleton<LoadManager>.InstanceExists && PersistentSingleton<LoadManager>.Instance.IsGameLoaded && InstanceFinder.IsServer;
}
