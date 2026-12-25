using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppMep;
using MelonLoader;
using PBSLoaderCommonUtils;
using PBSLoaderCommonUtils.Mundo;
using PBSLoaderCommonUtils.Veiculos;
using UnityEngine;

namespace BetterAnimations;

/// <summary>
/// Anima suavemente (morph vértice a vértice entre as malhas reais OFF/ON/L/R do mod) todos os controles
/// mecânicos do painel: maneco do freio de mão, chave de seta, faróis, pisca-alerta, botões de luzes,
/// pinos/botões das portas, limpadores, trava do diferencial, retarder e câmbio automático.
/// Peças puramente luminosas que não se deslocam em 3D (&lt; 1,5 mm) são preservadas para o jogo alternar normalmente.
/// </summary>
internal sealed class SmoothPanelControls
{
    static SmoothPanelControls? _active;

    const float MinDisplacement = 0.0015f; // 1.5 mm: separa botões/alavancas móveis de LEDs planos fixos
    const float SetupGiveUpSeconds = 12f;

    readonly MelonLogger.Instance _log;
    readonly MelonPreferences_Entry<bool> _enabled;
    ChassisVibration? _vibration;

    internal void SetVibration(ChassisVibration? vibration) => _vibration = vibration;

    internal bool Enabled
    {
        get => _enabled.Value;
        set { if (_enabled.Value == value) return; _enabled.Value = value; BetterAnimationsMod.RequestPrefsSave(); }
    }

    enum ProbeGroup { None, FazAnimacoes, AnimacoesLentas, CambioAuto }

    MEPControlesBus? _bus;
    bool _ready;
    bool _attempted;
    float _firstSetupAttempt = -1f;

    readonly List<AnimatedControl> _controls = new();

    sealed class MorphPiece
    {
        public readonly MeshRenderer BaseRenderer;
        public readonly MeshFilter Filter;
        public readonly Mesh OrigMesh;
        public readonly Mesh CloneMesh;
        public readonly Material? OrigMaterial;
        public readonly bool IsRainOverlay;
        public readonly bool BaseWasActive;
        public readonly Il2CppStructArray<Vector3> WorkVerts;
        public readonly Dictionary<int, Vector3[]> StateVerts;
        public readonly Dictionary<int, Material?> StateMaterials;
        public readonly Dictionary<int, MeshRenderer> StateRenderers;
        public readonly Vector3[] FromBuffer;
        public Vector3[]? FromVerts;
        public Vector3[]? ToVerts;
        public Vector3[]? QueuedVerts;

        // Suporte para vibração rígida no eixo superior do para-sol (compartilhado entre peças do mesmo para-sol!)
        public readonly Vector3 BaseLocalPos;
        public readonly Quaternion BaseLocalRot;
        public Vector3 TopPivotParent;
        public readonly Quaternion ParentFromBus;
        public readonly Quaternion BusFromParent;
        public bool VibApplied;

        public MorphPiece(
            MeshRenderer baseRenderer,
            MeshFilter filter,
            Mesh origMesh,
            Mesh cloneMesh,
            Material? origMaterial,
            bool isRainOverlay,
            Il2CppStructArray<Vector3> workVerts,
            Dictionary<int, Vector3[]> stateVerts,
            Dictionary<int, Material?> stateMaterials,
            Dictionary<int, MeshRenderer> stateRenderers)
        {
            BaseRenderer = baseRenderer;
            Filter = filter;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            OrigMaterial = origMaterial;
            IsRainOverlay = isRainOverlay;
            BaseWasActive = baseRenderer.gameObject.activeSelf;
            WorkVerts = workVerts;
            FromBuffer = new Vector3[workVerts.Length];
            StateVerts = stateVerts;
            StateMaterials = stateMaterials;
            StateRenderers = stateRenderers;

            var tf = baseRenderer.transform;
            BaseLocalPos = tf.localPosition;
            BaseLocalRot = tf.localRotation;
            Bounds b = origMesh.bounds;
            var raiz = Veiculo.Raiz;
            if (raiz != null && !raiz.WasCollected && tf.parent != null && !tf.parent.WasCollected)
            {
                BusFromParent = Quaternion.Inverse(raiz.rotation) * tf.parent.rotation;
                ParentFromBus = Quaternion.Inverse(BusFromParent);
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
                Vector3 topBus = new((minB.x + maxB.x) * 0.5f, maxB.y, (minB.z + maxB.z) * 0.5f);
                TopPivotParent = tf.parent.InverseTransformPoint(raiz.TransformPoint(topBus));
            }
            else
            {
                BusFromParent = Quaternion.identity;
                ParentFromBus = Quaternion.identity;
                TopPivotParent = BaseLocalPos + BaseLocalRot * Vector3.Scale(new Vector3(b.center.x, b.max.y, b.center.z), tf.localScale);
            }
        }
    }

