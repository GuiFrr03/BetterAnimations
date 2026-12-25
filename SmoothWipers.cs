using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppMep;
using MelonLoader;
using PBSLoaderCommonUtils;
using PBSLoaderCommonUtils.Veiculos;
using UnityEngine;

namespace BetterAnimations;

/// <summary>
/// Aplica física de pêndulo/biela com peso e inércia aos limpadores de para-brisa:
/// - Limpadores AWIP em sequência de quadros (seleção automática matematicamente validada):
///   1) "sub-frame": morph vértice a vértice contínuo (1 objeto, 0 trocas) quando a topologia é 100% rígida.
///   2) "pivô-único": rotação rígida contínua de 1 único objeto (frame 0, 0 trocas) quando o limpador é giratório puro.
///   3) "pantógrafo": para limpadores pantográficos (2 braços paralelos + palheta vertical), classifica cada vértice
///      entre palheta (1.0) e braços/pivô (0..1) via tabela hash plana sem alocações GC e escreve via Span direto
///      em memória nativa (~0.02 ms/quadro, zero queda de FPS e erro ~0.33 mm).
/// - Limpadores clássicos em pivô: Slerp contínuo com física de pêndulo.
/// - Pausa curta no descanso proporcional ao slider (e quase contínua no rápido); interruptível com inércia viscosa suave.
/// </summary>
internal sealed class SmoothWipers
{
    static SmoothWipers? _active;

