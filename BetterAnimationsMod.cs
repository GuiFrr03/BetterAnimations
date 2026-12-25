using System;
using MelonLoader;
using PBSLoaderCommonUtils;
using UnityEngine;

[assembly: MelonInfo(typeof(BetterAnimations.BetterAnimationsMod), "BetterAnimations", "1.0.0", "GuiFrr03")]
[assembly: MelonGame(null, "Proton Bus Simulator")]
[assembly: MelonAdditionalDependencies("PBSLoaderCommonUtils")]
[assembly: MelonOptionalDependencies("PBSLoaderCommonInterface")]

namespace BetterAnimations;

public sealed class BetterAnimationsMod : MelonMod
{
    internal const string ModName = "BetterAnimations";
    internal const string CategoryDisplayName = "BetterAnimations (marcha, painel, portas, janelas, limpadores e conservação)";

    static bool _prefsDirty;
    static float _prefsDirtyAt;

    /// <summary>Agenda gravação em disco com debounce (0.45s), evitando travadas ao arrastar sliders ou clicar em Restaurar.</summary>
    internal static void RequestPrefsSave()
    {
        _prefsDirty = true;
        _prefsDirtyAt = Time.unscaledTime;
    }

    static void FlushPrefsIfDue(bool force = false)
    {
        if (!_prefsDirty) return;
        if (!force && Time.unscaledTime - _prefsDirtyAt < 0.45f) return;
        _prefsDirty = false;
        try { MelonPreferences.Save(); } catch { }
    }

    bool _enabled;
    SmoothGearLever? _gearLever;
    SmoothPanelControls? _panelControls;
    SmoothDoors? _doors;
    SmoothWipers? _wipers;
    ChassisVibration? _vibration;

    public override void OnInitializeMelon()
    {
        _enabled = Sdk.Requer("2.2", ModName);
        if (!_enabled) return;

        MelonPreferences.CreateCategory(ModName, CategoryDisplayName);

        _vibration = new ChassisVibration(ModName, LoggerInstance);
        _gearLever = new SmoothGearLever(ModName, LoggerInstance);
        _panelControls = new SmoothPanelControls(ModName, LoggerInstance);
        _doors = new SmoothDoors(ModName, LoggerInstance);
        _wipers = new SmoothWipers(ModName, LoggerInstance);

        _doors.SetVibration(_vibration);
        _gearLever.SetVibration(_vibration);
        _panelControls.SetVibration(_vibration);

        // ChassisVibration roda primeiro no QuadroTardio para fornecer valores frescos à alavanca, painel e portas
        Sdk.VeiculoTrocou += _vibration.OnVehicleChanged;
        Sdk.QuadroTardio += _vibration.Tick;

        Sdk.VeiculoTrocou += _gearLever.OnVehicleChanged;
        Sdk.QuadroTardio += _gearLever.Tick;

        Sdk.VeiculoTrocou += _panelControls.OnVehicleChanged;
        Sdk.QuadroTardio += _panelControls.Tick;

        Sdk.VeiculoTrocou += _doors.OnVehicleChanged;
        Sdk.QuadroTardio += _doors.Tick;

        Sdk.VeiculoTrocou += _wipers.OnVehicleChanged;
        Sdk.QuadroTardio += _wipers.Tick;

        Sdk.QuadroTardio += FlushPrefsTick;
    }

    static void FlushPrefsTick() => FlushPrefsIfDue(force: false);

    public override void OnApplicationQuit() => FlushPrefsIfDue(force: true);
    public override void OnDeinitializeMelon() => FlushPrefsIfDue(force: true);

    public override void OnFixedUpdate()
    {
        if (!_enabled) return;
        _vibration?.FixedTick();
    }

    public override void OnLateInitializeMelon()
    {
        if (!_enabled || _doors == null || _wipers == null || _gearLever == null || _panelControls == null || _vibration == null) return;
        try { RegisterMenu(); }
        catch (Exception ex) { LoggerInstance.Warning($"[BetterAnimations] menu de mods indisponível: {ex.Message}"); }
    }

    void RegisterMenu() => BetterAnimationsMenu.Register(ModName, _doors!, _wipers!, _gearLever!, _panelControls!, _vibration!);
}