    sealed class AnimatedControl
    {
        public readonly string Name;
        public readonly float Duration;
        public readonly bool PassThroughZero;
        public readonly ProbeGroup Group;
        public readonly Func<MEPControlesBus, int>? StateReader;
        public readonly List<MorphPiece> Pieces;
        public int TargetState;
        public int QueuedState;
        public bool HasQueued;
        public float T = 1f;
        bool _visDirty = true;
        bool _lastRaining;

        public AnimatedControl(
            string name,
            float duration,
            bool passThroughZero,
            List<MorphPiece> pieces,
            int initialState,
            Func<MEPControlesBus, int>? stateReader = null,
            ProbeGroup group = ProbeGroup.None)
        {
            Name = name;
            Duration = duration;
            PassThroughZero = passThroughZero;
            Group = group;
            StateReader = stateReader;
            Pieces = pieces;
            TargetState = initialState;
        }

        public int DetectGameState(MEPControlesBus? bus = null)
        {
            if (StateReader != null && bus != null && !bus.WasCollected) return StateReader(bus);
            // Lê qual estado o jogo acabou de ativar nos renderers originais.
            var p = Pieces[0];
            foreach (var kv in p.StateRenderers)
            {
                if (kv.Key == 0) continue;
                var r = kv.Value;
                if (r != null && !r.WasCollected && r.enabled && r.gameObject.activeInHierarchy)
                    return kv.Key;
            }
            return 0;
        }

        public void SyncStateFromGame(MEPControlesBus? bus = null, bool forceVis = false)
        {
            int state = DetectGameState(bus);
            if (state != TargetState)
            {
                StartTransition(TargetState, state);
                TargetState = state;
                _visDirty = true;
            }
            ApplyVisibility(forceVis);
        }

        void StartTransition(int fromState, int toState)
        {
            T = 0f;
            bool viaZero = PassThroughZero && fromState != 0 && toState != 0;
            HasQueued = viaZero;
            QueuedState = toState;

            for (int i = 0; i < Pieces.Count; i++)
            {
                var mp = Pieces[i];
                mp.WorkVerts.AsSpan().CopyTo(mp.FromBuffer);
                mp.FromVerts = mp.FromBuffer;

                if (viaZero && mp.StateVerts.TryGetValue(0, out var zeroVerts) && mp.StateVerts.TryGetValue(toState, out var finalVerts))
                {
                    mp.ToVerts = zeroVerts;
                    mp.QueuedVerts = finalVerts;
                }
                else
                {
                    mp.ToVerts = mp.StateVerts.TryGetValue(toState, out var tv) ? tv : mp.StateVerts[0];
                    mp.QueuedVerts = null;
                }
            }
        }

        public void Advance(float dt)
        {
            if (T >= 1f || dt <= 0f) return;

            float segDuration = HasQueued ? Duration * 0.65f : Duration;
            T = Mathf.Min(1f, T + dt / Mathf.Max(0.01f, segDuration));
            // SmootherStep (6t^5 - 15t^4 + 10t^3): partida e parada macias sem tranco inicial
            float ease = T * T * T * (T * (T * 6f - 15f) + 10f);

            bool swapMat = !HasQueued && T >= 0.5f;

            for (int i = 0; i < Pieces.Count; i++)
            {
                var mp = Pieces[i];
                if (mp.FromVerts != null && mp.ToVerts != null && mp.CloneMesh != null && !mp.CloneMesh.WasCollected)
                {
                    var from = mp.FromVerts;
                    var to = mp.ToVerts;
                    var dst = mp.WorkVerts.AsSpan();
                    int len = dst.Length;
                    for (int v = 0; v < len; v++)
                    {
                        Vector3 a = from[v], b = to[v];
                        dst[v] = new Vector3(
                            a.x + (b.x - a.x) * ease,
                            a.y + (b.y - a.y) * ease,
                            a.z + (b.z - a.z) * ease);
                    }
                    mp.CloneMesh.vertices = mp.WorkVerts;
                }

                if (swapMat && mp.BaseRenderer != null && !mp.BaseRenderer.WasCollected
                    && mp.StateMaterials.TryGetValue(TargetState, out var targetMat)
                    && targetMat != null && !targetMat.WasCollected && mp.BaseRenderer.sharedMaterial != targetMat)
                {
                    mp.BaseRenderer.sharedMaterial = targetMat;
                }

                if (T >= 1f && mp.QueuedVerts != null)
                {
                    mp.FromVerts = mp.ToVerts;
                    mp.ToVerts = mp.QueuedVerts;
                    mp.QueuedVerts = null;
                }
            }

            if (T >= 1f && HasQueued)
            {
                HasQueued = false;
                T = 0f;
            }
        }