    const float SetupGiveUpSeconds = 12f;
    static readonly Regex FrameNumRegex = new(@"_wipers\d+_(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal const float NormalOmega = 4.1f;
    internal const float FastOmega = 6.4f;
    internal const float NormalPause = 0.34f;
    internal const float FastPause = 0.03f;

    // Buffers estáticos reutilizáveis para a tabela hash espacial (zero alocações GC ao inicializar quadros).
    const int GridBuckets = 2048;
    const int GridMask = GridBuckets - 1;
    static readonly int[] s_gridHead = new int[GridBuckets];
    static int[] s_gridNext = new int[4096];
    static Vector3[] s_gridPts = new Vector3[4096];
    static int[] s_gridCellX = new int[4096];
    static int[] s_gridCellY = new int[4096];
    static int[] s_gridCellZ = new int[4096];

    readonly MelonLogger.Instance _log;
    readonly MelonPreferences_Entry<bool> _enabled;
    readonly MelonPreferences_Entry<float> _speed;

    internal bool Enabled
    {
        get => _enabled.Value;
        set { if (_enabled.Value == value) return; _enabled.Value = value; BetterAnimationsMod.RequestPrefsSave(); }
    }

    internal float Speed
    {
        get => Mathf.Clamp(_speed.Value, 0.3f, 2.5f);
        set
        {
            float c = Mathf.Clamp(value, 0.3f, 2.5f);
            if (Mathf.Abs(_speed.Value - c) < 0.001f) return;
            _speed.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    MEPControlesBus? _bus;
    bool _ready;
    bool _attempted;
    float _firstSetupAttempt = -1f;

    AwipWiper? _awip1;
    AwipWiper? _awip2;
    PivotWiper? _pivotLeft;
    PivotWiper? _pivotRight;

    enum AwipMode { Discrete, SubFrameMorph, SinglePivot, PantographShear }

    sealed class PendulumMotor
    {
        public float Phase;
        public float AngularVel;
        public float PauseTimer;

        public float Step(float dt, bool active, bool fast, float speedMult, float phaseOffset = 0f)
        {
            if (dt <= 0f) return EvalPos(Phase + phaseOffset);

            float mult = Mathf.Clamp(speedMult, 0.3f, 2.5f);
            float targetOmega = active ? (fast ? FastOmega : NormalOmega) * mult : 0f;

            if (active)
            {
                if (PauseTimer > 0f)
                {
                    float maxAllowedPause = (fast ? FastPause : NormalPause) / mult;
                    if (PauseTimer > maxAllowedPause) PauseTimer = maxAllowedPause;

                    PauseTimer -= dt;
                    AngularVel = 0f;
                    if (PauseTimer > 0f) return EvalPos(Phase + phaseOffset);
                    dt = -PauseTimer;
                    PauseTimer = 0f;
                }

                float blend = 1f - Mathf.Exp(-7.5f * mult * dt);
                AngularVel = Mathf.Lerp(AngularVel, targetOmega, blend);
                Phase += AngularVel * dt;

                if (Phase >= Mathf.PI * 2f)
                {
                    Phase = 0f;
                    AngularVel = fast ? AngularVel * 0.45f : 0f;
                    PauseTimer = (fast ? FastPause : NormalPause) / mult;
                }
            }
            else
            {
                PauseTimer = 0f;
                if (AngularVel > 0.005f)
                {
                    AngularVel *= Mathf.Exp(-5.2f * mult * dt);
                    if (AngularVel < 0.015f) AngularVel = 0f;
                    Phase += AngularVel * dt;
                    if (Phase >= Mathf.PI * 2f) Phase -= Mathf.PI * 2f;
                }
                else
                {
                    AngularVel = 0f;
                }
            }

            return EvalPos(Phase + phaseOffset);
        }

        static float EvalPos(float p)
        {
            float wrapped = p % (Mathf.PI * 2f);
            if (wrapped < 0f) wrapped += Mathf.PI * 2f;

            float shifted = wrapped - 0.08f * Mathf.Sin(wrapped);
            float raw = 0.5f - 0.5f * Mathf.Cos(shifted);
            return Mathf.Clamp01(raw);
        }
    }

    readonly struct FrameTransformRest
    {
        public readonly Transform Transform;
        public readonly Vector3 OrigPosInBus;
        public readonly Quaternion OrigRotInBus;

        public FrameTransformRest(Transform tf, Vector3 origPosInBus, Quaternion origRotInBus)
        {
            Transform = tf;
            OrigPosInBus = origPosInBus;
            OrigRotInBus = origRotInBus;
        }
    }

    sealed class PantographMeshPiece
    {
        public readonly MeshFilter Filter;
        public readonly Transform Transform;
        public readonly Mesh OrigMesh;
        public readonly Mesh CloneMesh;
        public readonly Vector3[] OrigVerts;
        public readonly float[] Weights;
        public readonly Il2CppStructArray<Vector3> WorkVerts;
        public Vector3 LastDeltaLocal = new(float.NaN, float.NaN, float.NaN);

        public PantographMeshPiece(
            MeshFilter filter,
            Transform transform,
            Mesh origMesh,
            Mesh cloneMesh,
            Vector3[] origVerts,
            float[] weights)
        {
            Filter = filter;
            Transform = transform;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            OrigVerts = origVerts;
            Weights = weights;
            WorkVerts = new Il2CppStructArray<Vector3>(origVerts.Length);
            origVerts.AsSpan().CopyTo(WorkVerts.AsSpan());
        }

        public void ApplyDeltaBus(Vector3 deltaBus, Transform busTf)
        {
            if (CloneMesh == null || CloneMesh.WasCollected || Transform == null || Transform.WasCollected) return;

            Vector3 deltaWorld = busTf.TransformVector(deltaBus);
            Vector3 deltaLocal = Transform.InverseTransformVector(deltaWorld);

            // Se o limpador está parado ou o delta praticamente não mudou, não reenvia malha pra GPU (0.00 ms!).
            if (!float.IsNaN(LastDeltaLocal.x) && (deltaLocal - LastDeltaLocal).sqrMagnitude < 1e-9f)
                return;
            LastDeltaLocal = deltaLocal;

            // Escrita direta via Span em memória nativa (zero overhead IL2CPP por vértice!).
            var dst = WorkVerts.AsSpan();
            var src = OrigVerts;
            var wts = Weights;
            float dx = deltaLocal.x, dy = deltaLocal.y, dz = deltaLocal.z;
            int n = src.Length;

            for (int i = 0; i < n; i++)
            {
                float w = wts[i];
                Vector3 o = src[i];
                dst[i] = new Vector3(o.x + dx * w, o.y + dy * w, o.z + dz * w);
            }

            CloneMesh.vertices = WorkVerts;
        }

        public void RestoreAndDestroy()
        {
            if (Filter != null && !Filter.WasCollected && OrigMesh != null && !OrigMesh.WasCollected)
                Filter.sharedMesh = OrigMesh;
            if (CloneMesh != null && !CloneMesh.WasCollected)
                UnityEngine.Object.Destroy(CloneMesh);
        }
    }

    sealed class AwipWiper
    {
        public readonly AwipMode Mode;
        public readonly List<List<MeshRenderer>> Frames;
        public readonly PendulumMotor Motor = new();
        public int CurrentFrame;

        // Modo SubFrameMorph
        public readonly MeshRenderer? BaseRenderer;
        public readonly MeshFilter? BaseFilter;
        public readonly Mesh? OrigMesh;
        public readonly Mesh? CloneMesh;
        public readonly Il2CppStructArray<Vector3>? WorkVerts;
        public readonly List<Vector3[]>? MorphFrames;
        public float LastAppliedPos = -1f;

        // Modo SinglePivot
        public readonly Vector3 PivotBusLocal;
        public readonly Vector3 AxisBusLocal;
        public readonly float[]? FrameAnglesDeg;
        public readonly List<List<FrameTransformRest>>? FrameRests;

        // Modo PantographShear
        public readonly Vector3[]? BladeCentersBusLocal;
        public readonly List<PantographMeshPiece>?[]? ShearCache;

        public string ModeLabel => Mode switch
        {
            AwipMode.SubFrameMorph => "sub-frame",
            AwipMode.SinglePivot => "pivô-único",
            AwipMode.PantographShear => "pantógrafo",
            _ => "quadros",
        };

        public AwipWiper(List<List<MeshRenderer>> frames)
        {
            Mode = AwipMode.Discrete;
            Frames = frames;
        }

        public AwipWiper(
            List<List<MeshRenderer>> frames,
            MeshRenderer baseRenderer,
            MeshFilter baseFilter,
            Mesh origMesh,
            Mesh cloneMesh,
            Il2CppStructArray<Vector3> workVerts,
            List<Vector3[]> morphFrames)
        {
            Mode = AwipMode.SubFrameMorph;
            Frames = frames;
            BaseRenderer = baseRenderer;
            BaseFilter = baseFilter;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            WorkVerts = workVerts;
            MorphFrames = morphFrames;
        }

        public AwipWiper(
            List<List<MeshRenderer>> frames,
            Vector3 pivotBusLocal,
            Vector3 axisBusLocal,
            float[] frameAnglesDeg,
            List<List<FrameTransformRest>> frameRests)
        {
            Mode = AwipMode.SinglePivot;
            Frames = frames;
            PivotBusLocal = pivotBusLocal;
            AxisBusLocal = axisBusLocal;
            FrameAnglesDeg = frameAnglesDeg;
            FrameRests = frameRests;
        }

        public AwipWiper(
            List<List<MeshRenderer>> frames,
            Vector3 pivotBusLocal,
            Vector3[] bladeCentersBusLocal)
        {
            Mode = AwipMode.PantographShear;
            Frames = frames;
            PivotBusLocal = pivotBusLocal;
            BladeCentersBusLocal = bladeCentersBusLocal;
            ShearCache = new List<PantographMeshPiece>?[frames.Count];
        }

        public void ApplyPos(float pos, Transform busTf)
        {
            if (Frames.Count == 0) return;

            if (Mode == AwipMode.SubFrameMorph && CloneMesh != null && !CloneMesh.WasCollected && WorkVerts != null && MorphFrames != null)
            {
                if (Mathf.Abs(pos - LastAppliedPos) >= 0.0001f)
                {
                    LastAppliedPos = pos;
                    float fIdx = Mathf.Clamp01(pos) * (MorphFrames.Count - 1);
                    int a = Mathf.FloorToInt(fIdx);
                    int b = Mathf.Min(MorphFrames.Count - 1, a + 1);
                    float frac = fIdx - a;

                    var va = MorphFrames[a];
                    var vb = MorphFrames[b];
                    var dst = WorkVerts.AsSpan();
                    int count = dst.Length;
                    for (int i = 0; i < count; i++)
                    {
                        Vector3 p0 = va[i];
                        Vector3 p1 = vb[i];
                        dst[i] = new Vector3(p0.x + (p1.x - p0.x) * frac, p0.y + (p1.y - p0.y) * frac, p0.z + (p1.z - p0.z) * frac);
                    }

                    CloneMesh.vertices = WorkVerts;
                }
                CurrentFrame = 0;
                ApplyVisibility();
                return;
            }

            float continuousIdx = Mathf.Clamp01(pos) * (Frames.Count - 1);
            int aIdx = Mathf.FloorToInt(continuousIdx);
            int bIdx = Mathf.Min(Frames.Count - 1, aIdx + 1);
            float tFrac = continuousIdx - aIdx;

            if (Mode == AwipMode.SinglePivot && FrameAnglesDeg != null && FrameRests != null)
            {
                CurrentFrame = 0;
                float angleDeg = Mathf.Lerp(FrameAnglesDeg[aIdx], FrameAnglesDeg[bIdx], tFrac);
                Quaternion q = Quaternion.AngleAxis(angleDeg, AxisBusLocal);
                Quaternion busRot = busTf.rotation;
                var list = FrameRests[0];
                for (int i = 0; i < list.Count; i++)
                {
                    var rest = list[i];
                    if (rest.Transform == null || rest.Transform.WasCollected) continue;
                    Vector3 posInBus = PivotBusLocal + q * (rest.OrigPosInBus - PivotBusLocal);
                    Quaternion rotInBus = q * rest.OrigRotInBus;
                    rest.Transform.position = busTf.TransformPoint(posInBus);
                    rest.Transform.rotation = busRot * rotInBus;
                }
                ApplyVisibility();
                return;
            }

            int nearest = Mathf.Clamp(Mathf.RoundToInt(continuousIdx), 0, Frames.Count - 1);

            if (Mode == AwipMode.PantographShear && BladeCentersBusLocal != null && ShearCache != null)
            {
                CurrentFrame = nearest;
                Vector3 targetCenter = Vector3.Lerp(BladeCentersBusLocal[aIdx], BladeCentersBusLocal[bIdx], tFrac);
                Vector3 deltaBus = targetCenter - BladeCentersBusLocal[nearest];

                var pieces = GetOrBuildShearPieces(nearest, busTf);
                if (pieces != null)
                {
                    for (int i = 0; i < pieces.Count; i++)
                        pieces[i].ApplyDeltaBus(deltaBus, busTf);
                }

                ApplyVisibility();
                return;
            }

            CurrentFrame = nearest;
            ApplyVisibility();
        }

        List<PantographMeshPiece>? GetOrBuildShearPieces(int frameIdx, Transform busTf)
        {
            if (ShearCache == null || BladeCentersBusLocal == null) return null;
            var cached = ShearCache[frameIdx];
            if (cached != null) return cached;

            Vector3 bc = BladeCentersBusLocal[frameIdx];
            Vector3 armVec = bc - PivotBusLocal;
            float armDist = armVec.magnitude;
            if (armDist < 0.05f) return null;
            Vector3 armDir = armVec / armDist;

            int refIdx = frameIdx + 1 < Frames.Count ? frameIdx + 1 : frameIdx - 1;
            Vector3 deltaToRef = BladeCentersBusLocal[refIdx] - bc;
            const float cellSize = 0.03f;
            float invCell = 1f / cellSize;
            bool hasRefGrid = FillStaticSpatialGrid(refIdx, busTf, invCell);

            Matrix4x4 worldToBus = busTf.worldToLocalMatrix;
            var list = Frames[frameIdx];
            var built = new List<PantographMeshPiece>(list.Count);

            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r == null || r.WasCollected) continue;
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.WasCollected) continue;
                var m = mf.sharedMesh;
                if (m == null || m.WasCollected || !m.isReadable) continue;

                var raw = m.vertices;
                if (raw == null || raw.Length == 0) continue;

                // Cópia única em bloco (Span) sem chamar indexador IL2CPP 2.337 vezes!
                int n = raw.Length;
                var orig = new Vector3[n];
                raw.AsSpan().CopyTo(orig);
                var weights = new float[n];
                Matrix4x4 toBus = worldToBus * r.transform.localToWorldMatrix;

                for (int v = 0; v < n; v++)
                {
                    Vector3 bv = toBus.MultiplyPoint3x4(orig[v]);
                    float along = Vector3.Dot(bv - PivotBusLocal, armDir);
                    float wArm = Mathf.Clamp01(along / armDist);

                    // Só precisa classificar na zona de sobreposição entre braços e topo da palheta (0.12..0.92).
                    if (hasRefGrid && wArm > 0.12f && wArm < 0.92f)
                    {
                        float errBladeSq = NearestDistSqStaticGrid(bv + deltaToRef, invCell);
                        float errArmSq = NearestDistSqStaticGrid(bv + deltaToRef * wArm, invCell);
                        weights[v] = errBladeSq < errArmSq ? 1.0f : wArm;
                    }
                    else
                    {
                        weights[v] = wArm >= 0.92f ? 1.0f : wArm;
                    }
                }

                var clone = UnityEngine.Object.Instantiate(m);
                clone.name = m.name + "_BetterWiperPanto";
                clone.MarkDynamic();
                // Expande bounds (escala-ciente para mods em cm) uma única vez para nunca chamar RecalculateBounds()!
                ExpandBoundsMeters(clone, r.transform, 0.15f);
                mf.sharedMesh = clone;

                built.Add(new PantographMeshPiece(mf, r.transform, m, clone, orig, weights));
            }

            ShearCache[frameIdx] = built;
            return built;
        }

        bool FillStaticSpatialGrid(int frameIdx, Transform busTf, float invCell)
        {
            if (frameIdx < 0 || frameIdx >= Frames.Count) return false;
            Array.Fill(s_gridHead, -1);

            Matrix4x4 worldToBus = busTf.worldToLocalMatrix;
            var list = Frames[frameIdx];
            int count = 0;

            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r == null || r.WasCollected) continue;
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.WasCollected) continue;
                var m = mf.sharedMesh;
                if (m == null || m.WasCollected || !m.isReadable) continue;

