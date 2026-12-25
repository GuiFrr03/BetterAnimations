using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using PBSLoaderCommonUtils;
using PBSLoaderCommonUtils.Veiculos;
using UnityEngine;

namespace BetterAnimations;

public enum EstiloPorta
{
    Suave,
    Forte
}

/// <summary>
/// Substitui a interpolação linear/robótica das portas (MEPCadaPortaBus.FazAnimacaoPivo90 e FazAnimacaoTrem)
/// por física pneumática com peso, respeitando os parâmetros do script de porta do mod
/// (anim_rotate_1/2, anim_time_1/2, tempoAberturaF1/F2, tipoAnim, localPosPortaTrem).
/// Ambas as folhas se movem de forma independente sem esperar a outra completar o curso.
/// </summary>
internal sealed class SmoothDoors
{
    static SmoothDoors? _active;

    readonly MelonLogger.Instance _log;
    readonly MelonPreferences_Entry<bool> _enabled;
    readonly MelonPreferences_Entry<EstiloPorta> _style;
    readonly MelonPreferences_Entry<float> _leaf1Speed;
    readonly MelonPreferences_Entry<float> _leaf2Speed;
    ChassisVibration? _vibration;

    internal void SetVibration(ChassisVibration? vibration) => _vibration = vibration;

    internal bool Enabled
    {
        get => _enabled.Value;
        set { if (_enabled.Value == value) return; _enabled.Value = value; BetterAnimationsMod.RequestPrefsSave(); }
    }

    internal EstiloPorta Style
    {
        get => _style.Value;
        set { if (_style.Value == value) return; _style.Value = value; BetterAnimationsMod.RequestPrefsSave(); }
    }