        public void ApplyVisibility(bool force = false, bool raining = false, bool rainKnown = false)
        {
            if (!rainKnown) raining = Clima.Chovendo || Il2Cpp.MepMobileControls.TahChovendo;
            if (!force && !_visDirty && raining == _lastRaining) return;
            _visDirty = false;
            _lastRaining = raining;

            for (int i = 0; i < Pieces.Count; i++)
            {
                var mp = Pieces[i];
                foreach (var kv in mp.StateRenderers)
                {
                    if (kv.Key == 0) continue;
                    var r = kv.Value;
                    if (r != null && !r.WasCollected && r.enabled) r.enabled = false;
                }

                if (mp.BaseRenderer != null && !mp.BaseRenderer.WasCollected)
                {
                    if (mp.IsRainOverlay)
                    {
                        if (raining)
                        {
                            if (mp.BaseWasActive && !mp.BaseRenderer.gameObject.activeSelf) mp.BaseRenderer.gameObject.SetActive(true);
                            if (!mp.BaseRenderer.enabled) mp.BaseRenderer.enabled = true;
                        }
                        else if (mp.BaseRenderer.enabled)
                        {
                            mp.BaseRenderer.enabled = false;
                        }
                    }
                    else
                    {
                        if (mp.BaseWasActive && !mp.BaseRenderer.gameObject.activeSelf) mp.BaseRenderer.gameObject.SetActive(true);
                        if (!mp.BaseRenderer.enabled) mp.BaseRenderer.enabled = true;
                    }
                }
            }
        }
    }