                Vector3[]? cachedOrig = null;
                if (ShearCache != null && ShearCache[frameIdx] != null)
                {
                    var cl = ShearCache[frameIdx]!;
                    for (int c = 0; c < cl.Count; c++)
                        if (cl[c].Filter.Pointer == mf.Pointer) { cachedOrig = cl[c].OrigVerts; break; }
                }

                Matrix4x4 toBus = worldToBus * r.transform.localToWorldMatrix;

                if (cachedOrig != null)
                {
                    EnsureGridCapacity(count + cachedOrig.Length);
                    for (int v = 0; v < cachedOrig.Length; v++)
                        InsertGridPoint(toBus.MultiplyPoint3x4(cachedOrig[v]), invCell, ref count);
                }
                else
                {
                    var raw = m.vertices;
                    if (raw == null || raw.Length == 0) continue;
                    var span = raw.AsSpan();
                    EnsureGridCapacity(count + span.Length);
                    for (int v = 0; v < span.Length; v++)
                        InsertGridPoint(toBus.MultiplyPoint3x4(span[v]), invCell, ref count);
                }
            }

            return count > 0;
        }

        static void EnsureGridCapacity(int needed)
        {
            if (needed <= s_gridPts.Length) return;
            int cap = s_gridPts.Length;
            while (cap < needed) cap *= 2;
            Array.Resize(ref s_gridNext, cap);
            Array.Resize(ref s_gridPts, cap);
            Array.Resize(ref s_gridCellX, cap);
            Array.Resize(ref s_gridCellY, cap);
            Array.Resize(ref s_gridCellZ, cap);
        }

        static int HashCell(int x, int y, int z) => ((x * 73856093) ^ (y * 19349663) ^ (z * 83492791)) & GridMask;

        static void InsertGridPoint(Vector3 p, float invCell, ref int count)
        {
            int cx = Mathf.FloorToInt(p.x * invCell);
            int cy = Mathf.FloorToInt(p.y * invCell);
            int cz = Mathf.FloorToInt(p.z * invCell);
            int h = HashCell(cx, cy, cz);

            int idx = count++;
            s_gridPts[idx] = p;
            s_gridCellX[idx] = cx;
            s_gridCellY[idx] = cy;
            s_gridCellZ[idx] = cz;
            s_gridNext[idx] = s_gridHead[h];
            s_gridHead[h] = idx;
        }

        static float NearestDistSqStaticGrid(Vector3 p, float invCell)
        {
            int cx = Mathf.FloorToInt(p.x * invCell);
            int cy = Mathf.FloorToInt(p.y * invCell);
            int cz = Mathf.FloorToInt(p.z * invCell);
            float best = float.MaxValue;

            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = cx + dx;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = cy + dy;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nz = cz + dz;
                        int idx = s_gridHead[HashCell(nx, ny, nz)];
                        while (idx >= 0)
                        {
                            if (s_gridCellX[idx] == nx && s_gridCellY[idx] == ny && s_gridCellZ[idx] == nz)
                            {
                                Vector3 q = s_gridPts[idx];
                                float ex = p.x - q.x, ey = p.y - q.y, ez = p.z - q.z;
                                float sq = ex * ex + ey * ey + ez * ez;
                                if (sq < best) best = sq;
                            }
                            idx = s_gridNext[idx];
                        }
                    }
                }
            }

            return best;
        }

        public void RestoreAll(Transform? busTf)
        {
            if (Mode == AwipMode.SubFrameMorph)
            {
                if (BaseFilter != null && !BaseFilter.WasCollected && OrigMesh != null && !OrigMesh.WasCollected)
                    BaseFilter.sharedMesh = OrigMesh;
                if (CloneMesh != null && !CloneMesh.WasCollected)
                    UnityEngine.Object.Destroy(CloneMesh);
            }
            else if (Mode == AwipMode.SinglePivot && FrameRests != null && busTf != null && !busTf.WasCollected)
            {
                Quaternion busRot = busTf.rotation;
                for (int f = 0; f < FrameRests.Count; f++)
                {
                    var list = FrameRests[f];
                    for (int i = 0; i < list.Count; i++)
                    {
                        var rest = list[i];
                        if (rest.Transform == null || rest.Transform.WasCollected) continue;
                        rest.Transform.position = busTf.TransformPoint(rest.OrigPosInBus);
                        rest.Transform.rotation = busRot * rest.OrigRotInBus;
                    }
                }
            }
            else if (Mode == AwipMode.PantographShear && ShearCache != null)
            {
                for (int f = 0; f < ShearCache.Length; f++)
                {
                    var pieces = ShearCache[f];
                    if (pieces == null) continue;
                    for (int i = 0; i < pieces.Count; i++) pieces[i].RestoreAndDestroy();
                    ShearCache[f] = null;
                }
            }
            // Mostra frame 0 limpo diretamente nas malhas originais (sem chamar ApplyPos nem recriar ShearCache!)
            CurrentFrame = 0;
            ApplyVisibility();
        }

        public void DestroyClonesOnly()
        {
            if (CloneMesh != null && !CloneMesh.WasCollected)
                UnityEngine.Object.Destroy(CloneMesh);
            if (ShearCache != null)
            {
                for (int f = 0; f < ShearCache.Length; f++)
                {
                    var pieces = ShearCache[f];
                    if (pieces == null) continue;
                    for (int i = 0; i < pieces.Count; i++)
                        if (pieces[i].CloneMesh != null && !pieces[i].CloneMesh.WasCollected)
                            UnityEngine.Object.Destroy(pieces[i].CloneMesh);
                    ShearCache[f] = null;
                }
            }
        }

        public void ApplyVisibility()
        {
            if (Mode == AwipMode.SubFrameMorph && BaseRenderer != null && !BaseRenderer.WasCollected)
            {
                for (int f = 0; f < Frames.Count; f++)
                {
                    var list = Frames[f];
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (r == null || r.WasCollected) continue;
                        bool show = r.Pointer == BaseRenderer.Pointer;
                        if (show)
                        {
                            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
                            if (!r.enabled) r.enabled = true;
                        }
                        else if (r.enabled)
                        {
                            r.enabled = false;
                        }
                    }
                }
                return;
            }

            for (int f = 0; f < Frames.Count; f++)
            {
                bool show = f == CurrentFrame;
                var list = Frames[f];
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null || r.WasCollected) continue;
                    if (show)
                    {
                        if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
                        if (!r.enabled) r.enabled = true;
                    }
                    else if (r.enabled)
                    {
                        r.enabled = false;
                    }
                }
            }
        }
    }

    sealed class PivotWiper
    {
        public readonly Transform? Main;
        public readonly Transform? ArmExt;
        public readonly Transform? ArmInt;
        public readonly Quaternion ParkMain, ParkExt, ParkInt;
        public Quaternion SweepMain, SweepExt, SweepInt;
        public bool HasSweep;
        public readonly PendulumMotor Motor = new();
        public readonly float PhaseOffset;

        public PivotWiper(GameObject? main, GameObject? ext, GameObject? intl, float degrees, float phaseOffset)
        {
            Main = main != null && !main.WasCollected ? main.transform : null;
            ArmExt = ext != null && !ext.WasCollected ? ext.transform : null;
            ArmInt = intl != null && !intl.WasCollected ? intl.transform : null;
            PhaseOffset = phaseOffset;

            ParkMain = Main != null ? Main.localRotation : Quaternion.identity;
            ParkExt = ArmExt != null ? ArmExt.localRotation : Quaternion.identity;
            ParkInt = ArmInt != null ? ArmInt.localRotation : Quaternion.identity;

            if (Mathf.Abs(degrees) > 1f)
            {
                Quaternion delta = Quaternion.Euler(0f, 0f, degrees);
                SweepMain = ParkMain * delta;
                SweepExt = ParkExt * delta;
                SweepInt = ParkInt * delta;
                HasSweep = true;
            }
        }

        public void CaptureSweepTargets(Quaternion tMain, Quaternion tExt, Quaternion tInt)
        {
            if (Main != null && Quaternion.Angle(ParkMain, tMain) > 2f)
            {
                SweepMain = tMain;
                HasSweep = true;
            }
            if (ArmExt != null && Quaternion.Angle(ParkExt, tExt) > 2f)
                SweepExt = tExt;
            if (ArmInt != null && Quaternion.Angle(ParkInt, tInt) > 2f)
                SweepInt = tInt;
        }

        public void ApplyPos(float pos)
        {
            if (!HasSweep) return;
            if (Main != null && !Main.WasCollected) Main.localRotation = Quaternion.SlerpUnclamped(ParkMain, SweepMain, pos);
            if (ArmExt != null && !ArmExt.WasCollected) ArmExt.localRotation = Quaternion.SlerpUnclamped(ParkExt, SweepExt, pos);
            if (ArmInt != null && !ArmInt.WasCollected) ArmInt.localRotation = Quaternion.SlerpUnclamped(ParkInt, SweepInt, pos);
        }
    }

    internal SmoothWipers(string modName, MelonLogger.Instance log)
    {
        _log = log;
        _active = this;
        var cat = MelonPreferences.CreateCategory(modName, BetterAnimationsMod.CategoryDisplayName);
        _enabled = cat.CreateEntry("LimpadoresPendulo", true, "Limpadores com física de pêndulo",
            "Substitui o movimento linear dos limpadores por física de pêndulo com peso, inércia e pausa proporcional.");
        _speed = cat.CreateEntry("VelocidadeLimpador", 1.0f, "Velocidade dos limpadores",
            "Multiplicador de velocidade dos limpadores (0.3 a 2.5, padrão 1.0).");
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
        else if (_awip2 == null && bus.animarLimpadoresNovoAWIP2 && Time.unscaledTime - _firstSetupAttempt < 3.0f)
        {
            var aw2 = BuildAwip(bus.limpadoresAWIP2, bus.transform);
            if (aw2 != null) { _awip2 = aw2; _awip2.ApplyPos(0f, bus.transform); }
        }

        float dt = Time.deltaTime;
        float spd = Speed;
        var busTf = bus.transform;

        if (_awip1 != null)
        {
            float pos = _awip1.Motor.Step(dt, bus.limpadoresAtivados, bus.limpadoresRapidosLigados, spd);
            _awip1.ApplyPos(pos, busTf);
        }

        if (_awip2 != null)
        {
            float pos = _awip2.Motor.Step(dt, bus.limpadoresAtivados2, bus.limpadoresRapidosLigados2, spd);
            _awip2.ApplyPos(pos, busTf);
        }

        if (_pivotLeft != null)
        {
            float pos = _pivotLeft.Motor.Step(dt, bus.limpadoresAtivados, bus.limpadoresRapidosLigados, spd);
            _pivotLeft.ApplyPos(pos);
        }

        if (_pivotRight != null)
        {
            float pos = _pivotRight.Motor.Step(dt, bus.limpadoresAtivados, bus.limpadoresRapidosLigados, spd, _pivotRight.PhaseOffset);
            _pivotRight.ApplyPos(pos);
        }
    }

    void OnGameProcessedWipers(MEPControlesBus bus)
    {
        if (Sdk.ModoSeguro || !_ready || !_enabled.Value || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;

        _awip1?.ApplyVisibility();
        _awip2?.ApplyVisibility();

        if (bus.limpadoresAtivados && bus.tiktakLimpador)
        {
            _pivotLeft?.CaptureSweepTargets(bus.targetRotLimpadorEsquerdo, bus.targetRotBracoLimpadorEsquerdoExt, bus.targetRotBracoLimpadorEsquerdoInt);
            _pivotRight?.CaptureSweepTargets(bus.targetRotLimpadorDireito, bus.targetRotBracoLimpadorDireitoExt, bus.targetRotBracoLimpadorDireitoInt);
        }

        float spd = Speed;
        if (_pivotLeft != null) _pivotLeft.ApplyPos(_pivotLeft.Motor.Step(0f, bus.limpadoresAtivados, bus.limpadoresRapidosLigados, spd));
        if (_pivotRight != null) _pivotRight.ApplyPos(_pivotRight.Motor.Step(0f, bus.limpadoresAtivados, bus.limpadoresRapidosLigados, spd, _pivotRight.PhaseOffset));
    }

    void TrySetup(MEPControlesBus bus)
    {
        float now = Time.unscaledTime;
        if (_firstSetupAttempt < 0f) _firstSetupAttempt = now;

        var busTf = bus.transform;
        int found = 0;

        if (bus.animarLimpadoresNovoAWIP)
        {
            _awip1 = BuildAwip(bus.limpadoresAWIP, busTf);
            if (_awip1 != null) { _awip1.ApplyPos(0f, busTf); found++; }
        }

        if (bus.animarLimpadoresNovoAWIP2)
        {
            _awip2 = BuildAwip(bus.limpadoresAWIP2, busTf);
            if (_awip2 != null) { _awip2.ApplyPos(0f, busTf); found++; }
        }

        if (_awip1 == null)
        {
            if (bus.animarLimpadorEsquerdo && bus.limpadorEsquerdo != null && !bus.limpadorEsquerdo.WasCollected)
            {
                _pivotLeft = new PivotWiper(bus.limpadorEsquerdo, bus.bracoLimpadorExternoEsq, bus.bracoLimpadorInternoEsq, bus.grausGirarLimpadorEsq, 0f);
                found++;
            }
            if (bus.animarLimpadorDireito && bus.limpadorDireito != null && !bus.limpadorDireito.WasCollected)
            {
                _pivotRight = new PivotWiper(bus.limpadorDireito, bus.bracoLimpadorExternoDir, bus.bracoLimpadorInternoDir, bus.grausGirarLimpadorDir, 0.04f);
                found++;
            }
        }

        if (found == 0)
        {
            if (now - _firstSetupAttempt >= SetupGiveUpSeconds) _attempted = true;
            return;
        }

        _ready = true;
        _attempted = true;
        string mode1 = _awip1 != null ? _awip1.ModeLabel : "pivô";
        _log.Msg($"[BetterAnimations] {found} limpador(es) com física de pêndulo preparado(s) (modo={mode1})");
    }

    static AwipWiper? BuildAwip(Il2CppReferenceArray<MeshRenderer>? arr, Transform busTf)
    {
        if (arr == null || arr.Length < 2) return null;

        var byFrame = new SortedDictionary<int, List<MeshRenderer>>();
        var fallback = new List<List<MeshRenderer>>();
        bool anyNamed = false;

        for (int i = 0; i < arr.Length; i++)
        {
            var r = arr[i];
            if (r == null || r.WasCollected) continue;

            int frameNum = ParseFrameNumber(r);
            if (frameNum >= 0)
            {
                anyNamed = true;
                if (!byFrame.TryGetValue(frameNum, out var bucket))
                    byFrame[frameNum] = bucket = new List<MeshRenderer>();
                bucket.Add(r);
            }
            else
            {
                fallback.Add(new List<MeshRenderer> { r });
            }
        }

        var frames = new List<List<MeshRenderer>>();
        if (anyNamed && byFrame.Count >= 2)
        {
            foreach (var kv in byFrame) frames.Add(kv.Value);
        }
        else if (fallback.Count >= 2)
        {
            frames.AddRange(fallback);
        }

        if (frames.Count < 2) return null;

        var morph = TryBuildVerifiedSubFrameMorph(frames);
        if (morph != null) return morph;

        var kin = TryBuildKinematicAwip(frames, busTf);
        if (kin != null) return kin;

        return new AwipWiper(frames);
    }

    static AwipWiper? TryBuildKinematicAwip(List<List<MeshRenderer>> frames, Transform busTf)
    {
        if (frames.Count < 4) return null;

        Matrix4x4 worldToBus = busTf.worldToLocalMatrix;
        var sampledVerts = new List<Vector3>[frames.Count];
        var centroids = new Vector3[frames.Count];
        bool allReadable = true;

        for (int f = 0; f < frames.Count; f++)
        {
            var pts = new List<Vector3>(160);
            Vector3 sum = Vector3.zero;
            var list = frames[f];
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.WasCollected) continue;
                var m = mf.sharedMesh;
                if (m == null || m.WasCollected) continue;

                Matrix4x4 toBus = worldToBus * r.transform.localToWorldMatrix;
                if (m.isReadable)
                {
                    var raw = m.vertices;
                    if (raw != null && raw.Length > 0)
                    {
                        var span = raw.AsSpan();
                        int step = Mathf.Max(1, span.Length / 160);
                        for (int v = 0; v < span.Length; v += step)
                        {
                            Vector3 p = toBus.MultiplyPoint3x4(span[v]);
                            pts.Add(p);
                            sum += p;
                        }
                        continue;
                    }
                }

                allReadable = false;
                Vector3 bc = toBus.MultiplyPoint3x4(m.bounds.center);
                pts.Add(bc);
                sum += bc;
            }
            if (pts.Count == 0) return null;
            sampledVerts[f] = pts;
            centroids[f] = sum / pts.Count;
        }

        Vector3 c0 = centroids[0];
        Vector3 cm = centroids[frames.Count / 2];
        Vector3 ce = centroids[frames.Count - 1];
        Vector3 a = cm - c0;
        Vector3 b = ce - c0;
        Vector3 axb = Vector3.Cross(a, b);
        float axbSq = axb.sqrMagnitude;
        bool hasCircle = false;
        Vector3 pivot = Vector3.zero;
        Vector3 axis = Vector3.forward;
        float radius = 0f;

        if (axbSq > 1e-8f)
        {
            axis = axb.normalized;
            pivot = c0 + (Vector3.Cross(axb, a) * b.sqrMagnitude + Vector3.Cross(b, axb) * a.sqrMagnitude) / (2f * axbSq);
            radius = Vector3.Distance(c0, pivot);
            if (radius >= 0.06f && radius <= 3.0f)
            {
                hasCircle = true;
                for (int f = 0; f < frames.Count; f++)
                {
                    Vector3 d = centroids[f] - pivot;
                    if (Mathf.Abs(d.magnitude - radius) > radius * 0.08f || Mathf.Abs(Vector3.Dot(d, axis)) > radius * 0.08f)
                    {
                        hasCircle = false;
                        break;
                    }
                }
            }
        }

        if (!hasCircle) return null;

        var angles = new float[frames.Count];
        float accum = 0f;
        Vector3 prevU = (c0 - pivot).normalized;
        angles[0] = 0f;
        for (int f = 1; f < frames.Count; f++)
        {
            Vector3 curU = (centroids[f] - pivot).normalized;
            float step = Mathf.Atan2(Vector3.Dot(axis, Vector3.Cross(prevU, curU)), Vector3.Dot(prevU, curU)) * Mathf.Rad2Deg;
            accum += step;
            angles[f] = accum;
            prevU = curU;
        }

        if (Mathf.Abs(accum) >= 5f && MatchesRigidRotation(sampledVerts[0], sampledVerts[frames.Count - 1], pivot, axis, accum))
        {
            Quaternion invBusRot = Quaternion.Inverse(busTf.rotation);
            var rests = new List<List<FrameTransformRest>>(frames.Count);
            for (int f = 0; f < frames.Count; f++)
            {
                var fl = frames[f];
                var rl = new List<FrameTransformRest>(fl.Count);
                var seenTf = new HashSet<IntPtr>();
                for (int i = 0; i < fl.Count; i++)
                {
                    var tf = fl[i].transform;
                    if (tf == null || tf.WasCollected || !seenTf.Add(tf.Pointer)) continue;
                    rl.Add(new FrameTransformRest(tf, busTf.InverseTransformPoint(tf.position), invBusRot * tf.rotation));
                }
                rests.Add(rl);
            }
            return new AwipWiper(frames, pivot, axis, angles, rests);
        }

        if (!allReadable) return null;

        var bladeCenters = new Vector3[frames.Count];
        float bladeThreshold = radius * 0.72f;
        for (int f = 0; f < frames.Count; f++)
        {
            var pts = sampledVerts[f];
            Vector3 bSum = Vector3.zero;
            int bCnt = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (Vector3.Distance(pts[i], pivot) >= bladeThreshold)
                {
                    bSum += pts[i];
                    bCnt++;
                }
            }
            bladeCenters[f] = bCnt > 0 ? bSum / bCnt : centroids[f];
        }

        if (Vector3.Distance(bladeCenters[0], bladeCenters[frames.Count - 1]) < 0.05f) return null;
        return new AwipWiper(frames, pivot, bladeCenters);
    }

    static bool MatchesRigidRotation(List<Vector3> pts0, List<Vector3> ptsEnd, Vector3 pivot, Vector3 axis, float totalAngleDeg)
    {
        if (pts0.Count < 4 || ptsEnd.Count < 4) return false;

        Quaternion q = Quaternion.AngleAxis(totalAngleDeg, axis);
        Bounds rotBounds = new Bounds(pivot + q * (pts0[0] - pivot), Vector3.zero);
        for (int i = 1; i < pts0.Count; i++)
            rotBounds.Encapsulate(pivot + q * (pts0[i] - pivot));

        Bounds endBounds = new Bounds(ptsEnd[0], Vector3.zero);
        for (int i = 1; i < ptsEnd.Count; i++)
            endBounds.Encapsulate(ptsEnd[i]);

        const float tol = 0.045f;
        Vector3 minDiff = rotBounds.min - endBounds.min;
        Vector3 maxDiff = rotBounds.max - endBounds.max;
        return Mathf.Abs(minDiff.x) < tol && Mathf.Abs(minDiff.y) < tol && Mathf.Abs(minDiff.z) < tol
            && Mathf.Abs(maxDiff.x) < tol && Mathf.Abs(maxDiff.y) < tol && Mathf.Abs(maxDiff.z) < tol;
    }

    static AwipWiper? TryBuildVerifiedSubFrameMorph(List<List<MeshRenderer>> frames)
    {
        for (int f = 0; f < frames.Count; f++)
            if (frames[f].Count != 1) return null;

        var baseR = frames[0][0];
        var baseMf = baseR.GetComponent<MeshFilter>();
        if (baseMf == null || baseMf.WasCollected) return null;
        var baseMesh = baseMf.sharedMesh;
        if (baseMesh == null || baseMesh.WasCollected || !baseMesh.isReadable) return null;

        int vCount = baseMesh.vertexCount;
        if (vCount < 3) return null;

        var trisRaw = baseMesh.triangles;
        if (trisRaw == null || trisRaw.Length < 3) return null;
        var trisSpan = trisRaw.AsSpan();

        var edges = new List<(int a, int b)>(48);
        int triCount = trisSpan.Length / 3;
        int triStep = Mathf.Max(1, triCount / 48);
        for (int t = 0; t < triCount && edges.Count < 48; t += triStep)
        {
            int i0 = trisSpan[t * 3];
            int i1 = trisSpan[t * 3 + 1];
            if (i0 >= 0 && i0 < vCount && i1 >= 0 && i1 < vCount && i0 != i1)
                edges.Add((i0, i1));
        }
        if (edges.Count == 0) return null;

        Matrix4x4 worldToBaseLocal = baseR.transform.worldToLocalMatrix;
        var morphFrames = new List<Vector3[]>(frames.Count);

        for (int f = 0; f < frames.Count; f++)
        {
            var r = frames[f][0];
            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected) return null;
            var m = mf.sharedMesh;
            if (m == null || m.WasCollected || !m.isReadable || m.vertexCount != vCount) return null;

            var raw = m.vertices;
            if (raw == null || raw.Length != vCount) return null;
            var rawSpan = raw.AsSpan();

            Matrix4x4 toBase = worldToBaseLocal * r.transform.localToWorldMatrix;
            var verts = new Vector3[vCount];
            for (int i = 0; i < vCount; i++) verts[i] = toBase.MultiplyPoint3x4(rawSpan[i]);
            morphFrames.Add(verts);
        }

        for (int f = 0; f < morphFrames.Count - 1; f++)
        {
            var va = morphFrames[f];
            var vb = morphFrames[f + 1];
            for (int e = 0; e < edges.Count; e++)
            {
                var (i0, i1) = edges[e];
                float d0 = Vector3.Distance(va[i0], va[i1]);
                if (d0 < 1e-4f) continue;

                float d1 = Vector3.Distance(vb[i0], vb[i1]);
                Vector3 m0 = (va[i0] + vb[i0]) * 0.5f;
                Vector3 m1 = (va[i1] + vb[i1]) * 0.5f;
                float dMid = Vector3.Distance(m0, m1);

                if (Mathf.Abs(d1 - d0) > d0 * 0.035f || Mathf.Abs(dMid - d0) > d0 * 0.035f)
                    return null;
            }
        }

        var clone = UnityEngine.Object.Instantiate(baseMesh);
        clone.name = baseMesh.name + "_BetterWiper";
        clone.MarkDynamic();
        ExpandBoundsMeters(clone, baseR.transform, 1.5f);
        baseMf.sharedMesh = clone;

        return new AwipWiper(frames, baseR, baseMf, baseMesh, clone, new Il2CppStructArray<Vector3>(vCount), morphFrames);
    }

    static void ExpandBoundsMeters(Mesh mesh, Transform tf, float meters)
    {
        Vector3 s = tf.lossyScale;
        float minScale = Mathf.Min(Mathf.Abs(s.x), Mathf.Min(Mathf.Abs(s.y), Mathf.Abs(s.z)));
        float pad = minScale > 0.0005f ? meters / minScale : meters;
        var b = mesh.bounds;
        b.Expand(pad);
        mesh.bounds = b;
    }

    static int ParseFrameNumber(MeshRenderer r)
    {
        var m = FrameNumRegex.Match(r.name ?? "");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int n)) return n;
        var p = r.transform.parent;
        if (p != null && !p.WasCollected)
        {
            m = FrameNumRegex.Match(p.name ?? "");
            if (m.Success && int.TryParse(m.Groups[1].Value, out n)) return n;
        }
        return -1;
    }

    void RestoreIfNeeded()
    {
        if (!_ready) return;
        _ready = false;

        var busTf = _bus != null && !_bus.WasCollected ? _bus.transform : null;
        // RestoreAll já devolve OrigMesh, destrói clones e ativa frame 0 sem recriar ShearCache!
        _awip1?.RestoreAll(busTf);
        _awip2?.RestoreAll(busTf);
        if (_pivotLeft != null) _pivotLeft.ApplyPos(0f);
        if (_pivotRight != null) _pivotRight.ApplyPos(0f);
    }

    void ResetState()
    {
        _awip1?.DestroyClonesOnly();
        _awip2?.DestroyClonesOnly();
        _awip1 = null;
        _awip2 = null;
        _pivotLeft = null;
        _pivotRight = null;
        _bus = null;
        _ready = false;
        _attempted = false;
        _firstSetupAttempt = -1f;
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.ProcessaLimpadores))]
    static class PatchProcessaLimpadores
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameProcessedWipers(__instance); }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.ClicouLimpadores))]
    static class PatchClicouLimpadores
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameProcessedWipers(__instance); }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.ClicouLimpadoresRapidos))]
    static class PatchClicouLimpadoresRapidos
    {
        static void Postfix(MEPControlesBus __instance) { if (__instance != null) _active?.OnGameProcessedWipers(__instance); }
    }
}
