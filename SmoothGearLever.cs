using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppMep;
using MelonLoader;
using PBSLoaderCommonUtils;
using PBSLoaderCommonUtils.Veiculos;
using UnityEngine;

namespace BetterAnimations;

public enum EstiloMarcha
{
    Suave,
    Forte
}

/// <summary>
/// Faz transição suave (padrão H: marcha atual -> neutro -> nova marcha, estilo OMSI) entre as próprias
/// malhas 3D de marcha do mod (cambioAGBN / cambioAGB1..6 / cambioAGBR).
/// Identifica cada peça da alavanca pelo deslocamento real entre as marchas engatadas (1..6 e R), separando
/// automaticamente alavanca (incluindo múltiplas peças/coifa) de indicadores no painel e pedais de embreagem
/// que também usem as tags _manualgear_.
/// </summary>
internal sealed class SmoothGearLever
{
    static SmoothGearLever? _active;

    // Deslocamento mínimo entre marchas engatadas (1..6, R) para uma malha ser considerada peça da alavanca
    // (indicadores de marcha no painel e pedais de embreagem ficam na mesma posição entre 1..6).
    const float MinLeverDisplacement = 0.015f;
    const float SetupGiveUpSeconds = 15f;

    readonly MelonLogger.Instance _log;
    readonly MelonPreferences_Entry<bool> _enabled;
    readonly MelonPreferences_Entry<EstiloMarcha> _style;
    readonly MelonPreferences_Entry<float> _resistance;
    ChassisVibration? _vibration;

    internal void SetVibration(ChassisVibration? vibration) => _vibration = vibration;

    internal bool Enabled
    {
        get => _enabled.Value;
        set { if (_enabled.Value == value) return; _enabled.Value = value; BetterAnimationsMod.RequestPrefsSave(); }
    }