    internal SmoothPanelControls(string modName, MelonLogger.Instance log)
    {
        _log = log;
        _active = this;
        var cat = MelonPreferences.CreateCategory(modName, BetterAnimationsMod.CategoryDisplayName);
        _enabled = cat.CreateEntry("ControlesPainelSuaves", true, "Botões, setas, pinos e freio de mão suaves",
            "Interpola suavemente chave de seta, faróis, maneco do freio de mão, pinos de porta e botões ON/OFF.");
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

        float dt = Time.deltaTime;
        bool visorVibOn = _vibration != null && _vibration.Enabled && _vibration.InteriorEnabled;
        Quaternion visorRotBus = Quaternion.identity;
        if (visorVibOn)
        {
            _vibration!.GetSunVisorVibration(out Vector3 visorEuler);
            visorRotBus = Quaternion.Euler(visorEuler);
        }

        Vector3 colBaseBus = Vector3.zero;
        Quaternion colRotBus = Quaternion.identity;
        bool colVibOn = _vibration != null && _vibration.TryGetSteeringColumnMotion(out colBaseBus, out colRotBus);
        Transform? raiz = colVibOn ? Veiculo.Raiz : null;
        if (raiz == null || raiz.WasCollected) colVibOn = false;

        bool raining = Clima.Chovendo || Il2Cpp.MepMobileControls.TahChovendo;
        for (int i = 0; i < _controls.Count; i++)
        {
            var c = _controls[i];
            if (c.StateReader != null) c.SyncStateFromGame(bus);
            c.Advance(dt);
            c.ApplyVisibility(force: false, raining: raining, rainKnown: true);

            if (c.Name == "Parasol")
            {
                for (int k = 0; k < c.Pieces.Count; k++)
                {
                    var mp = c.Pieces[k];
                    if (mp.BaseRenderer == null || mp.BaseRenderer.WasCollected) continue;
                    var tf = mp.BaseRenderer.transform;
                    if (tf == null || tf.WasCollected) continue;
                    if (visorVibOn)
                    {
                        Quaternion dRot = mp.ParentFromBus * visorRotBus * mp.BusFromParent;
                        tf.localPosition = mp.TopPivotParent + dRot * (mp.BaseLocalPos - mp.TopPivotParent);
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
            else if (c.Name == "ChaveSeta")
            {
                for (int k = 0; k < c.Pieces.Count; k++)
                {
                    var mp = c.Pieces[k];
                    if (mp.BaseRenderer == null || mp.BaseRenderer.WasCollected) continue;
                    var tf = mp.BaseRenderer.transform;
                    if (tf == null || tf.WasCollected || tf.parent == null || tf.parent.WasCollected) continue;
                    if (colVibOn)
                    {
                        // Chave de seta gira rigidamente junto com a coluna de direção em torno da MESMA base inferior!
                        Vector3 colPivotParent = tf.parent.InverseTransformPoint(raiz!.TransformPoint(colBaseBus));
                        Quaternion dRot = mp.ParentFromBus * colRotBus * mp.BusFromParent;
                        tf.localPosition = colPivotParent + dRot * (mp.BaseLocalPos - colPivotParent);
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
        }
    }

    void OnGameUpdatedAnimations(MEPControlesBus bus, ProbeGroup group)
    {
        if (Sdk.ModoSeguro || !_ready || !_enabled.Value || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;
        bool raining = Clima.Chovendo || Il2Cpp.MepMobileControls.TahChovendo;
        for (int i = 0; i < _controls.Count; i++)
        {
            var c = _controls[i];
            // Só sonda renderers do grupo que o método do jogo acabou de atualizar (ZERO contaminação cruzada entre portas e câmbio auto!)
            if (c.StateReader != null || (group != ProbeGroup.None && c.Group == group))
                c.SyncStateFromGame(bus, forceVis: true);
            else
                c.ApplyVisibility(force: true, raining: raining, rainKnown: true);
        }
    }

    void TrySetup(MEPControlesBus bus)
    {
        float now = Time.unscaledTime;
        if (_firstSetupAttempt < 0f) _firstSetupAttempt = now;

        _controls.Clear();
        var busTf = bus.transform;

        // 1. Chave de seta (3 estados: OFF, L, R — lê diretamente o estado real do ônibus para ficar travada até desativar)
        if (bus.animarChaveDeSetaABLK)
        {
            TryAddArrayControl("ChaveSeta", 0.16f, passThroughZero: true, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.chaveSetaABLKXOFF),
                (-1, bus.chaveSetaABLKXONL),
                (1, bus.chaveSetaABLKXONR),
            }, stateReader: b => b.setaEsquerdaAtivada ? -1 : (b.setaDireitaAtivada ? 1 : 0), bus: bus);
        }

        // 2. Maneco do freio de mão (alavanca pesada e suave)
        if (bus.animarFreioDeMaoAHBK)
            TryAddPairControl("FreioDeMao", 0.34f, bus.freioAHBKOff, bus.freioAHBKOn, b => b.freioDeMaoAtivado ? 1 : 0, bus);

        // 3. Faróis e pisca-alerta
        if (bus.animarBtFarolBaixoABLB) TryAddPairControl("FarolBaixo", 0.15f, bus.btABLBOff, bus.btABLBOn, b => b.farolBaixoAceso ? 1 : 0, bus);
        if (bus.animarBtFarolAltoABHB) TryAddPairControl("FarolAlto", 0.15f, bus.btABHBOff, bus.btABHBOn, b => b.farolAltoAceso ? 1 : 0, bus);
        if (bus.animarBtPiscaAlerta) TryAddPairControl("PiscaAlerta", 0.14f, bus.btPiscaAlertaOff, bus.btPiscaAlertaOn, b => b.piscaAlertaAtivado ? 1 : 0, bus);

        // 4. Botões de luzes internas
        if (bus.animarBtLuzABL1) TryAddPairControl("Luz1", 0.14f, bus.btABL1Off, bus.btABL1On, b => b.luzInterna1Ativada ? 1 : 0, bus);
        if (bus.animarBtLuzABL2) TryAddPairControl("Luz2", 0.14f, bus.btABL2Off, bus.btABL2On, b => b.luzInterna2Ativada ? 1 : 0, bus);
        if (bus.animarBtLuzABL3) TryAddPairControl("Luz3", 0.14f, bus.btABL3Off, bus.btABL3On, b => b.luzInterna3Ativada ? 1 : 0, bus);

        // 5. Pinos / botões das portas direitas e esquerdas (atualizados em FazAnimacoes)
        if (bus.animarbtR1) TryAddPairControl("PortaR1", 0.18f, bus.btPortaAR1Off, bus.btPortaAR1On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtR2) TryAddPairControl("PortaR2", 0.18f, bus.btPortaAR2Off, bus.btPortaAR2On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtR3) TryAddPairControl("PortaR3", 0.18f, bus.btPortaAR3Off, bus.btPortaAR3On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtR4) TryAddPairControl("PortaR4", 0.18f, bus.btPortaAR4Off, bus.btPortaAR4On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtR5) TryAddPairControl("PortaR5", 0.18f, bus.btPortaAR5Off, bus.btPortaAR5On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtR6) TryAddPairControl("PortaR6", 0.18f, bus.btPortaAR6Off, bus.btPortaAR6On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL1) TryAddPairControl("PortaL1", 0.18f, bus.btPortaAL1Off, bus.btPortaAL1On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL2) TryAddPairControl("PortaL2", 0.18f, bus.btPortaAL2Off, bus.btPortaAL2On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL3) TryAddPairControl("PortaL3", 0.18f, bus.btPortaAL3Off, bus.btPortaAL3On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL4) TryAddPairControl("PortaL4", 0.18f, bus.btPortaAL4Off, bus.btPortaAL4On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL5) TryAddPairControl("PortaL5", 0.18f, bus.btPortaAL5Off, bus.btPortaAL5On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtL6) TryAddPairControl("PortaL6", 0.18f, bus.btPortaAL6Off, bus.btPortaAL6On, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtAllDoors) TryAddPairControl("TodasPortas", 0.14f, bus.btAllDoorsOff, bus.btAllDoorsOn, group: ProbeGroup.FazAnimacoes);
        if (bus.animarbtSwitchPortaEsquerda) TryAddPairControl("AlternarPortasEsq", 0.14f, bus.btSwitchLeftDoorOff, bus.btSwitchLeftDoorOn, group: ProbeGroup.FazAnimacoes);

        // 6. Outros botões ON/OFF do painel (trava diferencial em FazAnimacoes; câmbio automático em AtualizaCambioAutomatico)
        if (bus.animarBtTravaDiferencial) TryAddPairControl("TravaDiferencial", 0.14f, bus.btTravaDiferencialOff, bus.btTravaDiferencialOn, group: ProbeGroup.FazAnimacoes);
        if (bus.animarBtRetarderAuto) TryAddPairControl("RetarderAuto", 0.14f, bus.btRetarderAutoOff, bus.btRetarderAutoOn, b => b.retarderAuto ? 1 : 0, bus);
        if (bus.animarbtAWB1) TryAddPairControl("Limpador1", 0.14f, bus.btLimpadorAWB1Off, bus.btLimpadorAWB1On, b => b.limpadoresAtivados ? 1 : 0, bus);
        if (bus.animarbtAWBF1) TryAddPairControl("Limpador1Rapido", 0.14f, bus.btLimpadorAWBF1Off, bus.btLimpadorAWBF1On, b => b.limpadoresRapidosLigados ? 1 : 0, bus);
        if (bus.animarbtAWB2) TryAddPairControl("Limpador2", 0.14f, bus.btLimpadorAWB2Off, bus.btLimpadorAWB2On, b => b.limpadoresAtivados2 ? 1 : 0, bus);
        if (bus.animarbtAWBF2) TryAddPairControl("Limpador2Rapido", 0.14f, bus.btLimpadorAWBF2Off, bus.btLimpadorAWBF2On, b => b.limpadoresRapidosLigados2 ? 1 : 0, bus);
        if (bus.animarCambioAutomatico)
        {
            TryAddPairControl("CambioAutoD", 0.14f, bus.cambioAAUDXOFF, bus.cambioAAUDXON, group: ProbeGroup.CambioAuto);
            TryAddPairControl("CambioAutoN", 0.14f, bus.cambioAAUNXOFF, bus.cambioAAUNXON, group: ProbeGroup.CambioAuto);
            TryAddPairControl("CambioAutoR", 0.14f, bus.cambioAAURXOFF, bus.cambioAAURXON, group: ProbeGroup.CambioAuto);
        }

        // 7. Janelas deslizantes (motorista e passageiros)
        if (bus.animarJanelasAWD)
        {
            TryAddArrayControl("JanelaMotorista", 0.60f, passThroughZero: false, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.janelasAWDXOFF),
                (1, bus.janelasAWDXON),
            }, maxMatchDist: 1.2f, stateReader: b => b.janelasAWDabertas ? 1 : 0, bus: bus);
        }
        if (bus.animarJanelasAWBK)
        {
            TryAddArrayControl("JanelasPassTras", 0.60f, passThroughZero: false, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.janelasAWBKXOFF),
                (1, bus.janelasAWBKXON),
            }, maxMatchDist: 1.2f, stateReader: b => b.janelasAWBKabertas ? 1 : 0, bus: bus);
        }
        if (bus.animarJanelasAWFR)
        {
            TryAddArrayControl("JanelasPassFrente", 0.60f, passThroughZero: false, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.janelasAWFRXOFF),
                (1, bus.janelasAWFRXON),
            }, maxMatchDist: 1.2f, stateReader: b => b.janelasAWFRabertas ? 1 : 0, bus: bus);
        }