    internal float Leaf1Speed
    {
        get => Mathf.Clamp(_leaf1Speed.Value, 0.3f, 2.5f);
        set
        {
            float c = Mathf.Clamp(value, 0.3f, 2.5f);
            if (Mathf.Abs(_leaf1Speed.Value - c) < 0.001f) return;
            _leaf1Speed.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    internal float Leaf2Speed
    {
        get => Mathf.Clamp(_leaf2Speed.Value, 0.3f, 2.5f);
        set
        {
            float c = Mathf.Clamp(value, 0.3f, 2.5f);
            if (Mathf.Abs(_leaf2Speed.Value - c) < 0.001f) return;
            _leaf2Speed.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    readonly Dictionary<IntPtr, DoorState> _doors = new();
    readonly List<IntPtr> _staleKeys = new();
    int _scannedGen = -1;

    enum DoorKind { Unknown, Pivot, Train }

    sealed class LeafMotion
    {
        public float Pos;       // 0 = fechada, 1 = aberta (pode passar levemente no batente no modo Forte)
        public float Vel;
        public float Target;
        public bool Settled = true;
    }

    sealed class DoorState
    {
        public readonly MEPCadaPortaBus Door;
        public DoorKind Kind;
        public readonly LeafMotion Leaf1 = new();
        public readonly LeafMotion Leaf2 = new();

        public bool LastOpen;
        public bool HasClosedPose;
        public bool HasOpen1;
        public bool HasOpen2;
        public int LastStepFrame = -1;

        // Taxas medidas diretamente do script da porta do mod (fração do curso por segundo)
        public float Rate1 = 1.0f;
        public float Rate2 = 1.0f;
        public bool MeasuredRate1;
        public bool MeasuredRate2;

        // Estado temporário entre Prefix e Postfix para medir a velocidade exata do script do mod
        public bool Measuring;
        public Quaternion PreRot1, PreRot2;
        public Vector3 PrePos1, PrePos2;

        // Pivot (localRotation de cada folha)
        public Quaternion ClosedRot1 = Quaternion.identity;
        public Quaternion ClosedRot2 = Quaternion.identity;
        public Quaternion OpenRot1 = Quaternion.identity;
        public Quaternion OpenRot2 = Quaternion.identity;

        // Trem / deslizante (localPosition de cada folha)
        public Vector3 ClosedPos1;
        public Vector3 ClosedPos2;
        public Vector3 OpenPos1;
        public Vector3 OpenPos2;

        // Metadados e cache gerenciado de Transforms (zero reacesso IL2CPP repetido por frame!)
        public readonly float DoorLocalZ;
        public readonly bool IsRightSide;
        public readonly float Seed;
        public Transform[]? Leaves1;
        public Transform[]? Leaves2;
        public Vector3 UpAxis1 = Vector3.up;
        public Vector3 UpAxis2 = Vector3.up;
        public Vector3 HingeAxis1 = Vector3.up;
        public Vector3 HingeAxis2 = Vector3.up;
        public Vector3[]? PivotBasePos1;
        public Vector3[]? PivotBasePos2;
        public bool RattleApplied;

        public DoorState(MEPCadaPortaBus door, DoorKind kind)
        {
            Door = door;
            Kind = kind != DoorKind.Unknown ? kind : InferDoorKind(door);
            bool open = door.tahAberta;
            LastOpen = open;
            Leaf1.Pos = Leaf1.Target = open ? 1f : 0f;
            Leaf2.Pos = Leaf2.Target = open ? 1f : 0f;
            Rate1 = FallbackRate(door.tempoAberturaF1);
            Rate2 = FallbackRate(door.tempoAberturaF2);
            int id = (int)door.tipoPorta;
            IsRightSide = id < 6;
            Seed = (id + 1) * 0.37f;
            DoorLocalZ = ComputeDoorLocalZ(door);
            CaptureClosedPoseIfClosed();
        }

        static DoorKind InferDoorKind(MEPCadaPortaBus door)
        {
            try
            {
                return door.tipoAnim == MEPCadaPortaBus.tipoAnimacaoPorta.pivot90graus
                    ? DoorKind.Pivot
                    : DoorKind.Train;
            }
            catch
            {
                return DoorKind.Unknown;
            }
        }

        static float ComputeDoorLocalZ(MEPCadaPortaBus door)
        {
            try
            {
                var raiz = Veiculo.Raiz;
                var f1 = FirstValid(door.objPortaFolha1) ?? FirstValid(door.objPortaFolha2) ?? door.transform;
                if (raiz != null && !raiz.WasCollected && f1 != null && !f1.WasCollected)
                    return raiz.InverseTransformPoint(f1.position).z;
            }
            catch { }
            return 0f;
        }

        void RefreshLeafCaches()
        {
            Leaves1 = CacheLeaves(Door.objPortaFolha1);
            Leaves2 = CacheLeaves(Door.objPortaFolha2);
        }

        static Transform[]? CacheLeaves(Il2CppReferenceArray<Transform>? arr)
        {
            if (arr == null || arr.Length == 0) return null;
            var res = new Transform[arr.Length];
            for (int i = 0; i < arr.Length; i++) res[i] = arr[i];
            return res;
        }

        void UpdateHingeAxes()
        {
            if (HasOpen1) HingeAxis1 = ComputeHingeAxis(ClosedRot1, OpenRot1, HingeAxis1);
            if (HasOpen2) HingeAxis2 = ComputeHingeAxis(ClosedRot2, OpenRot2, HingeAxis2);
        }

        static Vector3 ComputeHingeAxis(Quaternion closedRot, Quaternion openRot, Vector3 fallback)
        {
            Quaternion delta = Quaternion.Inverse(closedRot) * openRot;
            delta.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) { angle = 360f - angle; axis = -axis; }
            if (angle > 1f && axis.sqrMagnitude > 0.5f) return axis.normalized;
            return fallback;
        }

        void CaptureClosedPoseIfClosed()
        {
            RefreshLeafCaches();
            var f1 = FirstValid(Leaves1);
            var f2 = FirstValid(Leaves2);

            UpAxis1 = ComputeLocalUpAxis(f1);
            UpAxis2 = ComputeLocalUpAxis(f2);
            HingeAxis1 = ComputeLeafLocalUpAxis(f1);
            HingeAxis2 = ComputeLeafLocalUpAxis(f2);
            PivotBasePos1 = CapturePositions(Leaves1);
            PivotBasePos2 = CapturePositions(Leaves2);

            Quaternion defRot = Quaternion.Euler(Door.rotacaoXpadrao, Door.rotacaoYpadrao, Door.rotacaoZpadrao);
            if (!Door.tahAberta)
            {
                ClosedRot1 = f1 != null ? f1.localRotation : defRot;
                ClosedRot2 = f2 != null ? f2.localRotation : defRot;
                ClosedPos1 = f1 != null ? f1.localPosition : Vector3.zero;
                ClosedPos2 = f2 != null ? f2.localPosition : Vector3.zero;
                HasClosedPose = true;

                // Pré-calcula pose aberta a partir de grausGirarFolha1/2 (anim_rotate_1/2 do script do mod)
                if (f1 != null && Mathf.Abs(Door.grausGirarFolha1) > 0.5f)
                {
                    OpenRot1 = ClosedRot1 * Quaternion.Euler(0f, Door.grausGirarFolha1, 0f);
                    HasOpen1 = true;
                }
                if (f2 != null && Mathf.Abs(Door.grausGirarFolha2) > 0.5f)
                {
                    OpenRot2 = ClosedRot2 * Quaternion.Euler(0f, Door.grausGirarFolha2, 0f);
                    HasOpen2 = true;
                }
                UpdateHingeAxes();
            }
            else
            {
                ClosedRot1 = defRot;
                ClosedRot2 = defRot;
                // Para porta deslizante (Train) spawnada aberta, não chuta (0,0,0) como pose fechada!
                HasClosedPose = Kind == DoorKind.Pivot;

                if (f1 != null) { OpenRot1 = f1.localRotation; OpenPos1 = f1.localPosition; HasOpen1 = true; }
                if (f2 != null) { OpenRot2 = f2.localRotation; OpenPos2 = f2.localPosition; HasOpen2 = true; }
                UpdateHingeAxes();
            }
        }

        public void OnGameAnimationPrefix(DoorKind kind)
        {
            if (Kind == DoorKind.Unknown) Kind = kind;
            if (Leaves1 == null && Leaves2 == null) RefreshLeafCaches();

            if (!MeasuredRate1 || !MeasuredRate2)
            {
                var f1 = FirstValid(Leaves1);
                var f2 = FirstValid(Leaves2);
                if (f1 != null) { PreRot1 = f1.localRotation; PrePos1 = f1.localPosition; }
                if (f2 != null) { PreRot2 = f2.localRotation; PrePos2 = f2.localPosition; }
                Measuring = true;
            }
            else
            {
                Measuring = false;
            }
        }

        public void OnGameAnimationPostfix(DoorKind kind, bool strongStyle, float leaf1Mult, float leaf2Mult)
        {
            if (Kind == DoorKind.Unknown) Kind = kind;
            if (Leaves1 == null && Leaves2 == null) RefreshLeafCaches();

            bool wantOpen = Door.tahAberta;

            if (Kind == DoorKind.Pivot)
            {
                if (wantOpen)
                {
                    var t1 = Door.targetRotF1;
                    if (Quaternion.Angle(ClosedRot1, t1) > 1f)
                    {
                        OpenRot1 = t1;
                        HasOpen1 = true;
                    }
                    var t2 = Door.targetRotF2;
                    if (Quaternion.Angle(ClosedRot2, t2) > 1f)
                    {
                        OpenRot2 = t2;
                        HasOpen2 = true;
                    }
                    UpdateHingeAxes();
                }
            }
            else if (Kind == DoorKind.Train)
            {
                if (!HasClosedPose && !wantOpen)
                {
                    var f1 = FirstValid(Leaves1);
                    var f2 = FirstValid(Leaves2);
                    if (f1 != null) ClosedPos1 = f1.localPosition;
                    if (f2 != null) ClosedPos2 = f2.localPosition;
                    HasClosedPose = true;
                }
                if (HasClosedPose)
                {
                    var o1 = Door.localPosPortaTremX1Aberta;
                    if ((o1 - ClosedPos1).sqrMagnitude > 0.0001f)
                    {
                        OpenPos1 = o1;
                        HasOpen1 = true;
                    }
                    var o2 = Door.localPosPortaTremX2Aberta;
                    if ((o2 - ClosedPos2).sqrMagnitude > 0.0001f)
                    {
                        OpenPos2 = o2;
                        HasOpen2 = true;
                    }
                }
            }

            if (Measuring && (HasOpen1 || HasOpen2))
            {
                Measuring = false;
                MeasureModLeafRates(Time.deltaTime);
            }

            SyncTarget(wantOpen);

            if (ReadyToAnimate)
            {
                StepOnceThisFrame(Time.deltaTime, strongStyle, leaf1Mult, leaf2Mult);
                ApplyTransforms(_active?._vibration);
            }
        }

        void MeasureModLeafRates(float dt)
        {
            if (dt <= 0.0005f) return;

            var f1 = FirstValid(Leaves1);
            var f2 = FirstValid(Leaves2);

            UpAxis1 = ComputeLocalUpAxis(f1);
            UpAxis2 = ComputeLocalUpAxis(f2);
            // NOTA: NÃO sobrescrever PivotBasePos1/2 aqui (já foram capturados limpos no spawn antes de qualquer chacoalho!)

            if (Kind == DoorKind.Pivot)
            {
                if (!MeasuredRate1 && HasOpen1 && f1 != null)
                {
                    float total = Quaternion.Angle(ClosedRot1, OpenRot1);
                    float step = Quaternion.Angle(PreRot1, f1.localRotation);
                    if (total > 1f && step > 0.01f)
                    {
                        Rate1 = Mathf.Clamp((step / total) / dt, 0.35f, 3.0f);
                        MeasuredRate1 = true;
                    }
                }
                if (!MeasuredRate2 && HasOpen2 && f2 != null)
                {
                    float total = Quaternion.Angle(ClosedRot2, OpenRot2);
                    float step = Quaternion.Angle(PreRot2, f2.localRotation);
                    if (total > 1f && step > 0.01f)
                    {
                        Rate2 = Mathf.Clamp((step / total) / dt, 0.35f, 3.0f);
                        MeasuredRate2 = true;
                    }
                }
            }
            else if (Kind == DoorKind.Train)
            {
                if (!MeasuredRate1 && HasOpen1 && f1 != null)
                {
                    float total = Vector3.Distance(ClosedPos1, OpenPos1);
                    float step = Vector3.Distance(PrePos1, f1.localPosition);
                    if (total > 0.01f && step > 0.0001f)
                    {
                        Rate1 = Mathf.Clamp((step / total) / dt, 0.35f, 3.0f);
                        MeasuredRate1 = true;
                    }
                }
                if (!MeasuredRate2 && HasOpen2 && f2 != null)
                {
                    float total = Vector3.Distance(ClosedPos2, OpenPos2);
                    float step = Vector3.Distance(PrePos2, f2.localPosition);
                    if (total > 0.01f && step > 0.0001f)
                    {
                        Rate2 = Mathf.Clamp((step / total) / dt, 0.35f, 3.0f);
                        MeasuredRate2 = true;
                    }
                }
            }
        }

        public void SyncTarget(bool wantOpen)
        {
            if (wantOpen == LastOpen) return;

            LastOpen = wantOpen;
            float target = wantOpen ? 1f : 0f;

            // Ambas as folhas iniciam imediatamente, sem esperar a outra completar o curso.
            Leaf1.Target = target;
            Leaf1.Settled = false;

            Leaf2.Target = target;
            Leaf2.Settled = false;
        }

        public bool ReadyToAnimate => Kind != DoorKind.Unknown && HasClosedPose && (HasOpen1 || HasOpen2);

        bool IsPhysicallyAtClosedPose()
        {
            var f1 = FirstValid(Leaves1);
            var f2 = FirstValid(Leaves2);
            if (Kind == DoorKind.Pivot)
            {
                if (f1 != null && Quaternion.Angle(f1.localRotation, ClosedRot1) > 3.2f) return false;
                if (f2 != null && Quaternion.Angle(f2.localRotation, ClosedRot2) > 3.2f) return false;
                return true;
            }
            if (Kind == DoorKind.Train)
            {
                if (f1 != null && (f1.localPosition - ClosedPos1).sqrMagnitude > 0.0009f) return false;
                if (f2 != null && (f2.localPosition - ClosedPos2).sqrMagnitude > 0.0009f) return false;
                return true;
            }
            return false;
        }

        public void ClearRattleIfNeeded()
        {
            if (!RattleApplied) return;
            ApplyClosedRattleOnly(null);
        }

        public void TickFromUpdate(float dt, bool strongStyle, float leaf1Mult, float leaf2Mult, bool animateDoors, ChassisVibration? vibration)
        {
            bool rattleOn = vibration != null && vibration.HasActiveDoorRattle;

            if (animateDoors)
            {
                SyncTarget(Door.tahAberta);
                if (!ReadyToAnimate)
                {
                    if (HasClosedPose && Kind != DoorKind.Unknown && !Door.tahAberta && IsPhysicallyAtClosedPose() && (rattleOn || RattleApplied))
                        ApplyClosedRattleOnly(rattleOn ? vibration : null);
                    else if (RattleApplied)
                        ClearRattleIfNeeded();
                    return;
                }

                bool moving = !Leaf1.Settled || !Leaf2.Settled;
                if (moving)
                {
                    StepOnceThisFrame(dt, strongStyle, leaf1Mult, leaf2Mult);
                    ApplyTransforms(rattleOn ? vibration : null);
                }
                else if (rattleOn || RattleApplied)
                {
                    ApplyTransforms(rattleOn ? vibration : null);
                }
            }
            else if (HasClosedPose && Kind != DoorKind.Unknown && !Door.tahAberta)
            {
                // Só aplica chacoalho quando a porta REALMENTE terminou de fechar (nunca teleporta enquanto está fechando!)
                if (IsPhysicallyAtClosedPose())
                {
                    if (rattleOn || RattleApplied) ApplyClosedRattleOnly(rattleOn ? vibration : null);
                }
                else if (RattleApplied)
                {
                    RattleApplied = false;
                }
            }
            else if (RattleApplied)
            {
                RattleApplied = false;
            }
        }

        static Vector3[]? CapturePositions(Transform[]? arr)
        {
            if (arr == null || arr.Length == 0) return null;
            var res = new Vector3[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                var tf = arr[i];
                res[i] = tf != null && !tf.WasCollected ? tf.localPosition : Vector3.zero;
            }
            return res;
        }

        static void ApplyPivotVertOffset(Transform[]? arr, Vector3[]? basePositions, Vector3 offset)
        {
            if (arr == null || basePositions == null) return;
            int n = Mathf.Min(arr.Length, basePositions.Length);
            for (int i = 0; i < n; i++)
            {
                var tf = arr[i];
                if (tf != null && !tf.WasCollected) tf.localPosition = basePositions[i] + offset;
            }
        }

        static Vector3 ComputeLocalUpAxis(Transform? leaf)
        {
            try
            {
                var raiz = Veiculo.Raiz;
                if (raiz != null && !raiz.WasCollected && leaf != null && !leaf.WasCollected && leaf.parent != null && !leaf.parent.WasCollected)
                    return leaf.parent.InverseTransformDirection(raiz.up);
            }
            catch { }
            return Vector3.up;
        }

        static Vector3 ComputeLeafLocalUpAxis(Transform? leaf)
        {
            try
            {
                var raiz = Veiculo.Raiz;
                if (raiz != null && !raiz.WasCollected && leaf != null && !leaf.WasCollected)
                    return leaf.InverseTransformDirection(raiz.up).normalized;
            }
            catch { }
            return Vector3.up;
        }

        void ApplyClosedRattleOnly(ChassisVibration? vibration)
        {
            if (vibration == null)
            {
                if (Kind == DoorKind.Pivot)
                {
                    ApplyRot(Leaves1, ClosedRot1);
                    ApplyRot(Leaves2, ClosedRot2);
                    ApplyPivotVertOffset(Leaves1, PivotBasePos1, Vector3.zero);
                    ApplyPivotVertOffset(Leaves2, PivotBasePos2, Vector3.zero);
                }
                else if (Kind == DoorKind.Train)
                {
                    ApplyPos(Leaves1, ClosedPos1);
                    ApplyPos(Leaves2, ClosedPos2);
                }
                RattleApplied = false;
                return;
            }

            vibration.GetDoorRattle(DoorLocalZ, IsRightSide, false, Seed, out float h1, out Vector3 p1, out float v1);
            vibration.GetDoorRattle(DoorLocalZ, IsRightSide, false, Seed + 0.53f, out float h2, out Vector3 p2, out float v2);
            if (Kind == DoorKind.Pivot)
            {
                // Somente no eixo real da dobradiça (HingeAxis) + folga vertical sutil (<= 3.6mm) no próprio pino!
                float s1 = Mathf.Abs(Door.grausGirarFolha1) > 0.5f ? Mathf.Sign(Door.grausGirarFolha1) : 1f;
                float s2 = Mathf.Abs(Door.grausGirarFolha2) > 0.5f ? Mathf.Sign(Door.grausGirarFolha2) : -s1;
                ApplyRot(Leaves1, ClosedRot1 * Quaternion.AngleAxis(h1 * s1, HingeAxis1));
                ApplyRot(Leaves2, ClosedRot2 * Quaternion.AngleAxis(h2 * s2, HingeAxis2));
                ApplyPivotVertOffset(Leaves1, PivotBasePos1, UpAxis1 * v1);
                ApplyPivotVertOffset(Leaves2, PivotBasePos2, UpAxis2 * v2);
            }
            else if (Kind == DoorKind.Train)
            {
                ApplyPos(Leaves1, ClosedPos1 + p1);
                ApplyPos(Leaves2, ClosedPos2 + p2);
            }
            RattleApplied = true;
        }

        void StepOnceThisFrame(float dt, bool strongStyle, float leaf1Mult, float leaf2Mult)
        {
            int frame = Time.frameCount;
            if (LastStepFrame == frame || dt <= 0f) return;
            LastStepFrame = frame;

            if (HasOpen1) StepLeaf(Leaf1, dt, Mathf.Clamp(Rate1 * leaf1Mult, 0.2f, 4.5f), strongStyle);
            if (HasOpen2) StepLeaf(Leaf2, dt, Mathf.Clamp(Rate2 * leaf2Mult, 0.2f, 4.5f), strongStyle);
        }

        static float FallbackRate(float tempoMod)
        {
            if (tempoMod <= 0.05f || float.IsNaN(tempoMod)) return 1.0f;
            return Mathf.Clamp(tempoMod, 0.35f, 3.0f);
        }

        static void StepLeaf(LeafMotion leaf, float dt, float baseRate, bool strongStyle)
        {
            if (leaf.Settled) return;

            bool opening = leaf.Target > 0.5f;

            // Parâmetros em frequência natural (omega) e razão de amortecimento (zeta) escalados pela taxa do mod:
            // - Suave: amortecimento crítico (zeta >= 1.04) -> aceleração com inércia e parada macia sem quique.
            // - Forte: subamortecido (zeta ~0.52) -> pressão pneumática mais forte, batida e quique no batente.
            float omega, zeta, maxSpeed, openStop, closeStop, openBounce, closeBounce;
            if (strongStyle)
            {
                omega = (opening ? 5.6f : 6.2f) * baseRate;
                zeta = opening ? 0.52f : 0.62f;
                maxSpeed = (opening ? 2.15f : 2.35f) * baseRate;
                openStop = 1.025f;
                closeStop = -0.010f;
                openBounce = 0.42f;
                closeBounce = 0.28f;
            }
            else
            {
                omega = (opening ? 4.2f : 4.6f) * baseRate;
                zeta = opening ? 1.04f : 1.08f;
                maxSpeed = (opening ? 1.45f : 1.55f) * baseRate;
                openStop = 1.0f;
                closeStop = 0.0f;
                openBounce = 0.0f;
                closeBounce = 0.0f;
            }

            float stiffness = omega * omega;
            float damping = 2f * zeta * omega;

            int steps = Mathf.Clamp(Mathf.CeilToInt(dt / 0.01f), 1, 6);
            float h = dt / steps;

            for (int i = 0; i < steps; i++)
            {
                float err = leaf.Target - leaf.Pos;
                float accel = err * stiffness - leaf.Vel * damping;
                leaf.Vel = Mathf.Clamp(leaf.Vel + accel * h, -maxSpeed, maxSpeed);
                leaf.Pos += leaf.Vel * h;

                if (leaf.Pos < closeStop)
                {
                    leaf.Pos = closeStop;
                    if (leaf.Vel < 0f) leaf.Vel = -leaf.Vel * closeBounce;
                }
                else if (leaf.Pos > openStop)
                {
                    leaf.Pos = openStop;
                    if (leaf.Vel > 0f) leaf.Vel = -leaf.Vel * openBounce;
                }
            }

            if (Mathf.Abs(leaf.Target - leaf.Pos) < 0.001f && Mathf.Abs(leaf.Vel) < 0.004f)
            {
                leaf.Pos = leaf.Target;
                leaf.Vel = 0f;
                leaf.Settled = true;
            }
        }

        void ApplyTransforms(ChassisVibration? vibration)
        {
            bool rattleOn = vibration != null && vibration.HasActiveDoorRattle;
            if (Kind == DoorKind.Pivot)
            {
                float s1 = Mathf.Abs(Door.grausGirarFolha1) > 0.5f ? Mathf.Sign(Door.grausGirarFolha1) : 1f;
                float s2 = Mathf.Abs(Door.grausGirarFolha2) > 0.5f ? Mathf.Sign(Door.grausGirarFolha2) : -s1;
                if (HasOpen1)
                {
                    Quaternion r1 = Quaternion.SlerpUnclamped(ClosedRot1, OpenRot1, Leaf1.Pos);
                    float v1 = 0f;
                    if (rattleOn)
                    {
                        vibration!.GetDoorRattle(DoorLocalZ, IsRightSide, Leaf1.Pos > 0.25f, Seed, out float h1, out _, out v1);
                        r1 = r1 * Quaternion.AngleAxis(h1 * s1, HingeAxis1);
                    }
                    ApplyRot(Leaves1, r1);
                    if (rattleOn || RattleApplied) ApplyPivotVertOffset(Leaves1, PivotBasePos1, UpAxis1 * v1);
                }
                if (HasOpen2)
                {
                    Quaternion r2 = Quaternion.SlerpUnclamped(ClosedRot2, OpenRot2, Leaf2.Pos);
                    float v2 = 0f;
                    if (rattleOn)
                    {
                        vibration!.GetDoorRattle(DoorLocalZ, IsRightSide, Leaf2.Pos > 0.25f, Seed + 0.53f, out float h2, out _, out v2);
                        r2 = r2 * Quaternion.AngleAxis(h2 * s2, HingeAxis2);
                    }
                    ApplyRot(Leaves2, r2);
                    if (rattleOn || RattleApplied) ApplyPivotVertOffset(Leaves2, PivotBasePos2, UpAxis2 * v2);
                }
            }
            else if (Kind == DoorKind.Train)
            {
                if (HasOpen1)
                {
                    Vector3 p1 = Vector3.LerpUnclamped(ClosedPos1, OpenPos1, Leaf1.Pos);
                    if (rattleOn)
                    {
                        vibration!.GetDoorRattle(DoorLocalZ, IsRightSide, Leaf1.Pos > 0.25f, Seed, out _, out Vector3 off1, out _);
                        p1 += off1;
                    }
                    ApplyPos(Leaves1, p1);
                }
                if (HasOpen2)
                {
                    Vector3 p2 = Vector3.LerpUnclamped(ClosedPos2, OpenPos2, Leaf2.Pos);
                    if (rattleOn)
                    {
                        vibration!.GetDoorRattle(DoorLocalZ, IsRightSide, Leaf2.Pos > 0.25f, Seed + 0.53f, out _, out Vector3 off2, out _);
                        p2 += off2;
                    }
                    ApplyPos(Leaves2, p2);
                }
            }
            RattleApplied = rattleOn;
        }

        static Transform? FirstValid(Il2CppReferenceArray<Transform>? arr)
        {
            if (arr == null) return null;
            for (int i = 0; i < arr.Length; i++)
            {
                var tf = arr[i];
                if (tf != null && !tf.WasCollected) return tf;
            }
            return null;
        }

        static Transform? FirstValid(Transform[]? arr)
        {
            if (arr == null) return null;
            for (int i = 0; i < arr.Length; i++)
            {
                var tf = arr[i];
                if (tf != null && !tf.WasCollected) return tf;
            }
            return null;
        }

        static void ApplyRot(Transform[]? arr, Quaternion rot)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                var tf = arr[i];
                if (tf != null && !tf.WasCollected) tf.localRotation = rot;
            }
        }

        static void ApplyPos(Transform[]? arr, Vector3 pos)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                var tf = arr[i];
                if (tf != null && !tf.WasCollected) tf.localPosition = pos;
            }
        }
    }

    internal SmoothDoors(string modName, MelonLogger.Instance log)
    {
        _log = log;
        _active = this;
        var cat = MelonPreferences.CreateCategory(modName, BetterAnimationsMod.CategoryDisplayName);
        _enabled = cat.CreateEntry("PortasComPeso", true, "Portas com peso e amortecimento pneumático",
            "Substitui o movimento linear das portas por aceleração com inércia e desaceleração pneumática.");
        _style = cat.CreateEntry("EstiloPorta", EstiloPorta.Suave, "Estilo da porta",
            "Suave: desaceleração macia sem batida. Forte: pressão maior com batida e quique no batente.");
        _leaf1Speed = cat.CreateEntry("VelocidadePortaFolha1", 1.0f, "Velocidade da folha 1",
            "Multiplicador de velocidade da primeira folha da porta (0.3 a 2.5, padrão 1.0).");
        _leaf2Speed = cat.CreateEntry("VelocidadePortaFolha2", 1.0f, "Velocidade da folha 2",
            "Multiplicador de velocidade da segunda folha da porta (0.3 a 2.5, padrão 1.0).");
    }

    bool IsStrongStyle => _style.Value == EstiloPorta.Forte;

    internal void ToggleStyle()
    {
        _style.Value = _style.Value == EstiloPorta.Forte ? EstiloPorta.Suave : EstiloPorta.Forte;
        BetterAnimationsMod.RequestPrefsSave();
        _log.Msg($"[BetterAnimations] estilo da porta alterado para: {_style.Value}");
    }

    internal void OnVehicleChanged()
    {
        _doors.Clear();
        _scannedGen = -1;
    }

    void ScanVehicleDoorsIfNeeded()
    {
        if (!Veiculo.Existe || Veiculo.Geracao == _scannedGen) return;
        var raiz = Veiculo.Raiz;
        if (raiz == null || raiz.WasCollected) return;

        var todas = raiz.GetComponentsInChildren<MEPCadaPortaBus>(true);
        if (todas == null || todas.Length == 0) return;

        _scannedGen = Veiculo.Geracao;
        int added = 0;
        for (int i = 0; i < todas.Length; i++)
        {
            var d = todas[i];
            if (d == null || d.WasCollected) continue;
            if (!_doors.ContainsKey(d.Pointer))
            {
                _doors[d.Pointer] = new DoorState(d, DoorKind.Unknown);
                added++;
            }
        }

        if (added > 0)
            _log.Msg($"[BetterAnimations] {added} porta(s) pneumática(s) preparada(s) (estilo={_style.Value})");
    }

    internal void Tick()
    {
        if (Sdk.ModoSeguro)
        {
            if (_doors.Count > 0)
            {
                foreach (var kv in _doors)
                    if (kv.Value.Door != null && !kv.Value.Door.WasCollected) kv.Value.ClearRattleIfNeeded();
            }
            return;
        }
        bool animateDoors = _enabled.Value;
        bool needRattle = _vibration != null && _vibration.HasActiveDoorRattle;
        if (!animateDoors && !needRattle && _doors.Count == 0) return;

        ScanVehicleDoorsIfNeeded();
        if (_doors.Count == 0) return;

        float dt = Time.deltaTime;
        bool strong = IsStrongStyle;
        float s1 = Leaf1Speed;
        float s2 = Leaf2Speed;
        _staleKeys.Clear();

        foreach (var kv in _doors)
        {
            var ds = kv.Value;
            if (ds.Door == null || ds.Door.WasCollected)
            {
                _staleKeys.Add(kv.Key);
                continue;
            }
            ds.TickFromUpdate(dt, strong, s1, s2, animateDoors, _vibration);
        }

        for (int i = 0; i < _staleKeys.Count; i++)
            _doors.Remove(_staleKeys[i]);
    }

    static bool IsPlayerVehicleDoor(MEPCadaPortaBus door)
    {
        var raiz = Veiculo.Raiz;
        if (raiz == null || raiz.WasCollected || door.transform == null || door.transform.WasCollected) return false;
        return door.transform.IsChildOf(raiz);
    }

    void OnPrefix(MEPCadaPortaBus door, DoorKind kind)
    {
        if (Sdk.ModoSeguro || !_enabled.Value || door == null || door.WasCollected || !IsPlayerVehicleDoor(door)) return;

        if (!_doors.TryGetValue(door.Pointer, out var ds))
        {
            ds = new DoorState(door, kind);
            _doors[door.Pointer] = ds;
        }

        ds.OnGameAnimationPrefix(kind);
    }

    void OnPostfix(MEPCadaPortaBus door, DoorKind kind)
    {
        if (Sdk.ModoSeguro || !_enabled.Value || door == null || door.WasCollected || !IsPlayerVehicleDoor(door)) return;

        if (!_doors.TryGetValue(door.Pointer, out var ds))
        {
            ds = new DoorState(door, kind);
            _doors[door.Pointer] = ds;
        }

        ds.OnGameAnimationPostfix(kind, IsStrongStyle, Leaf1Speed, Leaf2Speed);
    }

    [HarmonyPatch(typeof(MEPCadaPortaBus), nameof(MEPCadaPortaBus.FazAnimacaoPivo90))]
    static class PatchPivo90
    {
        static void Prefix(MEPCadaPortaBus __instance) => _active?.OnPrefix(__instance, DoorKind.Pivot);
        static void Postfix(MEPCadaPortaBus __instance) => _active?.OnPostfix(__instance, DoorKind.Pivot);
    }

    [HarmonyPatch(typeof(MEPCadaPortaBus), nameof(MEPCadaPortaBus.FazAnimacaoTrem))]
    static class PatchTrem
    {
        static void Prefix(MEPCadaPortaBus __instance) => _active?.OnPrefix(__instance, DoorKind.Train);
        static void Postfix(MEPCadaPortaBus __instance) => _active?.OnPostfix(__instance, DoorKind.Train);
    }
}