    internal EstiloMarcha Style
    {
        get => _style.Value;
        set
        {
            if (_style.Value == value) return;
            _style.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    internal float Resistance
    {
        get => Mathf.Clamp(_resistance.Value, 0f, 1f);
        set
        {
            float c = Mathf.Clamp(value, 0f, 1f);
            if (Mathf.Abs(_resistance.Value - c) < 0.001f) return;
            _resistance.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    MEPControlesBus? _bus;
    bool _ready;
    bool _attempted;
    bool _morphMode;
    float _firstSetupAttempt = -1f;

    // Modo morph (suporta 1 ou mais peças/materiais da alavanca simultaneamente)
    readonly List<MorphPart> _morphParts = new();
    readonly List<MeshRenderer> _hiddenOtherGearRenderers = new();

    // Modo fallback (rotação em torno do pivô durante a transição + malha original ao assentar)
    Vector3 _pivotBusLocal;
    readonly List<NeutralPart> _neutralParts = new();
    readonly Dictionary<int, List<MeshRenderer>> _gearLeverRenderers = new();
    readonly Dictionary<int, Quaternion> _gearRotations = new();

    int _lastTargetGear;
    float _pendingNeutralSince = -1f;
    float _waitingForEngageTime;
    bool _transitionEngagingGear;
    bool _transitionHPattern;
    float _tSpeed;
    Quaternion _currentRot = Quaternion.identity;
    Quaternion _fromRot = Quaternion.identity;
    Quaternion _toRot = Quaternion.identity;
    float _t = 1f;
    float _duration = 0.24f;

    sealed class MorphPart
    {
        public readonly MeshRenderer Renderer;
        public readonly MeshFilter Filter;
        public readonly Mesh OrigMesh;
        public readonly Mesh CloneMesh;
        public readonly Il2CppStructArray<Vector3> WorkVerts;
        public readonly Vector3[] P0Buffer;
        public readonly Dictionary<int, Vector3[]> GearVerts;
        public readonly Dictionary<int, Vector3[]> GateVerts;
        public readonly int MaxGear;
        public Vector3[]? P0;
        public Vector3[]? P1;
        public Vector3[]? P2;
        public Vector3[]? P3;
        public bool UseCubicBezier;

        // Pose base + pivô unificado na base da alavanca para micro-vibração (mantém haste + manopla solidárias!)
        public readonly Vector3 BaseLocalPos;
        public readonly Quaternion BaseLocalRot;
        public Vector3 PivotParent;
        public readonly Quaternion ParentFromBus;
        public readonly Quaternion BusFromParent;
        public bool VibApplied;

        public MorphPart(MeshRenderer renderer, MeshFilter filter, Mesh origMesh, Mesh cloneMesh, Il2CppStructArray<Vector3> workVerts, Dictionary<int, Vector3[]> gearVerts)
        {
            Renderer = renderer;
            Filter = filter;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            WorkVerts = workVerts;
            P0Buffer = new Vector3[workVerts.Length];
            GearVerts = gearVerts;
            var tf = renderer.transform;
            BaseLocalPos = tf.localPosition;
            BaseLocalRot = tf.localRotation;
            Bounds b = origMesh.bounds;
            var raiz = Veiculo.Raiz;
            if (raiz != null && !raiz.WasCollected && tf.parent != null && !tf.parent.WasCollected)
            {
                BusFromParent = Quaternion.Inverse(raiz.rotation) * tf.parent.rotation;
                ParentFromBus = Quaternion.Inverse(BusFromParent);
                // Calcula a base inferior real da alavanca em espaço do ônibus (imune a -90° X do Blender)
                Vector3 ext = b.extents;
                Vector3 c = b.center;
                Vector3 minB = new(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 maxB = new(float.MinValue, float.MinValue, float.MinValue);
                for (int dx = -1; dx <= 1; dx += 2)
                for (int dy = -1; dy <= 1; dy += 2)
                for (int dz = -1; dz <= 1; dz += 2)
                {
                    Vector3 p = raiz.InverseTransformPoint(tf.TransformPoint(new Vector3(c.x + dx * ext.x, c.y + dy * ext.y, c.z + dz * ext.z)));
                    if (p.x < minB.x) minB.x = p.x; if (p.x > maxB.x) maxB.x = p.x;
                    if (p.y < minB.y) minB.y = p.y; if (p.y > maxB.y) maxB.y = p.y;
                    if (p.z < minB.z) minB.z = p.z; if (p.z > maxB.z) maxB.z = p.z;
                }
                Vector3 baseBus = new((minB.x + maxB.x) * 0.5f, minB.y, (minB.z + maxB.z) * 0.5f);
                PivotParent = tf.parent.InverseTransformPoint(raiz.TransformPoint(baseBus));
            }
            else
            {
                BusFromParent = Quaternion.identity;
                ParentFromBus = Quaternion.identity;
                Vector3 meshPivot = new(b.center.x, b.min.y, b.center.z);
                PivotParent = BaseLocalPos + BaseLocalRot * Vector3.Scale(meshPivot, tf.localScale);
            }
            int max = 0;
            foreach (int g in gearVerts.Keys) if (g > max) max = g;
            MaxGear = max;
            GateVerts = BuildRailGates(gearVerts);
        }

        public Vector3[]? VertsFor(int gear)
        {
            if (GearVerts.TryGetValue(gear, out var v)) return v;
            if (gear > MaxGear && MaxGear > 0 && GearVerts.TryGetValue(MaxGear, out var m)) return m;
            return GearVerts.TryGetValue(0, out var n) ? n : null;
        }

        public Vector3[]? GateFor(int gear)
        {
            if (GateVerts.TryGetValue(gear, out var g)) return g;
            return GearVerts.TryGetValue(0, out var n) ? n : null;
        }

        // Calcula o ponto lateral exato de cada trilho do padrão H (1/2, 3/4, 5/6, R) a partir das próprias malhas 3D:
        // - Trilho 1/2: ponto médio entre 1ª e 2ª (lateral esquerda na altura do neutro)
        // - Trilho 3/4: próprio neutro (centro)
        // - Trilho 5/6: ponto médio entre 5ª e 6ª (ou, em câmbio de 5 marchas, 5ª menos o avanço frontal 3ª-N)
        static Dictionary<int, Vector3[]> BuildRailGates(Dictionary<int, Vector3[]> gv)
        {
            var gates = new Dictionary<int, Vector3[]>();
            if (!gv.TryGetValue(0, out var neutral)) return gates;
            int count = neutral.Length;

            gates[0] = neutral;
            gates[3] = neutral;
            gates[4] = neutral;

            if (gv.TryGetValue(1, out var g1) && gv.TryGetValue(2, out var g2))
            {
                var gate12 = Midpoint(g1, g2);
                gates[1] = gate12;
                gates[2] = gate12;
            }
            else if (gv.TryGetValue(1, out g1) && gv.TryGetValue(3, out var g3a))
            {
                gates[1] = SubtractThrow(g1, g3a, neutral);
            }

            if (gv.TryGetValue(5, out var g5) && gv.TryGetValue(6, out var g6))
            {
                var gate56 = Midpoint(g5, g6);
                gates[5] = gate56;
                gates[6] = gate56;
            }
            else if (gv.TryGetValue(5, out g5) && gv.TryGetValue(3, out var g3b))
            {
                // Câmbio de 5 marchas sem 6ª: remove apenas o componente frontal (3ª - N) mantendo o deslocamento lateral da 5ª
                var gate56 = SubtractThrow(g5, g3b, neutral);
                gates[5] = gate56;
                gates[6] = gate56;
            }

            if (gv.TryGetValue(-1, out var gr))
            {
                // Usa apenas marcha puramente longitudinal (3ª ou 4ª) como referência para não contaminar a ré com deslocamento lateral da 1ª!
                Vector3[]? fwdRef = gv.TryGetValue(3, out var g3c) ? g3c : (gv.TryGetValue(4, out var g4c) ? g4c : null);
                if (fwdRef != null)
                {
                    var gateR = new Vector3[count];
                    // Usa vetor médio de avanço longitudinal para projetar o componente frente/trás
                    Vector3 avgFwd = Vector3.zero;
                    int step = Mathf.Max(1, count / 64);
                    int samples = 0;
                    for (int i = 0; i < count; i += step) { avgFwd += fwdRef[i] - neutral[i]; samples++; }
                    if (samples > 0) avgFwd /= samples;
                    float fwdSq = avgFwd.sqrMagnitude;
                    if (fwdSq > 1e-6f)
                    {
                        Vector3 avgR = Vector3.zero;
                        for (int i = 0; i < count; i += step) avgR += gr[i] - neutral[i];
                        avgR /= samples;
                        float proj = Vector3.Dot(avgR, avgFwd) / fwdSq;
                        for (int i = 0; i < count; i++)
                            gateR[i] = gr[i] - (fwdRef[i] - neutral[i]) * proj;
                        gates[-1] = gateR;
                    }
                    else
                    {
                        gates[-1] = neutral;
                    }
                }
                else
                {
                    gates[-1] = neutral;
                }
            }

            return gates;
        }

        static Vector3[] Midpoint(Vector3[] a, Vector3[] b)
        {
            var r = new Vector3[a.Length];
            for (int i = 0; i < a.Length; i++) r[i] = (a[i] + b[i]) * 0.5f;
            return r;
        }

        static Vector3[] SubtractThrow(Vector3[] gearVerts, Vector3[] fwdGearVerts, Vector3[] neutralVerts)
        {
            var r = new Vector3[gearVerts.Length];
            for (int i = 0; i < gearVerts.Length; i++)
                r[i] = gearVerts[i] - (fwdGearVerts[i] - neutralVerts[i]);
            return r;
        }
    }

    readonly struct NeutralPart
    {
        public readonly MeshRenderer Renderer;
        public readonly Transform Transform;
        public readonly Vector3 OrigPosInBus;
        public readonly Quaternion OrigRotInBus;

        public NeutralPart(MeshRenderer renderer, Transform transform, Vector3 origPosInBus, Quaternion origRotInBus)
        {
            Renderer = renderer;
            Transform = transform;
            OrigPosInBus = origPosInBus;
            OrigRotInBus = origRotInBus;
        }
    }

    internal SmoothGearLever(string modName, MelonLogger.Instance log)
    {
        _log = log;
        _active = this;
        var cat = MelonPreferences.CreateCategory(modName, BetterAnimationsMod.CategoryDisplayName);
        _enabled = cat.CreateEntry("AlavancaMarchaSuave", true, "Alavanca de marcha suave (estilo OMSI)",
            "Faz transição suave em padrão H entre as malhas da alavanca de câmbio manual.");
        _style = cat.CreateEntry("EstiloMarcha", EstiloMarcha.Suave, "Estilo do engate da marcha",
            "Suave: assenta macio no fim. Forte: vence a resistência e encaixa com batida seca no batente, sem quicar.");
        _resistance = cat.CreateEntry("ResistenciaMarcha", 0.75f, "Resistência mecânica do câmbio",
            "Sensação de engate duro/pesado com resistência no sincronizador antes de encaixar a marcha (0 = leve, 1 = bem duro).");
    }

    bool _checkedExtraConflict;

    void DisableCommonExtraConflictIfNeeded()
    {
        if (_checkedExtraConflict) return;
        _checkedExtraConflict = true;
        try
        {
            var extraCat = MelonPreferences.GetCategory("PBSLoaderCommonExtra");
            var extraEntry = extraCat?.GetEntry<bool>("AlavancaMarchaSuave");
            if (extraEntry != null && extraEntry.Value)
            {
                extraEntry.Value = false;
                MelonPreferences.Save();
                _log.Msg("[AlavancaSuave] conflito resolvido: AlavancaMarchaSuave do PBSLoaderCommonExtra foi desativada automaticamente.");
            }
        }
        catch { }
    }

    internal void OnVehicleChanged()
    {
        RestoreIfNeeded();
        ResetState();
    }

    internal void Tick()
    {
        if (Sdk.ModoSeguro || !_enabled.Value)
        {
            if (_ready) { RestoreIfNeeded(); ResetState(); }
            return;
        }

        // Evita conflito com a versão antiga da alavanca em PBSLoaderCommonExtra (que sobrescrevia sharedMesh)
        DisableCommonExtraConflictIfNeeded();

        if (!Veiculo.Existe)
        {
            if (_ready || _attempted) { RestoreIfNeeded(); ResetState(); }
            return;
        }

        var bus = Avancado.Controles;
        if (bus == null || bus.WasCollected)
        {
            if (_ready || _attempted) { RestoreIfNeeded(); ResetState(); }
            return;
        }

        if (_bus == null || _bus.WasCollected || _bus.Pointer != bus.Pointer)
        {
            RestoreIfNeeded();
            ResetState();
            _bus = bus;
        }

        if (!_ready)
        {
            if (_attempted) return;
            TrySetup(bus);
            if (!_ready) return;
        }

        if (!bus.ehCambioManual || bus.ehSoAutomatico || !bus.animarCambioManual) return;

        int gear = ResolveTargetGear(bus);
        if (gear != _lastTargetGear)
        {
            StartTransition(_lastTargetGear, gear);
            _lastTargetGear = gear;
        }

        AdvanceAnimation(Time.deltaTime, bus);
        ApplyCurrentVisibilityAndPose(bus);
        ApplyGearLeverVibration();
    }

    void ApplyGearLeverVibration()
    {
        if (!_morphMode || _morphParts.Count == 0) return;

        Vector3 rotDeg = Vector3.zero;
        bool active = _vibration != null && _vibration.Enabled && _vibration.InteriorEnabled;
        if (active) _vibration!.GetGearLeverVibration(out rotDeg);

        Quaternion dRotBus = active ? Quaternion.Euler(rotDeg) : Quaternion.identity;

        for (int i = 0; i < _morphParts.Count; i++)
        {
            var mp = _morphParts[i];
            if (mp.Renderer == null || mp.Renderer.WasCollected) continue;
            var tf = mp.Renderer.transform;
            if (tf == null || tf.WasCollected) continue;

            if (active)
            {
                // Rotação pura na base inferior da alavanca (zero deslocamento linear -> base nunca sai do encaixe!)
                Quaternion dRot = mp.ParentFromBus * dRotBus * mp.BusFromParent;
                tf.localPosition = mp.PivotParent + dRot * (mp.BaseLocalPos - mp.PivotParent);
                tf.localRotation = dRot * mp.BaseLocalRot;
                mp.VibApplied = true;
            }
            else if (mp.VibApplied)
            {
                tf.localPosition = mp.BaseLocalPos;
                tf.localRotation = mp.BaseLocalRot;
                mp.VibApplied = false;
            }
        }
    }

    // Chamado logo após MEPControlesBus.AtualizaCambioManual para impedir que o jogo pisque a malha antiga.
    void OnGameUpdatedManualGear(MEPControlesBus bus)
    {
        if (Sdk.ModoSeguro || !_ready || !_enabled.Value || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;
        int gear = ResolveTargetGear(bus);
        if (gear != _lastTargetGear)
        {
            StartTransition(_lastTargetGear, gear);
            _lastTargetGear = gear;
        }
        ApplyCurrentVisibilityAndPose(bus);
    }

    int ResolveTargetGear(MEPControlesBus bus)
    {
        int actual = CurrentGear(bus);
        int desired = bus.busMarchaManual_DESEJADAviaInput;
        bool shifting = Veiculo.Cambio.Trocando || bus.tahTrocandoDeMarcha;

        // Durante a troca de marcha (ex.: 1 -> 2), o VPP passa momentaneamente por 0 (neutro).
        // Se estiver trocando e o input já aponta para a nova marcha engatada, usamos ela direto.
        if (shifting && desired != 0 && actual == 0)
        {
            _pendingNeutralSince = -1f;
            return desired;
        }

        if (actual != 0)
        {
            _pendingNeutralSince = -1f;
            return actual;
        }

        // actual == 0: se veio de uma marcha engatada, segura brevemente (Time.time para respeitar pausa)
        // enquanto o câmbio está trocando para permitir 1<->2 e 5<->6 irem direto sem puxar pro neutro.
        if (_lastTargetGear != 0)
        {
            float now = Time.time;
            if (_pendingNeutralSince < 0f) _pendingNeutralSince = now;
            float espera = shifting ? 0.45f : 0.08f;
            if (now - _pendingNeutralSince < espera) return _lastTargetGear;
        }

        return 0;
    }

    static int CurrentGear(MEPControlesBus bus)
    {
        int g = Veiculo.Cambio.Marcha;
        if (g == 0 && bus.busMarchaManual != 0) g = bus.busMarchaManual;
        return g;
    }

    void ApplyCurrentVisibilityAndPose(MEPControlesBus bus)
    {
        if (_morphMode) ApplyMorphVisibility(bus);
        else ApplyRotationPose(bus);
    }

    void TrySetup(MEPControlesBus bus)
    {
        if (!bus.ehCambioManual || bus.ehSoAutomatico || !bus.animarCambioManual)
        {
            _attempted = true;
            return;
        }

        var neutralArr = bus.cambioAGBN;
        if (neutralArr == null || neutralArr.Length == 0)
        {
            _attempted = true;
            return;
        }

        float now = Time.unscaledTime;
        if (_firstSetupAttempt < 0f) _firstSetupAttempt = now;
        bool timedOut = now - _firstSetupAttempt >= SetupGiveUpSeconds;

        var busTf = bus.transform;
        var allGearArrays = new (int gear, Il2CppReferenceArray<MeshRenderer>? arr)[]
        {
            (-1, bus.cambioAGBR),
            (1, bus.cambioAGB1),
            (2, bus.cambioAGB2),
            (3, bus.cambioAGB3),
            (4, bus.cambioAGB4),
            (5, bus.cambioAGB5),
            (6, bus.cambioAGB6),
        };

        // Aguarda carregamento de cambioAGBN e pelo menos 2 outras marchas (ou timeout de 15 s).
        bool neutralLoaded = false;
        for (int i = 0; i < neutralArr.Length; i++)
        {
            var r = neutralArr[i];
            if (r != null && !r.WasCollected && TryComputeRendererBounds(busTf, r, out _)) { neutralLoaded = true; break; }
        }
        int loadedOtherGears = 0;
        for (int g = 0; g < allGearArrays.Length; g++)
        {
            var arr = allGearArrays[g].arr;
            if (arr == null) continue;
            for (int i = 0; i < arr.Length; i++)
            {
                var r = arr[i];
                if (r != null && !r.WasCollected && TryComputeRendererBounds(busTf, r, out _)) { loadedOtherGears++; break; }
            }
        }
        if (!neutralLoaded || loadedOtherGears < 2)
        {
            if (timedOut) _attempted = true;
            return;
        }

        // 1. Modo morph exato por peça: avalia CADA MeshRenderer de cambioAGBN individualmente.
        if (TrySetupMorphByDisplacement(busTf, neutralArr, allGearArrays, out int preservedCount))
        {
            _lastTargetGear = CurrentGear(bus);
            _t = 1f;
            for (int i = 0; i < _morphParts.Count; i++)
            {
                var mp = _morphParts[i];
                var initVerts = mp.VertsFor(_lastTargetGear);
                mp.P0 = mp.P1 = mp.P2 = mp.P3 = initVerts;
                mp.UseCubicBezier = false;
                if (initVerts != null)
                {
                    initVerts.AsSpan().CopyTo(mp.WorkVerts.AsSpan());
                    mp.CloneMesh.vertices = mp.WorkVerts;
                    Bounds unionB = mp.CloneMesh.bounds;
                    foreach (var gv in mp.GearVerts.Values)
                    {
                        int step = Mathf.Max(1, gv.Length / 64);
                        for (int k = 0; k < gv.Length; k += step) unionB.Encapsulate(gv[k]);
                    }
                    Vector3 s = mp.Renderer.transform.lossyScale;
                    float minS = Mathf.Min(Mathf.Abs(s.x), Mathf.Min(Mathf.Abs(s.y), Mathf.Abs(s.z)));
                    unionB.Expand(minS > 0.0005f ? 0.15f / minS : 0.15f);
                    mp.CloneMesh.bounds = unionB;
                }
            }

            // Alavanca multi-peça (haste + manopla + coifa separados por arquitetura do jogo):
            // compartilha o MESMO pivô inferior unificado na base para todas as peças girarem juntas sem descolar na vibração!
            if (_morphParts.Count > 1)
            {
                var raiz = Veiculo.Raiz;
                if (raiz != null && !raiz.WasCollected)
                {
                    Vector3 minB = new(float.MaxValue, float.MaxValue, float.MaxValue);
                    Vector3 maxB = new(float.MinValue, float.MinValue, float.MinValue);
                    for (int i = 0; i < _morphParts.Count; i++)
                    {
                        var mp = _morphParts[i];
                        var tf = mp.Renderer.transform;
                        Bounds b = mp.OrigMesh.bounds;
                        Vector3 ext = b.extents, c = b.center;
                        for (int dx = -1; dx <= 1; dx += 2)
                        for (int dy = -1; dy <= 1; dy += 2)
                        for (int dz = -1; dz <= 1; dz += 2)
                        {
                            Vector3 p = raiz.InverseTransformPoint(tf.TransformPoint(new Vector3(c.x + dx * ext.x, c.y + dy * ext.y, c.z + dz * ext.z)));
                            if (p.x < minB.x) minB.x = p.x; if (p.x > maxB.x) maxB.x = p.x;
                            if (p.y < minB.y) minB.y = p.y; if (p.y > maxB.y) maxB.y = p.y;
                            if (p.z < minB.z) minB.z = p.z; if (p.z > maxB.z) maxB.z = p.z;
                        }
                    }
                    Vector3 sharedBaseBus = new((minB.x + maxB.x) * 0.5f, minB.y, (minB.z + maxB.z) * 0.5f);
                    for (int i = 0; i < _morphParts.Count; i++)
                    {
                        var tf = _morphParts[i].Renderer.transform;
                        if (tf.parent != null && !tf.parent.WasCollected)
                            _morphParts[i].PivotParent = tf.parent.InverseTransformPoint(raiz.TransformPoint(sharedBaseBus));
                    }
                }
            }
            _morphMode = true;
            _ready = true;
            _attempted = true;
            _log.Msg($"[AlavancaSuave] modo morph ativado ({_morphParts.Count} peça(s), {preservedCount} peça(s) não-alavanca preservada(s))");
            return;
        }

        // 2. Fallback por rotação (quando a topologia difere entre marchas): encontra peças que se deslocam
        // entre as marchas engatadas usando caixas delimitadoras.
        if (TrySetupRotationFallback(busTf, neutralArr, allGearArrays, out int fallbackPreserved))
        {
            _lastTargetGear = CurrentGear(bus);
            _currentRot = _fromRot = _toRot = RotationFor(_lastTargetGear);
            _t = 1f;
            _morphMode = false;
            _ready = true;
            _attempted = true;
            _log.Msg($"[AlavancaSuave] modo rotação ativado ({_neutralParts.Count} peça(s), {_gearRotations.Count - 1} marchas, {fallbackPreserved} preservada(s))");
            return;
        }

        _attempted = true;
    }

    bool TrySetupMorphByDisplacement(
        Transform busTf,
        Il2CppReferenceArray<MeshRenderer> neutralArr,
        (int gear, Il2CppReferenceArray<MeshRenderer>? arr)[] allGearArrays,
        out int preservedCount)
    {
        _morphParts.Clear();
        _hiddenOtherGearRenderers.Clear();
        preservedCount = 0;

        var createdClones = new List<(MeshFilter mf, Mesh orig, Mesh clone)>();
        var usedOtherRenderers = new HashSet<IntPtr>();

        try
        {
            for (int n = 0; n < neutralArr.Length; n++)
            {
                var nr = neutralArr[n];
                if (nr == null || nr.WasCollected) continue;
                if (!TryComputeRendererBounds(busTf, nr, out Bounds nBounds)) { preservedCount++; continue; }

                // Ignora objetos muito pequenos (dígitos no painel) ou muito largos (malha mesclada com painel).
                float maxDim = Mathf.Max(nBounds.size.x, Mathf.Max(nBounds.size.y, nBounds.size.z));
                if (maxDim < 0.08f || nBounds.size.x > 0.50f || nBounds.size.z > 0.50f)
                {
                    preservedCount++;
                    continue;
                }

                var mf = nr.GetComponent<MeshFilter>();
                if (mf == null || mf.WasCollected) { preservedCount++; continue; }
                var neutralMesh = mf.sharedMesh;
                if (neutralMesh == null || neutralMesh.WasCollected || !neutralMesh.isReadable) { preservedCount++; continue; }

                var nVertsRaw = neutralMesh.vertices;
                if (nVertsRaw == null || nVertsRaw.Length == 0) { preservedCount++; continue; }

                int count = nVertsRaw.Length;
                string? matName = nr.sharedMaterial != null && !nr.sharedMaterial.WasCollected ? nr.sharedMaterial.name : null;
                var nVerts = new Vector3[count];
                for (int i = 0; i < count; i++) nVerts[i] = nVertsRaw[i];

                Bounds searchRegion = nBounds;
                searchRegion.Expand(0.35f);

                Matrix4x4 worldToNeutralLocal = nr.transform.worldToLocalMatrix;
                var gearVerts = new Dictionary<int, Vector3[]> { [0] = nVerts };
                var matchedOthers = new List<MeshRenderer>();

                for (int g = 0; g < allGearArrays.Length; g++)
                {
                    var (gear, arr) = allGearArrays[g];
                    if (arr == null || arr.Length == 0) continue;

                    MeshRenderer? match = FindMatchingRendererInRegion(busTf, arr, searchRegion, nBounds.center, count, matName, usedOtherRenderers);
                    if (match == null) continue;

                    var gmf = match.GetComponent<MeshFilter>();
                    if (gmf == null || gmf.WasCollected) continue;
                    var gmesh = gmf.sharedMesh;
                    if (gmesh == null || gmesh.WasCollected || !gmesh.isReadable) continue;
                    var gVertsRaw = gmesh.vertices;
                    if (gVertsRaw == null || gVertsRaw.Length != count) continue;

                    Matrix4x4 toNeutralLocal = worldToNeutralLocal * match.transform.localToWorldMatrix;
                    var converted = new Vector3[count];
                    for (int i = 0; i < count; i++) converted[i] = toNeutralLocal.MultiplyPoint3x4(gVertsRaw[i]);

                    gearVerts[gear] = converted;
                    matchedOthers.Add(match);
                }

                // Checa se os vértices realmente se movem entre as marchas engatadas (1..6 e R).
                // Pedais de embreagem (idênticos em 1..6 e R) e indicadores de painel (< 1.5 cm) são descartados aqui.
                if (gearVerts.Count <= 2 || MaxEngagedGearDisplacement(nr.transform, gearVerts) < MinLeverDisplacement)
                {
                    preservedCount++;
                    continue;
                }

                var clone = UnityEngine.Object.Instantiate(neutralMesh);
                clone.name = neutralMesh.name + "_SmoothMorph";
                clone.MarkDynamic();
                createdClones.Add((mf, neutralMesh, clone));
                _morphParts.Add(new MorphPart(nr, mf, neutralMesh, clone, new Il2CppStructArray<Vector3>(count), gearVerts));

                for (int i = 0; i < matchedOthers.Count; i++)
                {
                    usedOtherRenderers.Add(matchedOthers[i].Pointer);
                    _hiddenOtherGearRenderers.Add(matchedOthers[i]);
                }
            }

            if (_morphParts.Count == 0) goto Fail;

            for (int i = 0; i < createdClones.Count; i++)
                createdClones[i].mf.sharedMesh = createdClones[i].clone;
            return true;
        }
        catch (Exception e)
        {
            _log.Warning($"[AlavancaSuave] falha no morph: {e.Message}");
        }

    Fail:
        for (int i = 0; i < createdClones.Count; i++)
        {
            if (createdClones[i].clone != null && !createdClones[i].clone.WasCollected)
                UnityEngine.Object.Destroy(createdClones[i].clone);
        }
        _morphParts.Clear();
        _hiddenOtherGearRenderers.Clear();
        return false;
    }

    static float MaxEngagedGearDisplacement(Transform neutralTf, Dictionary<int, Vector3[]> gearVerts)
    {
        Vector3[]? reference = null;
        float maxDistSq = 0f;
        Vector3 scale = neutralTf.lossyScale;

        foreach (var kv in gearVerts)
        {
            if (kv.Key == 0) continue; // compara somente marchas engatadas (-1, 1..6) entre si
            if (reference == null) { reference = kv.Value; continue; }

            var verts = kv.Value;
            int step = Mathf.Max(1, verts.Length / 64);
            for (int i = 0; i < verts.Length; i += step)
            {
                Vector3 d = verts[i] - reference[i];
                float dx = d.x * scale.x, dy = d.y * scale.y, dz = d.z * scale.z;
                float distSq = dx * dx + dy * dy + dz * dz;
                if (distSq > maxDistSq) maxDistSq = distSq;
            }
        }

        return Mathf.Sqrt(maxDistSq);
    }

    static MeshRenderer? FindMatchingRendererInRegion(
        Transform busTf,
        Il2CppReferenceArray<MeshRenderer> arr,
        Bounds region,
        Vector3 neutralCenter,
        int vertexCount,
        string? matName,
        HashSet<IntPtr> alreadyUsed)
    {
        MeshRenderer? bestMat = null;
        float bestMatDist = float.MaxValue;
        MeshRenderer? bestAny = null;
        float bestAnyDist = float.MaxValue;

        for (int i = 0; i < arr.Length; i++)
        {
            var r = arr[i];
            if (r == null || r.WasCollected || alreadyUsed.Contains(r.Pointer)) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected) continue;
            var mesh = mf.sharedMesh;
            if (mesh == null || mesh.WasCollected || mesh.vertexCount != vertexCount) continue;
            if (!TryComputeRendererBounds(busTf, r, out Bounds rb) || !region.Intersects(rb)) continue;

            float distSq = (rb.center - neutralCenter).sqrMagnitude;
            bool sameMat = !string.IsNullOrEmpty(matName) && r.sharedMaterial != null && !r.sharedMaterial.WasCollected && r.sharedMaterial.name == matName;
            if (sameMat)
            {
                if (distSq < bestMatDist) { bestMatDist = distSq; bestMat = r; }
            }
            else if (distSq < bestAnyDist)
            {
                bestAnyDist = distSq; bestAny = r;
            }
        }
        return bestMat ?? bestAny;
    }

    bool TrySetupRotationFallback(
        Transform busTf,
        Il2CppReferenceArray<MeshRenderer> neutralArr,
        (int gear, Il2CppReferenceArray<MeshRenderer>? arr)[] allGearArrays,
        out int preservedCount)
    {
        preservedCount = 0;

        // Procura em cambioAGBN o candidato cujas marchas engatadas (1..6, R) têm maior deslocamento de centro.
        MeshRenderer? bestAnchor = null;
        Bounds bestAnchorBounds = default;
        float bestSpread = 0f;

        var validNeutral = new List<(MeshRenderer r, Bounds b)>();
        for (int i = 0; i < neutralArr.Length; i++)
        {
            var r = neutralArr[i];
            if (r == null || r.WasCollected) continue;
            if (!TryComputeRendererBounds(busTf, r, out Bounds rb)) continue;
            validNeutral.Add((r, rb));

            float maxDim = Mathf.Max(rb.size.x, Mathf.Max(rb.size.y, rb.size.z));
            if (maxDim < 0.08f || rb.size.x > 0.50f || rb.size.z > 0.50f) continue;

            Bounds search = rb;
            search.Expand(0.35f);
            Vector3? refCenter = null;
            float spread = 0f;

            for (int g = 0; g < allGearArrays.Length; g++)
            {
                var arr = allGearArrays[g].arr;
                if (arr == null) continue;
                bool has = false;
                Bounds gb = default;
                for (int j = 0; j < arr.Length; j++)
                {
                    var gr = arr[j];
                    if (gr == null || gr.WasCollected) continue;
                    if (!TryComputeRendererBounds(busTf, gr, out Bounds grb) || !search.Intersects(grb)) continue;
                    if (!has) { gb = grb; has = true; }
                    else gb.Encapsulate(grb);
                }
                if (!has) continue;
                if (refCenter == null) refCenter = gb.center;
                else spread = Mathf.Max(spread, Vector3.Distance(gb.center, refCenter.Value));
            }

            if (spread > bestSpread)
            {
                bestSpread = spread;
                bestAnchor = r;
                bestAnchorBounds = rb;
            }
        }

        if (bestAnchor == null || bestSpread < MinLeverDisplacement) return false;

        Bounds neutralRegion = bestAnchorBounds;
        neutralRegion.Expand(0.20f);
        var neutralLeverRenderers = new List<MeshRenderer>();
        for (int i = 0; i < validNeutral.Count; i++)
        {
            if (neutralRegion.Intersects(validNeutral[i].b)) neutralLeverRenderers.Add(validNeutral[i].r);
            else preservedCount++;
        }

        Bounds gearSearchRegion = bestAnchorBounds;
        gearSearchRegion.Expand(0.35f);

        _gearLeverRenderers.Clear();
        _gearLeverRenderers[0] = neutralLeverRenderers;
        for (int g = 0; g < allGearArrays.Length; g++)
            CollectGearRenderers(busTf, allGearArrays[g].gear, allGearArrays[g].arr, gearSearchRegion);

        if (_gearLeverRenderers.Count <= 1) return false;
        if (!TryComputeLeverPivotAndKnob(busTf, neutralLeverRenderers, out _pivotBusLocal, out Vector3 neutralKnob)) return false;

        Vector3 neutralDir = neutralKnob - _pivotBusLocal;
        if (neutralDir.sqrMagnitude < 1e-4f) return false;
        neutralDir.Normalize();

        _gearRotations.Clear();
        _gearRotations[0] = Quaternion.identity;
        foreach (var kv in _gearLeverRenderers)
        {
            if (kv.Key == 0) continue;
            if (!TryComputeLeverPivotAndKnob(busTf, kv.Value, out _, out Vector3 knob)) continue;
            Vector3 dir = knob - _pivotBusLocal;
            if (dir.sqrMagnitude < 1e-4f) continue;
            _gearRotations[kv.Key] = Quaternion.FromToRotation(neutralDir, dir.normalized);
        }

        if (_gearRotations.Count <= 1) return false;

        _neutralParts.Clear();
        Quaternion invBusRot = Quaternion.Inverse(busTf.rotation);
        for (int i = 0; i < neutralLeverRenderers.Count; i++)
        {
            var r = neutralLeverRenderers[i];
            var tf = r.transform;
            _neutralParts.Add(new NeutralPart(r, tf, busTf.InverseTransformPoint(tf.position), invBusRot * tf.rotation));
        }

        return _neutralParts.Count > 0;
    }

    void CollectGearRenderers(Transform busTf, int gear, Il2CppReferenceArray<MeshRenderer>? arr, Bounds searchRegion)
    {
        if (arr == null || arr.Length == 0) return;
        var list = new List<MeshRenderer>();
        for (int i = 0; i < arr.Length; i++)
        {
            var r = arr[i];
            if (r == null || r.WasCollected) continue;
            if (!TryComputeRendererBounds(busTf, r, out Bounds rb)) continue;
            if (!searchRegion.Intersects(rb)) continue;
            list.Add(r);
        }
        if (list.Count > 0) _gearLeverRenderers[gear] = list;
    }

    static bool TryComputeRendererBounds(Transform busTf, MeshRenderer r, out Bounds result)
    {
        result = default;
        var mf = r.GetComponent<MeshFilter>();
        if (mf == null || mf.WasCollected) return false;
        var mesh = mf.sharedMesh;
        if (mesh == null || mesh.WasCollected) return false;

        Bounds mb = mesh.bounds;
        Matrix4x4 toBus = busTf.worldToLocalMatrix * r.transform.localToWorldMatrix;
        Vector3 c = mb.center;
        Vector3 e = mb.extents;

        bool first = true;
        for (int sx = -1; sx <= 1; sx += 2)
            for (int sy = -1; sy <= 1; sy += 2)
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    Vector3 p = toBus.MultiplyPoint3x4(new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z));
                    if (first) { result = new Bounds(p, Vector3.zero); first = false; }
                    else result.Encapsulate(p);
                }

        return !first;
    }

    static bool TryComputeLeverPivotAndKnob(Transform busTf, List<MeshRenderer> renderers, out Vector3 pivot, out Vector3 knob)
    {
        pivot = Vector3.zero;
        knob = Vector3.zero;

        Matrix4x4 worldToBus = busTf.worldToLocalMatrix;
        var points = new List<Vector3>();
        float minY = float.MaxValue, maxY = float.MinValue;

        for (int i = 0; i < renderers.Count; i++)
        {
            var r = renderers[i];
            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected) continue;
            var mesh = mf.sharedMesh;
            if (mesh == null || mesh.WasCollected || !mesh.isReadable) continue;

            var verts = mesh.vertices;
            if (verts == null || verts.Length == 0) continue;
            Matrix4x4 toBus = worldToBus * r.transform.localToWorldMatrix;

            for (int v = 0; v < verts.Length; v++)
            {
                Vector3 p = toBus.MultiplyPoint3x4(verts[v]);
                points.Add(p);
                if (p.y < minY) minY = p.y;
                if (p.y > maxY) maxY = p.y;
            }
        }

        if (points.Count > 0 && maxY - minY > 0.03f)
        {
            float h = maxY - minY;
            float topCut = maxY - Mathf.Max(0.02f, h * 0.18f);
            float botCut = minY + Mathf.Max(0.02f, h * 0.15f);

            Vector3 topSum = Vector3.zero, botSum = Vector3.zero;
            int topCount = 0, botCount = 0;
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 p = points[i];
                if (p.y >= topCut) { topSum += p; topCount++; }
                if (p.y <= botCut) { botSum += p; botCount++; }
            }

            if (topCount > 0 && botCount > 0)
            {
                knob = topSum / topCount;
                Vector3 bot = botSum / botCount;
                pivot = new Vector3(bot.x, minY, bot.z);
                return true;
            }
        }

        bool hasAny = false;
        Bounds combined = default;
        for (int i = 0; i < renderers.Count; i++)
        {
            if (!TryComputeRendererBounds(busTf, renderers[i], out Bounds rb)) continue;
            if (!hasAny) { combined = rb; hasAny = true; }
            else combined.Encapsulate(rb);
        }
        if (!hasAny) return false;

        pivot = new Vector3(combined.center.x, combined.min.y, combined.center.z);
        knob = new Vector3(combined.center.x, combined.max.y, combined.center.z);
        return true;
    }

    Quaternion RotationFor(int gear)
    {
        if (_gearRotations.TryGetValue(gear, out Quaternion q)) return q;
        int maxGear = 0;
        foreach (int g in _gearRotations.Keys) if (g > maxGear) maxGear = g;
        if (gear > maxGear && maxGear > 0 && _gearRotations.TryGetValue(maxGear, out Quaternion mq)) return mq;
        return Quaternion.identity;
    }

    // 1 <-> 2 e 5 <-> 6 vão direto no mesmo trilho sem passar pelo neutro;
    // 3 <-> 4, 4 <-> 5 e demais trocas entre marchas engatadas passam pelo neutro.
    static bool ShouldPassThroughNeutral(int fromGear, int toGear)
    {
        if (fromGear == 0 || toGear == 0) return false;
        if ((fromGear == 1 && toGear == 2) || (fromGear == 2 && toGear == 1)) return false;
        if ((fromGear == 5 && toGear == 6) || (fromGear == 6 && toGear == 5)) return false;
        return true;
    }

    static bool IsLateralRail(int gear) => gear == 1 || gear == 2 || gear == 5 || gear == 6 || gear < 0;

    void StartTransition(int fromGear, int toGear)
    {
        _t = 0f;
        _tSpeed = 0f;
        _waitingForEngageTime = 0f;
        _transitionEngagingGear = toGear != 0;
        _transitionHPattern = ShouldPassThroughNeutral(fromGear, toGear);
        _duration = toGear == 0 ? 0.17f : (_transitionHPattern ? 0.28f : 0.24f);

        if (_morphMode)
        {
            for (int i = 0; i < _morphParts.Count; i++)
            {
                var mp = _morphParts[i];
                mp.WorkVerts.AsSpan().CopyTo(mp.P0Buffer);

                var neutral = mp.VertsFor(0);
                var target = mp.VertsFor(toGear);
                mp.P0 = mp.P0Buffer;
                mp.P3 = target;

                if (target == null || neutral == null)
                {
                    mp.P1 = mp.P2 = null;
                    mp.UseCubicBezier = false;
                    continue;
                }

                if (_transitionHPattern)
                {
                    // Curva Bézier cúbica C∞ fluida (P0 -> P1 -> P2 -> P3):
                    // Ex. 4 -> 5: (4 -> Neutro -> Lateral da 5ª -> 5ª) — puxa pro neutro, vai lateralmente e avança pra 5ª!
                    // Ex. 5 -> 4: (5ª -> Lateral da 5ª -> Neutro -> 4ª)
                    // Ex. 2 -> 3: (2ª -> Lateral da 1/2 -> Neutro -> 3ª)
                    // Ex. 3 -> 4: (3ª -> Neutro -> Neutro -> 4ª)
                    var fromGate = IsLateralRail(fromGear) ? mp.GateFor(fromGear) ?? neutral : neutral;
                    var toGate = IsLateralRail(toGear) ? mp.GateFor(toGear) ?? neutral : neutral;
                    mp.P1 = fromGate;
                    mp.P2 = toGate;
                    mp.UseCubicBezier = true;
                }
                else if (fromGear == 0 && IsLateralRail(toGear))
                {
                    // Neutro -> marcha lateral (ex.: N -> 5ª ou N -> 1ª): curva lateralmente pro trilho antes de empurrar!
                    var toGate = mp.GateFor(toGear);
                    if (toGate != null && toGate != neutral)
                    {
                        mp.P1 = toGate;
                        mp.P2 = toGate;
                        mp.UseCubicBezier = true;
                    }
                    else
                    {
                        mp.P1 = mp.P2 = null;
                        mp.UseCubicBezier = false;
                    }
                }
                else if (toGear == 0 && IsLateralRail(fromGear))
                {
                    // Marcha lateral -> Neutro (ex.: 5ª -> N): puxa reto pro trilho lateral e desliza pro centro.
                    var fromGate = mp.GateFor(fromGear);
                    if (fromGate != null && fromGate != neutral)
                    {
                        mp.P1 = fromGate;
                        mp.P2 = fromGate;
                        mp.UseCubicBezier = true;
                    }
                    else
                    {
                        mp.P1 = mp.P2 = null;
                        mp.UseCubicBezier = false;
                    }
                }
                else
                {
                    // 1 <-> 2, 5 <-> 6, N <-> 3, N <-> 4: reto no mesmo trilho (exatamente como o 1 <-> 2 suave).
                    mp.P1 = mp.P2 = null;
                    mp.UseCubicBezier = false;
                }
            }
            return;
        }

        _fromRot = _currentRot;
        _toRot = RotationFor(toGear);
    }

    // Curva contínua com resistência mecânica centrada em 50%:
    // - Suave: mantém desaceleração macia ao assentar em 1.0.
    // - Forte: duas pancadas secas (sem quicar) — uma entrando seco na parede de resistência (~47%),
    //   uma resistência mais longa no sincronizador (47%..53%) compensando o tempo, e a segunda pancada
    //   seca encaixando firme no batente final (100%).
    static float EvalMechanicalEase(float t, bool toNeutral, float resistance, bool strong)
    {
        t = Mathf.Clamp01(t);
        float r = Mathf.Clamp01(resistance);
        float smooth = t * t * (3f - 2f * t);

        if (toNeutral)
        {
            if (r <= 0.01f) return smooth;
            float u = Mathf.Lerp(t, smooth, 0.55f);
            return Mathf.Clamp01(u + (0.055f * r) * Mathf.Sin(Mathf.PI * 2f * u));
        }

        if (strong)
        {
            // Zona 1 (0.00..0.34): pancada seca entrando até bater na parede de resistência (0.00 -> 0.47)
            // Zona 2 (0.34..0.68): resistência mais longa e pesada no sincronizador (0.47 -> 0.53)
            // Zona 3 (0.68..1.00): rompe a trava e dá a segunda pancada seca até o batente final (0.53 -> 1.00), sem quicar
            const float z1 = 0.34f;
            const float z2 = 0.68f;
            if (t <= z1)
            {
                float u = t / z1;
                float punch1 = Mathf.Pow(u, 1.45f + 0.30f * r);
                return 0.47f * punch1;
            }
            if (t <= z2)
            {
                float u = (t - z1) / (z2 - z1);
                return 0.47f + 0.06f * u;
            }
            {
                float u = (t - z2) / (1f - z2);
                float punch2 = Mathf.Pow(u, 1.55f + 0.30f * r);
                return 0.53f + 0.47f * punch2;
            }
        }

        if (r <= 0.01f) return smooth;
        float uEngage = Mathf.Lerp(t, smooth, 0.45f);
        float amp = 0.132f * r;
        return Mathf.Clamp01(uEngage + amp * Mathf.Sin(Mathf.PI * 2f * uEngage));
    }

    void AdvanceAnimation(float dt, MEPControlesBus bus)
    {
        if (_t >= 1f || dt <= 0f) return;

        bool strong = _style.Value == EstiloMarcha.Forte;

        // Sincronização limpa com o engate do simulador:
        // Segura na zona de resistência enquanto o VPP está trocando (GearboxShifting ou marcha momentaneamente em 0).
        bool isVpp = Veiculo.Fisica == FisicaVeiculo.Vpp;
        bool shifting = Veiculo.Cambio.Trocando || bus.tahTrocandoDeMarcha;
        int simGear = isVpp ? Veiculo.Cambio.Marcha : CurrentGear(bus);
        bool waitingForSimEngage = _transitionEngagingGear && _lastTargetGear != 0
            && (shifting || simGear == 0) && simGear != _lastTargetGear && _waitingForEngageTime < 0.48f;

        float baseRate = 1f / Mathf.Max(0.08f, _duration);

        if (strong && _transitionEngagingGear)
        {
            // No modo Forte:
            // - Antes da resistência (0..0.34): entra rápido e seco direto na parede de 50% (sem frear antes!).
            // - Na resistência (0.34..0.68): segura firme e mais demorado no sincronizador.
            // - Depois da resistência (0.68..1.00): rompe rápido e bate seco no batente final, sem quicar.
            const float resistStart = 0.34f;
            const float resistEnd = 0.68f;

            if (_t < resistStart)
            {
                // Primeira pancada seca direto até a parede de resistência (~0.08s)
                _tSpeed = 4.2f;
                _t = Mathf.Min(resistStart, _t + _tSpeed * dt);
            }
            else if (waitingForSimEngage)
            {
                _waitingForEngageTime += dt;
                // Empurra devagar contra a parede do sincronizador enquanto o simulador conclui o engate
                _tSpeed = _t < resistEnd ? 0.65f : 0f;
                _t = Mathf.Min(resistEnd, _t + _tSpeed * dt);
            }
            else if (_t < resistEnd)
            {
                // Mesmo se o simulador já liberou, cumpre o tempo de resistência firme antes da segunda pancada
                _tSpeed = 2.0f;
                _t = Mathf.Min(resistEnd, _t + _tSpeed * dt);
            }
            else
            {
                // Segunda pancada seca da resistência até o batente final (~0.08s)
                _tSpeed = 4.2f;
                _t = Mathf.Min(1f, _t + _tSpeed * dt);
            }
        }
        else
        {
            const float midWall = 0.48f;
            const float midMax = 0.53f;

            if (waitingForSimEngage)
            {
                _waitingForEngageTime += dt;
                float targetSpeed = _t < midWall
                    ? Mathf.Min(baseRate, Mathf.Max(0.35f, (midWall - _t) * 7.5f))
                    : (_t < midMax ? 0.12f : 0f);
                _tSpeed = Mathf.MoveTowards(_tSpeed, targetSpeed, 22f * dt);
                _t = Mathf.Min(midMax, _t + _tSpeed * dt);
            }
            else
            {
                float finishRate = (_transitionEngagingGear && _t >= 0.42f) ? 2.85f : baseRate;
                float rampAccel = (_transitionEngagingGear && _t >= 0.42f) ? 18f : 28f;
                _tSpeed = Mathf.MoveTowards(_tSpeed, finishRate, rampAccel * dt);
                _t = Mathf.Min(1f, _t + _tSpeed * dt);
            }
        }

        float s = EvalMechanicalEase(_t, !_transitionEngagingGear, Resistance, strong);

        if (_morphMode)
        {
            float omt = 1f - s;
            float b0 = omt * omt * omt;
            float b1 = 3f * omt * omt * s;
            float b2 = 3f * omt * s * s;
            float b3 = s * s * s;

            for (int p = 0; p < _morphParts.Count; p++)
            {
                var mp = _morphParts[p];
                if (mp.P0 == null || mp.P3 == null || mp.CloneMesh == null || mp.CloneMesh.WasCollected) continue;

                var dst = mp.WorkVerts.AsSpan();
                int len = dst.Length;

                if (mp.UseCubicBezier && mp.P1 != null && mp.P2 != null)
                {
                    var p0 = mp.P0; var p1 = mp.P1; var p2 = mp.P2; var p3 = mp.P3;
                    for (int i = 0; i < len; i++)
                    {
                        Vector3 v0 = p0[i], v1 = p1[i], v2 = p2[i], v3 = p3[i];
                        dst[i] = new Vector3(
                            v0.x * b0 + v1.x * b1 + v2.x * b2 + v3.x * b3,
                            v0.y * b0 + v1.y * b1 + v2.y * b2 + v3.y * b3,
                            v0.z * b0 + v1.z * b1 + v2.z * b2 + v3.z * b3);
                    }
                }
                else
                {
                    var p0 = mp.P0; var p3 = mp.P3;
                    for (int i = 0; i < len; i++)
                    {
                        Vector3 v0 = p0[i], v3 = p3[i];
                        dst[i] = new Vector3(
                            v0.x + (v3.x - v0.x) * s,
                            v0.y + (v3.y - v0.y) * s,
                            v0.z + (v3.z - v0.z) * s);
                    }
                }

                mp.CloneMesh.vertices = mp.WorkVerts;
            }
            return;
        }

        if (_transitionHPattern)
        {
            Quaternion q1 = Quaternion.Slerp(_fromRot, Quaternion.identity, s);
            Quaternion q2 = Quaternion.Slerp(Quaternion.identity, _toRot, s);
            Quaternion qMid = Quaternion.Slerp(q1, q2, s);
            _currentRot = Quaternion.Slerp(qMid, Quaternion.identity, 0.5f * 4f * s * (1f - s) * 0.5f);
        }
        else
        {
            _currentRot = Quaternion.Slerp(_fromRot, _toRot, s);
        }
    }

    static void SetRendererVisible(MeshRenderer r, bool visible)
    {
        if (r == null || r.WasCollected) return;
        if (visible)
        {
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
            if (!r.enabled) r.enabled = true;
        }
        else
        {
            if (r.enabled) r.enabled = false;
        }
    }

    void ApplyMorphVisibility(MEPControlesBus bus)
    {
        for (int i = 0; i < _hiddenOtherGearRenderers.Count; i++)
            SetRendererVisible(_hiddenOtherGearRenderers[i], false);

        for (int i = 0; i < _morphParts.Count; i++)
            SetRendererVisible(_morphParts[i].Renderer, true);
    }

    void ApplyRotationPose(MEPControlesBus bus)
    {
        var busTf = bus.transform;
        bool settled = _t >= 1f;
        bool showOriginalGear = settled && _lastTargetGear != 0 && _gearLeverRenderers.ContainsKey(_lastTargetGear);

        foreach (var kv in _gearLeverRenderers)
        {
            if (kv.Key == 0) continue;
            bool shouldShow = showOriginalGear && kv.Key == _lastTargetGear;
            var list = kv.Value;
            for (int i = 0; i < list.Count; i++) SetRendererVisible(list[i], shouldShow);
        }

        Quaternion busRot = busTf.rotation;

        for (int i = 0; i < _neutralParts.Count; i++)
        {
            var p = _neutralParts[i];
            if (p.Renderer == null || p.Renderer.WasCollected || p.Transform == null || p.Transform.WasCollected) continue;
            bool showNeutral = !showOriginalGear;
            SetRendererVisible(p.Renderer, showNeutral);
            if (!showNeutral) continue;

            Vector3 posInBus = _pivotBusLocal + _currentRot * (p.OrigPosInBus - _pivotBusLocal);
            Quaternion rotInBus = _currentRot * p.OrigRotInBus;
            p.Transform.position = busTf.TransformPoint(posInBus);
            p.Transform.rotation = busRot * rotInBus;
        }
    }

    void RestoreIfNeeded()
    {
        if (!_ready) return;
        // Marca _ready = false antes de chamar AtualizaCambioManual() para evitar reentrância no Postfix.
        _ready = false;

        if (_morphMode)
        {
            for (int i = 0; i < _morphParts.Count; i++)
            {
                var mp = _morphParts[i];
                if (mp.VibApplied && mp.Renderer != null && !mp.Renderer.WasCollected)
                {
                    var tf = mp.Renderer.transform;
                    if (tf != null && !tf.WasCollected)
                    {
                        tf.localPosition = mp.BaseLocalPos;
                        tf.localRotation = mp.BaseLocalRot;
                    }
                    mp.VibApplied = false;
                }
                if (mp.Filter != null && !mp.Filter.WasCollected && mp.OrigMesh != null && !mp.OrigMesh.WasCollected)
                    mp.Filter.sharedMesh = mp.OrigMesh;
                if (mp.CloneMesh != null && !mp.CloneMesh.WasCollected)
                    UnityEngine.Object.Destroy(mp.CloneMesh);
            }
        }
        else if (_bus != null && !_bus.WasCollected)
        {
            var busTf = _bus.transform;
            Quaternion busRot = busTf.rotation;
            for (int i = 0; i < _neutralParts.Count; i++)
            {
                var p = _neutralParts[i];
                if (p.Transform == null || p.Transform.WasCollected) continue;
                p.Transform.position = busTf.TransformPoint(p.OrigPosInBus);
                p.Transform.rotation = busRot * p.OrigRotInBus;
            }
        }

        if (_bus != null && !_bus.WasCollected)
        {
            try { _bus.AtualizaCambioManual(); } catch { }
        }
    }

    void ResetState()
    {
        for (int i = 0; i < _morphParts.Count; i++)
        {
            var clone = _morphParts[i].CloneMesh;
            if (clone != null && !clone.WasCollected) UnityEngine.Object.Destroy(clone);
        }
        _bus = null;
        _ready = false;
        _attempted = false;
        _morphMode = false;
        _firstSetupAttempt = -1f;
        _morphParts.Clear();
        _hiddenOtherGearRenderers.Clear();
        _neutralParts.Clear();
        _gearLeverRenderers.Clear();
        _gearRotations.Clear();
        _lastTargetGear = 0;
        _pendingNeutralSince = -1f;
        _currentRot = _fromRot = _toRot = Quaternion.identity;
        _t = 1f;
        _tSpeed = 0f;
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.AtualizaCambioManual))]
    static class PatchAtualizaCambioManual
    {
        static void Postfix(MEPControlesBus __instance)
        {
            if (__instance != null) _active?.OnGameUpdatedManualGear(__instance);
        }
    }
}