        // 8. Para-sol e tampões de teto
        if (bus.animarParasolASU)
        {
            TryAddArrayControl("Parasol", 0.48f, passThroughZero: false, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.parasolASUXOFF),
                (1, bus.parasolASUXON),
            }, maxMatchDist: 1.0f, stateReader: b => b.parasolAtivadoASU ? 1 : 0, bus: bus);
        }
        if (bus.animarTampaoAEM1)
        {
            TryAddArrayControl("TampoesTeto", 0.52f, passThroughZero: false, busTf, new (int, Il2CppReferenceArray<MeshRenderer>?)[]
            {
                (0, bus.tampoesAEM1XOFF),
                (1, bus.tampoesAEM1XON),
            }, maxMatchDist: 1.5f, stateReader: b => b.tampaoAEM1aberto ? 1 : 0, bus: bus);
        }

        if (_controls.Count == 0)
        {
            if (now - _firstSetupAttempt >= SetupGiveUpSeconds) _attempted = true;
            return;
        }

        _ready = true;
        _attempted = true;
        _log.Msg($"[BetterAnimations] {_controls.Count} controle(s) do painel suavizado(s)");
    }

    void TryAddPairControl(
        string name,
        float duration,
        MeshRenderer? offRenderer,
        MeshRenderer? onRenderer,
        Func<MEPControlesBus, int>? stateReader = null,
        MEPControlesBus? bus = null,
        ProbeGroup group = ProbeGroup.None)
    {
        if (offRenderer == null || offRenderer.WasCollected || onRenderer == null || onRenderer.WasCollected) return;

        var piece = BuildMorphPiece(offRenderer, new (int, MeshRenderer)[] { (1, onRenderer) });
        if (piece == null) return;

        int initState = stateReader != null && bus != null && !bus.WasCollected
            ? stateReader(bus)
            : (onRenderer.enabled && onRenderer.gameObject.activeInHierarchy ? 1 : 0);
        InitializePiece(piece, initState);
        var ctrl = new AnimatedControl(name, duration, passThroughZero: false, new List<MorphPiece> { piece }, initState, stateReader, group);
        ctrl.ApplyVisibility(force: true);
        _controls.Add(ctrl);
    }

    void TryAddArrayControl(
        string name,
        float duration,
        bool passThroughZero,
        Transform busTf,
        (int stateId, Il2CppReferenceArray<MeshRenderer>? arr)[] states,
        float maxMatchDist = 0.25f,
        Func<MEPControlesBus, int>? stateReader = null,
        MEPControlesBus? bus = null)
    {
        var baseArr = states[0].arr;
        if (baseArr == null || baseArr.Length == 0) return;

        var pieces = new List<MorphPiece>();
        var used = new HashSet<IntPtr>();

        for (int i = 0; i < baseArr.Length; i++)
        {
            var br = baseArr[i];
            if (br == null || br.WasCollected) continue;
            var bmf = br.GetComponent<MeshFilter>();
            if (bmf == null || bmf.WasCollected) continue;
            var bmesh = bmf.sharedMesh;
            if (bmesh == null || bmesh.WasCollected || !bmesh.isReadable) continue;

            int vCount = bmesh.vertexCount;
            if (vCount == 0) continue;
            string? matName = br.sharedMaterial != null && !br.sharedMaterial.WasCollected ? br.sharedMaterial.name : null;
            Vector3 baseCenter = WorldCenter(busTf, br, bmesh);

            var matches = new List<(int, MeshRenderer)>();
            for (int s = 1; s < states.Length; s++)
            {
                var arr = states[s].arr;
                if (arr == null || arr.Length == 0) continue;
                var m = FindMatch(busTf, arr, baseCenter, vCount, matName, used, maxMatchDist);
                if (m != null) matches.Add((states[s].stateId, m));
            }

            if (matches.Count == 0) continue;
            var piece = BuildMorphPiece(br, matches);
            if (piece == null) continue;

            for (int m = 0; m < matches.Count; m++) used.Add(matches[m].Item2.Pointer);
            pieces.Add(piece);
        }

        if (pieces.Count == 0) return;

        int initState = 0;
        if (stateReader != null && bus != null && !bus.WasCollected)
        {
            initState = stateReader(bus);
        }
        else
        {
            foreach (var kv in pieces[0].StateRenderers)
            {
                if (kv.Key == 0) continue;
                if (kv.Value != null && !kv.Value.WasCollected && kv.Value.enabled && kv.Value.gameObject.activeInHierarchy)
                {
                    initState = kv.Key;
                    break;
                }
            }
        }

        for (int i = 0; i < pieces.Count; i++) InitializePiece(pieces[i], initState);

        // Para-sol multi-peça: unifica o pivô superior (topo real da união) para todas as peças girarem juntas!
        if (name == "Parasol" && pieces.Count > 1)
        {
            var raiz = Veiculo.Raiz;
            if (raiz != null && !raiz.WasCollected)
            {
                Vector3 minB = new(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 maxB = new(float.MinValue, float.MinValue, float.MinValue);
                for (int i = 0; i < pieces.Count; i++)
                {
                    var mp = pieces[i];
                    var tf = mp.BaseRenderer.transform;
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
                Vector3 sharedTopBus = new((minB.x + maxB.x) * 0.5f, maxB.y, (minB.z + maxB.z) * 0.5f);
                for (int i = 0; i < pieces.Count; i++)
                {
                    var tf = pieces[i].BaseRenderer.transform;
                    if (tf.parent != null && !tf.parent.WasCollected)
                        pieces[i].TopPivotParent = tf.parent.InverseTransformPoint(raiz.TransformPoint(sharedTopBus));
                }
            }
        }

        var ctrl = new AnimatedControl(name, duration, passThroughZero, pieces, initState, stateReader);
        ctrl.ApplyVisibility(force: true);
        _controls.Add(ctrl);
    }

    static MorphPiece? BuildMorphPiece(MeshRenderer baseRenderer, IReadOnlyList<(int stateId, MeshRenderer renderer)> otherStates)
    {
        var mf = baseRenderer.GetComponent<MeshFilter>();
        if (mf == null || mf.WasCollected) return null;
        var baseMesh = mf.sharedMesh;
        if (baseMesh == null || baseMesh.WasCollected || !baseMesh.isReadable) return null;

        var baseVertsRaw = baseMesh.vertices;
        if (baseVertsRaw == null || baseVertsRaw.Length == 0) return null;

        int count = baseVertsRaw.Length;
        var baseVerts = new Vector3[count];
        baseVertsRaw.AsSpan().CopyTo(baseVerts);

        Matrix4x4 worldToBaseLocal = baseRenderer.transform.worldToLocalMatrix;
        Material? origMat = baseRenderer.sharedMaterial != null && !baseRenderer.sharedMaterial.WasCollected ? baseRenderer.sharedMaterial : null;

        var stateVerts = new Dictionary<int, Vector3[]> { [0] = baseVerts };
        var stateMats = new Dictionary<int, Material?> { [0] = origMat };
        var stateRenderers = new Dictionary<int, MeshRenderer> { [0] = baseRenderer };

        float maxDispSq = 0f;
        Vector3 scale = baseRenderer.transform.lossyScale;
        Bounds unionLocalBounds = baseMesh.bounds;

        for (int s = 0; s < otherStates.Count; s++)
        {
            var (stateId, r) = otherStates[s];
            if (r == null || r.WasCollected) continue;
            var gmf = r.GetComponent<MeshFilter>();
            if (gmf == null || gmf.WasCollected) continue;
            var gmesh = gmf.sharedMesh;
            if (gmesh == null || gmesh.WasCollected || !gmesh.isReadable) continue;

            var gVertsRaw = gmesh.vertices;
            if (gVertsRaw == null || gVertsRaw.Length != count) continue;

            Matrix4x4 toBaseLocal = worldToBaseLocal * r.transform.localToWorldMatrix;
            var converted = new Vector3[count];
            var gSpan = gVertsRaw.AsSpan();
            int step = Mathf.Max(1, count / 64);

            for (int i = 0; i < count; i++)
            {
                Vector3 p = toBaseLocal.MultiplyPoint3x4(gSpan[i]);
                converted[i] = p;
                if (i % step == 0)
                {
                    unionLocalBounds.Encapsulate(p);
                    Vector3 d = p - baseVerts[i];
                    float dx = d.x * scale.x, dy = d.y * scale.y, dz = d.z * scale.z;
                    float sq = dx * dx + dy * dy + dz * dz;
                    if (sq > maxDispSq) maxDispSq = sq;
                }
            }

            stateVerts[stateId] = converted;
            stateMats[stateId] = r.sharedMaterial != null && !r.sharedMaterial.WasCollected ? r.sharedMaterial : origMat;
            stateRenderers[stateId] = r;
        }

        // Ignora peças que não se movem em 3D (ex.: apenas luzes emissivas planas).
        if (stateVerts.Count <= 1 || Mathf.Sqrt(maxDispSq) < MinDisplacement) return null;

        var clone = UnityEngine.Object.Instantiate(baseMesh);
        clone.name = baseMesh.name + "_BetterAnim";
        clone.MarkDynamic();
        // Bounds estático cobrindo TODOS os estados (escala-ciente) -> ZERO RecalculateBounds() por quadro!
        float minScale = Mathf.Min(Mathf.Abs(scale.x), Mathf.Min(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
        unionLocalBounds.Expand(minScale > 0.0005f ? 0.06f / minScale : 0.06f);
        clone.bounds = unionLocalBounds;
        mf.sharedMesh = clone;

        bool isRain = IsRainOverlayRenderer(baseRenderer, origMat);
        return new MorphPiece(baseRenderer, mf, baseMesh, clone, origMat, isRain, new Il2CppStructArray<Vector3>(count), stateVerts, stateMats, stateRenderers);
    }

    static bool IsRainOverlayRenderer(MeshRenderer r, Material? mat)
    {
        if (ContainsWet(r.name)) return true;
        var parent = r.transform.parent;
        if (parent != null && !parent.WasCollected && ContainsWet(parent.name)) return true;
        if (mat != null && !mat.WasCollected && ContainsWet(mat.name)) return true;
        return false;
    }

    static bool ContainsWet(string? s) =>
        !string.IsNullOrEmpty(s) && s.IndexOf("_wet_", StringComparison.OrdinalIgnoreCase) >= 0;

    static void InitializePiece(MorphPiece mp, int state)
    {
        var verts = mp.StateVerts.TryGetValue(state, out var v) ? v : mp.StateVerts[0];
        mp.FromVerts = mp.ToVerts = verts;
        mp.QueuedVerts = null;
        verts.AsSpan().CopyTo(mp.WorkVerts.AsSpan());
        mp.CloneMesh.vertices = mp.WorkVerts;
        if (mp.StateMaterials.TryGetValue(state, out var mat) && mat != null && !mat.WasCollected)
            mp.BaseRenderer.sharedMaterial = mat;
    }

    static Vector3 WorldCenter(Transform busTf, MeshRenderer r, Mesh mesh) =>
        busTf.InverseTransformPoint(r.transform.TransformPoint(mesh.bounds.center));

    static MeshRenderer? FindMatch(
        Transform busTf,
        Il2CppReferenceArray<MeshRenderer> arr,
        Vector3 baseCenter,
        int vertexCount,
        string? matName,
        HashSet<IntPtr> used,
        float maxMatchDist = 0.25f)
    {
        float maxDistSq = maxMatchDist * maxMatchDist;
        MeshRenderer? bestMat = null;
        float bestMatDist = maxDistSq;
        MeshRenderer? bestAny = null;
        float bestAnyDist = maxDistSq;

        for (int i = 0; i < arr.Length; i++)
        {
            var r = arr[i];
            if (r == null || r.WasCollected || used.Contains(r.Pointer)) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected) continue;
            var mesh = mf.sharedMesh;
            if (mesh == null || mesh.WasCollected || mesh.vertexCount != vertexCount) continue;

            float distSq = (WorldCenter(busTf, r, mesh) - baseCenter).sqrMagnitude;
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

    void RestoreIfNeeded()
    {
        if (!_ready) return;
        _ready = false;

        for (int c = 0; c < _controls.Count; c++)
        {
            var pieces = _controls[c].Pieces;
            for (int i = 0; i < pieces.Count; i++)
            {
                var mp = pieces[i];
                if (mp.VibApplied && mp.BaseRenderer != null && !mp.BaseRenderer.WasCollected)
                {
                    var tf = mp.BaseRenderer.transform;
                    if (tf != null && !tf.WasCollected)
                    {
                        tf.localPosition = mp.BaseLocalPos;
                        tf.localRotation = mp.BaseLocalRot;
                    }
                    mp.VibApplied = false;
                }
                if (mp.Filter != null && !mp.Filter.WasCollected && mp.OrigMesh != null && !mp.OrigMesh.WasCollected)
                    mp.Filter.sharedMesh = mp.OrigMesh;
                if (mp.BaseRenderer != null && !mp.BaseRenderer.WasCollected && mp.OrigMaterial != null && !mp.OrigMaterial.WasCollected)
                    mp.BaseRenderer.sharedMaterial = mp.OrigMaterial;
                if (mp.CloneMesh != null && !mp.CloneMesh.WasCollected)
                    UnityEngine.Object.Destroy(mp.CloneMesh);
            }
        }

        if (_bus != null && !_bus.WasCollected)
        {
            try { _bus.FazAnimacoes(); } catch { }
            try { _bus.AtualizaSetaAnimada(); } catch { }
            try { _bus.AtualizaCambioAutomatico(); } catch { }
        }
    }

    void ResetState()
    {
        for (int c = 0; c < _controls.Count; c++)
        {
            var pieces = _controls[c].Pieces;
            for (int i = 0; i < pieces.Count; i++)
            {
                var clone = pieces[i].CloneMesh;
                if (clone != null && !clone.WasCollected) UnityEngine.Object.Destroy(clone);
            }
        }
        _bus = null;
        _ready = false;
        _attempted = false;
        _firstSetupAttempt = -1f;
        _controls.Clear();
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.FazAnimacoes))]
    static class PatchFazAnimacoes
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameUpdatedAnimations(__instance, ProbeGroup.FazAnimacoes); }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.ProcessaAnimacoesLentas))]
    static class PatchAnimacoesLentas
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameUpdatedAnimations(__instance, ProbeGroup.AnimacoesLentas); }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.AtualizaSetaAnimada))]
    static class PatchSeta
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameUpdatedAnimations(__instance, ProbeGroup.None); }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.AtualizaCambioAutomatico))]
    static class PatchCambioAuto
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameUpdatedAnimations(__instance, ProbeGroup.CambioAuto); }
    }
}
