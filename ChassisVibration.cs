using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppMep;
using Il2CppVehiclePhysics;
using MelonLoader;
using PBSLoaderCommonUtils;
using PBSLoaderCommonUtils.Veiculos;
using UnityEngine;

namespace BetterAnimations;

public enum EstadoConservacao
{
    Novo,
    Seminovo,
    Usado,
    Desgastado,
    Sucata
}

/// <summary>
/// Simula vibração mecânica rígida e realista, esforço de curvas, torção estrutural contida e estados de conservação
/// usando a telemetria real da suspensão de cada roda (VPP em FixedUpdate) + aceleração/curvas do chassi + RPM diesel.
///
/// Princípios anti-gelatina (peças sólidas de verdade):
/// - Nenhuma câmera é alterada.
/// - Volante: Harmony Prefix restaura pose limpa antes de MEPControlesBus.Update; eixo real de giro é detectado
///   pelo alinhamento da coluna e confirmado pelo delta real (ToAngleAxis) -> nunca vira pra baixo nem trava!
/// - Bancos e catraca: rampa ESTRITAMENTE LINEAR acima dos pés (matematicamente igual a rotação rígida na base
///   fixa no chão -> encosto/pedestal permanece 100% reto, zero efeito gelatina!).
/// - Balaústres: tubos de aço rígidos, deslocamento sutil (<= 2.2 mm), ancorados no chão/teto/paredes/juntas.
/// - Retrovisores externos + braços: alavanca LINEAR rígida (base 100% sólida na carroceria, ponta + vidro tremem juntos).
/// - Espelho do meio/interno: só move se a moldura/haste acompanhar junto na mesma peça/caixa (nunca sai da moldura!).
/// - Parachoques + ponteiras + placas + faixas refletivas: face inferior rígida (placa/faixas/logos colados no parachoque!).
/// - Para-sol: vibração rígida no eixo superior (tanto animado em SmoothPanelControls quanto base fixa).
/// </summary>
internal sealed class ChassisVibration
{
    static ChassisVibration? _active;

    const float ScanDelaySeconds = 1.2f;
    const int MaxRigidParts = 140;
    const int MaxDeformMeshes = 112;
    const int MaxTotalDeformVerts = 190000;

    readonly MelonLogger.Instance _log;
    readonly MelonPreferences_Entry<bool> _enabled;
    readonly MelonPreferences_Entry<float> _wear;
    readonly MelonPreferences_Entry<float> _intensity;
    readonly MelonPreferences_Entry<bool> _steeringEnabled;
    readonly MelonPreferences_Entry<bool> _steeringPlayEnabled;
    readonly MelonPreferences_Entry<bool> _interiorEnabled;
    readonly MelonPreferences_Entry<bool> _bodyFlexEnabled;
    readonly MelonPreferences_Entry<bool> _bumpersEnabled;

    internal bool Enabled
    {
        get => _enabled.Value;
        set
        {
            if (_enabled.Value == value) return;
            _enabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value) RestoreAllParts(destroyDeforms: false);
        }
    }

    internal float Wear
    {
        get => Mathf.Clamp01(_wear.Value);
        set
        {
            float c = Mathf.Clamp01(value);
            if (Mathf.Abs(_wear.Value - c) < 0.001f) return;
            _wear.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    internal float Intensity
    {
        get => Mathf.Clamp(_intensity.Value, 0.2f, 2.0f);
        set
        {
            float c = Mathf.Clamp(value, 0.2f, 2.0f);
            if (Mathf.Abs(_intensity.Value - c) < 0.001f) return;
            _intensity.Value = c;
            BetterAnimationsMod.RequestPrefsSave();
        }
    }

    internal bool SteeringEnabled
    {
        get => _steeringEnabled.Value;
        set
        {
            if (_steeringEnabled.Value == value) return;
            _steeringEnabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value)
            {
                RestoreSteeringWheel();
                RestoreRigidCategory(PartCategory.SteeringColumn);
            }
        }
    }

    internal bool SteeringPlayEnabled
    {
        get => _steeringPlayEnabled.Value;
        set
        {
            if (_steeringPlayEnabled.Value == value) return;
            _steeringPlayEnabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value) _hasEngagedSteer = false;
        }
    }

    /// <summary>Folga total atual na caixa de direção em graus no volante (0° no Novo até ~90° em falso no modo Sucata).</summary>
    internal float CurrentSteeringPlayDegrees
    {
        get
        {
            if (!_enabled.Value || !_steeringPlayEnabled.Value) return 0f;
            float t = Mathf.Clamp01((Wear - 0.06f) / 0.94f);
            return 90f * t * t;
        }
    }

    internal bool InteriorEnabled
    {
        get => _interiorEnabled.Value;
        set
        {
            if (_interiorEnabled.Value == value) return;
            _interiorEnabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value)
            {
                RestoreRigidCategory(PartCategory.EngineCover);
                RestoreRigidCategory(PartCategory.Dashboard);
                RestoreRigidCategory(PartCategory.InternalMirror);
                RestoreRigidCategory(PartCategory.SunVisor);
                RestoreRigidCategory(PartCategory.SeatRigid);
                RestoreRigidCategory(PartCategory.TurnstileButterfly);
                RestoreDeformCategory(DeformKind.Seat);
                RestoreDeformCategory(DeformKind.EngineHood);
                RestoreDeformCategory(DeformKind.ExternalMirror);
                RestoreMergedTurnstiles();
            }
        }
    }

    internal bool BodyFlexEnabled
    {
        get => _bodyFlexEnabled.Value;
        set
        {
            if (_bodyFlexEnabled.Value == value) return;
            _bodyFlexEnabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value)
            {
                RestoreDeformCategory(DeformKind.Handrail);
                RestoreDeformCategory(DeformKind.Floor);
                RestoreRigidCategory(PartCategory.InteriorTrim);
            }
        }
    }

    internal bool BumpersEnabled
    {
        get => _bumpersEnabled.Value;
        set
        {
            if (_bumpersEnabled.Value == value) return;
            _bumpersEnabled.Value = value;
            BetterAnimationsMod.RequestPrefsSave();
            if (!value)
            {
                RestoreRigidCategory(PartCategory.Bumper);
                RestoreDeformCategory(DeformKind.BumperZone);
            }
        }
    }

    internal EstadoConservacao CurrentPreset
    {
        get
        {
            float w = Wear;
            if (w < 0.18f) return EstadoConservacao.Novo;
            if (w < 0.40f) return EstadoConservacao.Seminovo;
            if (w < 0.65f) return EstadoConservacao.Usado;
            if (w < 0.89f) return EstadoConservacao.Desgastado;
            return EstadoConservacao.Sucata;
        }
    }

    internal void ApplyPreset(EstadoConservacao preset)
    {
        Wear = preset switch
        {
            EstadoConservacao.Novo => 0.08f,
            EstadoConservacao.Seminovo => 0.28f,
            EstadoConservacao.Usado => 0.52f,
            EstadoConservacao.Desgastado => 0.78f,
            EstadoConservacao.Sucata => 1.00f,
            _ => 0.52f
        };
    }

    internal static string DescribePreset(EstadoConservacao preset) => preset switch
    {
        EstadoConservacao.Novo => "Novo: tudo firme; só sente impactos fortes de buraco/lombada/curva e leve vibração do motor.",
        EstadoConservacao.Seminovo => "Seminovo: conjunto justo; volante acompanha o piso e leve tremor em marcha lenta.",
        EstadoConservacao.Usado => "Usado: coxins cansando; bancos, catraca, retrovisores, para-sol, ferros e portas reagem a pisos e curvas.",
        EstadoConservacao.Desgastado => "Desgastado: folga na direção e coluna, lenta vibrante, portas batendo e carroceria trabalhando.",
        EstadoConservacao.Sucata => "Sucata: ônibus surrado — tudo solto, volante/coluna/retrovisores chacoalhando e parachoques frouxos!",
        _ => ""
    };

    // -------------------- Estado do veículo atual --------------------
    MEPControlesBus? _bus;
    Rigidbody? _mainRb;
    int _scannedGen = -1;
    float _vehicleSeenAt = -1f;
    bool _scannedOnce;
    bool _rescanTried;
    Bounds _busBounds;

    // Volante (restaurado ANTES de MEPControlesBus.Update via Harmony Prefix + eixo real medido!)
    Transform? _wheelTf;
    Vector3 _wheelSpinAxis = Vector3.forward;
    bool _wheelSpinAxisVerified;
    Quaternion _prevCleanWheelRot = Quaternion.identity;
    bool _hasPrevCleanWheelRot;
    Vector3 _columnBaseBus;
    Vector3 _wheelArmFromColBaseBus;
    Quaternion _lastColRotBus = Quaternion.identity;
    Quaternion _cleanWheelRot = Quaternion.identity;
    Vector3 _cleanWheelPos = Vector3.zero;
    bool _wheelModifiedThisFrame;

    // Folga real da caixa de direção (histerese mecânica sem-fim/setor: roda não mexe dentro da folga!)
    float _engagedSteer;
    bool _hasEngagedSteer;
    float _cachedWheelHalfLockDeg = 540f;
    float _lastFixedFrontDeltaForPlay;
    float _lastPlayFixedTime = -1f;

    // Rodas VPP rastreadas (50 Hz em FixedUpdate)
    readonly List<TrackedWheel> _wheels = new();

    sealed class TrackedWheel
    {
        public readonly VehicleBase.WheelState State;
        public readonly bool IsFront;
        public readonly bool IsLeft;
        public float PrevDepth;
        public float SmoothDepth;
        public float SmoothDownforce;
        public bool Initialized;

        public TrackedWheel(VehicleBase.WheelState state, bool isFront, bool isLeft)
        {
            State = state;
            IsFront = isFront;
            IsLeft = isLeft;
        }
    }

    // Buffers preenchidos em OnFixedUpdate (50 Hz)
    float _fixedFrontDelta;
    float _fixedFrontBump;
    float _fixedRearBump;
    float _fixedDiagTwist;
    float _fixedDiagTwistVel;
    float _fixedLongG;
    float _fixedLatG;
    float _fixedRoadShock;
    bool _fixedAnyGrounded;
    int _fixedSamples;

    Vector3 _prevFixedVel;
    Vector3 _prevFixedAngVel;
    bool _hasPrevFixedRb;
    float _prevFixedTwist;
    bool _hasPrevFixedTwist;

    // -------------------- Peças rígidas (Transform) --------------------
    enum PartCategory
    {
        SteeringColumn,
        TurnstileButterfly,
        TurnstileBase,
        SeatRigid,
        EngineCover,
        Dashboard,
        InternalMirror,
        SunVisor,
        InteriorTrim,
        Bumper
    }

    sealed class RigidPart
    {
        public readonly Transform Transform;
        public readonly PartCategory Category;
        public readonly Vector3 PivotParent;
        public readonly Quaternion ParentFromBus;
        public readonly Quaternion BusFromParent;
        public readonly Vector3 ParentScaleInv;
        public readonly float ZNorm;
        public readonly float ArchFactor;
        public readonly float SizeAngleScale;
        public readonly float Seed;
        public readonly float SagSign;
        public readonly bool IsFront;

        public Vector3 BasePos;
        public Quaternion BaseRot;
        public Vector3 LastWrittenPos;
        public Quaternion LastWrittenRot;
        public bool HasApplied;

        public RigidPart(
            Transform tf,
            PartCategory category,
            Vector3 pivotParent,
            Quaternion parentFromBus,
            Quaternion busFromParent,
            Vector3 parentScaleInv,
            float zNorm,
            float sizeAngleScale,
            float seed,
            bool isFront,
            float archFactor = 0f)
        {
            Transform = tf;
            Category = category;
            PivotParent = pivotParent;
            ParentFromBus = parentFromBus;
            BusFromParent = busFromParent;
            ParentScaleInv = parentScaleInv;
            ZNorm = zNorm;
            ArchFactor = archFactor;
            SizeAngleScale = sizeAngleScale;
            Seed = seed;
            SagSign = (Mathf.Sin(seed * 7.3f) >= 0f) ? 1f : -1f;
            IsFront = isFront;
            BasePos = tf.localPosition;
            BaseRot = tf.localRotation;
            LastWrittenPos = BasePos;
            LastWrittenRot = BaseRot;
        }

        public void ApplyBusSpace(Quaternion deltaRotBus, Vector3 deltaPosBus, bool lockBasePose = false)
        {
            if (Transform == null || Transform.WasCollected) return;

            if (!lockBasePose)
            {
                if (HasApplied)
                {
                    if ((Transform.localPosition - LastWrittenPos).sqrMagnitude > 0.0004f ||
                        Quaternion.Angle(Transform.localRotation, LastWrittenRot) > 0.35f)
                    {
                        BasePos = Transform.localPosition;
                        BaseRot = Transform.localRotation;
                    }
                }
                else
                {
                    BasePos = Transform.localPosition;
                    BaseRot = Transform.localRotation;
                }
            }

            Quaternion deltaRot = ParentFromBus * deltaRotBus * BusFromParent;
            Vector3 deltaPos = Vector3.Scale(ParentFromBus * deltaPosBus, ParentScaleInv);

            Vector3 newPos = PivotParent + (deltaRot * (BasePos - PivotParent)) + deltaPos;
            Quaternion newRot = deltaRot * BaseRot;

            Transform.localPosition = newPos;
            Transform.localRotation = newRot;
            LastWrittenPos = newPos;
            LastWrittenRot = newRot;
            HasApplied = true;
        }

        public void Restore()
        {
            if (!HasApplied) return;
            HasApplied = false;
            if (Transform == null || Transform.WasCollected) return;
            if ((Transform.localPosition - LastWrittenPos).sqrMagnitude <= 0.0004f)
                Transform.localPosition = BasePos;
            if (Quaternion.Angle(Transform.localRotation, LastWrittenRot) <= 0.35f)
                Transform.localRotation = BaseRot;
        }
    }

    // -------------------- Peças ancoradas com cinemática linear rígida (AsSpan) --------------------
    enum DeformKind
    {
        Seat,
        EngineHood,
        Handrail,
        Floor,
        ExternalMirror,
        BumperZone
    }

    sealed class DeformPart
    {
        public readonly MeshFilter Filter;
        public readonly MeshRenderer? Renderer;
        public readonly Mesh OrigMesh;
        public readonly Mesh CloneMesh;
        public readonly DeformKind Kind;
        public readonly Vector3[] BaseVerts;
        public readonly float[] Weights;      // 0 = soldado na ancoragem; rampa LINEAR = rotação rígida sem gelatina!
        public readonly float[] BlendB;       // 0..1 (trás->frente ou esq->dir)
        public readonly float[] SideSign;     // -1..+1 (ponteira esq vs dir)
        public readonly float[] BendFactor;   // perfil de flambagem do piso em arco (eixo Y)
        public readonly float[]? BendLateral; // componente lateral (eixo X) da rotação rígida em torno da âncora da parede (bancos!)
        public readonly float[]? SeatCoupling; // 0..1 (só Handrail: acopla barras/junções presas aos encostos dos bancos!)
        public readonly int[] ActiveIndices;  // só vértices com Weight > 0.002!
        public readonly Il2CppStructArray<Vector3> WorkVerts;

        public readonly Vector3 BusRightLocal;
        public readonly Vector3 BusUpLocal;
        public readonly Vector3 BusFwdLocal;
        public bool IsAtRest = true;
        public bool HadBendLastFrame;

        // Dirty-check: evita reenviar 100k+ vértices para GPU quando parado/inalterado ou fora do frustum!
        bool _hasApplied;
        Vector3 _lastA, _lastB, _lastC, _lastD;
        float _lastP1, _lastP2;

        public DeformPart(
            MeshFilter filter,
            MeshRenderer? renderer,
            Mesh origMesh,
            Mesh cloneMesh,
            DeformKind kind,
            Vector3[] baseVerts,
            float[] weights,
            float[] blendB,
            float[] sideSign,
            float[] bendFactor,
            int[] activeIndices,
            Il2CppStructArray<Vector3> workVerts,
            Vector3 busRightLocal,
            Vector3 busUpLocal,
            Vector3 busFwdLocal,
            float[]? seatCoupling = null,
            float[]? bendLateral = null)
        {
            Filter = filter;
            Renderer = renderer;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            Kind = kind;
            BaseVerts = baseVerts;
            Weights = weights;
            BlendB = blendB;
            SideSign = sideSign;
            BendFactor = bendFactor;
            BendLateral = bendLateral;
            SeatCoupling = seatCoupling;
            ActiveIndices = activeIndices;
            WorkVerts = workVerts;
            BusRightLocal = busRightLocal;
            BusUpLocal = busUpLocal;
            BusFwdLocal = busFwdLocal;
        }

        public void ApplyTwoEndField(Vector3 dispA, Vector3 dispB, float bendAmpMeters)
        {
            if (CloneMesh == null || CloneMesh.WasCollected) return;

            bool hasBend = Mathf.Abs(bendAmpMeters) > 0.00025f;
            bool hasDisp = dispA.sqrMagnitude + dispB.sqrMagnitude >= 1e-9f;

            if (!hasDisp && !hasBend)
            {
                if (!IsAtRest) ResetToRest();
                return;
            }

            if (_hasApplied && !IsAtRest &&
                (dispA - _lastA).sqrMagnitude < 1e-9f &&
                (dispB - _lastB).sqrMagnitude < 1e-9f &&
                Mathf.Abs(bendAmpMeters - _lastP1) < 0.00008f)
                return;

            _hasApplied = true;
            _lastA = dispA; _lastB = dispB; _lastP1 = bendAmpMeters;

            Vector3 aLoc = hasDisp ? (BusRightLocal * dispA.x + BusUpLocal * dispA.y + BusFwdLocal * dispA.z) : Vector3.zero;
            Vector3 bLoc = hasDisp ? (BusRightLocal * dispB.x + BusUpLocal * dispB.y + BusFwdLocal * dispB.z) : Vector3.zero;
            Vector3 dLoc = bLoc - aLoc;

            Span<Vector3> dst = WorkVerts.AsSpan();
            var baseV = BaseVerts;
            var weights = Weights;
            var blend = BlendB;

            if (hasBend || HadBendLastFrame)
            {
                Vector3 upBend = BusUpLocal * bendAmpMeters;
                var bendF = BendFactor;
                var bendLat = BendLateral;
                int n = baseV.Length;
                if (bendLat != null)
                {
                    Vector3 rightBend = BusRightLocal * bendAmpMeters;
                    for (int i = 0; i < n; i++)
                    {
                        float w = weights[i];
                        float bf = bendF[i];
                        float bl = bendLat[i];
                        Vector3 b = baseV[i];
                        float bx = upBend.x * bf + rightBend.x * bl;
                        float by = upBend.y * bf + rightBend.y * bl;
                        float bz = upBend.z * bf + rightBend.z * bl;
                        if (w > 0.002f)
                        {
                            float t = blend[i];
                            dst[i] = new Vector3(
                                b.x + (aLoc.x + dLoc.x * t) * w + bx,
                                b.y + (aLoc.y + dLoc.y * t) * w + by,
                                b.z + (aLoc.z + dLoc.z * t) * w + bz);
                        }
                        else
                        {
                            dst[i] = new Vector3(b.x + bx, b.y + by, b.z + bz);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        float w = weights[i];
                        float bf = bendF[i];
                        Vector3 b = baseV[i];
                        if (w > 0.002f)
                        {
                            float t = blend[i];
                            dst[i] = new Vector3(
                                b.x + (aLoc.x + dLoc.x * t) * w + upBend.x * bf,
                                b.y + (aLoc.y + dLoc.y * t) * w + upBend.y * bf,
                                b.z + (aLoc.z + dLoc.z * t) * w + upBend.z * bf);
                        }
                        else
                        {
                            dst[i] = new Vector3(
                                b.x + upBend.x * bf,
                                b.y + upBend.y * bf,
                                b.z + upBend.z * bf);
                        }
                    }
                }
                HadBendLastFrame = hasBend;
            }
            else
            {
                var active = ActiveIndices;
                for (int k = 0; k < active.Length; k++)
                {
                    int i = active[k];
                    float w = weights[i];
                    float t = blend[i];
                    Vector3 b = baseV[i];
                    dst[i] = new Vector3(
                        b.x + (aLoc.x + dLoc.x * t) * w,
                        b.y + (aLoc.y + dLoc.y * t) * w,
                        b.z + (aLoc.z + dLoc.z * t) * w);
                }
            }

            CloneMesh.vertices = WorkVerts;
            IsAtRest = false;
        }

        public void ApplyHandrailField(Vector3 railRear, Vector3 railFront, Vector3 seatRear, Vector3 seatFront, float sideTwistZ, float bendAmpMeters)
        {
            if (CloneMesh == null || CloneMesh.WasCollected) return;

            bool hasBend = Mathf.Abs(bendAmpMeters) > 0.00025f;
            bool hasDisp = railRear.sqrMagnitude + railFront.sqrMagnitude + seatRear.sqrMagnitude + seatFront.sqrMagnitude + sideTwistZ * sideTwistZ >= 1e-9f;

            if (!hasDisp && !hasBend)
            {
                if (!IsAtRest) ResetToRest();
                return;
            }

            if (_hasApplied && !IsAtRest &&
                (railRear - _lastA).sqrMagnitude < 1e-9f &&
                (railFront - _lastB).sqrMagnitude < 1e-9f &&
                (seatRear - _lastC).sqrMagnitude < 1e-9f &&
                (seatFront - _lastD).sqrMagnitude < 1e-9f &&
                Mathf.Abs(bendAmpMeters - _lastP1) < 0.00008f &&
                Mathf.Abs(sideTwistZ - _lastP2) < 0.00008f)
                return;

            _hasApplied = true;
            _lastA = railRear; _lastB = railFront; _lastC = seatRear; _lastD = seatFront;
            _lastP1 = bendAmpMeters; _lastP2 = sideTwistZ;

            Vector3 rALoc = BusRightLocal * railRear.x + BusUpLocal * railRear.y + BusFwdLocal * railRear.z;
            Vector3 rBLoc = BusRightLocal * railFront.x + BusUpLocal * railFront.y + BusFwdLocal * railFront.z;
            Vector3 rDLoc = rBLoc - rALoc;

            Vector3 sALoc = BusRightLocal * seatRear.x + BusUpLocal * seatRear.y + BusFwdLocal * seatRear.z;
            Vector3 sBLoc = BusRightLocal * seatFront.x + BusUpLocal * seatFront.y + BusFwdLocal * seatFront.z;
            Vector3 sDLoc = sBLoc - sALoc;

            Vector3 twistFwdLoc = BusFwdLocal * sideTwistZ;

            Span<Vector3> dst = WorkVerts.AsSpan();
            var baseV = BaseVerts;
            var weights = Weights;
            var blend = BlendB;
            var sides = SideSign;
            var seatCoup = SeatCoupling;

            if (hasBend || HadBendLastFrame)
            {
                Vector3 upBend = BusUpLocal * bendAmpMeters;
                var bendF = BendFactor;
                int n = baseV.Length;
                for (int i = 0; i < n; i++)
                {
                    float w = weights[i];
                    float bf = bendF[i];
                    Vector3 b = baseV[i];
                    if (w > 0.002f)
                    {
                        float t = blend[i];
                        float sd = sides[i];
                        float rx = rALoc.x + rDLoc.x * t + twistFwdLoc.x * sd;
                        float ry = rALoc.y + rDLoc.y * t + twistFwdLoc.y * sd;
                        float rz = rALoc.z + rDLoc.z * t + twistFwdLoc.z * sd;
                        if (seatCoup != null)
                        {
                            float sc = seatCoup[i];
                            if (sc > 0.002f)
                            {
                                float sx = sALoc.x + sDLoc.x * t;
                                float sy = sALoc.y + sDLoc.y * t;
                                float sz = sALoc.z + sDLoc.z * t;
                                rx += (sx - rx) * sc;
                                ry += (sy - ry) * sc;
                                rz += (sz - rz) * sc;
                            }
                        }
                        dst[i] = new Vector3(
                            b.x + rx * w + upBend.x * bf,
                            b.y + ry * w + upBend.y * bf,
                            b.z + rz * w + upBend.z * bf);
                    }
                    else
                    {
                        dst[i] = new Vector3(
                            b.x + upBend.x * bf,
                            b.y + upBend.y * bf,
                            b.z + upBend.z * bf);
                    }
                }
                HadBendLastFrame = hasBend;
            }
            else
            {
                var active = ActiveIndices;
                for (int k = 0; k < active.Length; k++)
                {
                    int i = active[k];
                    float w = weights[i];
                    float t = blend[i];
                    float sd = sides[i];
                    Vector3 b = baseV[i];
                    float rx = rALoc.x + rDLoc.x * t + twistFwdLoc.x * sd;
                    float ry = rALoc.y + rDLoc.y * t + twistFwdLoc.y * sd;
                    float rz = rALoc.z + rDLoc.z * t + twistFwdLoc.z * sd;
                    if (seatCoup != null)
                    {
                        float sc = seatCoup[i];
                        if (sc > 0.002f)
                        {
                            float sx = sALoc.x + sDLoc.x * t;
                            float sy = sALoc.y + sDLoc.y * t;
                            float sz = sALoc.z + sDLoc.z * t;
                            rx += (sx - rx) * sc;
                            ry += (sy - ry) * sc;
                            rz += (sz - rz) * sc;
                        }
                    }
                    dst[i] = new Vector3(
                        b.x + rx * w,
                        b.y + ry * w,
                        b.z + rz * w);
                }
            }

            CloneMesh.vertices = WorkVerts;
            IsAtRest = false;
        }

        public void ApplyBumperZoneField(Vector3 rearDisp, Vector3 frontDisp, float rearSagTiltY, float frontSagTiltY)
        {
            if (CloneMesh == null || CloneMesh.WasCollected) return;

            if (rearDisp.sqrMagnitude + frontDisp.sqrMagnitude + rearSagTiltY * rearSagTiltY + frontSagTiltY * frontSagTiltY < 1e-9f)
            {
                if (!IsAtRest) ResetToRest();
                return;
            }

            if (_hasApplied && !IsAtRest &&
                (rearDisp - _lastA).sqrMagnitude < 1e-9f &&
                (frontDisp - _lastB).sqrMagnitude < 1e-9f &&
                Mathf.Abs(rearSagTiltY - _lastP1) < 0.00008f &&
                Mathf.Abs(frontSagTiltY - _lastP2) < 0.00008f)
                return;

            _hasApplied = true;
            _lastA = rearDisp; _lastB = frontDisp; _lastP1 = rearSagTiltY; _lastP2 = frontSagTiltY;

            Vector3 rLoc = BusRightLocal * rearDisp.x + BusUpLocal * rearDisp.y + BusFwdLocal * rearDisp.z;
            Vector3 fLoc = BusRightLocal * frontDisp.x + BusUpLocal * frontDisp.y + BusFwdLocal * frontDisp.z;
            Vector3 dLoc = fLoc - rLoc;
            Vector3 upLoc = BusUpLocal;

            Span<Vector3> dst = WorkVerts.AsSpan();
            var baseV = BaseVerts;
            var weights = Weights;
            var frontB = BlendB;
            var sides = SideSign;
            var active = ActiveIndices;

            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                float w = weights[i];
                float fb = frontB[i];
                float sag = (rearSagTiltY + (frontSagTiltY - rearSagTiltY) * fb) * sides[i];
                Vector3 b = baseV[i];
                dst[i] = new Vector3(
                    b.x + (rLoc.x + dLoc.x * fb + upLoc.x * sag) * w,
                    b.y + (rLoc.y + dLoc.y * fb + upLoc.y * sag) * w,
                    b.z + (rLoc.z + dLoc.z * fb + upLoc.z * sag) * w);
            }

            CloneMesh.vertices = WorkVerts;
            IsAtRest = false;
        }

        public void ResetToRest()
        {
            if (IsAtRest || CloneMesh == null || CloneMesh.WasCollected) return;
            Span<Vector3> dst = WorkVerts.AsSpan();
            var baseV = BaseVerts;
            if (HadBendLastFrame)
            {
                baseV.CopyTo(dst);
                HadBendLastFrame = false;
            }
            else
            {
                var active = ActiveIndices;
                for (int k = 0; k < active.Length; k++)
                {
                    int i = active[k];
                    dst[i] = baseV[i];
                }
            }
            CloneMesh.vertices = WorkVerts;
            IsAtRest = true;
            _hasApplied = false;
        }

        public void RestoreAndDestroy()
        {
            if (Filter != null && !Filter.WasCollected && OrigMesh != null && !OrigMesh.WasCollected)
                Filter.sharedMesh = OrigMesh;
            if (CloneMesh != null && !CloneMesh.WasCollected)
                UnityEngine.Object.Destroy(CloneMesh);
        }
    }

    // Catraca mesclada (caixa quadrada fixa + borboleta rígida no mesmo objeto):
    // separa a caixa pelo footprint real dos 15cm inferiores e gira a borboleta INTEIRA (incluindo alças em U!)
    // rigidamente em torno do mancal (balanço joão-bobo + giro de 90° ao pagar passagem!).
    sealed class MergedTurnstilePart
    {
        public readonly MeshFilter Filter;
        public readonly MeshRenderer? Renderer;
        public readonly Mesh OrigMesh;
        public readonly Mesh CloneMesh;
        public readonly Vector3[] BaseVerts;
        public readonly Vector3[] ButterflyRelBus;
        public readonly int[] ButterflyIndices;
        public readonly int[] BoxIndices;
        public readonly Vector3 PivotBus;
        public readonly Vector3 BusUpLocal;
        public readonly Matrix4x4 BusToLocal;
        public readonly float ArchFactor;
        public readonly Il2CppStructArray<Vector3> WorkVerts;
        public bool IsAtRest = true;
        bool _hasApplied;
        Quaternion _lastRot = Quaternion.identity;
        float _lastBendY;

        public MergedTurnstilePart(
            MeshFilter filter,
            MeshRenderer? renderer,
            Mesh origMesh,
            Mesh cloneMesh,
            Vector3[] baseVerts,
            Vector3[] butterflyRelBus,
            int[] butterflyIndices,
            int[] boxIndices,
            Vector3 pivotBus,
            Vector3 busUpLocal,
            Matrix4x4 busToLocal,
            float archFactor,
            Il2CppStructArray<Vector3> workVerts)
        {
            Filter = filter;
            Renderer = renderer;
            OrigMesh = origMesh;
            CloneMesh = cloneMesh;
            BaseVerts = baseVerts;
            ButterflyRelBus = butterflyRelBus;
            ButterflyIndices = butterflyIndices;
            BoxIndices = boxIndices;
            PivotBus = pivotBus;
            BusUpLocal = busUpLocal;
            BusToLocal = busToLocal;
            ArchFactor = archFactor;
            WorkVerts = workVerts;
        }

        public void ApplyRotationBus(Quaternion rotBus, float bendOffsetYBus)
        {
            if (CloneMesh == null || CloneMesh.WasCollected) return;
            if (Quaternion.Angle(Quaternion.identity, rotBus) < 0.02f && Mathf.Abs(bendOffsetYBus) < 0.00025f)
            {
                if (!IsAtRest) ResetToRest();
                return;
            }

            if (_hasApplied && !IsAtRest &&
                Quaternion.Angle(_lastRot, rotBus) < 0.015f &&
                Mathf.Abs(bendOffsetYBus - _lastBendY) < 0.00008f)
                return;

            _hasApplied = true;
            _lastRot = rotBus;
            _lastBendY = bendOffsetYBus;

            Span<Vector3> dst = WorkVerts.AsSpan();
            var baseV = BaseVerts;
            var boxIdx = BoxIndices;
            Vector3 upLoc = BusUpLocal * bendOffsetYBus;
            for (int k = 0; k < boxIdx.Length; k++)
            {
                int i = boxIdx[k];
                Vector3 b = baseV[i];
                dst[i] = new Vector3(b.x + upLoc.x, b.y + upLoc.y, b.z + upLoc.z);
            }

            var rel = ButterflyRelBus;
            var idx = ButterflyIndices;
            Vector3 piv = PivotBus;
            piv.y += bendOffsetYBus;
            Matrix4x4 b2l = BusToLocal;

            for (int k = 0; k < idx.Length; k++)
            {
                int i = idx[k];
                Vector3 rotatedBus = piv + rotBus * rel[k];
                dst[i] = b2l.MultiplyPoint3x4(rotatedBus);
            }

            CloneMesh.vertices = WorkVerts;
            IsAtRest = false;
        }

        public void ResetToRest()
        {
            if (IsAtRest || CloneMesh == null || CloneMesh.WasCollected) return;
            BaseVerts.CopyTo(WorkVerts.AsSpan());
            CloneMesh.vertices = WorkVerts;
            IsAtRest = true;
            _hasApplied = false;
        }

        public void RestoreAndDestroy()
        {
            if (Filter != null && !Filter.WasCollected && OrigMesh != null && !OrigMesh.WasCollected)
                Filter.sharedMesh = OrigMesh;
            if (CloneMesh != null && !CloneMesh.WasCollected)
                UnityEngine.Object.Destroy(CloneMesh);
        }
    }

    readonly List<RigidPart> _rigidParts = new();
    readonly List<DeformPart> _deformParts = new();
    readonly List<MergedTurnstilePart> _mergedTurnstiles = new();
    int _countCol, _countSeats, _countTurnstiles, _countEngine, _countDash, _countRails, _countFloors, _countExtMirrors, _countIntMirrors, _countVisors, _countTrim, _countBumpers;

    // Giro de 90° da catraca sincronizado com o momento exato em que o passageiro volta a andar (State 2 de FinalizaPassadaNaCatraca!)
    float _turnstileSpinAngle;
    float _turnstileSpinTarget;
    float _turnstileSpinVel;
    float _turnstileRampStart;
    float _turnstileRampEnd;
    float _turnstileRampElapsed;
    bool _turnstileRampActive;
    readonly List<float> _pendingTurnstileSpins = new();
    float _fallbackCatracaSpinAt = -1f;
    float _turnstileSpinDir = -1f;
    float _lastTurnstilePaidAt = -10f;
    int _lastCatracaCount = -1;
    int _lastCatracaTotal = -1;
    bool _prevPodeAnimarCatracaAtu1;
    Catraca? _catracaScript;
    IntPtr _lastCatracaPaxPtr;
    bool _lastCatracaPaxWalking;
    bool _lastCatracaPaxSpun;
    bool _loggedTurnstileSpin;

    // -------------------- Osciladores físicos (solução analítica exata: 100% estável em qualquer FPS!) --------------------
    struct Spring1D
    {
        public float Pos;
        public float Vel;

        public void Step(float target, float velImpulse, float omega, float zeta, float dt, float clampPos)
        {
            Vel += velImpulse;
            if (dt > 0f && omega > 0.01f)
            {
                float x0 = Pos - target;
                float v0 = Vel;
                if (zeta < 0.999f)
                {
                    float wd = omega * Mathf.Sqrt(1f - zeta * zeta);
                    float a = zeta * omega;
                    float decay = Mathf.Exp(-a * dt);
                    float cos = Mathf.Cos(wd * dt);
                    float sin = Mathf.Sin(wd * dt);
                    float b = (v0 + a * x0) / wd;
                    Pos = target + decay * (x0 * cos + b * sin);
                    Vel = decay * ((b * wd - a * x0) * cos - (x0 * wd + a * b) * sin);
                }
                else
                {
                    float decay = Mathf.Exp(-omega * dt);
                    float c2 = v0 + omega * x0;
                    Pos = target + decay * (x0 + c2 * dt);
                    Vel = decay * (v0 - omega * c2 * dt);
                }
            }
            if (Pos > clampPos) { Pos = clampPos; if (Vel > 0f) Vel *= -0.20f; }
            else if (Pos < -clampPos) { Pos = -clampPos; if (Vel < 0f) Vel *= -0.20f; }
        }

        public void Reset() { Pos = 0f; Vel = 0f; }
    }

    Spring1D _steerKickOsc;
    Spring1D _colPitchOsc;
    Spring1D _colYawOsc;
    Spring1D _frontBumpOsc;
    Spring1D _rearBumpOsc;
    Spring1D _torsionOsc;
    Spring1D _doorRattleOsc;
    Spring1D _bumperFrontOsc;
    Spring1D _bumperRearOsc;
    Spring1D _longPitchOsc;
    Spring1D _latLoadOsc;
    Spring1D _seatBackFrontOsc;
    Spring1D _seatBackRearOsc;
    Spring1D _turnstileLatOsc;
    Spring1D _turnstileFwdOsc;
    Spring1D _mirrorLeftOsc;
    Spring1D _mirrorRightOsc;
    Spring1D _visorOsc;
    Spring1D _gearLinkFwdOsc;
    Spring1D _gearLinkLatOsc;
    Spring1D _chassisBendOsc;
    Spring1D _railCageLatOsc;
    Spring1D _railCageFwdOsc;

    float _roadEnergy;
    float _lastFixedRoadTarget;
    float _engPhase1;
    float _engPhase2;
    float _roadPhase;
    bool _prevEngineOn;
    float _crankShudder;

    // Saídas em cache para SmoothDoors, SmoothGearLever e SmoothPanelControls (para-sol)
    float _outEngineHigh;
    float _outEngineSub;
    float _outTorsionDeg;
    float _outLatLoad;
    float _outWearLoose;
    float _outIdleMount;
    float _outIntensity;
    bool _outActive;

    internal ChassisVibration(string modName, MelonLogger.Instance log)
    {
        _log = log;
        _active = this;
        var cat = MelonPreferences.CreateCategory(modName, BetterAnimationsMod.CategoryDisplayName);
        _enabled = cat.CreateEntry("VibracaoConservacaoAtiva", true, "Vibração mecânica e conservação",
            "Simula vibração do volante, coluna, bancos, catraca, retrovisores, para-sol, cofre, portas, parachoques e torção.");
        _wear = cat.CreateEntry("DesgasteConservacao", 0.52f, "Desgaste / Conservação (0 = Novo, 1 = Sucata)",
            "Define o estado de conservação do ônibus (0.00 = Novo, 0.52 = Usado, 1.00 = Sucata).");
        _intensity = cat.CreateEntry("IntensidadeVibracao", 1.0f, "Intensidade geral da vibração",
            "Multiplicador global de amplitude das vibrações (0.20 a 2.00, padrão 1.00).");
        _steeringEnabled = cat.CreateEntry("VibracaoVolanteColuna", true, "Volante e coluna de direção",
            "Volante dá tranco em buracos/curvas, treme na lenta e balança junto com a coluna de direção.");
        _steeringPlayEnabled = cat.CreateEntry("FolgaCaixaDirecao", true, "Folga real na caixa de direção",
            "Simula folga mecânica real com histerese (0° no Novo até ~90° em falso no modo Sucata antes de virar as rodas).");
        _interiorEnabled = cat.CreateEntry("VibracaoInteriorBancosCofre", true, "Bancos, catraca, retrovisores, para-sol e cofre",
            "Faz bancos, catraca, retrovisores + braços, para-sol, cofre, painel e alavanca reagirem ao motor, pisos e curvas.");
        _bodyFlexEnabled = cat.CreateEntry("TorcaoCarroceriaPortas", true, "Torção interna da carroceria e portas",
            "Simula flexão rígida nos balaústres ancorados com a suspensão/curvas e chacoalho nas portas.");
        _bumpersEnabled = cat.CreateEntry("ParachoquesFrouxos", true, "Parachoques e ponteiras frouxos no desgaste alto",
            "No modo Desgastado/Sucata, parachoques, ponteiras, placa e faixas refletivas balançam juntos.");
    }

    internal bool HasActiveDoorRattle => _outActive && _bodyFlexEnabled.Value && _outWearLoose > 0.05f;

    internal void GetDoorRattle(float doorLocalZ, bool isRightSide, bool isOpen, float leafSeed, out float hingeDeg, out Vector3 localPosOffset, out float verticalPlayMeters)
    {
        hingeDeg = 0f;
        localPosOffset = Vector3.zero;
        verticalPlayMeters = 0f;
        if (!HasActiveDoorRattle) return;

        float g = _outIntensity;
        float w = Wear;
        float doorLoose = Mathf.Lerp(0.05f, 1.0f, w * w);
        float sideSign = isRightSide ? 1f : -1f;

        float idleDoor = Mathf.Clamp01((w - 0.55f) / 0.45f) * _outIdleMount;
        float phase = _roadPhase * (1.0f + 0.17f * leafSeed) + leafSeed * 5.1f;
        float cornerPush = _outLatLoad * sideSign * 0.40f;
        float rattle = _doorRattleOsc.Pos * (0.78f + 0.22f * Mathf.Sin(phase))
                     + cornerPush
                     + (_outEngineHigh * 0.14f + _outEngineSub * 0.20f) * idleDoor;

        // Folga vertical bem sutil no próprio eixo da dobradiça (0 no Novo, até no máx ~3.5 mm em Sucata nos buracos!)
        float vertLoose = Mathf.Clamp01((w - 0.30f) / 0.70f);
        float bumpZ = doorLocalZ >= 0f ? _frontBumpOsc.Pos : _rearBumpOsc.Pos;
        float vertSignal = bumpZ * 0.72f + _doorRattleOsc.Pos * 0.28f;
        verticalPlayMeters = Mathf.Clamp(vertSignal * 0.0022f * vertLoose * g, -0.0036f, 0.0036f);

        if (!isOpen)
        {
            float rawAngle = rattle * (1.45f * doorLoose * g);
            hingeDeg = rawAngle > 0f ? rawAngle : rawAngle * 0.30f;
            hingeDeg = Mathf.Clamp(hingeDeg, -0.65f, 1.85f);

            float mm = 0.0040f * doorLoose * g;
            localPosOffset = new Vector3(
                rattle * mm * 0.85f * sideSign,
                verticalPlayMeters,
                rattle * mm * 0.30f);
        }
        else
        {
            float sway = (_frontBumpOsc.Pos * 0.45f + _rearBumpOsc.Pos * 0.45f + cornerPush + _outEngineSub * 0.20f * idleDoor) * (1.10f * doorLoose * g);
            hingeDeg = Mathf.Clamp(sway, -1.9f, 1.9f);
        }
    }

    internal void GetGearLeverVibration(out Vector3 rotEulerDeg)
    {
        rotEulerDeg = Vector3.zero;
        if (!_outActive || !_interiorEnabled.Value) return;

        float g = _outIntensity;
        float loose = _outWearLoose;
        float idle = _outIdleMount;
        float neutralBoost = Veiculo.Cambio.Marcha == 0 ? 1.25f : 0.92f;

        // Folga realista no terminal / trambulador: mexe visivelmente nas ondulações, lombadas, torque e lenta
        // mantendo a base 100% cravada no encaixe!
        float vibX = (_gearLinkFwdOsc.Pos * 1.65f + _longPitchOsc.Pos * 0.75f + _outEngineSub * 0.85f * idle + _outEngineHigh * 0.42f * idle)
                     * (1.35f * loose * g * neutralBoost);
        float vibZ = (_gearLinkLatOsc.Pos * 1.40f + _outLatLoad * 0.55f + _outEngineHigh * 0.60f * idle - _outEngineSub * 0.50f * idle)
                     * (1.15f * loose * g * neutralBoost);

        rotEulerDeg = new Vector3(
            Mathf.Clamp(vibX, -3.8f, 3.8f),
            0f,
            Mathf.Clamp(vibZ, -3.4f, 3.4f));
    }

    /// <summary>
    /// Vibração rígida no eixo superior do para-sol (chamada por SmoothPanelControls e por para-sóis fixos).
    /// </summary>
    /// <summary>
    /// Retorna a base e a rotação atual da coluna de direção (usado por SmoothPanelControls para a chave de seta acompanhar a coluna!).
    /// </summary>
    internal bool TryGetSteeringColumnMotion(out Vector3 colBaseBus, out Quaternion colRotBus)
    {
        colBaseBus = _columnBaseBus;
        colRotBus = _lastColRotBus;
        return _outActive && _steeringEnabled.Value && _scannedOnce;
    }

    internal void GetSunVisorVibration(out Vector3 rotEulerDeg)
    {
        rotEulerDeg = Vector3.zero;
        if (!_outActive || !_interiorEnabled.Value) return;

        float g = _outIntensity;
        float loose = _outWearLoose;
        float idle = _outIdleMount;

        float pitch = (_visorOsc.Pos * 1.45f + _longPitchOsc.Pos * 0.65f + _outEngineHigh * 0.42f * idle + _outEngineSub * 0.35f * idle)
                      * (1.35f * loose * g);
        float roll = (-_outLatLoad * 0.45f + _outEngineHigh * 0.22f * idle) * (0.75f * loose * g);

        rotEulerDeg = new Vector3(
            Mathf.Clamp(pitch, -2.6f, 2.6f),
            0f,
            Mathf.Clamp(roll, -1.2f, 1.2f));
    }

    internal void OnVehicleChanged()
    {
        RestoreAllParts(destroyDeforms: true);
        ClearVehicleState();
    }

    void ClearVehicleState()
    {
        _bus = null;
        _mainRb = null;
        _scannedGen = -1;
        _vehicleSeenAt = -1f;
        _scannedOnce = false;
        _rescanTried = false;
        _wheelTf = null;
        _wheelSpinAxisVerified = false;
        _hasPrevCleanWheelRot = false;
        _wheelModifiedThisFrame = false;
        _engagedSteer = 0f;
        _hasEngagedSteer = false;
        _cachedWheelHalfLockDeg = 540f;
        _lastFixedFrontDeltaForPlay = 0f;
        _wheels.Clear();
        _rigidParts.Clear();
        _deformParts.Clear();
        _mergedTurnstiles.Clear();
        _countCol = _countSeats = _countTurnstiles = _countEngine = _countDash = _countRails = _countFloors = _countExtMirrors = _countIntMirrors = _countVisors = _countTrim = _countBumpers = 0;
        _turnstileSpinAngle = _turnstileSpinTarget = _turnstileSpinVel = 0f;
        _turnstileRampStart = _turnstileRampEnd = _turnstileRampElapsed = 0f;
        _turnstileRampActive = false;
        _pendingTurnstileSpins.Clear();
        _fallbackCatracaSpinAt = -1f;
        _turnstileSpinDir = -1f;
        _lastTurnstilePaidAt = -10f;
        _lastCatracaCount = -1;
        _lastCatracaTotal = -1;
        _prevPodeAnimarCatracaAtu1 = false;
        _catracaScript = null;
        _lastCatracaPaxPtr = IntPtr.Zero;
        _lastCatracaPaxWalking = false;
        _lastCatracaPaxSpun = false;
        _loggedTurnstileSpin = false;
        _lastColRotBus = Quaternion.identity;

        _steerKickOsc.Reset();
        _colPitchOsc.Reset();
        _colYawOsc.Reset();
        _frontBumpOsc.Reset();
        _rearBumpOsc.Reset();
        _torsionOsc.Reset();
        _doorRattleOsc.Reset();
        _bumperFrontOsc.Reset();
        _bumperRearOsc.Reset();
        _longPitchOsc.Reset();
        _latLoadOsc.Reset();
        _seatBackFrontOsc.Reset();
        _seatBackRearOsc.Reset();
        _turnstileLatOsc.Reset();
        _turnstileFwdOsc.Reset();
        _mirrorLeftOsc.Reset();
        _mirrorRightOsc.Reset();
        _visorOsc.Reset();
        _gearLinkFwdOsc.Reset();
        _gearLinkLatOsc.Reset();
        _chassisBendOsc.Reset();
        _railCageLatOsc.Reset();
        _railCageFwdOsc.Reset();

        _fixedFrontDelta = _fixedFrontBump = _fixedRearBump = _fixedDiagTwist = _fixedDiagTwistVel = _fixedLongG = _fixedLatG = _fixedRoadShock = 0f;
        _fixedSamples = 0;
        _fixedAnyGrounded = false;
        _hasPrevFixedRb = false;
        _hasPrevFixedTwist = false;
        _roadEnergy = 0f;
        _lastFixedRoadTarget = 0f;
        _crankShudder = 0f;
        _prevEngineOn = false;
        _outActive = false;
    }

    void ScheduleTurnstileSpin(MEPControlesBus bus, string source, float delaySeconds, int steps = 1)
    {
        if (!_scannedOnce || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;
        if (_countTurnstiles <= 0) return;

        float now = Time.unscaledTime;
        // Deduplica sinais do mesmo passageiro (ex.: podeAndarAgora + podeAnimarCatracaATU1 + TocaCatraca no mesmo passo)
        if (steps <= 1 && now - _lastTurnstilePaidAt < 0.45f) return;

        _lastTurnstilePaidAt = now;
        _fallbackCatracaSpinAt = -1f; // Sinal exato chegou: cancela o timer reserva!
        int clamped = Mathf.Clamp(steps, 1, 4);
        for (int k = 0; k < clamped; k++)
            _pendingTurnstileSpins.Add(now + delaySeconds + k * 0.95f);

        try
        {
            _lastCatracaCount = bus.qtdeCatracadosSessao;
            _lastCatracaTotal = bus.qtdeCatracadosEsteBusTotal;
        }
        catch { }

        if (!_loggedTurnstileSpin)
        {
            _loggedTurnstileSpin = true;
            _log.Msg($"[Conservacao] giro de 90° da catraca agendado ({source}, atraso={delaySeconds:0.00}s, dir={_turnstileSpinDir:+0;-0})");
        }
    }

    // No PBSU (Passageiros.FinalizaPassadaNaCatraca State 2), o jogo chama MEPControlesBus.TocaSom(bus.ASsomCatraca)
    // no EXATO frame em que libera o passageiro para voltar a andar (podeAndarAgora = true)!
    void OnBusSoundPlayed(MEPControlesBus bus, AudioSource src)
    {
        if (!_scannedOnce || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;
        if (_countTurnstiles <= 0) return;
        try
        {
            var catAudio = bus.ASsomCatraca;
            if (catAudio != null && !catAudio.WasCollected && src.Pointer == catAudio.Pointer)
                ScheduleTurnstileSpin(bus, "TocaSom(ASsomCatraca)", 0.14f);
        }
        catch { }
    }

    // TocaCatraca dispara exatamente quando o passageiro começa a andar após o pagamento (State 2 -> 0.14s até encostar na haste)
    void OnTurnstilePaid(MEPControlesBus bus) => ScheduleTurnstileSpin(bus, "TocaCatraca", 0.14f);

    void OnBeforeGameBusUpdate(MEPControlesBus bus)
    {
        if (!_wheelModifiedThisFrame || _bus == null || _bus.WasCollected || bus.Pointer != _bus.Pointer) return;
        if (_wheelTf != null && !_wheelTf.WasCollected)
        {
            _wheelTf.localRotation = _cleanWheelRot;
            _wheelTf.localPosition = _cleanWheelPos;
        }
        _wheelModifiedThisFrame = false;
    }

    internal void FixedTick()
    {
        if (Sdk.ModoSeguro || !_enabled.Value || !_scannedOnce || !Veiculo.Existe) return;

        float fdt = Time.fixedDeltaTime;
        if (fdt <= 0.0001f || fdt > 0.1f) return;

        float flShock = 0f, frShock = 0f, rlShock = 0f, rrShock = 0f;
        float flDepth = 0f, frDepth = 0f, rlDepth = 0f, rrDepth = 0f;
        int nFL = 0, nFR = 0, nRL = 0, nRR = 0;
        bool anyGrounded = false;

        for (int i = 0; i < _wheels.Count; i++)
        {
            var tw = _wheels[i];
            var st = tw.State;
            if (st == null || st.wheelCol == null || st.wheelCol.WasCollected) continue;

            if (st.grounded) anyGrounded = true;

            float depth = st.contactDepth;
            if (depth <= 0.00001f && st.suspensionCompression > 0.00001f)
                depth = st.suspensionCompression * Mathf.Max(0.15f, st.wheelCol.suspensionDistance);
            float downforce = st.downforce;
            float damper = st.damperForce;

            if (!tw.Initialized)
            {
                tw.PrevDepth = depth;
                tw.SmoothDepth = depth;
                tw.SmoothDownforce = Mathf.Max(downforce, 6000f);
                tw.Initialized = true;
                continue;
            }

            float depthVel = Mathf.Clamp((depth - tw.PrevDepth) / fdt, -6f, 6f);
            tw.PrevDepth = depth;
            tw.SmoothDepth = Mathf.Lerp(tw.SmoothDepth, depth, Mathf.Clamp01(fdt * 2.5f));
            tw.SmoothDownforce = Mathf.Lerp(tw.SmoothDownforce, Mathf.Max(downforce, 3000f), Mathf.Clamp01(fdt * 1.8f));

            float baseLoad = Mathf.Max(tw.SmoothDownforce, 4500f);
            float loadG = Mathf.Clamp((downforce - tw.SmoothDownforce) / baseLoad, -2.5f, 2.5f);
            float damperG = Mathf.Clamp(damper / baseLoad, -2.5f, 2.5f);
            float bumpDefl = Mathf.Clamp((depth - tw.SmoothDepth) * 14f, -2.5f, 2.5f);

            float shock = Mathf.Clamp(depthVel * 1.55f + loadG * 1.35f + damperG * 0.90f + bumpDefl * 0.70f, -4.5f, 4.5f);

            if (tw.IsFront)
            {
                if (tw.IsLeft) { flShock += shock; flDepth += depth; nFL++; }
                else { frShock += shock; frDepth += depth; nFR++; }
            }
            else
            {
                if (tw.IsLeft) { rlShock += shock; rlDepth += depth; nRL++; }
                else { rrShock += shock; rrDepth += depth; nRR++; }
            }
        }

        if (nFL > 0) { flShock /= nFL; flDepth /= nFL; }
        if (nFR > 0) { frShock /= nFR; frDepth /= nFR; }
        if (nRL > 0) { rlShock /= nRL; rlDepth /= nRL; }
        if (nRR > 0) { rrShock /= nRR; rrDepth /= nRR; }

        float longG = 0f;
        float latG = 0f;
        float speedKmh = Mathf.Abs(Veiculo.VelocidadeKmh);
        float moveGate = Mathf.Clamp01((speedKmh - 0.4f) / 2.2f);

        if (_mainRb != null && !_mainRb.WasCollected)
        {
            Vector3 vel = _mainRb.velocity;
            Vector3 angVel = _mainRb.angularVelocity;
            var tf = _mainRb.transform;

            float vFwd = Vector3.Dot(vel, tf.forward);
            float yawRate = Vector3.Dot(angVel, tf.up);
            float centripG = Mathf.Clamp((vFwd * yawRate) / 9.81f, -1.2f, 1.2f);

            if (_hasPrevFixedRb)
            {
                Vector3 acc = (vel - _prevFixedVel) / fdt;
                Vector3 angAcc = (angVel - _prevFixedAngVel) / fdt;
                longG = Mathf.Clamp(Vector3.Dot(acc, tf.forward) / 9.81f, -1.8f, 1.8f);
                float dynLatG = Mathf.Clamp(Vector3.Dot(acc, tf.right) / 9.81f, -1.2f, 1.2f);
                latG = Mathf.Clamp(centripG * 0.70f + dynLatG * 0.30f, -1.2f, 1.2f);

                float rbVertG = Mathf.Clamp(Vector3.Dot(acc, tf.up) / 9.81f, -2.5f, 2.5f);
                float rbRollJerk = Mathf.Clamp(Vector3.Dot(angAcc, tf.forward) * 0.28f, -2.5f, 2.5f);

                if (_wheels.Count == 0)
                {
                    flShock = rbVertG * 1.8f + rbRollJerk * 1.4f;
                    frShock = rbVertG * 1.8f - rbRollJerk * 1.4f;
                    rlShock = rbVertG * 1.5f + rbRollJerk * 1.0f;
                    rrShock = rbVertG * 1.5f - rbRollJerk * 1.0f;
                    anyGrounded = speedKmh > 0.5f;
                }
                else
                {
                    flShock += rbVertG * 0.55f + rbRollJerk * 0.45f;
                    frShock += rbVertG * 0.55f - rbRollJerk * 0.45f;
                    rlShock += rbVertG * 0.45f + rbRollJerk * 0.35f;
                    rrShock += rbVertG * 0.45f - rbRollJerk * 0.35f;
                }
            }
            else
            {
                latG = centripG;
            }
            _prevFixedVel = vel;
            _prevFixedAngVel = angVel;
            _hasPrevFixedRb = true;
        }

        float frontDelta = (flShock - frShock) * moveGate;
        float frontBump = (flShock + frShock) * 0.5f * moveGate;
        float rearBump = (rlShock + rrShock) * 0.5f * moveGate;

        float diagTwist = Mathf.Clamp(((flDepth - frDepth) - (rlDepth - rrDepth)) * 12.0f, -2.2f, 2.2f);
        float diagTwistVel = 0f;
        if (_hasPrevFixedTwist)
            diagTwistVel = Mathf.Clamp((diagTwist - _prevFixedTwist) / fdt, -10f, 10f) * moveGate;
        _prevFixedTwist = diagTwist;
        _hasPrevFixedTwist = true;

        float roadInst = (Mathf.Abs(flShock) + Mathf.Abs(frShock) + Mathf.Abs(rlShock) + Mathf.Abs(rrShock)) * 0.25f * moveGate;

        _fixedFrontDelta = PickStronger(_fixedFrontDelta, frontDelta);
        _lastFixedFrontDeltaForPlay = frontDelta;
        _fixedFrontBump = PickStronger(_fixedFrontBump, frontBump);
        _fixedRearBump = PickStronger(_fixedRearBump, rearBump);
        _fixedDiagTwist = diagTwist;
        _fixedDiagTwistVel = PickStronger(_fixedDiagTwistVel, diagTwistVel);
        _fixedLongG = PickStronger(_fixedLongG, longG * moveGate);
        _fixedLatG = latG * moveGate;
        _fixedRoadShock = Mathf.Max(_fixedRoadShock, roadInst);
        _fixedAnyGrounded = anyGrounded;
        _fixedSamples++;
    }

    static float PickStronger(float a, float b) => Mathf.Abs(b) > Mathf.Abs(a) ? b : a;

    internal void Tick()
    {
        if (Sdk.ModoSeguro || !_enabled.Value || !Veiculo.Existe)
        {
            bool hasAllocated = _outActive || (!Veiculo.Existe && (_deformParts.Count > 0 || _mergedTurnstiles.Count > 0 || _rigidParts.Count > 0));
            if (hasAllocated)
            {
                RestoreAllParts(destroyDeforms: !Veiculo.Existe);
                if (!Veiculo.Existe) ClearVehicleState();
                _outActive = false;
            }
            return;
        }

        var bus = Avancado.Controles;
        if (bus == null || bus.WasCollected)
        {
            if (_outActive || _deformParts.Count > 0 || _mergedTurnstiles.Count > 0 || _rigidParts.Count > 0)
            {
                RestoreAllParts(destroyDeforms: true);
                ClearVehicleState();
                _outActive = false;
            }
            return;
        }

        if (_bus == null || _bus.WasCollected || _bus.Pointer != bus.Pointer || _scannedGen != Veiculo.Geracao)
        {
            RestoreAllParts(destroyDeforms: true);
            ClearVehicleState();
            _bus = bus;
            _scannedGen = Veiculo.Geracao;
            _vehicleSeenAt = Time.unscaledTime;
        }

        if (!_scannedOnce)
        {
            if (Time.unscaledTime - _vehicleSeenAt < ScanDelaySeconds) return;
            ScanVehicle(bus);
            _scannedOnce = true;
        }
        else if (!_rescanTried && (_wheels.Count == 0 || (_rigidParts.Count == 0 && _deformParts.Count == 0)) && Time.unscaledTime - _vehicleSeenAt > 3.5f)
        {
            _rescanTried = true;
            if (_wheels.Count == 0) ScanWheels();
            if (_wheelTf == null) FindSteeringWheel(bus);
            if (_rigidParts.Count == 0 && _deformParts.Count == 0) ScanVehicle(bus);
        }

        float dt = Time.deltaTime;
        if (dt <= 0.0001f || dt > 0.25f) return;

        StepPhysics(bus, dt);
        ApplyAllVisuals();
    }

    // -------------------- Descoberta de peças e rodas --------------------
    void ScanVehicle(MEPControlesBus bus)
    {
        var raiz = Veiculo.Raiz;
        if (raiz == null || raiz.WasCollected) return;

        _busBounds = Veiculo.Caixa;
        if (_busBounds.size.z < 1f) _busBounds = new Bounds(new Vector3(0f, 1.5f, 0f), new Vector3(2.5f, 3.0f, 11.5f));

        _mainRb = bus.GetComponentInParent<Rigidbody>() ?? raiz.GetComponentInChildren<Rigidbody>();

        ScanWheels();
        FindSteeringWheel(bus);
        ScanParts(bus, raiz);

        _log.Msg(
            $"[Conservacao] pronto ({CurrentPreset}, {Mathf.RoundToInt(Wear * 100f)}%): " +
            $"volante={(_wheelTf != null ? "sim" : "nao")} (eixo={_wheelSpinAxis}), rodasVPP={_wheels.Count}, " +
            $"coluna={_countCol}, bancos={_countSeats}, catraca={_countTurnstiles}, cofre={_countEngine}, painel={_countDash}, " +
            $"balaustres={_countRails}, piso={_countFloors}, retrovExt={_countExtMirrors}, retrovInt={_countIntMirrors}, parasol={_countVisors}, parachoques={_countBumpers}");
    }

    void ScanWheels()
    {
        _wheels.Clear();
        var todas = Veiculo.Rodas.Todas;
        var vpps = Avancado.TodosVpp;
        if (todas == null || todas.Count == 0 || vpps == null || vpps.Count == 0) return;

        var infoByCol = new Dictionary<IntPtr, (bool isFront, bool isLeft)>();
        for (int i = 0; i < todas.Count; i++)
        {
            var r = todas[i];
            if (r?.Jogo == null || r.Jogo.WasCollected) continue;
            infoByCol[r.Jogo.Pointer] = (r.Eixo == 0, r.Lado == Lado.Esquerdo);
        }

        var seen = new HashSet<IntPtr>();
        for (int v = 0; v < vpps.Count; v++)
        {
            var vpp = vpps[v];
            if (vpp == null || vpp.WasCollected) continue;
            Il2CppReferenceArray<VehicleBase.WheelState>? ws = null;
            try { ws = vpp.wheelState; } catch { }
            if (ws == null) continue;

            for (int i = 0; i < ws.Length; i++)
            {
                var st = ws[i];
                var col = st?.wheelCol;
                if (st == null || col == null || col.WasCollected) continue;
                if (!seen.Add(col.Pointer)) continue;
                if (infoByCol.TryGetValue(col.Pointer, out var info))
                    _wheels.Add(new TrackedWheel(st, info.isFront, info.isLeft));
            }
        }
    }

    void FindSteeringWheel(MEPControlesBus bus)
    {
        _wheelTf = null;
        _wheelSpinAxisVerified = false;
        _hasPrevCleanWheelRot = false;
        try
        {
            if (bus.temTransformVolante && bus.transformVolante != null && !bus.transformVolante.WasCollected)
                _wheelTf = bus.transformVolante;
            else if (bus.pecaVolante != null && !bus.pecaVolante.WasCollected)
                _wheelTf = bus.pecaVolante.transform;
        }
        catch { }

        if (_wheelTf == null)
        {
            var raiz = Veiculo.Raiz;
            if (raiz != null && !raiz.WasCollected)
            {
                var all = raiz.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t == null || t.WasCollected) continue;
                    if (t.name.IndexOf("_steering_wheel_", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _wheelTf = t;
                        break;
                    }
                }
            }
        }

        if (_wheelTf != null)
        {
            // Lê o curso real de giro do volante (graus do centro até o batente) para calibrar os 90° exatos de folga!
            try
            {
                float maxDeg = bus.maxGrausGiroVolanteAAplicar > 180f
                    ? bus.maxGrausGiroVolanteAAplicar
                    : (bus.maxGrausGiroVolante > 180f ? bus.maxGrausGiroVolante : 540f);
                _cachedWheelHalfLockDeg = Mathf.Clamp(maxDeg, 220f, 900f);
            }
            catch
            {
                _cachedWheelHalfLockDeg = 540f;
            }

            // Escolhe o eixo local inicial pelo alinhamento geométrico real com o eixo da coluna do ônibus
            // (funciona mesmo em modelos Blender -90° X onde o eixo de giro é Y em vez de Z!),
            // e ainda é refinado automaticamente pelo ToAngleAxis no primeiro giro do jogador!
            var raiz = Veiculo.Raiz;
            if (raiz != null && !raiz.WasCollected)
            {
                Vector3 expectedShaftWorld = raiz.TransformDirection(new Vector3(0f, 0.72f, -0.69f).normalized);
                float dx = Mathf.Abs(Vector3.Dot(_wheelTf.TransformDirection(Vector3.right).normalized, expectedShaftWorld));
                float dy = Mathf.Abs(Vector3.Dot(_wheelTf.TransformDirection(Vector3.up).normalized, expectedShaftWorld));
                float dz = Mathf.Abs(Vector3.Dot(_wheelTf.TransformDirection(Vector3.forward).normalized, expectedShaftWorld));

                if (dy >= dx && dy >= dz) _wheelSpinAxis = Vector3.up;
                else if (dx >= dy && dx >= dz) _wheelSpinAxis = Vector3.right;
                else _wheelSpinAxis = Vector3.forward;
            }
            else
            {
                if (bus.rotateSteeringWheelOnX) _wheelSpinAxis = Vector3.right;
                else if (bus.rotateSteeringWheelOnY) _wheelSpinAxis = Vector3.up;
                else _wheelSpinAxis = Vector3.forward;
            }
        }
    }

    static Vector3 SafeInvScale(Vector3 s)
    {
        return new Vector3(
            Mathf.Abs(s.x) > 0.001f ? 1f / s.x : 1f,
            Mathf.Abs(s.y) > 0.001f ? 1f / s.y : 1f,
            Mathf.Abs(s.z) > 0.001f ? 1f / s.z : 1f);
    }

    void ScanParts(MEPControlesBus bus, Transform raiz)
    {
        _rigidParts.Clear();
        _deformParts.Clear();
        _mergedTurnstiles.Clear();
        _countCol = _countSeats = _countTurnstiles = _countEngine = _countDash = _countRails = _countFloors = _countExtMirrors = _countIntMirrors = _countVisors = _countTrim = _countBumpers = 0;

        var nativeTurnstiles = new HashSet<IntPtr>();
        try
        {
            _turnstileSpinDir = -1f; // Padrão brasileiro (cobrador à direita / passagem à esquerda andando +Z -> -Z => -90° em +Y)
            _lastCatracaCount = bus.qtdeCatracadosSessao;
            _lastCatracaTotal = bus.qtdeCatracadosEsteBusTotal;
            _prevPodeAnimarCatracaAtu1 = bus.podeAnimarCatracaATU1;

            var atu = bus.catracaATU1;
            if (atu != null)
            {
                void CollectSubtree(Transform? t)
                {
                    if (t == null || t.WasCollected) return;
                    nativeTurnstiles.Add(t.Pointer);
                    for (int c = 0; c < t.childCount; c++) CollectSubtree(t.GetChild(c));
                }
                for (int i = 0; i < atu.Length; i++) CollectSubtree(atu[i]);
            }
        }
        catch
        {
            _turnstileSpinDir = -1f;
            _lastCatracaCount = -1;
            _lastCatracaTotal = -1;
        }

        try
        {
            _catracaScript = null;
            if (bus.posCatraca != null && !bus.posCatraca.WasCollected)
                _catracaScript = bus.posCatraca.GetComponent<Catraca>() ?? bus.posCatraca.GetComponentInChildren<Catraca>(true);
            if (_catracaScript == null)
                _catracaScript = raiz.GetComponentInChildren<Catraca>(true);
        }
        catch { _catracaScript = null; }

        var forbidden = new HashSet<IntPtr>();
        void ForbidAncestors(Transform? t)
        {
            while (t != null && !t.WasCollected)
            {
                if (!forbidden.Add(t.Pointer)) break;
                t = t.parent;
            }
        }
        void ForbidSubtree(Transform? t)
        {
            if (t == null || t.WasCollected) return;
            forbidden.Add(t.Pointer);
            for (int i = 0; i < t.childCount; i++)
                ForbidSubtree(t.GetChild(i));
        }

        ForbidAncestors(raiz);
        ForbidAncestors(bus.transform);
        if (_wheelTf != null) { ForbidSubtree(_wheelTf); ForbidAncestors(_wheelTf.parent); }

        foreach (var cam in raiz.GetComponentsInChildren<Camera>(true))
            if (cam != null && !cam.WasCollected) ForbidAncestors(cam.transform);
        foreach (var w in raiz.GetComponentsInChildren<VPWheelCollider>(true))
            if (w != null && !w.WasCollected) { ForbidSubtree(w.transform); ForbidAncestors(w.transform); }
        foreach (var d in raiz.GetComponentsInChildren<MEPCadaPortaBus>(true))
        {
            if (d == null || d.WasCollected) continue;
            ForbidAncestors(d.transform);
            if (d.objPortaFolha1 != null)
                for (int i = 0; i < d.objPortaFolha1.Length; i++) ForbidSubtree(d.objPortaFolha1[i]);
            if (d.objPortaFolha2 != null)
                for (int i = 0; i < d.objPortaFolha2.Length; i++) ForbidSubtree(d.objPortaFolha2[i]);
        }

        // Marca para-sóis animados do SmoothPanelControls para não duplicar vibração com para-sóis fixos
        var animatedSunVisors = new HashSet<IntPtr>();
        try
        {
            if (bus.parasolASUXOFF != null)
                for (int i = 0; i < bus.parasolASUXOFF.Length; i++)
                    if (bus.parasolASUXOFF[i] != null && !bus.parasolASUXOFF[i].WasCollected)
                        animatedSunVisors.Add(bus.parasolASUXOFF[i].transform.Pointer);
            if (bus.parasolASUXON != null)
                for (int i = 0; i < bus.parasolASUXON.Length; i++)
                    if (bus.parasolASUXON[i] != null && !bus.parasolASUXON[i].WasCollected)
                        animatedSunVisors.Add(bus.parasolASUXON[i].transform.Pointer);
        }
        catch { }

        bool hasWheelPos = _wheelTf != null && !_wheelTf.WasCollected;
        Vector3 wheelBusPos = hasWheelPos ? raiz.InverseTransformPoint(_wheelTf!.position) : new Vector3(-0.75f, 1.4f, _busBounds.max.z - 1.2f);

        float minZ = _busBounds.min.z;
        float maxZ = _busBounds.max.z;
        float busLen = Mathf.Max(4f, maxZ - minZ);
        float midZ = (minZ + maxZ) * 0.5f;
        float halfLen = busLen * 0.5f;
        float minY = _busBounds.min.y;
        float bodyHalfWidth = Mathf.Clamp(_busBounds.extents.x, 1.05f, 1.38f);

        var renderers = raiz.GetComponentsInChildren<MeshRenderer>(true);

        // Pré-passada: limites REAIS da lataria (sem sombra no chão) + caixas de _mirror1_, _mirror2_, _mirror3_
        bool hasBodyBounds = false;
        Bounds bodyBounds = default;
        bool hasM1 = false, hasM2 = false, hasM3 = false;
        Bounds m1Bounds = default, m2Bounds = default, m3Bounds = default;

        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r == null || r.WasCollected) continue;
            var tf = r.transform;
            if (tf == null || tf.WasCollected || forbidden.Contains(tf.Pointer)) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected || mf.sharedMesh == null || mf.sharedMesh.WasCollected) continue;
            var mesh = mf.sharedMesh;
            if (mesh.vertexCount < 8) continue;

            string low = tf.name.ToLowerInvariant();
            bool is1 = low.Contains("_mirror1_");
            bool is2 = low.Contains("_mirror2_");
            bool is3 = low.Contains("_mirror3_");
            if (is1 || is2 || is3)
            {
                Bounds mb = ComputeBusBounds(raiz, tf, mesh.bounds);
                if (is1) { if (!hasM1) { m1Bounds = mb; hasM1 = true; } else m1Bounds.Encapsulate(mb); }
                if (is2) { if (!hasM2) { m2Bounds = mb; hasM2 = true; } else m2Bounds.Encapsulate(mb); }
                if (is3) { if (!hasM3) { m3Bounds = mb; hasM3 = true; } else m3Bounds.Encapsulate(mb); }
                continue;
            }

            if (low.Contains("_transparent_") || low.Contains("sombra") || low.Contains("shadow") ||
                low.Contains("_wheel_") || low.Contains("pneu") || low.Contains("_sit_") || low.Contains("_stand_") ||
                low.Contains("_rdoor") || low.Contains("_ldoor") || low.Contains("retrovisor"))
                continue;

            if (low.Contains("_skin001") || low.Contains("carroceria") || low.Contains("exterior_base") || low.Contains("exterior_detalhes"))
            {
                Bounds bb = ComputeBusBounds(raiz, tf, mesh.bounds);
                if (bb.size.z > 3.5f && bb.size.y > 1.2f)
                {
                    if (!hasBodyBounds) { bodyBounds = bb; hasBodyBounds = true; }
                    else bodyBounds.Encapsulate(bb);
                }
            }
        }

        if (hasBodyBounds)
        {
            minZ = bodyBounds.min.z;
            maxZ = bodyBounds.max.z;
            busLen = Mathf.Max(4f, maxZ - minZ);
            midZ = (minZ + maxZ) * 0.5f;
            halfLen = busLen * 0.5f;
            minY = bodyBounds.min.y;
            bodyHalfWidth = Mathf.Clamp(bodyBounds.extents.x, 1.05f, 1.34f);
        }

        Bounds m1ArmRegion = m1Bounds;
        if (hasM1) m1ArmRegion.Expand(new Vector3(0.45f, 0.45f, 0.50f));
        Bounds m2ArmRegion = m2Bounds;
        if (hasM2) m2ArmRegion.Expand(new Vector3(0.45f, 0.45f, 0.50f));
        Bounds m3HousingRegion = m3Bounds;
        if (hasM3) m3HousingRegion.Expand(new Vector3(0.18f, 0.22f, 0.18f));

        var addedTransforms = new HashSet<IntPtr>();
        var columnCandidates = new List<(Transform tf, Bounds busBounds, string name, float zNorm)>();
        var seatCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds, string name, float zNorm)>();
        var engineHoodCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds, string name, float zNorm)>();
        var turnstileCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds, string name, float zNorm)>();
        var turnstileBaseCandidates = new List<(Transform tf, Bounds busBounds, string name, float zNorm)>();
        var railCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds)>();
        var railAttachCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds, string low, bool isStopBtn)>();
        var floorCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh)>();
        var extMirrorCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds)>();
        var intMirrorGlass = new List<(Transform tf, Bounds busBounds, string name, float zNorm)>();
        var intMirrorHousings = new List<(Transform tf, Bounds busBounds, string name, float zNorm)>();
        var bumperZoneCandidates = new List<(Transform tf, MeshFilter mf, Mesh mesh, Bounds busBounds)>();
        var otherCandidates = new List<(Transform tf, PartCategory cat, Bounds busBounds, string name, float zNorm)>();

        float bumperMaxY = minY + 0.42f;

        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r == null || r.WasCollected) continue;
            var tf = r.transform;
            if (tf == null || tf.WasCollected || tf.parent == null) continue;
            if (forbidden.Contains(tf.Pointer) || !addedTransforms.Add(tf.Pointer)) continue;
            if (tf.GetComponent<Collider>() != null || tf.GetComponent<Light>() != null || tf.GetComponent<Rigidbody>() != null)
                continue;

            var mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.WasCollected) continue;
            var mesh = mf.sharedMesh;
            if (mesh == null || mesh.WasCollected || mesh.vertexCount < 4) continue;

            string rawName = tf.name;
            string low = rawName.ToLowerInvariant();

            Bounds localBounds = mesh.bounds;
            if (localBounds.size.sqrMagnitude < 0.0001f) continue;

            Bounds partBusBounds = ComputeBusBounds(raiz, tf, localBounds);
            Vector3 centerBus = partBusBounds.center;
            Vector3 sizeBus = partBusBounds.size;

            float lengthFrac = sizeBus.z / busLen;
            float zNorm = Mathf.Clamp((centerBus.z - midZ) / halfLen, -1f, 1f);
            float distToWheel = Vector3.Distance(centerBus, wheelBusPos);

            // 0. Para-sol fixo / base do para-sol (não duplicar os _off_/_on_ que SmoothPanelControls já controla!)
            if ((low.Contains("parasol") || low.Contains("quebrasol") || low.Contains("sunvisor")) &&
                !animatedSunVisors.Contains(tf.Pointer) &&
                sizeBus.z < 1.5f)
            {
                otherCandidates.Add((tf, PartCategory.SunVisor, partBusBounds, rawName, zNorm));
                continue;
            }

            // 0b. Placas e faixas refletivas BAIXAS montadas no parachoque (nunca pega logo interno nem grade frontal!)
            bool touchesBumperFront = partBusBounds.max.z > maxZ - 0.55f && partBusBounds.min.y < bumperMaxY;
            bool touchesBumperRear = partBusBounds.min.z < minZ + 0.55f && partBusBounds.min.y < bumperMaxY;
            bool isLowExteriorAttachment = partBusBounds.min.y < minY + 0.34f && partBusBounds.center.y < minY + 0.46f;
            if ((touchesBumperFront || touchesBumperRear) && isLowExteriorAttachment &&
                (low.Contains("placa") || low.Contains("faixa") || low.Contains("refletiv") ||
                 low.Contains("_skin002") || low.Contains("_skin003") || low.Contains("_emissive_") ||
                 low.Contains("_tex_high_beam") || low.Contains("_tex_reverse") || low.Contains("neblina") || low.Contains("milha")) &&
                !low.Contains("logo") && !low.Contains("grade") &&
                !low.Contains("_transparent_") && !low.Contains("vidro") && !low.Contains("glass"))
            {
                bumperZoneCandidates.Add((tf, mf, mesh, partBusBounds));
                continue;
            }

            // 0c. Botoeiras / botões de parada colados nos balaústres (capturados ANTES de IsExcludedName — inclusive objetos mesclados que vão até a porta dianteira!)
            bool isDriverDashOnly = partBusBounds.min.z > maxZ - 1.35f && partBusBounds.max.x < 0.05f;
            bool isStopBtnName = IsStopRequestButtonName(low) &&
                                 !isDriverDashOnly &&
                                 partBusBounds.min.y > minY + 0.50f &&
                                 partBusBounds.max.y < _busBounds.max.y - 0.10f;
            if (isStopBtnName)
            {
                railAttachCandidates.Add((tf, mf, mesh, partBusBounds, low, true));
                continue;
            }

            // 0d. Catraca / roleta / borboleta (detectada ANTES de IsExcludedName e incluindo catracaATU1 nativa do jogo!)
            if (low.Contains("catracabase") || low.Contains("catraca_base") || low.Contains("base_catraca") || low.Contains("basecatraca"))
            {
                turnstileBaseCandidates.Add((tf, partBusBounds, rawName, zNorm));
                continue;
            }
            if (nativeTurnstiles.Contains(tf.Pointer) ||
                ((low.Contains("catraca") || low.Contains("roleta") || low.Contains("borboleta") || low.Contains("turnstile")) &&
                 !low.Contains("luz") && !low.Contains("contador") && !low.Contains("display")))
            {
                turnstileCandidates.Add((tf, mf, mesh, partBusBounds, rawName, zNorm));
                continue;
            }

            if (IsExcludedName(low)) continue;

            // 1. Espelhos externos + braços externos
            bool isExtMirrorName = low.Contains("_mirror1_") || low.Contains("_mirror2_") ||
                                   (low.Contains("retrovisor") && !low.Contains("interno")) ||
                                   low.Contains("suporte_retrovisor");
            bool sticksOutAtMirror = (hasM1 && partBusBounds.Intersects(m1ArmRegion) && partBusBounds.min.x < -bodyHalfWidth - 0.03f && sizeBus.z < 2.2f) ||
                                     (hasM2 && partBusBounds.Intersects(m2ArmRegion) && partBusBounds.max.x > bodyHalfWidth + 0.03f && sizeBus.z < 2.2f);
            if (isExtMirrorName || sticksOutAtMirror)
            {
                extMirrorCandidates.Add((tf, mf, mesh, partBusBounds));
                continue;
            }

            // 2. Espelho do meio / interno: separa vidro (_mirror3_) de moldura/haste compacta!
            // Só vibra o conjunto se houver moldura/haste acompanhando — NUNCA solta o vidro de uma moldura fixa!
            if (low.Contains("_mirror3_"))
            {
                intMirrorGlass.Add((tf, partBusBounds, rawName, zNorm));
                continue;
            }
            bool isIntMirrorHousing = low.Contains("retrovisorinterno") || low.Contains("interior_espelho") ||
                                      low.Contains("espelho_porta") || low.Contains("espelhoporta") ||
                                      low.Contains("espelho_interno") ||
                                      (hasM3 && partBusBounds.Intersects(m3HousingRegion) && sizeBus.x < 0.95f && sizeBus.y < 0.70f && sizeBus.z < 0.65f);
            if (isIntMirrorHousing)
            {
                intMirrorHousings.Add((tf, partBusBounds, rawName, zNorm));
                continue;
            }

            // 4. Coluna de direção
            if (low.Contains("basevolante") || low.Contains("volante-base") || low.Contains("volante_base") ||
                low.Contains("colunadir") || low.Contains("anim_coluna") ||
                low.Contains("steering_col") || low.Contains("suporte_volante") || low.Contains("capa_volante") ||
                ((low.Contains("coluna") || low.Contains("volante")) && hasWheelPos && distToWheel < 1.35f && sizeBus.z < 1.8f))
            {
                columnCandidates.Add((tf, partBusBounds, rawName, zNorm));
                continue;
            }

            // 5. Balaústres / ferros internos / junções entre balaústres e bancos (ANTES de Bancos para capturar ferros-junção-cadeira!)
            bool isRailOrJoint = low.Contains("balaust") || low.Contains("corrim") ||
                                 low.Contains("pegamao") || low.Contains("pega_mao") || low.Contains("pega-mao") ||
                                 low.Contains("painelferro") || low.Contains("abracad") ||
                                 (low.Contains("ferro") && !low.Contains("prote") && partBusBounds.min.y > minY + 0.35f) ||
                                 (low.Contains("junc") && sizeBus.z < 3.5f && partBusBounds.min.y > minY + 0.45f);
            if (isRailOrJoint && partBusBounds.max.y > minY + 0.70f)
            {
                railCandidates.Add((tf, mf, mesh, partBusBounds));
                continue;
            }

            // 6. Bancos
            if (low.Contains("banco") || low.Contains("assento") || low.Contains("seat") || low.Contains("cadeira") ||
                low.Contains("caixacobrador") || low.Contains("poltrona"))
            {
                seatCandidates.Add((tf, mf, mesh, partBusBounds, rawName, zNorm));
                continue;
            }

            // 7. Cofre / capô do motor (inclui Painel-base / Painel_Base frontal, que abriga painel à esquerda + cofre à direita!)
            bool isEngineHood = low.Contains("painel_capo") || low.Contains("capo") || low.Contains("cofre") ||
                                low.Contains("motorfrontal") || low.Contains("tampaomotor") || low.Contains("tampamotor") ||
                                low.Contains("tampa_motor") || low.Contains("motortampa") ||
                                low.Contains("painel-base") || low.Contains("painel_base") ||
                                (low.Contains("motor") && !low.Contains("fmotor") && !low.Contains("freio") && sizeBus.z < 3.5f);
            if (isEngineHood)
            {
                engineHoodCandidates.Add((tf, mf, mesh, partBusBounds, rawName, zNorm));
                continue;
            }

            // 8. Parachoques e ponteiras dedicados
            bool isBumperName = low.Contains("parachoque") || low.Contains("para_choque") || low.Contains("para-choque") ||
                                low.Contains("pchoque") || low.Contains("p_choque") || low.Contains("ponteira") ||
                                low.Contains("bumper") || low.Contains("parabarro") || low.Contains("saiote");
            if (isBumperName)
            {
                bumperZoneCandidates.Add((tf, mf, mesh, partBusBounds));
                continue;
            }

            // 9. Painel / moedeiro: NÃO mover peças de painel do motorista (evita desalinhar botões, rádio, MUX e mostradores!).
            // Apenas se uma única malha abranger toda a frente (painel + cofre à direita), ela vai pro deformador do cofre
            // onde todo o lado do painel (x <= -0.04m) tem peso EXATO 0.000!
            if ((low.Contains("painel") || low.Contains("moedeiro") || low.Contains("console")) &&
                !low.Contains("logo") && !low.Contains("emblema") && !low.Contains("insignia") &&
                sizeBus.x > 1.35f && partBusBounds.max.x > 0.35f && partBusBounds.min.x < -0.45f && lengthFrac < 0.45f)
            {
                engineHoodCandidates.Add((tf, mf, mesh, partBusBounds, rawName, zNorm));
                continue;
            }

            // 9b. Chão / assoalho real (faixa baixa do ônibus -> exclui frisos/teto mal nomeados como Piso.005 a 1.83m!)
            if ((low.Contains("piso") || low.Contains("assoalho") || low.Contains("chao") ||
                 low.Contains("interior_base") || low.Contains("dentro")) &&
                sizeBus.z > 3.5f &&
                partBusBounds.min.y < minY + 1.15f && partBusBounds.max.y < minY + 1.50f &&
                !low.Contains("_transparent_"))
            {
                floorCandidates.Add((tf, mf, mesh));
                continue;
            }

            // 10. Qualquer malha exterior tocando a faixa BAIXA do parachoque / ponteiras (abaixo da grade frontal!)
            bool isUnderframeOrFloor = (sizeBus.z > 5.0f && partBusBounds.max.y < minY + 1.05f && !low.Contains("bumper") && !low.Contains("parachoque"));
            bool isFrontGrille = low.Contains("grade") || (partBusBounds.min.y > minY + 0.22f && sizeBus.y < 0.65f);
            if ((touchesBumperFront || touchesBumperRear) &&
                !isUnderframeOrFloor && !isFrontGrille &&
                !low.Contains("piso") && !low.Contains("chassi") && !low.Contains("dentro") && !low.Contains("interior") &&
                !low.Contains("logo") && !low.Contains("_transparent_") && mesh.vertexCount >= 8)
            {
                bumperZoneCandidates.Add((tf, mf, mesh, partBusBounds));
                continue;
            }

            // 11. Candidatos genéricos acoplados aos balaústres (botoeiras mescladas sem nome padrão, abraçadeiras/junções plásticas, validadores, hastes extras)
            // NOTA: NÃO bloquear por max.z < maxZ - 1.10f porque botoeiras e junções mescladas vão até a porta dianteira!
            // Bloqueia apenas peças restritas ao painel do motorista (isDriverDashOnly).
            if (mesh.isReadable && mesh.vertexCount >= 8 && mesh.vertexCount <= 24000 &&
                !isDriverDashOnly &&
                partBusBounds.min.y > minY + 0.45f &&
                !low.Contains("skin001") && !low.Contains("exterior") && !low.Contains("piso") &&
                !low.Contains("teto") && !low.Contains("borrach") && !low.Contains("carroceria") &&
                !low.Contains("moedeiro") && !low.Contains("din_") && !low.Contains("vao porta") &&
                !low.Contains("interior.001") && !low.Contains("interior_base") && !low.Contains("painel"))
            {
                railAttachCandidates.Add((tf, mf, mesh, partBusBounds, low, false));
                continue;
            }

            if ((low.Contains("interior_detalhes") || low.Contains("juncoes") || low.Contains("moldura") ||
                 low.Contains("caixa_ar") || low.Contains("divisoria")) &&
                sizeBus.z < 2.8f && lengthFrac < 0.28f &&
                !low.Contains("skin001") && !low.Contains("exterior") && !low.Contains("piso"))
            {
                otherCandidates.Add((tf, PartCategory.InteriorTrim, partBusBounds, rawName, zNorm));
            }
        }

        // Base compartilhada da coluna de direção
        if (columnCandidates.Count > 0)
        {
            Bounds colUnion = columnCandidates[0].busBounds;
            for (int i = 1; i < columnCandidates.Count; i++) colUnion.Encapsulate(columnCandidates[i].busBounds);
            _columnBaseBus = new Vector3(colUnion.center.x, colUnion.min.y, colUnion.center.z);
        }
        else
        {
            _columnBaseBus = wheelBusPos + new Vector3(0f, -0.52f, 0.18f);
        }
        _wheelArmFromColBaseBus = wheelBusPos - _columnBaseBus;
        if (_wheelArmFromColBaseBus.magnitude > 0.75f)
            _wheelArmFromColBaseBus = _wheelArmFromColBaseBus.normalized * 0.75f;

        for (int i = 0; i < columnCandidates.Count && _rigidParts.Count < MaxRigidParts; i++)
        {
            var c = columnCandidates[i];
            Vector3 pivotParent = c.tf.parent.InverseTransformPoint(raiz.TransformPoint(_columnBaseBus));
            Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * c.tf.parent.rotation;
            Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
            Vector3 parentScaleInv = SafeInvScale(c.tf.parent.lossyScale);
            _rigidParts.Add(new RigidPart(c.tf, PartCategory.SteeringColumn, pivotParent, parentFromBus, busFromParent, parentScaleInv, c.zNorm, 1.0f, DeterministicSeed(c.name, c.busBounds.center), true));
            _countCol++;
        }

        // Espelho do meio / interno: SOMENTE vibra quando existe moldura/haste separada!
        // Coloca moldura + vidro no MESMO pivô superior unificado -> NUNCA sai da moldura!
        if (intMirrorHousings.Count > 0)
        {
            Bounds m3Union = intMirrorHousings[0].busBounds;
            for (int i = 1; i < intMirrorHousings.Count; i++) m3Union.Encapsulate(intMirrorHousings[i].busBounds);
            for (int i = 0; i < intMirrorGlass.Count; i++)
            {
                if (intMirrorGlass[i].busBounds.Intersects(m3Union) || Vector3.Distance(intMirrorGlass[i].busBounds.center, m3Union.center) < 0.35f)
                    m3Union.Encapsulate(intMirrorGlass[i].busBounds);
            }

            Vector3 unifiedTopPivotBus = new(m3Union.center.x, m3Union.max.y, m3Union.center.z);
            void AddInternalMirrorRigid(Transform tf, string name, Bounds b, float zNorm)
            {
                if (_rigidParts.Count >= MaxRigidParts) return;
                Vector3 pivotParent = tf.parent.InverseTransformPoint(raiz.TransformPoint(unifiedTopPivotBus));
                Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * tf.parent.rotation;
                Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
                Vector3 parentScaleInv = SafeInvScale(tf.parent.lossyScale);
                _rigidParts.Add(new RigidPart(tf, PartCategory.InternalMirror, pivotParent, parentFromBus, busFromParent, parentScaleInv, zNorm, 1.0f, 0.5f, true));
                _countIntMirrors++;
            }

            for (int i = 0; i < intMirrorHousings.Count; i++)
                AddInternalMirrorRigid(intMirrorHousings[i].tf, intMirrorHousings[i].name, intMirrorHousings[i].busBounds, intMirrorHousings[i].zNorm);
            for (int i = 0; i < intMirrorGlass.Count; i++)
            {
                if (Vector3.Distance(intMirrorGlass[i].busBounds.center, m3Union.center) < 0.45f)
                    AddInternalMirrorRigid(intMirrorGlass[i].tf, intMirrorGlass[i].name, intMirrorGlass[i].busBounds, intMirrorGlass[i].zNorm);
            }
        }

        int totalDeformVerts = 0;

        // Bancos (pés 100% fixos + inclinação ESTRITAMENTE LINEAR + acompanham o arco do piso no corredor!)
        for (int i = 0; i < seatCandidates.Count; i++)
        {
            var s = seatCandidates[i];
            if (_deformParts.Count < MaxDeformMeshes && s.mesh.isReadable && totalDeformVerts + s.mesh.vertexCount <= MaxTotalDeformVerts &&
                TryBuildPinnedSeatDeform(raiz, s.tf, s.mf, s.mesh, s.busBounds, minZ, busLen, bodyHalfWidth, out var dp))
            {
                _deformParts.Add(dp);
                totalDeformVerts += s.mesh.vertexCount;
                _countSeats++;
            }
            else if (_rigidParts.Count < MaxRigidParts && s.busBounds.size.z < 1.35f)
            {
                Vector3 pivotBus = new(s.busBounds.center.x, s.busBounds.min.y, s.busBounds.center.z);
                Vector3 pivotParent = s.tf.parent.InverseTransformPoint(raiz.TransformPoint(pivotBus));
                Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * s.tf.parent.rotation;
                Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
                Vector3 parentScaleInv = SafeInvScale(s.tf.parent.lossyScale);
                float angScale = Mathf.Clamp(0.45f / Mathf.Max(0.35f, s.busBounds.extents.magnitude), 0.25f, 1.0f);
                float seatArch = FloorArchProfile(s.busBounds.center.x, bodyHalfWidth, s.zNorm);
                _rigidParts.Add(new RigidPart(s.tf, PartCategory.SeatRigid, pivotParent, parentFromBus, busFromParent, parentScaleInv, s.zNorm, angScale, DeterministicSeed(s.name, s.busBounds.center), s.zNorm >= 0f, seatArch));
                _countSeats++;
            }
        }

        // Catraca + caixa base: ambas acompanham EXATAMENTE o arco do piso do corredor embaixo delas!
        bool hasTurnstileZone = false;
        Bounds turnstileBaseRegion = default;
        for (int i = 0; i < turnstileCandidates.Count; i++)
        {
            var tc = turnstileCandidates[i];
            Bounds underBox = tc.busBounds;
            underBox.Encapsulate(new Vector3(tc.busBounds.center.x, tc.busBounds.min.y - 0.45f, tc.busBounds.center.z));
            underBox.Expand(new Vector3(0.12f, 0.08f, 0.12f));
            if (!hasTurnstileZone) { turnstileBaseRegion = underBox; hasTurnstileZone = true; }
            else turnstileBaseRegion.Encapsulate(underBox);

            if (IsPureButterflyTurnstile(raiz, tc.tf, tc.mesh, tc.busBounds))
            {
                if (_rigidParts.Count < MaxRigidParts)
                {
                    Vector3 pivotBus = new(tc.busBounds.center.x, tc.busBounds.min.y, tc.busBounds.center.z);
                    Vector3 pivotParent = tc.tf.parent.InverseTransformPoint(raiz.TransformPoint(pivotBus));
                    Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * tc.tf.parent.rotation;
                    Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
                    Vector3 parentScaleInv = SafeInvScale(tc.tf.parent.lossyScale);
                    float turnArch = FloorArchProfile(tc.busBounds.center.x, bodyHalfWidth, tc.zNorm);
                    _rigidParts.Add(new RigidPart(tc.tf, PartCategory.TurnstileButterfly, pivotParent, parentFromBus, busFromParent, parentScaleInv, tc.zNorm, 1.0f, DeterministicSeed(tc.name, tc.busBounds.center), true, turnArch));
                    _countTurnstiles++;
                }
            }
            else if (tc.mesh.isReadable && totalDeformVerts + tc.mesh.vertexCount <= MaxTotalDeformVerts &&
                     TryBuildMergedTurnstile(raiz, tc.tf, tc.mf, tc.mesh, tc.busBounds, tc.zNorm, bodyHalfWidth, out var mtp))
            {
                _mergedTurnstiles.Add(mtp);
                totalDeformVerts += tc.mesh.vertexCount;
                _countTurnstiles++;
            }
        }

        // Determina o sentido físico exato do giro conforme o lado onde o cobrador fica em relação à catraca:
        // Passageiro anda da frente (+Z) para trás (-Z).
        // - Cobrador à direita da catraca -> passageiro passa pela ESQUERDA (-X) empurrando a haste para -Z => giro -90° (-1).
        // - Cobrador à esquerda da catraca -> passageiro passa pela DIREITA (+X) empurrando a haste para -Z => giro +90° (+1).
        if (hasTurnstileZone)
        {
            try
            {
                if (bus.posCobrador != null && !bus.posCobrador.WasCollected)
                {
                    float cobX = raiz.InverseTransformPoint(bus.posCobrador.position).x;
                    float catX = turnstileBaseRegion.center.x;
                    if (cobX < catX - 0.15f) _turnstileSpinDir = 1f;
                    else if (cobX > catX + 0.15f) _turnstileSpinDir = -1f;
                }
            }
            catch { }
        }

        // Detecta automaticamente a caixa quadrada de base da catraca quando ela é um objeto separado (ex.: Interior_Detalhes.002 no Svelto!)
        if (hasTurnstileZone)
        {
            for (int i = railAttachCandidates.Count - 1; i >= 0; i--)
            {
                var ac = railAttachCandidates[i];
                Vector3 sz = ac.busBounds.size;
                if (!ac.isStopBtn && sz.x < 0.65f && sz.y < 0.70f && sz.z < 0.65f && turnstileBaseRegion.Intersects(ac.busBounds))
                {
                    float acZNorm = Mathf.Clamp((ac.busBounds.center.z - midZ) / halfLen, -1f, 1f);
                    turnstileBaseCandidates.Add((ac.tf, ac.busBounds, ac.low, acZNorm));
                    railAttachCandidates.RemoveAt(i);
                }
            }
        }

        for (int i = 0; i < turnstileBaseCandidates.Count && _rigidParts.Count < MaxRigidParts; i++)
        {
            var tb = turnstileBaseCandidates[i];
            Vector3 pivotBus = new(tb.busBounds.center.x, tb.busBounds.min.y, tb.busBounds.center.z);
            Vector3 pivotParent = tb.tf.parent.InverseTransformPoint(raiz.TransformPoint(pivotBus));
            Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * tb.tf.parent.rotation;
            Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
            Vector3 parentScaleInv = SafeInvScale(tb.tf.parent.lossyScale);
            float baseArch = FloorArchProfile(tb.busBounds.center.x, bodyHalfWidth, tb.zNorm);
            _rigidParts.Add(new RigidPart(tb.tf, PartCategory.TurnstileBase, pivotParent, parentFromBus, busFromParent, parentScaleInv, tb.zNorm, 1.0f, DeterministicSeed(tb.name, tb.busBounds.center), true, baseArch));
        }

        // Balaústres + junções + itens colados nos balaústres (botões de parada, validadores, suportes)
        if (railCandidates.Count > 0)
        {
            // Passo 1: Grade 3D de ocupação dos balaústres (24x20x80 ~= 11cm/voxel) para detectar AUTOMATICAMENTE
            // qualquer botão de parada, cigarra, validador, abraçadeira ou haste colada nos balaústres (mesmo sem nome padrão!)
            const int rgX = 24, rgY = 20, rgZ = 80;
            var railGrid = new byte[rgX * rgY * rgZ];
            float rgMinX = -bodyHalfWidth - 0.12f;
            float rgSpanX = Mathf.Max(1.0f, (bodyHalfWidth + 0.12f) * 2f);
            float rgMinY = minY;
            float rgSpanY = Mathf.Max(1.5f, _busBounds.max.y - minY + 0.15f);

            for (int i = 0; i < railCandidates.Count; i++)
            {
                var rc = railCandidates[i];
                if (!rc.mesh.isReadable) continue;
                var rv = rc.mesh.vertices;
                if (rv == null || rv.Length == 0) continue;
                var sp = rv.AsSpan();
                Matrix4x4 l2b = raiz.worldToLocalMatrix * rc.tf.localToWorldMatrix;
                int step = Mathf.Max(1, sp.Length / 1500);
                for (int k = 0; k < sp.Length; k += step)
                {
                    Vector3 p = l2b.MultiplyPoint3x4(sp[k]);
                    int gx = Mathf.Clamp((int)(((p.x - rgMinX) / rgSpanX) * rgX), 0, rgX - 1);
                    int gy = Mathf.Clamp((int)(((p.y - rgMinY) / rgSpanY) * rgY), 0, rgY - 1);
                    int gz = Mathf.Clamp((int)(((p.z - minZ) / busLen) * rgZ), 0, rgZ - 1);
                    railGrid[(gz * rgY + gy) * rgX + gx] = 1;
                }
            }

            bool TouchesRailGrid(Vector3 p)
            {
                int gx = Mathf.Clamp((int)(((p.x - rgMinX) / rgSpanX) * rgX), 0, rgX - 1);
                int gy = Mathf.Clamp((int)(((p.y - rgMinY) / rgSpanY) * rgY), 0, rgY - 1);
                int gz = Mathf.Clamp((int)(((p.z - minZ) / busLen) * rgZ), 0, rgZ - 1);
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = gz + dz;
                    if (nz < 0 || nz >= rgZ) continue;
                    int zOff = nz * rgY;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = gy + dy;
                        if (ny < 0 || ny >= rgY) continue;
                        int yzOff = (zOff + ny) * rgX;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = gx + dx;
                            if (nx < 0 || nx >= rgX) continue;
                            if (railGrid[yzOff + nx] != 0) return true;
                        }
                    }
                }
                return false;
            }

            for (int i = 0; i < railAttachCandidates.Count; i++)
            {
                var ac = railAttachCandidates[i];
                if (!ac.mesh.isReadable) continue;
                var av = ac.mesh.vertices;
                if (av == null || av.Length < 4) continue;
                var sp = av.AsSpan();
                Matrix4x4 l2b = raiz.worldToLocalMatrix * ac.tf.localToWorldMatrix;

                int step = Mathf.Max(1, sp.Length / 160);
                int samples = 0, hits = 0, wallHits = 0;
                for (int k = 0; k < sp.Length; k += step)
                {
                    Vector3 p = l2b.MultiplyPoint3x4(sp[k]);
                    samples++;
                    if (Mathf.Abs(p.x) > bodyHalfWidth - 0.06f) wallHits++;
                    if (TouchesRailGrid(p)) hits++;
                }

                if (samples == 0) continue;
                float hitFrac = (float)hits / samples;
                float wallFrac = (float)wallHits / samples;
                Vector3 sz = ac.busBounds.size;
                bool isFullBodyShell = sz.x > bodyHalfWidth * 1.92f && sz.y > 2.2f && hitFrac < 0.72f;
                bool isSlimPole = sz.x < 0.16f && sz.z < 0.16f && sz.y > 0.45f && hits >= 2;
                bool isClampOrTrimName = ac.low.Contains("junc") || ac.low.Contains("suport") || ac.low.Contains("abrac") ||
                                         ac.low.Contains("conec") || ac.low.Contains("detalh") || ac.low.Contains("plast");
                bool attachToRails = !isFullBodyShell && (
                                     (ac.isStopBtn && hitFrac >= 0.18f) ||
                                     isSlimPole ||
                                     (isClampOrTrimName && hitFrac >= 0.45f && wallFrac < 0.78f) ||
                                     (hitFrac >= 0.58f && wallFrac < 0.72f));
                if (attachToRails)
                    railCandidates.Add((ac.tf, ac.mf, ac.mesh, ac.busBounds));
            }

            // Passo 2: Perfis SUAVES de chão (24 Z x 2) e TETO CURVO 2D (24 Z x 8 X) com preenchimento de vizinhos
            // (eliminando degraus discretos entre células -> ZERO atravessamento entre tubos e abraçadeiras!)
            const int railZBins = 24;
            const int railCeilXBins = 8;
            var binMinY = new float[railZBins * 2];
            var ceilGridY = new float[railZBins * railCeilXBins];
            for (int b = 0; b < binMinY.Length; b++) binMinY[b] = float.MaxValue;
            for (int b = 0; b < ceilGridY.Length; b++) ceilGridY[b] = float.MinValue;

            Bounds railUnion = railCandidates[0].busBounds;
            for (int i = 0; i < railCandidates.Count; i++)
            {
                var rc = railCandidates[i];
                railUnion.Encapsulate(rc.busBounds);
                if (!rc.mesh.isReadable) continue;
                var rv = rc.mesh.vertices;
                if (rv == null || rv.Length == 0) continue;
                var sp = rv.AsSpan();
                Matrix4x4 l2b = raiz.worldToLocalMatrix * rc.tf.localToWorldMatrix;
                int step = Mathf.Max(1, sp.Length / 900);
                for (int k = 0; k < sp.Length; k += step)
                {
                    Vector3 p = l2b.MultiplyPoint3x4(sp[k]);
                    int zb = Mathf.Clamp((int)(((p.z - minZ) / busLen) * railZBins), 0, railZBins - 1);
                    int xb = Mathf.Clamp((int)(((p.x + bodyHalfWidth) / (bodyHalfWidth * 2f)) * railCeilXBins), 0, railCeilXBins - 1);
                    int fIdx = zb * 2 + (p.x >= 0f ? 1 : 0);
                    int cIdx = zb * railCeilXBins + xb;
                    if (p.y < binMinY[fIdx]) binMinY[fIdx] = p.y;
                    if (p.y > ceilGridY[cIdx]) ceilGridY[cIdx] = p.y;
                }
            }

            // Preenche células vazias / abaixo da faixa de teto com o valor válido mais próximo para interpolação bilinear 100% contínua
            float globalFloorY = railUnion.min.y;
            float globalCeilY = railUnion.max.y;
            float roofZoneMinY = globalCeilY - 0.58f;
            for (int side = 0; side < 2; side++)
            {
                for (int z = 0; z < railZBins; z++)
                {
                    int idx = z * 2 + side;
                    if (binMinY[idx] > 1e6f || binMinY[idx] > globalFloorY + 0.65f)
                        binMinY[idx] = globalFloorY;
                }
            }
            for (int c = 0; c < ceilGridY.Length; c++)
                if (ceilGridY[c] < roofZoneMinY) ceilGridY[c] = globalCeilY;

            // Suavização leve 1-pass em Z no binMinY e ceilGridY (evita saltos abruptos entre postes adjacentes)
            var smoothCeil = new float[ceilGridY.Length];
            for (int z = 0; z < railZBins; z++)
            {
                int z0 = Mathf.Max(0, z - 1), z1 = Mathf.Min(railZBins - 1, z + 1);
                for (int x = 0; x < railCeilXBins; x++)
                {
                    // Usa o mínimo local suave em Z para nunca perder ancoragem de um teto rebaixado!
                    float cMid = ceilGridY[z * railCeilXBins + x];
                    float cPrev = ceilGridY[z0 * railCeilXBins + x];
                    float cNext = ceilGridY[z1 * railCeilXBins + x];
                    smoothCeil[z * railCeilXBins + x] = Mathf.Min(cMid, (cPrev + cMid + cNext) / 3f);
                }
            }
            ceilGridY = smoothCeil;

            // Grade espacial 3D SUAVE dos encostos dos bancos (16x12x64 float + blur 3x3x3):
            // acoplamento contínuo C1 sem saltos -> balaústres e abraçadeiras nos bancos seguem os bancos sem atravessar nada!
            const int sgX = 16, sgY = 12, sgZ = 64;
            var seatRaw = new float[sgX * sgY * sgZ];
            float sgMinX = -bodyHalfWidth - 0.10f;
            float sgSpanX = Mathf.Max(1.0f, (bodyHalfWidth + 0.10f) * 2f);
            float sgMinY = minY;
            float sgSpanY = Mathf.Max(1.5f, _busBounds.max.y - minY);

            for (int i = 0; i < seatCandidates.Count; i++)
            {
                var sc = seatCandidates[i];
                if (!sc.mesh.isReadable) continue;
                var sv = sc.mesh.vertices;
                if (sv == null || sv.Length == 0) continue;
                var sp = sv.AsSpan();
                Matrix4x4 l2b = raiz.worldToLocalMatrix * sc.tf.localToWorldMatrix;
                float seatBackMinY = sc.busBounds.min.y + 0.36f;
                int step = Mathf.Max(1, sp.Length / 700);
                for (int k = 0; k < sp.Length; k += step)
                {
                    Vector3 p = l2b.MultiplyPoint3x4(sp[k]);
                    if (p.y < seatBackMinY) continue;
                    int gx = Mathf.Clamp((int)(((p.x - sgMinX) / sgSpanX) * sgX), 0, sgX - 1);
                    int gy = Mathf.Clamp((int)(((p.y - sgMinY) / sgSpanY) * sgY), 0, sgY - 1);
                    int gz = Mathf.Clamp((int)(((p.z - minZ) / busLen) * sgZ), 0, sgZ - 1);
                    seatRaw[(gz * sgY + gy) * sgX + gx] = 1f;
                }
            }

            // Blur 3D suave em 2 passes (3x3x3): transição C2 bem gradual sem degraus entre balaústres conectados!
            var seatField = new float[sgX * sgY * sgZ];
            var seatTemp = new float[sgX * sgY * sgZ];
            for (int gz = 0; gz < sgZ; gz++)
            for (int gy = 0; gy < sgY; gy++)
            for (int gx = 0; gx < sgX; gx++)
            {
                int centerIdx = (gz * sgY + gy) * sgX + gx;
                if (seatRaw[centerIdx] > 0.5f)
                {
                    seatTemp[centerIdx] = 0.85f;
                    continue;
                }
                float sum = 0f;
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = gz + dz;
                    if (nz < 0 || nz >= sgZ) continue;
                    int zOff = nz * sgY;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = gy + dy;
                        if (ny < 0 || ny >= sgY) continue;
                        int yzOff = (zOff + ny) * sgX;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = gx + dx;
                            if (nx < 0 || nx >= sgX) continue;
                            if (seatRaw[yzOff + nx] > 0.5f)
                            {
                                int manhattan = Mathf.Abs(dx) + Mathf.Abs(dy) + Mathf.Abs(dz);
                                sum += manhattan == 1 ? 0.42f : (manhattan == 2 ? 0.18f : 0.06f);
                            }
                        }
                    }
                }
                seatTemp[centerIdx] = Mathf.Clamp(sum, 0f, 0.72f);
            }
            for (int gz = 0; gz < sgZ; gz++)
            for (int gy = 0; gy < sgY; gy++)
            for (int gx = 0; gx < sgX; gx++)
            {
                float acc = 0f, wSum = 0f;
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = gz + dz;
                    if (nz < 0 || nz >= sgZ) continue;
                    int zOff = nz * sgY;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = gy + dy;
                        if (ny < 0 || ny >= sgY) continue;
                        int yzOff = (zOff + ny) * sgX;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = gx + dx;
                            if (nx < 0 || nx >= sgX) continue;
                            float kw = (dx == 0 && dy == 0 && dz == 0) ? 4f : 1f;
                            acc += seatTemp[yzOff + nx] * kw;
                            wSum += kw;
                        }
                    }
                }
                seatField[(gz * sgY + gy) * sgX + gx] = Mathf.Clamp(acc / Mathf.Max(1f, wSum), 0f, 0.55f);
            }

            for (int i = 0; i < railCandidates.Count; i++)
            {
                var rc = railCandidates[i];
                if (_deformParts.Count < MaxDeformMeshes && rc.mesh.isReadable && totalDeformVerts + rc.mesh.vertexCount <= MaxTotalDeformVerts &&
                    TryBuildPinnedHandrailDeform(
                        raiz, rc.tf, rc.mf, rc.mesh, railUnion, binMinY, ceilGridY, railZBins, railCeilXBins,
                        minZ, busLen, bodyHalfWidth, seatField, sgX, sgY, sgZ, sgMinX, sgSpanX, sgMinY, sgSpanY, out var dp))
                {
                    _deformParts.Add(dp);
                    totalDeformVerts += rc.mesh.vertexCount;
                    _countRails++;
                }
            }
        }

        // Cofre do motor (base 100% cravada no chão; lado esquerdo do painel quase imóvel; cofre à direita vibrando controlado!)
        for (int i = 0; i < engineHoodCandidates.Count; i++)
        {
            var eh = engineHoodCandidates[i];
            if (_deformParts.Count < MaxDeformMeshes && eh.mesh.isReadable && totalDeformVerts + eh.mesh.vertexCount <= MaxTotalDeformVerts &&
                TryBuildEngineHoodDeform(raiz, eh.tf, eh.mf, eh.mesh, eh.busBounds, midZ, halfLen, out var dp))
            {
                _deformParts.Add(dp);
                totalDeformVerts += dp.BaseVerts.Length;
                _countEngine++;
            }
            else if (_rigidParts.Count < MaxRigidParts)
            {
                otherCandidates.Add((eh.tf, PartCategory.EngineCover, eh.busBounds, eh.name, eh.zNorm));
            }
        }

        // Chão / assoalho (subdivisão automática em X+Z -> faixa central do corredor arqueia no comprido, bordas nas paredes 0.000!)
        int floorSubdivCount = 0;
        for (int i = 0; i < floorCandidates.Count; i++)
        {
            var fc = floorCandidates[i];
            if (_deformParts.Count < MaxDeformMeshes && fc.mesh.isReadable && totalDeformVerts + fc.mesh.vertexCount <= MaxTotalDeformVerts &&
                TryBuildFloorBendDeform(raiz, fc.tf, fc.mf, fc.mesh, midZ, halfLen, bodyHalfWidth, out var dp, out bool wasSubdiv))
            {
                _deformParts.Add(dp);
                totalDeformVerts += dp.BaseVerts.Length;
                _countFloors++;
                if (wasSubdiv) floorSubdivCount++;
            }
        }
        if (_countFloors > 0)
            _log.Msg($"[Conservacao] piso arco-corredor halfW={bodyHalfWidth:F2} malhas={_countFloors} (subdivididas={floorSubdivCount}), basesCatraca={turnstileBaseCandidates.Count}");

        // Espelhos externos + braços (vetor 3D real do braço + cabeça/moldura/vidro 100% rígidos na ponta, esq e dir iguais!)
        for (int i = 0; i < extMirrorCandidates.Count; i++)
        {
            var em = extMirrorCandidates[i];
            if (_deformParts.Count < MaxDeformMeshes && em.mesh.isReadable && totalDeformVerts + em.mesh.vertexCount <= MaxTotalDeformVerts &&
                TryBuildExternalMirrorDeform(raiz, em.tf, em.mf, em.mesh, bodyHalfWidth, maxZ, hasM1, m1Bounds, hasM2, m2Bounds, out var dp))
            {
                _deformParts.Add(dp);
                totalDeformVerts += em.mesh.vertexCount;
                _countExtMirrors++;
            }
        }

        // Parachoques + ponteiras + placas + faixas refletivas (chapa rígida uniforme na face inferior!)
        for (int i = 0; i < bumperZoneCandidates.Count; i++)
        {
            var bz = bumperZoneCandidates[i];
            if (_deformParts.Count < MaxDeformMeshes && bz.mesh.isReadable && totalDeformVerts + bz.mesh.vertexCount <= MaxTotalDeformVerts &&
                TryBuildBumperZoneDeform(raiz, bz.tf, bz.mf, bz.mesh, minY, minZ, maxZ, bodyHalfWidth, out var dp))
            {
                _deformParts.Add(dp);
                totalDeformVerts += bz.mesh.vertexCount;
                _countBumpers++;
            }
        }

        // Peças rígidas (cofre, painel, para-sol fixo, acabamentos compactos)
        for (int i = 0; i < otherCandidates.Count && _rigidParts.Count < MaxRigidParts; i++)
        {
            var o = otherCandidates[i];
            Vector3 pivotBus = ComputeIdealBusPivot(o.cat, o.busBounds, o.zNorm);
            Vector3 pivotParent = o.tf.parent.InverseTransformPoint(raiz.TransformPoint(pivotBus));
            Quaternion busFromParent = Quaternion.Inverse(raiz.rotation) * o.tf.parent.rotation;
            Quaternion parentFromBus = Quaternion.Inverse(busFromParent);
            Vector3 parentScaleInv = SafeInvScale(o.tf.parent.lossyScale);

            float maxR = Mathf.Max(0.35f, o.busBounds.extents.magnitude);
            float angScale = Mathf.Clamp(0.42f / maxR, 0.10f, 1.0f);
            float seed = DeterministicSeed(o.name, o.busBounds.center);

            _rigidParts.Add(new RigidPart(o.tf, o.cat, pivotParent, parentFromBus, busFromParent, parentScaleInv, o.zNorm, angScale, seed, o.zNorm >= 0f));
            switch (o.cat)
            {
                case PartCategory.EngineCover: _countEngine++; break;
                case PartCategory.Dashboard: _countDash++; break;
                case PartCategory.SunVisor: _countVisors++; break;
                case PartCategory.InteriorTrim: _countTrim++; break;
            }
        }
    }

    static bool TryBuildPinnedSeatDeform(Transform raiz, Transform tf, MeshFilter mf, Mesh origMesh, Bounds ownBusBounds, float busMinZ, float busLen, float bodyHalfWidth, out DeformPart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        var busY = new float[n];
        var busZ = new float[n];
        var busX = new float[n];

        // Se a malha for de 1 banco ou 1 fileira (size.z < 1.8m), NÃO picotar em fatias estreitas de Z!
        // (antes, encostos inclinados cruzavam de um zBin pro vizinho sem pedestal e ficavam com peso 0 no topo, esticando!)
        bool isSingleRow = ownBusBounds.size.z < 1.80f;
        const int zBins = 10; // ~1.2m por fatia quando todos os bancos do ônibus estão mesclados num único objeto
        var binMinY = new float[zBins * 2];
        for (int b = 0; b < binMinY.Length; b++) binMinY[b] = float.MaxValue;
        float leftMinY = float.MaxValue, rightMinY = float.MaxValue;

        // Sempre separa lado ESQUERDO (x < 0) e lado DIREITO (x >= 0) do ônibus!
        // NUNCA usar ownBusBounds.center.x em pares de bancos de um único lado (ex.: X=[-1.18,-0.34]),
        // pois o pedestal fica só sob o banco do corredor enquanto o banco da janela é engastado sem pé no chão;
        // dividir no centro do par fazia o banco da janela herdar floorY 40 cm mais alto e ficar estático!
        const float midX = 0f;
        var binPedXSum = new float[zBins * 2];
        var binPedXCnt = new int[zBins * 2];
        float leftPedXSum = 0f, rightPedXSum = 0f;
        int leftPedXCnt = 0, rightPedXCnt = 0;
        float leftMaxAbsX = 0f, rightMaxAbsX = 0f;

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            busX[i] = p.x; busY[i] = p.y; busZ[i] = p.z;
            float ax = Mathf.Abs(p.x);
            if (p.x >= midX)
            {
                if (p.y < rightMinY) rightMinY = p.y;
                if (ax > rightMaxAbsX) rightMaxAbsX = ax;
            }
            else
            {
                if (p.y < leftMinY) leftMinY = p.y;
                if (ax > leftMaxAbsX) leftMaxAbsX = ax;
            }

            if (!isSingleRow)
            {
                int zb = Mathf.Clamp((int)(((p.z - busMinZ) / busLen) * zBins), 0, zBins - 1);
                int idx = zb * 2 + (p.x >= midX ? 1 : 0);
                if (p.y < binMinY[idx]) binMinY[idx] = p.y;
            }
        }

        if (leftMinY > 1e6f) leftMinY = ownBusBounds.min.y;
        if (rightMinY > 1e6f) rightMinY = ownBusBounds.min.y;

        // Para malha com o ônibus inteiro mesclado: janela deslizante com os vizinhos + teto máximo (+0.52m acima do piso global)
        // garantindo que NUNCA pegue o topo de um encosto inclinado como "chão"!
        var safeFloorY = new float[zBins * 2];
        if (!isSingleRow)
        {
            float maxPlausibleFloor = ownBusBounds.min.y + 0.52f;
            for (int side = 0; side < 2; side++)
            {
                for (int b = 0; b < zBins; b++)
                {
                    float v = binMinY[b * 2 + side];
                    if (b > 0) v = Mathf.Min(v, binMinY[(b - 1) * 2 + side]);
                    if (b < zBins - 1) v = Mathf.Min(v, binMinY[(b + 1) * 2 + side]);
                    if (v > maxPlausibleFloor) v = ownBusBounds.min.y;
                    safeFloorY[b * 2 + side] = v;
                }
            }
        }

        // Localiza a posição X real do pedestal no piso para cada lado (ex.: |x| ~ 0.41m):
        // assim o par inteiro (banco do corredor + banco da janela) sobe/desce junto sobre o pedestal como uma estrutura rígida,
        // em vez de o banco do meio subir enquanto o banco do lado fica estático/torcido!
        for (int i = 0; i < n; i++)
        {
            bool isRight = busX[i] >= midX;
            float fY;
            int idx = 0;
            if (isSingleRow)
            {
                fY = isRight ? rightMinY : leftMinY;
            }
            else
            {
                int zb = Mathf.Clamp((int)(((busZ[i] - busMinZ) / busLen) * zBins), 0, zBins - 1);
                idx = zb * 2 + (isRight ? 1 : 0);
                fY = safeFloorY[idx];
            }

            if (busY[i] <= fY + 0.16f)
            {
                if (isRight) { rightPedXSum += busX[i]; rightPedXCnt++; }
                else { leftPedXSum += busX[i]; leftPedXCnt++; }
                if (!isSingleRow)
                {
                    binPedXSum[idx] += busX[i];
                    binPedXCnt[idx]++;
                }
            }
        }

        float defaultLeftPedX = leftPedXCnt > 0 ? (leftPedXSum / leftPedXCnt) : -0.45f;
        float defaultRightPedX = rightPedXCnt > 0 ? (rightPedXSum / rightPedXCnt) : 0.45f;

        var weights = new float[n];
        var frontBlend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];
        var bendLateral = new float[n];
        var activeList = new List<int>(n / 2);
        float midZ = busMinZ + busLen * 0.5f;
        float halfLen = Mathf.Max(2f, busLen * 0.5f);

        // Cadeiras encostadas na lateral ficam ANCORADAS na parede (|x| = wallX, y = wallHingeY) e rotacionam
        // rigidamente como uma dobradiça quando o pedestal interno acompanha o arco do piso!
        // Cadeiras soltas (ex.: banco do motorista) não tocam a parede e apenas acompanham o piso sob o pedestal.
        float wallX = Mathf.Max(0.95f, bodyHalfWidth - 0.04f);
        bool leftWallMounted = leftMaxAbsX >= bodyHalfWidth - 0.25f;
        bool rightWallMounted = rightMaxAbsX >= bodyHalfWidth - 0.25f;

        for (int i = 0; i < n; i++)
        {
            bool isRight = busX[i] >= midX;
            float floorY;
            float leftPedX = defaultLeftPedX;
            float rightPedX = defaultRightPedX;
            if (isSingleRow)
            {
                floorY = isRight ? rightMinY : leftMinY;
            }
            else
            {
                int zb = Mathf.Clamp((int)(((busZ[i] - busMinZ) / busLen) * zBins), 0, zBins - 1);
                int idxL = zb * 2;
                int idxR = idxL + 1;
                floorY = safeFloorY[isRight ? idxR : idxL];
                if (binPedXCnt[idxL] > 0) leftPedX = binPedXSum[idxL] / binPedXCnt[idxL];
                if (binPedXCnt[idxR] > 0) rightPedX = binPedXSum[idxR] / binPedXCnt[idxR];
            }
            float h = busY[i] - floorY;

            // Pedestal + assento (0..36cm do piso local) = 0.000 (100% rígidos e fixos no chão!).
            // Encosto (36cm..98cm): rampa linear limpa e contínua até o topo -> ZERO esticamento no topo!
            float w = Mathf.Clamp01((h - 0.36f) / 0.62f);
            weights[i] = w;
            frontBlend[i] = Mathf.Clamp01((busZ[i] - busMinZ) / busLen);
            sideSign[i] = Mathf.Clamp(busX[i] / 0.55f, -1f, 1f);

            float zNorm = (busZ[i] - midZ) / halfLen;
            bool wallMounted = isRight ? rightWallMounted : leftWallMounted;
            float pedX = isRight ? rightPedX : leftPedX;
            float absX = Mathf.Abs(busX[i]);

            if (wallMounted)
            {
                float archPed = FloorArchProfile(pedX, bodyHalfWidth, zNorm);
                float lever = Mathf.Max(0.35f, wallX - Mathf.Abs(pedX));
                float thetaPerMeter = archPed / lever;
                float distFromWall = Mathf.Clamp(wallX - absX, 0f, wallX);
                float wallHingeY = floorY + 0.44f;
                float s = isRight ? 1f : -1f;

                // Rotação rígida de dobradiça na parede: dY = 0 na parede, dY = archPed no pedestal,
                // e leve giro angular (dX) ao redor da âncora para o par de bancos pivotar de forma natural!
                float hingeBf = thetaPerMeter * distFromWall;
                float hingeBl = s * thetaPerMeter * (busY[i] - wallHingeY) * 0.78f;

                // Em bancos traseiros inteiriços de 5 lugares que cruzam o corredor (|x| < 0.28m), suaviza para o arco central
                float tWall = Mathf.Clamp01((absX - 0.14f) / 0.16f);
                float centerBf = FloorArchProfile(busX[i], bodyHalfWidth, zNorm);
                bendFactor[i] = Mathf.Lerp(centerBf, hingeBf, tWall);
                bendLateral[i] = hingeBl * tWall;
            }
            else
            {
                bendFactor[i] = FloorArchProfile(pedX, bodyHalfWidth, zNorm);
                bendLateral[i] = 0f;
            }

            if (w > 0.002f) activeList.Add(i);
        }

        if (activeList.Count == 0) return false;
        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibSeat", DeformKind.Seat, baseVerts, weights, frontBlend, sideSign, bendFactor, activeList.ToArray(), 0.18f, null, bendLateral);
        return true;
    }

    static float FloorArchProfile(float xBus, float bodyHalfWidth, float zNorm)
    {
        // Arco do corredor ao longo do comprimento do ônibus:
        // - Laterais junto às paredes (|x| >= bodyHalfWidth - 0.04m): 0.000 (VERDE — fixo, não deforma!)
        // - Faixa central / corredor (x = 0) de ponta a ponta no comprido: +1.000 (VERMELHO — sobe em arco/barriga!)
        float xNorm = Mathf.Clamp(Mathf.Abs(xBus) / Mathf.Max(0.85f, bodyHalfWidth - 0.04f), 0f, 1f);
        float c = Mathf.Cos(xNorm * (Mathf.PI * 0.5f));
        float archX = c * c;

        // Atenua suavemente apenas nos extremos extremos (sob o painel dianteiro e parede traseira) para não abrir frestas
        float zFrontFade = Mathf.Clamp01((0.94f - zNorm) / 0.16f);
        float zRearFade = Mathf.Clamp01((zNorm - (-0.98f)) / 0.12f);
        return archX * zFrontFade * zRearFade;
    }

    static bool TryBuildEngineHoodDeform(
        Transform raiz,
        Transform tf,
        MeshFilter mf,
        Mesh origMesh,
        Bounds busBounds,
        float midZ,
        float halfLen,
        out DeformPart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        var busPos = new Vector3[n];

        // Calcula o piso local ao longo de X (12 faixas) para cravar 100% toda a base inferior no assoalho (nunca desgruda!)
        const int xBins = 12;
        var binMinY = new float[xBins];
        for (int b = 0; b < xBins; b++) binMinY[b] = float.MaxValue;
        float minX = busBounds.min.x;
        float spanX = Mathf.Max(0.25f, busBounds.size.x);

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            busPos[i] = p;
            int xb = Mathf.Clamp((int)(((p.x - minX) / spanX) * xBins), 0, xBins - 1);
            if (p.y < binMinY[xb]) binMinY[xb] = p.y;
        }
        for (int b = 0; b < xBins; b++)
            if (binMinY[b] > 1e6f) binMinY[b] = busBounds.min.y;

        // Detecta malha combinada DIANTEIRA (painel do motorista/MUX/rádio/câmbio à esquerda + cofre do motor à direita):
        // só aplica trava lateral em cofres na metade dianteira (busBounds.max.z > midZ) para não congelar metade de cofres traseiros!
        bool hasDriverDashSide = busBounds.max.z > midZ && busBounds.min.x < -0.45f && busBounds.size.x > 1.25f;

        var weights = new float[n];
        var blend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];
        var activeList = new List<int>(n / 2);

        for (int i = 0; i < n; i++)
        {
            Vector3 p = busPos[i];
            int xb = Mathf.Clamp((int)(((p.x - minX) / spanX) * xBins), 0, xBins - 1);
            float localFloorY = Mathf.Min(binMinY[xb], busBounds.min.y + 0.14f);
            float h = p.y - localFloorY;

            // Base no chão (0..10 cm) = 0.000 (soldada no assoalho -> nunca desgruda do chão!)
            float wY = Mathf.Clamp01((h - 0.10f) / 0.28f);

            float wX;
            if (hasDriverDashSide)
            {
                if (p.x <= -0.04f)
                {
                    wX = 0f; // Painel do motorista, mostradores, MUX, rádio e botões: 100% imóveis!
                }
                else
                {
                    float tRight = Mathf.Clamp01((p.x - (-0.04f)) / 0.26f);
                    wX = tRight * tRight * (3f - 2f * tRight);
                }
            }
            else
            {
                wX = 1.0f;
            }

            float w = wY * wX;
            weights[i] = w;
            blend[i] = 1f;
            sideSign[i] = p.x >= 0f ? 1f : -1f;
            // bendFactor = 0 para o cofre/painel nunca desgrudar dos botões, rádio, MUX ou parede corta-fogo!
            bendFactor[i] = 0f;
            if (w > 0.002f) activeList.Add(i);
        }

        if (activeList.Count == 0) return false;
        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibEngineHood", DeformKind.EngineHood, baseVerts, weights, blend, sideSign, bendFactor, activeList.ToArray(), 0.10f);
        return true;
    }

    static bool TryBuildFloorBendDeform(Transform raiz, Transform tf, MeshFilter mf, Mesh origMesh, float midZ, float halfLen, float bodyHalfWidth, out DeformPart part, out bool wasSubdivided)
    {
        part = null!;
        wasSubdivided = false;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;

        // Subdivide arestas longas em X (> 0.28 m) e Z (> 1.20 m) uma única vez no spawn (sem T-junctions!)
        // para a faixa central do corredor dobrar em ARCO suave enquanto as bordas laterais ficam cravadas em 0.000!
        Mesh? subdivided = TrySubdivideFloorMesh(origMesh, localToBus, maxEdgeX: 0.28f, maxEdgeZ: 1.20f, maxVerts: 14000);
        wasSubdivided = subdivided != null;
        Mesh useMesh = subdivided ?? origMesh;

        var vertsSrc = useMesh.vertices;
        if (vertsSrc == null || vertsSrc.Length < 4)
        {
            if (subdivided != null) UnityEngine.Object.Destroy(subdivided);
            return false;
        }

        int n = vertsSrc.Length;
        var baseVerts = new Vector3[n];
        vertsSrc.AsSpan().CopyTo(baseVerts);

        var weights = new float[n];
        var blend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            bendFactor[i] = FloorArchProfile(p.x, bodyHalfWidth, (p.z - midZ) / halfLen);
        }

        if (subdivided != null)
        {
            subdivided.name = origMesh.name + "_VibFloor";
            subdivided.MarkDynamic();
            ExpandBoundsMeters(subdivided, tf, 0.22f);

            var work = new Il2CppStructArray<Vector3>(n);
            baseVerts.CopyTo(work.AsSpan());

            Matrix4x4 busToLocal = tf.worldToLocalMatrix * raiz.localToWorldMatrix;
            Vector3 busRight = busToLocal.MultiplyVector(Vector3.right);
            Vector3 busUp = busToLocal.MultiplyVector(Vector3.up);
            Vector3 busFwd = busToLocal.MultiplyVector(Vector3.forward);

            mf.sharedMesh = subdivided;
            part = new DeformPart(mf, tf.GetComponent<MeshRenderer>(), origMesh, subdivided, DeformKind.Floor, baseVerts, weights, blend, sideSign, bendFactor, Array.Empty<int>(), work, busRight, busUp, busFwd);
            return true;
        }

        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibFloor", DeformKind.Floor, baseVerts, weights, blend, sideSign, bendFactor, Array.Empty<int>(), 0.22f);
        return true;
    }

    static Mesh? TrySubdivideFloorMesh(Mesh origMesh, Matrix4x4 localToBus, float maxEdgeX, float maxEdgeZ, int maxVerts)
    {
        var origVerts = origMesh.vertices;
        if (origVerts == null || origVerts.Length < 3 || origVerts.Length >= maxVerts) return null;

        int subCount = origMesh.subMeshCount;
        if (subCount <= 0) return null;

        int n0 = origVerts.Length;
        var xList = new List<float>(n0 * 2);
        var zList = new List<float>(n0 * 2);
        var vList = new List<Vector3>(n0 * 2);
        var vSpan = origVerts.AsSpan();
        for (int i = 0; i < n0; i++)
        {
            Vector3 v = vSpan[i];
            Vector3 bp = localToBus.MultiplyPoint3x4(v);
            vList.Add(v);
            xList.Add(bp.x);
            zList.Add(bp.z);
        }

        bool IsLongEdge(int a, int b) =>
            Mathf.Abs(xList[a] - xList[b]) > maxEdgeX || Mathf.Abs(zList[a] - zList[b]) > maxEdgeZ;

        var subTris = new List<int>[subCount];
        bool needsSubdiv = false;
        for (int s = 0; s < subCount; s++)
        {
            var rawT = origMesh.GetTriangles(s);
            var tList = new List<int>(rawT != null ? rawT.Length : 0);
            if (rawT != null)
            {
                var tSpan = rawT.AsSpan();
                for (int k = 0; k + 2 < tSpan.Length; k += 3)
                {
                    int i0 = tSpan[k], i1 = tSpan[k + 1], i2 = tSpan[k + 2];
                    if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= n0 || i1 >= n0 || i2 >= n0) continue;
                    tList.Add(i0); tList.Add(i1); tList.Add(i2);
                    if (!needsSubdiv && (IsLongEdge(i0, i1) || IsLongEdge(i1, i2) || IsLongEdge(i2, i0)))
                        needsSubdiv = true;
                }
            }
            subTris[s] = tList;
        }

        if (!needsSubdiv) return null;

        var origNormals = origMesh.normals;
        bool hasNormals = origNormals != null && origNormals.Length == n0;
        var nList = hasNormals ? new List<Vector3>(n0 * 2) : null;
        if (hasNormals)
        {
            var sp = origNormals!.AsSpan();
            for (int i = 0; i < n0; i++) nList!.Add(sp[i]);
        }

        var origUv = origMesh.uv;
        bool hasUv = origUv != null && origUv.Length == n0;
        var uvList = hasUv ? new List<Vector2>(n0 * 2) : null;
        if (hasUv)
        {
            var sp = origUv!.AsSpan();
            for (int i = 0; i < n0; i++) uvList!.Add(sp[i]);
        }

        var origUv2 = origMesh.uv2;
        bool hasUv2 = origUv2 != null && origUv2.Length == n0;
        var uv2List = hasUv2 ? new List<Vector2>(n0 * 2) : null;
        if (hasUv2)
        {
            var sp = origUv2!.AsSpan();
            for (int i = 0; i < n0; i++) uv2List!.Add(sp[i]);
        }

        var origTangents = origMesh.tangents;
        bool hasTangents = origTangents != null && origTangents.Length == n0;
        var tanList = hasTangents ? new List<Vector4>(n0 * 2) : null;
        if (hasTangents)
        {
            var sp = origTangents!.AsSpan();
            for (int i = 0; i < n0; i++) tanList!.Add(sp[i]);
        }

        var origColors = origMesh.colors32;
        bool hasColors = origColors != null && origColors.Length == n0;
        var colList = hasColors ? new List<Color32>(n0 * 2) : null;
        if (hasColors)
        {
            var sp = origColors!.AsSpan();
            for (int i = 0; i < n0; i++) colList!.Add(sp[i]);
        }

        // Até 5 passes de bissecção consistente por aresta (checa orçamento ANTES do passe -> ZERO T-junctions / ZERO frestas!)
        var edgeMid = new Dictionary<ulong, int>();
        var countedEdges = new HashSet<ulong>();

        int GetOrCreateMid(int a, int b)
        {
            int lo = a < b ? a : b;
            int hi = a < b ? b : a;
            ulong key = ((ulong)(uint)lo << 32) | (uint)hi;
            if (edgeMid.TryGetValue(key, out int existing)) return existing;

            int m = vList.Count;
            vList.Add((vList[a] + vList[b]) * 0.5f);
            xList.Add((xList[a] + xList[b]) * 0.5f);
            zList.Add((zList[a] + zList[b]) * 0.5f);
            if (hasNormals)
            {
                Vector3 nm = nList![a] + nList[b];
                nList.Add(nm.sqrMagnitude > 1e-6f ? nm.normalized : Vector3.up);
            }
            if (hasUv) uvList!.Add((uvList[a] + uvList[b]) * 0.5f);
            if (hasUv2) uv2List!.Add((uv2List[a] + uv2List[b]) * 0.5f);
            if (hasTangents)
            {
                Vector4 ta = tanList![a], tb = tanList[b];
                Vector3 tv = new Vector3(ta.x + tb.x, ta.y + tb.y, ta.z + tb.z);
                if (tv.sqrMagnitude > 1e-6f) tv.Normalize();
                else tv = Vector3.right;
                tanList.Add(new Vector4(tv.x, tv.y, tv.z, ta.w));
            }
            if (hasColors) colList!.Add(Color32.Lerp(colList[a], colList[b], 0.5f));

            edgeMid[key] = m;
            return m;
        }

        for (int pass = 0; pass < 5; pass++)
        {
            countedEdges.Clear();
            for (int s = 0; s < subCount; s++)
            {
                var src = subTris[s];
                for (int k = 0; k + 2 < src.Count; k += 3)
                {
                    int i0 = src[k], i1 = src[k + 1], i2 = src[k + 2];
                    if (IsLongEdge(i0, i1))
                        countedEdges.Add(((ulong)(uint)(i0 < i1 ? i0 : i1) << 32) | (uint)(i0 < i1 ? i1 : i0));
                    if (IsLongEdge(i1, i2))
                        countedEdges.Add(((ulong)(uint)(i1 < i2 ? i1 : i2) << 32) | (uint)(i1 < i2 ? i2 : i1));
                    if (IsLongEdge(i2, i0))
                        countedEdges.Add(((ulong)(uint)(i2 < i0 ? i2 : i0) << 32) | (uint)(i2 < i0 ? i0 : i2));
                }
            }
            if (countedEdges.Count == 0 || vList.Count + countedEdges.Count > maxVerts) break;

            edgeMid.Clear();
            for (int s = 0; s < subCount; s++)
            {
                var src = subTris[s];
                var dst = new List<int>(src.Count);
                for (int k = 0; k + 2 < src.Count; k += 3)
                {
                    int i0 = src[k], i1 = src[k + 1], i2 = src[k + 2];
                    bool s01 = IsLongEdge(i0, i1);
                    bool s12 = IsLongEdge(i1, i2);
                    bool s20 = IsLongEdge(i2, i0);
                    int splits = (s01 ? 1 : 0) + (s12 ? 1 : 0) + (s20 ? 1 : 0);

                    if (splits == 0)
                    {
                        dst.Add(i0); dst.Add(i1); dst.Add(i2);
                        continue;
                    }

                    if (splits == 1)
                    {
                        int a, b, c;
                        if (s01) { a = i0; b = i1; c = i2; }
                        else if (s12) { a = i1; b = i2; c = i0; }
                        else { a = i2; b = i0; c = i1; }
                        int m = GetOrCreateMid(a, b);
                        dst.Add(a); dst.Add(m); dst.Add(c);
                        dst.Add(m); dst.Add(b); dst.Add(c);
                    }
                    else if (splits == 2)
                    {
                        int a, b, c;
                        if (!s20) { a = i0; b = i1; c = i2; }
                        else if (!s01) { a = i1; b = i2; c = i0; }
                        else { a = i2; b = i0; c = i1; }
                        int mAB = GetOrCreateMid(a, b);
                        int mBC = GetOrCreateMid(b, c);
                        dst.Add(mAB); dst.Add(b); dst.Add(mBC);
                        dst.Add(a); dst.Add(mAB); dst.Add(c);
                        dst.Add(mAB); dst.Add(mBC); dst.Add(c);
                    }
                    else
                    {
                        int m01 = GetOrCreateMid(i0, i1);
                        int m12 = GetOrCreateMid(i1, i2);
                        int m20 = GetOrCreateMid(i2, i0);
                        dst.Add(i0); dst.Add(m01); dst.Add(m20);
                        dst.Add(m01); dst.Add(i1); dst.Add(m12);
                        dst.Add(m20); dst.Add(m12); dst.Add(i2);
                        dst.Add(m01); dst.Add(m12); dst.Add(m20);
                    }
                }
                subTris[s] = dst;
            }
        }

        if (vList.Count == n0) return null;

        var mesh = new Mesh();
        int finalN = vList.Count;
        var vArr = new Il2CppStructArray<Vector3>(finalN);
        var vDst = vArr.AsSpan();
        for (int i = 0; i < finalN; i++) vDst[i] = vList[i];
        mesh.vertices = vArr;

        if (hasNormals)
        {
            var nArr = new Il2CppStructArray<Vector3>(finalN);
            var nDst = nArr.AsSpan();
            for (int i = 0; i < finalN; i++) nDst[i] = nList![i];
            mesh.normals = nArr;
        }
        if (hasUv)
        {
            var uArr = new Il2CppStructArray<Vector2>(finalN);
            var uDst = uArr.AsSpan();
            for (int i = 0; i < finalN; i++) uDst[i] = uvList![i];
            mesh.uv = uArr;
        }
        if (hasUv2)
        {
            var u2Arr = new Il2CppStructArray<Vector2>(finalN);
            var u2Dst = u2Arr.AsSpan();
            for (int i = 0; i < finalN; i++) u2Dst[i] = uv2List![i];
            mesh.uv2 = u2Arr;
        }
        if (hasTangents)
        {
            var tArr = new Il2CppStructArray<Vector4>(finalN);
            var tDst = tArr.AsSpan();
            for (int i = 0; i < finalN; i++) tDst[i] = tanList![i];
            mesh.tangents = tArr;
        }
        if (hasColors)
        {
            var cArr = new Il2CppStructArray<Color32>(finalN);
            var cDst = cArr.AsSpan();
            for (int i = 0; i < finalN; i++) cDst[i] = colList![i];
            mesh.colors32 = cArr;
        }

        mesh.subMeshCount = subCount;
        for (int s = 0; s < subCount; s++)
        {
            var st = subTris[s];
            var tArr = new Il2CppStructArray<int>(st.Count);
            var tDst = tArr.AsSpan();
            for (int k = 0; k < st.Count; k++) tDst[k] = st[k];
            mesh.SetTriangles(tArr, s);
        }

        if (!hasNormals) mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    static bool IsPureButterflyTurnstile(Transform raiz, Transform tf, Mesh mesh, Bounds busBounds)
    {
        if (!mesh.isReadable) return true;
        var rawVerts = mesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return true;

        var sp = rawVerts.AsSpan();
        Matrix4x4 l2b = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        float cutY = busBounds.min.y + 0.16f;
        float minX = float.MaxValue, maxX = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        int count = 0;

        for (int i = 0; i < sp.Length; i++)
        {
            Vector3 p = l2b.MultiplyPoint3x4(sp[i]);
            if (p.y <= cutY)
            {
                if (p.x < minX) minX = p.x; if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z; if (p.z > maxZ) maxZ = p.z;
                count++;
            }
        }

        if (count < 4) return true;
        float bottomSpan = Mathf.Max(maxX - minX, maxZ - minZ);
        // Caixa quadrada no chão tem ~18-30 cm; se os 16 cm inferiores já têm > 38 cm,
        // são as alças em U da borboleta -> a malha inteira já é a borboleta!
        return bottomSpan > 0.38f;
    }

    static bool TryBuildMergedTurnstile(Transform raiz, Transform tf, MeshFilter mf, Mesh origMesh, Bounds busBounds, float zNorm, float bodyHalfWidth, out MergedTurnstilePart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        var busPos = new Vector3[n];

        float floorY = busBounds.min.y;
        float footCutY = floorY + 0.15f;
        float bMinX = float.MaxValue, bMaxX = float.MinValue;
        float bMinZ = float.MaxValue, bMaxZ = float.MinValue;
        int footCount = 0;

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            busPos[i] = p;
            if (p.y <= footCutY)
            {
                if (p.x < bMinX) bMinX = p.x; if (p.x > bMaxX) bMaxX = p.x;
                if (p.z < bMinZ) bMinZ = p.z; if (p.z > bMaxZ) bMaxZ = p.z;
                footCount++;
            }
        }

        if (footCount < 4) return false;
        float shaftX = (bMinX + bMaxX) * 0.5f;
        float shaftZ = (bMinZ + bMaxZ) * 0.5f;
        float boxTopY = floorY + Mathf.Clamp(busBounds.size.y * 0.36f, 0.26f, 0.42f);
        const float margin = 0.025f;

        var idxList = new List<int>(n);
        var boxList = new List<int>(n / 3);
        var relList = new List<Vector3>(n);
        Vector3 pivotBus = new(shaftX, boxTopY, shaftZ);

        for (int i = 0; i < n; i++)
        {
            Vector3 p = busPos[i];
            bool insideBox = p.y < boxTopY &&
                             p.x >= bMinX - margin && p.x <= bMaxX + margin &&
                             p.z >= bMinZ - margin && p.z <= bMaxZ + margin;
            if (!insideBox)
            {
                idxList.Add(i);
                relList.Add(p - pivotBus);
            }
            else
            {
                boxList.Add(i);
            }
        }

        if (idxList.Count == 0) return false;

        var clone = UnityEngine.Object.Instantiate(origMesh);
        clone.name = origMesh.name + "_VibCatraca";
        clone.MarkDynamic();
        ExpandBoundsMeters(clone, tf, 0.35f);

        var work = new Il2CppStructArray<Vector3>(n);
        baseVerts.CopyTo(work.AsSpan());

        Matrix4x4 busToLocal = tf.worldToLocalMatrix * raiz.localToWorldMatrix;
        Vector3 busUpLocal = busToLocal.MultiplyVector(Vector3.up);
        float archFactor = FloorArchProfile(pivotBus.x, bodyHalfWidth, zNorm);
        mf.sharedMesh = clone;
        part = new MergedTurnstilePart(mf, tf.GetComponent<MeshRenderer>(), origMesh, clone, baseVerts, relList.ToArray(), idxList.ToArray(), boxList.ToArray(), pivotBus, busUpLocal, busToLocal, archFactor, work);
        return true;
    }

    static bool TryBuildPinnedHandrailDeform(
        Transform raiz,
        Transform tf,
        MeshFilter mf,
        Mesh origMesh,
        Bounds railUnionBus,
        float[] binMinY,
        float[] ceilGridY,
        int railZBins,
        int railCeilXBins,
        float busMinZ,
        float busLen,
        float bodyHalfWidth,
        float[] seatField,
        int sgX,
        int sgY,
        int sgZ,
        float sgMinX,
        float sgSpanX,
        float sgMinY,
        float sgSpanY,
        out DeformPart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        float minZ = railUnionBus.min.z, spanZ = Mathf.Max(2.0f, railUnionBus.size.z);

        var weights = new float[n];
        var frontBlend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];
        var seatCoupling = new float[n];
        var activeList = new List<int>(n / 2);
        float midZ = busMinZ + busLen * 0.5f;
        float halfLen = Mathf.Max(2f, busLen * 0.5f);

        float SampleFloorY(float x, float z)
        {
            float fz = Mathf.Clamp(((z - busMinZ) / busLen) * railZBins - 0.5f, 0f, railZBins - 1.001f);
            int z0 = (int)fz;
            int z1 = Mathf.Min(railZBins - 1, z0 + 1);
            float tz = fz - z0;
            float yL = Mathf.Lerp(binMinY[z0 * 2], binMinY[z1 * 2], tz);
            float yR = Mathf.Lerp(binMinY[z0 * 2 + 1], binMinY[z1 * 2 + 1], tz);
            float tx = Mathf.Clamp01((x + 0.35f) / 0.70f);
            return Mathf.Lerp(yL, yR, tx);
        }

        float SampleCeilY(float x, float z)
        {
            float fz = Mathf.Clamp(((z - busMinZ) / busLen) * railZBins - 0.5f, 0f, railZBins - 1.001f);
            float fx = Mathf.Clamp(((x + bodyHalfWidth) / (bodyHalfWidth * 2f)) * railCeilXBins - 0.5f, 0f, railCeilXBins - 1.001f);
            int z0 = (int)fz, z1 = Mathf.Min(railZBins - 1, z0 + 1);
            int x0 = (int)fx, x1 = Mathf.Min(railCeilXBins - 1, x0 + 1);
            float tz = fz - z0, tx = fx - x0;
            float c00 = ceilGridY[z0 * railCeilXBins + x0];
            float c10 = ceilGridY[z0 * railCeilXBins + x1];
            float c01 = ceilGridY[z1 * railCeilXBins + x0];
            float c11 = ceilGridY[z1 * railCeilXBins + x1];
            return Mathf.Lerp(Mathf.Lerp(c00, c10, tx), Mathf.Lerp(c01, c11, tx), tz);
        }

        float SampleSeatField(float x, float y, float z)
        {
            float fx = Mathf.Clamp(((x - sgMinX) / sgSpanX) * sgX - 0.5f, 0f, sgX - 1.001f);
            float fy = Mathf.Clamp(((y - sgMinY) / sgSpanY) * sgY - 0.5f, 0f, sgY - 1.001f);
            float fz = Mathf.Clamp(((z - busMinZ) / busLen) * sgZ - 0.5f, 0f, sgZ - 1.001f);
            int x0 = (int)fx, x1 = Mathf.Min(sgX - 1, x0 + 1);
            int y0 = (int)fy, y1 = Mathf.Min(sgY - 1, y0 + 1);
            int z0 = (int)fz, z1 = Mathf.Min(sgZ - 1, z0 + 1);
            float tx = fx - x0, ty = fy - y0, tz = fz - z0;

            float At(int ix, int iy, int iz) => seatField[(iz * sgY + iy) * sgX + ix];
            float c00 = Mathf.Lerp(At(x0, y0, z0), At(x1, y0, z0), tx);
            float c10 = Mathf.Lerp(At(x0, y1, z0), At(x1, y1, z0), tx);
            float c01 = Mathf.Lerp(At(x0, y0, z1), At(x1, y0, z1), tx);
            float c11 = Mathf.Lerp(At(x0, y1, z1), At(x1, y1, z1), tx);
            return Mathf.Lerp(Mathf.Lerp(c00, c10, ty), Mathf.Lerp(c01, c11, ty), tz);
        }

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);

            // Campo espacial GLOBAL 100% CONTÍNUO (interpolação bilinear/trilinear, ZERO saltos discretos!):
            // tubos, abraçadeiras e CADA botoeira de parada no seu respectivo balaústre recebem exatamente o mesmo vetor!
            float localFloorY = SampleFloorY(p.x, p.z);
            float localCeilY = SampleCeilY(p.x, p.z);

            float seatRawProx = SampleSeatField(p.x, p.y, p.z);
            float seatHeightGate = Mathf.Clamp01((p.y - localFloorY - 0.34f) / 0.44f);
            float sc = seatRawProx * seatHeightGate;

            // Ancoragem suave no chão (0..11cm), teto curvo (0..18cm) e paredes laterais (0..3cm -> rampa gradual 24cm).
            // Se o balaústre está preso num banco encostado na janela (sc > 0), acompanha o encosto do banco até a janela!
            float wFloor = Mathf.Clamp01((p.y - localFloorY - 0.11f) / 0.36f);
            float wCeil = Mathf.Clamp01((localCeilY - p.y - 0.18f) / 0.38f);
            float wWall = Mathf.Clamp01((bodyHalfWidth - Mathf.Abs(p.x) - 0.03f) / 0.24f);
            float wX = Mathf.Lerp(wWall, 1.0f, sc * 0.85f);
            float tZ = Mathf.Clamp01((p.z - minZ) / spanZ);
            float wZ = Mathf.Clamp01(Mathf.Min(tZ, 1f - tZ) / 0.04f);

            float w = wFloor * wCeil * wX * wZ;

            // Flambagem do assoalho: 1.0 no chão, cai suavemente até EXATO 0.000 no terço superior perto do teto
            float spanY = Mathf.Max(0.50f, localCeilY - localFloorY);
            float tFromFloor = Mathf.Clamp01((p.y - localFloorY) / spanY);
            float floorBendMask = Mathf.Clamp01((0.70f - tFromFloor) / 0.70f);

            seatCoupling[i] = sc;
            weights[i] = w;
            frontBlend[i] = Mathf.Clamp01((p.z - busMinZ) / busLen);
            sideSign[i] = Mathf.Clamp(p.x / 0.55f, -1f, 1f);
            bendFactor[i] = FloorArchProfile(p.x, bodyHalfWidth, (p.z - midZ) / halfLen) * floorBendMask;
            if (w > 0.002f) activeList.Add(i);
        }

        if (activeList.Count == 0) return false;
        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibRail", DeformKind.Handrail, baseVerts, weights, frontBlend, sideSign, bendFactor, activeList.ToArray(), 0.18f, seatCoupling);
        return true;
    }

    static bool TryBuildExternalMirrorDeform(
        Transform raiz,
        Transform tf,
        MeshFilter mf,
        Mesh origMesh,
        float bodyHalfWidth,
        float busMaxZ,
        bool hasM1,
        Bounds m1Bounds,
        bool hasM2,
        Bounds m2Bounds,
        out DeformPart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        var weights = new float[n];
        var rightBlend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];
        var activeList = new List<int>(n / 2);

        // Caixas expandidas da CABEÇA completa de cada retrovisor (espelho + moldura inteira):
        // tudo na cabeça recebe peso 1.000 UNIFORME (treme inteiro como corpo rígido na ponta do braço!).
        // Ao longo do braço (da coluna da carroceria até a cabeça): rampa LINEAR 0 -> 1 (base 100% sólida, sem gelatina!).
        Bounds m1Head = m1Bounds;
        if (hasM1) m1Head.Expand(new Vector3(0.11f, 0.11f, 0.11f));
        Bounds m2Head = m2Bounds;
        if (hasM2) m2Head.Expand(new Vector3(0.11f, 0.11f, 0.11f));

        Vector3 m1Mount = hasM1 ? new Vector3(-bodyHalfWidth + 0.02f, m1Bounds.center.y, Mathf.Min(m1Bounds.center.z, busMaxZ - 0.06f)) : Vector3.zero;
        Vector3 m2Mount = hasM2 ? new Vector3(bodyHalfWidth - 0.02f, m2Bounds.center.y, Mathf.Min(m2Bounds.center.z, busMaxZ - 0.06f)) : Vector3.zero;
        Vector3 m1Arm = hasM1 ? (m1Bounds.center - m1Mount) : Vector3.left;
        Vector3 m2Arm = hasM2 ? (m2Bounds.center - m2Mount) : Vector3.right;
        if (m1Arm.sqrMagnitude < 0.01f) m1Arm = new Vector3(-0.22f, 0f, 0f);
        if (m2Arm.sqrMagnitude < 0.01f) m2Arm = new Vector3(0.22f, 0f, 0.15f);

        float anchorX = bodyHalfWidth - 0.02f;
        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            bool isRight = p.x >= 0f;
            float w;

            if (!isRight && hasM1)
            {
                if (m1Head.Contains(p))
                {
                    w = 1.0f; // Cabeça + moldura + vidro inteiros tremem juntos rigidamente!
                }
                else
                {
                    float t = Vector3.Dot(p - m1Mount, m1Arm) / m1Arm.sqrMagnitude;
                    w = Mathf.Clamp01((t - 0.06f) / 0.66f);
                }
            }
            else if (isRight && hasM2)
            {
                if (m2Head.Contains(p))
                {
                    w = 1.0f; // Retrovisor direito (inclusive montado à frente do para-brisa!) treme inteiro igual ao esquerdo!
                }
                else
                {
                    float t = Vector3.Dot(p - m2Mount, m2Arm) / m2Arm.sqrMagnitude;
                    w = Mathf.Clamp01((t - 0.06f) / 0.66f);
                }
            }
            else
            {
                float outX = Mathf.Max(0f, Mathf.Abs(p.x) - anchorX);
                float outZ = Mathf.Max(0f, p.z - (busMaxZ - 0.04f));
                w = Mathf.Clamp01(Mathf.Sqrt(outX * outX + outZ * outZ) / 0.18f);
            }

            weights[i] = w;
            rightBlend[i] = isRight ? 1f : 0f;
            sideSign[i] = isRight ? 1f : -1f;
            if (w > 0.002f) activeList.Add(i);
        }

        if (activeList.Count == 0) return false;
        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibMirrorExt", DeformKind.ExternalMirror, baseVerts, weights, rightBlend, sideSign, bendFactor, activeList.ToArray(), 0.15f);
        return true;
    }

    static bool TryBuildBumperZoneDeform(
        Transform raiz,
        Transform tf,
        MeshFilter mf,
        Mesh origMesh,
        float busMinY,
        float busMinZ,
        float busMaxZ,
        float bodyHalfWidth,
        out DeformPart part)
    {
        part = null!;
        var rawVerts = origMesh.vertices;
        if (rawVerts == null || rawVerts.Length < 4) return false;

        int n = rawVerts.Length;
        var baseVerts = new Vector3[n];
        rawVerts.AsSpan().CopyTo(baseVerts);

        Matrix4x4 localToBus = raiz.worldToLocalMatrix * tf.localToWorldMatrix;
        var weights = new float[n];
        var frontBlend = new float[n];
        var sideSign = new float[n];
        var bendFactor = new float[n];
        var activeList = new List<int>(n / 8);

        // CHAPA RÍGIDA SOMENTE NA FAIXA DO PARACHOQUE (abaixo da grade frontal!):
        // seamTopY = busMinY + 0.42m mantém a grade frontal 100% fixa na máscara dianteira!
        float seamTopY = busMinY + 0.42f;
        float frontSeamZ = busMaxZ - 0.85f;
        float rearSeamZ = busMinZ + 0.85f;

        for (int i = 0; i < n; i++)
        {
            Vector3 p = localToBus.MultiplyPoint3x4(baseVerts[i]);
            if (p.y > seamTopY) continue;

            float zWeight;
            float isFront;
            if (p.z > frontSeamZ)
            {
                zWeight = Mathf.Clamp01((p.z - frontSeamZ) / 0.25f);
                isFront = 1f;
            }
            else if (p.z < rearSeamZ)
            {
                zWeight = Mathf.Clamp01((rearSeamZ - p.z) / 0.25f);
                isFront = 0f;
            }
            else continue;

            // Transição curta (10cm) na linha de emenda -> toda a face do parachoque/placa/faixas move rígida (1.0)!
            float yWeight = Mathf.Clamp01((seamTopY - p.y) / 0.10f);
            float w = zWeight * yWeight;
            if (w > 0.01f)
            {
                weights[i] = w;
                frontBlend[i] = isFront;
                sideSign[i] = Mathf.Clamp(p.x / Mathf.Max(0.8f, bodyHalfWidth), -1f, 1f);
                activeList.Add(i);
            }
        }

        if (activeList.Count < 4) return false;
        part = CreateDeformPart(raiz, tf, mf, origMesh, "_VibBumperZone", DeformKind.BumperZone, baseVerts, weights, frontBlend, sideSign, bendFactor, activeList.ToArray(), 0.20f);
        return true;
    }

    static void ExpandBoundsMeters(Mesh mesh, Transform tf, float meters)
    {
        Vector3 s = tf.lossyScale;
        float minScale = Mathf.Min(Mathf.Abs(s.x), Mathf.Min(Mathf.Abs(s.y), Mathf.Abs(s.z)));
        float localPad = minScale > 0.0005f ? meters / minScale : meters;
        Bounds exp = mesh.bounds;
        exp.Expand(localPad);
        mesh.bounds = exp;
    }

    static DeformPart CreateDeformPart(
        Transform raiz,
        Transform tf,
        MeshFilter mf,
        Mesh origMesh,
        string suffix,
        DeformKind kind,
        Vector3[] baseVerts,
        float[] weights,
        float[] blendB,
        float[] sideSign,
        float[] bendFactor,
        int[] activeIndices,
        float boundsExpand,
        float[]? seatCoupling = null,
        float[]? bendLateral = null)
    {
        var clone = UnityEngine.Object.Instantiate(origMesh);
        clone.name = origMesh.name + suffix;
        clone.MarkDynamic();
        ExpandBoundsMeters(clone, tf, boundsExpand);

        var work = new Il2CppStructArray<Vector3>(baseVerts.Length);
        baseVerts.CopyTo(work.AsSpan());

        Matrix4x4 busToLocal = tf.worldToLocalMatrix * raiz.localToWorldMatrix;
        Vector3 busRight = busToLocal.MultiplyVector(Vector3.right);
        Vector3 busUp = busToLocal.MultiplyVector(Vector3.up);
        Vector3 busFwd = busToLocal.MultiplyVector(Vector3.forward);

        mf.sharedMesh = clone;
        return new DeformPart(mf, tf.GetComponent<MeshRenderer>(), origMesh, clone, kind, baseVerts, weights, blendB, sideSign, bendFactor, activeIndices, work, busRight, busUp, busFwd, seatCoupling, bendLateral);
    }

    static Bounds ComputeBusBounds(Transform raiz, Transform tf, Bounds meshBounds)
    {
        Vector3 ext = meshBounds.extents;
        Vector3 c = meshBounds.center;
        Vector3 min = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 max = new(float.MinValue, float.MinValue, float.MinValue);

        for (int dx = -1; dx <= 1; dx += 2)
        for (int dy = -1; dy <= 1; dy += 2)
        for (int dz = -1; dz <= 1; dz += 2)
        {
            Vector3 corner = new(c.x + dx * ext.x, c.y + dy * ext.y, c.z + dz * ext.z);
            Vector3 p = raiz.InverseTransformPoint(tf.TransformPoint(corner));
            if (p.x < min.x) min.x = p.x; if (p.x > max.x) max.x = p.x;
            if (p.y < min.y) min.y = p.y; if (p.y > max.y) max.y = p.y;
            if (p.z < min.z) min.z = p.z; if (p.z > max.z) max.z = p.z;
        }
        Bounds b = new();
        b.SetMinMax(min, max);
        return b;
    }

    static bool IsStopRequestButtonName(string low)
    {
        if (low.Contains("_cockpit_") || low.Contains("_tex_stop_request") || low.Contains("_click") ||
            low.Contains("player") || low.Contains("painel") || low.Contains("brake") || low.Contains("freio"))
            return false;

        return low.Contains("parada") || low.Contains("botoeira") || low.Contains("cigarra") ||
               low.Contains("campainha") || low.Contains("sinal") || low.Contains("solicita") ||
               low.Contains("stop_button") || low.Contains("stopbutton") || low.Contains("botao_stop") ||
               low.Contains("botaostop") || low.Contains("validador") ||
               (low.Contains("stop") && !low.Contains("luz") && !low.Contains("lamp") && !low.Contains("emissive"));
    }

    static bool IsExcludedName(string low)
    {
        if (low.Contains("_rdoor") || low.Contains("_ldoor") ||
            low.Contains("_wipers") || low.Contains("awip") ||
            low.Contains("_manualgear") || low.Contains("_autogear") || low.Contains("agb") ||
            low.Contains("_steering_wheel") ||
            low.Contains("_wheel_") || low.Contains("pneu") || low.Contains("calota") || low.Contains("cubo") ||
            low.Contains("_sit_") || low.Contains("_stand_") ||
            low.Contains("motorista") || low.Contains("passageiro") || low.Contains("pedestre") || low.Contains("cobrador_boneco") ||
            low.Contains("_wet_") || low.Contains("vidro") || low.Contains("glass") || low.Contains("window") || low.Contains("janela") ||
            low.Contains("tampoes") || low.Contains("tampaoabre") ||
            low.Contains("ponteiro") || low.Contains("agulha") || low.Contains("needle") ||
            low.Contains("velocim") || low.Contains("contagiro") || low.Contains("odometr") ||
            low.Contains("display") || low.Contains("letreiro") || low.Contains("itinerar") || low.Contains("letaux") ||
            low.Contains("logo") || low.Contains("emblema") || low.Contains("insignia") ||
            low.Contains("farol") || low.Contains("lanterna") || low.Contains("pisca") ||
            low.Contains("emissive") || low.Contains("_luz") || low.Contains("luz_") || low.Contains("light") || low.Contains("lamp") || low.Contains("led") ||
            low.Contains("camesp") ||
            low.Contains("_click") || low.Contains("botao") || low.Contains("button") ||
            low.Contains("tecla") || low.Contains("chave") || low.Contains("interrupt") ||
            low.Contains("maneco") || low.Contains("alavanca") || low.Contains("pedal") || low.Contains("pedais") ||
            low.Contains("_key_") || low.Contains("_cockpit_") || low.Contains("_speed_") || low.Contains("_rpm_") ||
            low.Contains("_parking_brake") || low.Contains("_btwipers") ||
            low.Contains("aseta") || low.Contains("afdm") || low.Contains("alz") || low.Contains("apt") || low.Contains("asux") || low.Contains("aem") ||
            low.Contains("sombra") || low.Contains("shadow") || low.Contains("colisor") || low.Contains("collider") ||
            low.Contains("suspensao") || low.Contains("eixo") || low.Contains("mola") || low.Contains("amortecedor"))
            return true;

        return false;
    }

    static Vector3 ComputeIdealBusPivot(PartCategory cat, Bounds b, float zNorm)
    {
        return cat switch
        {
            PartCategory.EngineCover => new Vector3(b.center.x, b.min.y, b.center.z),
            PartCategory.Dashboard => new Vector3(b.center.x, b.min.y, b.center.z),
            PartCategory.InternalMirror => new Vector3(b.center.x, b.max.y, b.center.z),
            PartCategory.SunVisor => new Vector3(b.center.x, b.max.y, b.center.z),
            PartCategory.Bumper => new Vector3(b.center.x, b.center.y + b.extents.y * 0.45f, zNorm >= 0f ? b.min.z : b.max.z),
            _ => b.center
        };
    }

    static float DeterministicSeed(string name, Vector3 pos)
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < name.Length; i++) h = h * 31 + name[i];
            h = h * 31 + Mathf.RoundToInt(pos.x * 100f);
            h = h * 31 + Mathf.RoundToInt(pos.z * 100f);
            return ((uint)h % 997u) / 997f;
        }
    }

    // -------------------- Física: Osciladores analíticos secos e estáveis em qualquer FPS --------------------
    void StepPhysics(MEPControlesBus bus, float dt)
    {
        float w = Wear;
        float g = Intensity;
        float loose = Mathf.Lerp(0.12f, 1.0f, w * w * 0.60f + w * 0.40f);
        float idleMount = Mathf.Lerp(0.06f, 1.0f, Mathf.Pow(w, 1.45f));

        _outWearLoose = loose;
        _outIdleMount = idleMount;
        _outIntensity = g;
        _outActive = true;

        bool hasNewFixed = _fixedSamples > 0;
        float fixedScale = 1f;
        float frontDelta = 0f, frontBump = 0f, rearBump = 0f, diagTwistVel = 0f, longG = 0f, roadInst = 0f;
        float diagTwist = _fixedDiagTwist;
        float latG = _fixedLatG;
        if (hasNewFixed)
        {
            fixedScale = Mathf.Min(1.55f, Mathf.Sqrt(_fixedSamples));
            frontDelta = _fixedFrontDelta * fixedScale;
            frontBump = _fixedFrontBump * fixedScale;
            rearBump = _fixedRearBump * fixedScale;
            diagTwistVel = _fixedDiagTwistVel * fixedScale;
            longG = _fixedLongG;
            roadInst = _fixedRoadShock;
            _fixedFrontDelta = _fixedFrontBump = _fixedRearBump = _fixedDiagTwistVel = _fixedLongG = _fixedRoadShock = 0f;
            _fixedSamples = 0;
        }

        float speedKmh = Mathf.Abs(Veiculo.VelocidadeKmh);
        float moveGate = Mathf.Clamp01((speedKmh - 0.5f) / 3.0f);

        // Mantém _roadEnergy independente de FPS (não zera nos quadros entre FixedUpdates acima de 50 FPS!)
        if (!_fixedAnyGrounded || moveGate <= 0.01f)
            _lastFixedRoadTarget = 0f;
        else if (hasNewFixed)
            _lastFixedRoadTarget = Mathf.Clamp01(roadInst * 0.55f) * moveGate;

        _roadEnergy = Mathf.Lerp(_roadEnergy, _lastFixedRoadTarget, Mathf.Clamp01(dt * (_lastFixedRoadTarget > _roadEnergy ? 14f : 5f)));
        if (moveGate > 0.01f)
        {
            _roadPhase += dt * (11f + Mathf.Min(speedKmh, 90f) * 0.36f);
            if (_roadPhase > 6283f) _roadPhase -= 6283f;
        }

        bool engineOn = Veiculo.Motor.Ligado;
        float rpm = Veiculo.Motor.Rpm > 1f ? Veiculo.Motor.Rpm : bus.busRPM;
        float idleRpm = Veiculo.Motor.RpmLenta > 350f ? Veiculo.Motor.RpmLenta : 650f;
        float load = Mathf.Clamp01(Veiculo.Motor.Carga);

        if (engineOn && !_prevEngineOn) _crankShudder = 1.0f;
        _prevEngineOn = engineOn;
        if (_crankShudder > 0.001f) _crankShudder *= Mathf.Exp(-2.6f * dt);
        else _crankShudder = 0f;

        float engHigh = 0f;
        float engSub = 0f;
        if (engineOn || rpm > 120f)
        {
            float effRpm = Mathf.Clamp(rpm, 180f, 3200f);
            float hz1 = Mathf.Clamp((effRpm / 60f) * 1.50f, 8f, 35f);
            float hz2 = Mathf.Clamp((effRpm / 60f) * 0.62f, 4f, 16f);

            _engPhase1 += hz1 * 6.283185f * dt;
            _engPhase2 += hz2 * 6.283185f * dt;
            if (_engPhase1 > 6283f) _engPhase1 -= 6283f;
            if (_engPhase2 > 6283f) _engPhase2 -= 6283f;

            float distIdle = Mathf.Abs(effRpm - idleRpm) / 360f;
            float idleResonance = Mathf.Exp(-distIdle * distIdle * 1.35f);
            float lugging = (effRpm < idleRpm * 1.75f) ? load * 0.48f : load * 0.16f;
            float baseHum = 0.14f + 0.10f * Mathf.Clamp01((effRpm - 1800f) / 1000f);
            float engEnv = Mathf.Clamp(baseHum + idleResonance * 0.84f + lugging + _crankShudder * 1.40f, 0f, 2.2f);

            engHigh = Mathf.Sin(_engPhase1) * engEnv;
            engSub = (Mathf.Sin(_engPhase2) * 0.72f + Mathf.Sin(_engPhase2 * 1.53f + 0.8f) * 0.28f) * engEnv;
        }
        _outEngineHigh = engHigh;
        _outEngineSub = engSub;

        // Atualiza esforços globais (curva e frenagem/aceleração) ANTES dos osciladores dependentes!
        float latEffort = Mathf.Clamp(latG * 2.0f, -1.8f, 1.8f);
        _latLoadOsc.Step(latEffort, 0f, 11f, Mathf.Lerp(0.72f, 0.40f, w), dt, 2.0f);
        _outLatLoad = _latLoadOsc.Pos;

        float longImp = hasNewFixed ? (longG * 13f * 0.48f) : 0f;
        _longPitchOsc.Step(0f, longImp, 13f, Mathf.Lerp(0.65f, 0.34f, w), dt, 1.6f);

        // Encostos dos bancos (no modo Sucata ficam bem mais soltos e flexíveis pra frente/trás!)
        float seatOmega = Mathf.Lerp(22f, 11.0f, w);
        float seatZeta = Mathf.Lerp(0.52f, 0.15f, w);
        float seatFImp = hasNewFixed ? ((frontBump * 0.78f + longG * 0.65f) * seatOmega) : 0f;
        float seatRImp = hasNewFixed ? ((rearBump * 0.78f + longG * 0.65f) * seatOmega) : 0f;
        _seatBackFrontOsc.Step(_longPitchOsc.Pos * 0.55f, seatFImp, seatOmega, seatZeta, dt, 3.2f);
        _seatBackRearOsc.Step(_longPitchOsc.Pos * 0.55f, seatRImp, seatOmega * 0.94f, seatZeta, dt, 3.2f);

        // Detecção exata de quando o passageiro VOLTA A ANDAR através da catraca:
        // No PBSU (Passageiros.FinalizaPassadaNaCatraca):
        //   1) Passageiro para (podeAndarAgora=false), toca validador e aguarda Random.Range(0.3f, 3.0f)s parado.
        //   2) Ao liberar, podeAndarAgora volta para TRUE, chama TocaSom(ASsomCatraca) e liga podeAnimarCatracaATU1!
        //   3) ~0.14s depois o passageiro encosta na barra e empurra 90° em ~0.82s acompanhando o passo!
        if (_countTurnstiles > 0)
        {
            if (_catracaScript != null && !_catracaScript.WasCollected)
            {
                try
                {
                    var pax = _catracaScript.passageiroNaCatraca;
                    IntPtr ptr = (pax != null && !pax.WasCollected) ? pax.Pointer : IntPtr.Zero;
                    bool walkingNow = false;
                    if (ptr != IntPtr.Zero)
                    {
                        var andante = pax!.scriptAndante;
                        walkingNow = andante != null && !andante.WasCollected && andante.podeAndarAgora;
                    }

                    if (ptr != _lastCatracaPaxPtr)
                    {
                        _lastCatracaPaxPtr = ptr;
                        _lastCatracaPaxWalking = walkingNow;
                        _lastCatracaPaxSpun = false;
                    }
                    else if (ptr != IntPtr.Zero && !_lastCatracaPaxSpun)
                    {
                        // Momento EXATO do State 2: passageiro saiu da pausa de pagamento e começou a andar!
                        if (!_lastCatracaPaxWalking && walkingNow)
                        {
                            _lastCatracaPaxSpun = true;
                            ScheduleTurnstileSpin(bus, "Catraca.podeAndarAgora", 0.14f);
                        }
                        _lastCatracaPaxWalking = walkingNow;
                    }
                }
                catch { }
            }

            // Flag nativa do State 2 (podeAnimarCatracaATU1 vira true exatamente junto com TocaSom(ASsomCatraca) e podeAndarAgora=true)
            bool podeAnimAtu1 = bus.podeAnimarCatracaATU1;
            if (podeAnimAtu1 && !_prevPodeAnimarCatracaAtu1)
            {
                ScheduleTurnstileSpin(bus, "podeAnimarCatracaATU1", 0.14f);
                try { bus.podeAnimarCatracaATU1 = false; } catch { }
            }
            _prevPodeAnimarCatracaAtu1 = podeAnimAtu1;

            // Rede de segurança (para mods sem som de catraca e sem script Catraca funcional):
            // se o contador subir, arma um timer reserva de 1.8s; se TocaSom(ASsomCatraca) ou podeAndarAgora disparar antes, ele é cancelado!
            float nowUnscaled = Time.unscaledTime;
            if (_lastCatracaCount >= 0)
            {
                int curCat = bus.qtdeCatracadosSessao;
                if (curCat > _lastCatracaCount)
                {
                    _lastCatracaCount = curCat;
                    if (nowUnscaled - _lastTurnstilePaidAt > 0.45f)
                        _fallbackCatracaSpinAt = nowUnscaled + 1.80f;
                }
                else if (curCat < _lastCatracaCount)
                {
                    _lastCatracaCount = curCat;
                }
            }

            if (_lastCatracaTotal >= 0)
            {
                int curTot = bus.qtdeCatracadosEsteBusTotal;
                if (curTot > _lastCatracaTotal)
                {
                    _lastCatracaTotal = curTot;
                    if (nowUnscaled - _lastTurnstilePaidAt > 0.45f && _fallbackCatracaSpinAt < 0f)
                        _fallbackCatracaSpinAt = nowUnscaled + 1.80f;
                }
                else if (curTot < _lastCatracaTotal)
                {
                    _lastCatracaTotal = curTot;
                }
            }

            if (_fallbackCatracaSpinAt > 0f && nowUnscaled >= _fallbackCatracaSpinAt)
            {
                _fallbackCatracaSpinAt = -1f;
                ScheduleTurnstileSpin(bus, "qtdeCatracadosFallback", 0f);
            }

            // Dispara giros agendados assim que o atraso de contato (0.14s) vence
            for (int i = _pendingTurnstileSpins.Count - 1; i >= 0; i--)
            {
                if (nowUnscaled >= _pendingTurnstileSpins[i])
                {
                    _pendingTurnstileSpins.RemoveAt(i);
                    float curGoal = _turnstileRampActive ? _turnstileRampEnd : _turnstileSpinTarget;
                    _turnstileRampStart = _turnstileSpinTarget;
                    _turnstileRampEnd = curGoal + 90f * _turnstileSpinDir;
                    _turnstileRampElapsed = 0f;
                    _turnstileRampActive = true;
                }
            }
        }

        // Avança a rampa suave (~0.82s) acompanhando o passo do passageiro empurrando a haste pesada de ferro
        const float spinRampDuration = 0.82f;
        if (_turnstileRampActive)
        {
            _turnstileRampElapsed += dt;
            float u = Mathf.Clamp01(_turnstileRampElapsed / spinRampDuration);
            float smooth = u * u * (3f - 2f * u);
            _turnstileSpinTarget = Mathf.Lerp(_turnstileRampStart, _turnstileRampEnd, smooth);
            if (u >= 1f)
            {
                _turnstileSpinTarget = _turnstileRampEnd;
                _turnstileRampActive = false;
            }
        }

        // Física analítica exata com leve travinha mecânica no batente de 90° (estável em qualquer FPS!)
        if (_turnstileRampActive || Mathf.Abs(_turnstileSpinTarget - _turnstileSpinAngle) > 0.02f || Mathf.Abs(_turnstileSpinVel) > 0.05f)
        {
            const float spinOmega = 11.5f;
            const float spinZeta = 0.68f;
            float wd = spinOmega * Mathf.Sqrt(1f - spinZeta * spinZeta);
            float a = spinZeta * spinOmega;
            float x0 = _turnstileSpinAngle - _turnstileSpinTarget;
            float v0 = _turnstileSpinVel;
            float decay = Mathf.Exp(-a * dt);
            float cos = Mathf.Cos(wd * dt);
            float sin = Mathf.Sin(wd * dt);
            float b = (v0 + a * x0) / wd;
            _turnstileSpinAngle = _turnstileSpinTarget + decay * (x0 * cos + b * sin);
            _turnstileSpinVel = decay * ((b * wd - a * x0) * cos - (x0 * wd + a * b) * sin);

            if (!_turnstileRampActive && Mathf.Abs(_turnstileSpinTarget - _turnstileSpinAngle) < 0.05f && Mathf.Abs(_turnstileSpinVel) < 0.2f)
            {
                _turnstileSpinTarget = Mathf.Repeat(_turnstileSpinTarget, 360f);
                _turnstileSpinAngle = _turnstileSpinTarget;
                _turnstileSpinVel = 0f;
            }
        }

        // Catraca "joão-bobo" em cima da caixa quadrada fixa: frouxa e bem viva em Sucata!
        float turnOmega = Mathf.Lerp(21f, 9.5f, w);
        float turnZeta = Mathf.Lerp(0.50f, 0.12f, w);
        float turnLatImp = hasNewFixed ? ((frontDelta * 0.78f + frontBump * 0.42f) * turnOmega) : 0f;
        float turnFwdImp = hasNewFixed ? ((frontBump * 0.55f + longG * 0.60f) * turnOmega) : 0f;
        _turnstileLatOsc.Step(-_latLoadOsc.Pos * 1.15f, turnLatImp, turnOmega, turnZeta, dt, 3.4f);
        _turnstileFwdOsc.Step(_longPitchOsc.Pos * 0.65f, turnFwdImp, turnOmega * 1.08f, turnZeta * 1.15f, dt, 2.8f);

        // Volante e coluna
        float steerOmega = Mathf.Lerp(26f, 16.5f, w);
        float steerZeta = Mathf.Lerp(0.58f, 0.26f, w);
        float shimmy = Mathf.Sin(_roadPhase * 1.3f) * _roadEnergy * Mathf.Clamp01(speedKmh / 35f) * (0.25f + 0.75f * w);
        float steerImp = hasNewFixed ? (frontDelta * steerOmega * 0.55f) : 0f;
        _steerKickOsc.Step(shimmy * 0.30f + _latLoadOsc.Pos * 0.18f, steerImp, steerOmega, steerZeta, dt, 2.8f);

        float colOmega = Mathf.Lerp(28f, 18.5f, w);
        float colZeta = Mathf.Lerp(0.58f, 0.28f, w);
        float colPitchImp = hasNewFixed ? ((frontBump * 0.50f + longG * 0.30f) * colOmega) : 0f;
        float colYawImp = hasNewFixed ? ((frontDelta * 0.42f) * colOmega) : 0f;
        _colPitchOsc.Step(0f, colPitchImp, colOmega, colZeta, dt, 2.0f);
        _colYawOsc.Step(_latLoadOsc.Pos * 0.28f, colYawImp, colOmega * 0.92f, colZeta, dt, 1.8f);

        // Bancos / estrutura: mais secos e rígidos (omega alto -> tremor metálico natural, nunca gelatina!)
        float bumpOmega = Mathf.Lerp(30f, 19.5f, w);
        float bumpZeta = Mathf.Lerp(0.58f, 0.30f, w);
        float fBumpImp = hasNewFixed ? (frontBump * bumpOmega * 0.52f) : 0f;
        float rBumpImp = hasNewFixed ? (rearBump * bumpOmega * 0.52f) : 0f;
        _frontBumpOsc.Step(0f, fBumpImp, bumpOmega, bumpZeta, dt, 2.4f);
        _rearBumpOsc.Step(0f, rBumpImp, bumpOmega * 0.95f, bumpZeta, dt, 2.4f);

        // Torção estrutural (contida)
        float torsOmega = Mathf.Lerp(24f, 16f, w);
        float torsZeta = Mathf.Lerp(0.62f, 0.34f, w);
        float torsTarget = Mathf.Clamp(diagTwist * 0.70f + _latLoadOsc.Pos * 0.45f, -1.4f, 1.4f);
        float torsImp = hasNewFixed ? ((diagTwistVel * 0.12f + frontDelta * 0.24f) * torsOmega) : 0f;
        _torsionOsc.Step(torsTarget, torsImp, torsOmega, torsZeta, dt, 2.0f);

        // Portas
        float doorOmega = Mathf.Lerp(34f, 21f, w);
        float doorZeta = Mathf.Lerp(0.50f, 0.22f, w);
        float doorImp = hasNewFixed ? ((frontBump * 0.40f + rearBump * 0.40f + Mathf.Abs(frontDelta) * 0.25f) * doorOmega) : 0f;
        _doorRattleOsc.Step(0f, doorImp, doorOmega, doorZeta, dt, 2.4f);

        // Retrovisores externos (vibração mais fraca, seca e RÁPIDA na ponta do braço!)
        float mirOmega = Mathf.Lerp(56f, 40f, w);
        float mirZeta = Mathf.Lerp(0.46f, 0.22f, w);
        float mlImp = hasNewFixed ? ((frontBump * 0.42f + frontDelta * 0.36f - longG * 0.22f) * mirOmega) : 0f;
        float mrImp = hasNewFixed ? ((frontBump * 0.42f - frontDelta * 0.36f - longG * 0.22f) * mirOmega) : 0f;
        _mirrorLeftOsc.Step(_latLoadOsc.Pos * 0.14f, mlImp, mirOmega, mirZeta, dt, 2.0f);
        _mirrorRightOsc.Step(_latLoadOsc.Pos * 0.14f, mrImp, mirOmega * 0.95f, mirZeta, dt, 2.0f);

        // Para-sol (pendurado no suporte superior -> batida curta em buracos)
        float visOmega = Mathf.Lerp(28f, 18f, w);
        float visZeta = Mathf.Lerp(0.52f, 0.24f, w);
        float visImp = hasNewFixed ? ((frontBump * 0.65f - longG * 0.45f) * visOmega) : 0f;
        _visorOsc.Step(0f, visImp, visOmega, visZeta, dt, 2.4f);

        // Parachoques (fibra/plástico frouxo em Sucata — mais seco que antes, nada de gelatina!)
        float bmpOmega = Mathf.Lerp(26f, 16.5f, w);
        float bmpZeta = Mathf.Lerp(0.52f, 0.24f, w);
        float bfImp = hasNewFixed ? ((frontBump * 0.68f + frontDelta * 0.35f - longG * 0.48f) * bmpOmega) : 0f;
        float brImp = hasNewFixed ? ((rearBump * 0.68f + longG * 0.48f) * bmpOmega) : 0f;
        _bumperFrontOsc.Step(_latLoadOsc.Pos * 0.22f, bfImp, bmpOmega, bmpZeta, dt, 2.6f);
        _bumperRearOsc.Step(_latLoadOsc.Pos * 0.22f, brImp, bmpOmega * 0.92f, bmpZeta, dt, 2.6f);

        // Folga no terminal/trambulador do câmbio nas ondulações, buracos e reação de torque
        float gearOmega = Mathf.Lerp(23f, 12.5f, w);
        float gearZeta = Mathf.Lerp(0.48f, 0.16f, w);
        float gearFwdImp = hasNewFixed ? ((frontBump * 0.85f + longG * 0.75f) * gearOmega) : 0f;
        float gearLatImp = hasNewFixed ? ((frontDelta * 0.80f + frontBump * 0.30f) * gearOmega) : 0f;
        _gearLinkFwdOsc.Step(_longPitchOsc.Pos * 0.35f + load * 0.25f, gearFwdImp, gearOmega, gearZeta, dt, 3.0f);
        _gearLinkLatOsc.Step(_latLoadOsc.Pos * 0.35f, gearLatImp, gearOmega * 0.92f, gearZeta, dt, 2.8f);

        // Flambagem em arco do piso/chassi (chapa de aço dura: SOMENTE PARA CIMA em impactos verticais, sem rebote negativo nem pitch de freio!)
        float bendOmega = Mathf.Lerp(26f, 18.5f, w);
        float bendZeta = Mathf.Lerp(0.92f, 0.78f, w);
        float bendImp = 0f;
        if (hasNewFixed)
        {
            // Apenas compressão vertical da suspensão (lombada/buraco) empurra o arco do piso PRA CIMA (sempre >= 0!)
            float vertHit = Mathf.Max(0f, frontBump) + Mathf.Max(0f, rearBump) + Mathf.Abs(frontBump + rearBump) * 0.22f;
            float resist = Mathf.Lerp(0.28f, 0.11f, w);
            if (vertHit > resist)
            {
                bendImp = (vertHit - resist) * 0.42f * bendOmega;
            }
        }
        _chassisBendOsc.Step(0f, bendImp, bendOmega, bendZeta, dt, 1.85f);
        if (_chassisBendOsc.Pos < 0f)
        {
            _chassisBendOsc.Pos = 0f;
            if (_chassisBendOsc.Vel < 0f) _chassisBendOsc.Vel = 0f;
        }

        // Gaiola de balaústres e junções: tubos de aço rígidos e contidos (amplitude baixa -> ZERO atravessamento em conexões!)
        float railOmega = Mathf.Lerp(30f, 18.5f, w);
        float railZeta = Mathf.Lerp(0.58f, 0.30f, w);
        float railLatImp = hasNewFixed ? ((frontDelta * 0.52f + diagTwistVel * 0.16f) * railOmega) : 0f;
        float railFwdImp = hasNewFixed ? (((frontBump + rearBump) * 0.35f + longG * 0.42f) * railOmega) : 0f;
        _railCageLatOsc.Step(-_latLoadOsc.Pos * 0.50f, railLatImp, railOmega, railZeta, dt, 2.0f);
        _railCageFwdOsc.Step(_longPitchOsc.Pos * 0.35f, railFwdImp, railOmega * 0.94f, railZeta, dt, 2.0f);

        _outTorsionDeg = _torsionOsc.Pos * Mathf.Lerp(0.05f, 0.55f, w * w * 0.6f + w * 0.4f) * g;
    }

    // -------------------- Aplicação nos Transforms e Malhas Rígidas --------------------
    void ApplyAllVisuals()
    {
        float w = Wear;
        float g = _outIntensity;
        float loose = _outWearLoose;
        float idle = _outIdleMount;
        float engHigh = _outEngineHigh;
        float engSub = _outEngineSub;

        // 1. Balanço rígido da coluna na base inferior (ZERO roll pra nunca parecer torto!)
        float colPitchDeg = (_colPitchOsc.Pos * 0.72f + engSub * 0.32f * idle) * 0.95f * loose * g;
        float colYawDeg = (_colYawOsc.Pos * 0.65f + _steerKickOsc.Pos * 0.12f + engHigh * 0.16f * idle) * 0.78f * loose * g;
        colPitchDeg = Mathf.Clamp(colPitchDeg, -1.35f, 1.35f);
        colYawDeg = Mathf.Clamp(colYawDeg, -1.10f, 1.10f);

        if (_steeringEnabled.Value)
            ApplySteeringWheelOnColumnBase(colPitchDeg, colYawDeg, loose, idle, g, engHigh, engSub);
        else if (_wheelModifiedThisFrame)
            RestoreSteeringWheel();

        // Flambagem em ARCO do corredor central ao longo do comprimento do ônibus (SOMENTE PRA CIMA >= 0.000!):
        // bordas laterais nas paredes = 0.000; faixa central do corredor sobe em arco com resistência de chapa de aço dura!
        float bendWear = Mathf.Clamp01((w - 0.54f) / 0.46f);
        float staticArch = 0.0050f * Mathf.Clamp01((w - 0.74f) / 0.26f) * Mathf.Min(g, 1.35f);
        float dynArch = Mathf.Max(0f, _chassisBendOsc.Pos) * 0.0115f * bendWear * g;
        float bendAmpMeters = _bodyFlexEnabled.Value && bendWear > 0.01f
            ? Mathf.Clamp(staticArch + dynArch, 0f, 0.020f)
            : 0f;

        // 2. Malhas ancoradas com cinemática linear rígida + flambagem acompanhada por chão, bancos e balaústres!
        ApplyAnchoredDeforms(w, loose, idle, g, engHigh, engSub, bendAmpMeters);

        // 3. Peças rígidas
        bool steerOn = _steeringEnabled.Value;
        bool intOn = _interiorEnabled.Value;
        bool flexOn = _bodyFlexEnabled.Value;

        Quaternion colRotBus = Quaternion.Euler(colPitchDeg, colYawDeg, 0f);
        _lastColRotBus = steerOn ? colRotBus : Quaternion.identity;
        GetSunVisorVibration(out Vector3 visorEuler);
        Quaternion visorRotBus = Quaternion.Euler(visorEuler);

        // Rotação rígida completa da borboleta da catraca: balanço joão-bobo + giro de 90° ao pagar!
        float turnIdleLatDeg = Mathf.Clamp01((w - 0.52f) / 0.48f) * 0.45f * g * (engHigh * 0.55f + engSub * 0.45f);
        float turnIdleFwdDeg = Mathf.Clamp01((w - 0.60f) / 0.40f) * 0.25f * g * engSub;
        float turnRollDeg = intOn ? Mathf.Clamp(-(_turnstileLatOsc.Pos * 1.45f * loose * g + turnIdleLatDeg), -3.8f, 3.8f) : 0f;
        float turnPitchDeg = intOn ? Mathf.Clamp(_turnstileFwdOsc.Pos * 0.78f * loose * g + turnIdleFwdDeg, -2.0f, 2.0f) : 0f;
        Quaternion turnstileRotBus = Quaternion.Euler(turnPitchDeg, _turnstileSpinAngle, turnRollDeg);

        bool turnstileSpinning = _turnstileRampActive ||
                                 Mathf.Abs(_turnstileSpinTarget - _turnstileSpinAngle) > 0.02f ||
                                 Mathf.Abs(_turnstileSpinVel) > 0.05f ||
                                 Mathf.Abs(_turnstileSpinAngle) > 0.05f;
        bool hasFloorBend = flexOn && Mathf.Abs(bendAmpMeters) > 0.00025f;
        for (int i = 0; i < _mergedTurnstiles.Count; i++)
        {
            var mt = _mergedTurnstiles[i];
            if (intOn || turnstileSpinning || hasFloorBend)
                mt.ApplyRotationBus(turnstileRotBus, bendAmpMeters * mt.ArchFactor);
            else
                mt.ResetToRest();
        }

        for (int i = 0; i < _rigidParts.Count; i++)
        {
            var p = _rigidParts[i];
            if (p.Transform == null || p.Transform.WasCollected) continue;

            bool active = p.Category switch
            {
                PartCategory.SteeringColumn => steerOn,
                PartCategory.TurnstileButterfly => intOn || turnstileSpinning || hasFloorBend,
                PartCategory.TurnstileBase => hasFloorBend,
                PartCategory.SeatRigid => intOn || hasFloorBend,
                PartCategory.EngineCover or PartCategory.Dashboard or PartCategory.InternalMirror or PartCategory.SunVisor => intOn,
                PartCategory.InteriorTrim => flexOn,
                _ => false
            };

            if (!active)
            {
                if (p.HasApplied) p.Restore();
                continue;
            }

            float partBendY = bendAmpMeters * p.ArchFactor;

            if (p.Category == PartCategory.SteeringColumn)
            {
                p.ApplyBusSpace(colRotBus, Vector3.zero);
                continue;
            }

            if (p.Category == PartCategory.TurnstileButterfly)
            {
                // lockBasePose = true -> garante que giro de 90° e acompanhamento do piso nunca sejam travados por catracaATU1!
                p.ApplyBusSpace(turnstileRotBus, new Vector3(0f, partBendY, 0f), lockBasePose: true);
                continue;
            }

            if (p.Category == PartCategory.TurnstileBase)
            {
                // Caixa quadrada de base da catraca: sobe/desce exatamente junto com o arco do piso!
                p.ApplyBusSpace(Quaternion.identity, new Vector3(0f, partBendY, 0f));
                continue;
            }

            if (p.Category == PartCategory.SunVisor)
            {
                p.ApplyBusSpace(visorRotBus, Vector3.zero);
                continue;
            }

            float bump = Mathf.Lerp(_rearBumpOsc.Pos, _frontBumpOsc.Pos, (p.ZNorm + 1f) * 0.5f);
            float angScale = p.SizeAngleScale;
            float twistDeg = flexOn ? (_outTorsionDeg * p.ZNorm * angScale) : 0f;
            float roadMicro = Mathf.Sin(_roadPhase + p.Seed * 6.283f) * _roadEnergy;

            Vector3 rotDeg = Vector3.zero;
            Vector3 posOff = new(0f, partBendY, 0f);

            switch (p.Category)
            {
                case PartCategory.SeatRigid:
                {
                    float sRot = loose * g * angScale;
                    float pitch = (bump * 0.65f + _longPitchOsc.Pos * 0.42f) * 0.72f * sRot;
                    float roll = (twistDeg * 0.40f - _outLatLoad * 0.50f * sRot + roadMicro * 0.18f * sRot);
                    rotDeg = new Vector3(Mathf.Clamp(pitch, -1.0f, 1.0f), 0f, Mathf.Clamp(roll, -0.9f, 0.9f));
                    break;
                }

                case PartCategory.EngineCover:
                {
                    // Fallback rígido (caso alguma malha de cofre não seja readable): quase nada na lenta, reage nas pancadas, sem levantar!
                    float sRot = loose * g * Mathf.Max(0.18f, angScale);
                    float engAmp = idle * g * (0.35f + 0.65f * loose);
                    float pitch = (bump * 0.42f + engSub * 0.09f * engAmp + engHigh * 0.08f * engAmp) * 0.45f * sRot;
                    float roll = (engHigh * 0.09f * engAmp + _steerKickOsc.Pos * 0.14f) * Mathf.Max(0.18f, angScale);
                    rotDeg = new Vector3(
                        Mathf.Clamp(pitch, -0.35f, 0.35f),
                        0f,
                        Mathf.Clamp(roll, -0.30f, 0.30f));
                    posOff = Vector3.zero;
                    break;
                }

                case PartCategory.Dashboard:
                {
                    // Painel nunca se desloca para nunca desalinhar botões/mostradores/rádio/MUX
                    posOff = Vector3.zero;
                    break;
                }

                case PartCategory.InternalMirror:
                {
                    // Moldura + vidro no MESMO pivô superior unificado -> tremor mais fraco e rápido!
                    float s = loose * g;
                    float pitch = (_mirrorLeftOsc.Pos * 0.48f + _longPitchOsc.Pos * 0.28f + engHigh * 0.52f * idle) * 0.65f * s;
                    float yaw = (_steerKickOsc.Pos * 0.16f - _outLatLoad * 0.25f + engHigh * 0.28f * idle) * 0.50f * s;
                    float roll = -_outLatLoad * 0.26f * s + engHigh * 0.24f * idle * s;
                    rotDeg = new Vector3(Mathf.Clamp(pitch, -1.05f, 1.05f), Mathf.Clamp(yaw, -0.75f, 0.75f), Mathf.Clamp(roll, -0.75f, 0.75f));
                    break;
                }

                case PartCategory.InteriorTrim:
                {
                    float sRot = loose * g * angScale;
                    float roll = twistDeg * 0.42f;
                    float pitch = bump * 0.28f * sRot;
                    rotDeg = new Vector3(Mathf.Clamp(pitch, -0.35f, 0.35f), 0f, Mathf.Clamp(roll, -0.40f, 0.40f));
                    break;
                }
            }

            p.ApplyBusSpace(Quaternion.Euler(rotDeg), posOff);
        }
    }

    void ApplyAnchoredDeforms(float w, float loose, float idle, float g, float engHigh, float engSub, float bendAmpMeters)
    {
        if (_deformParts.Count == 0) return;

        bool seatOn = _interiorEnabled.Value;
        bool railOn = _bodyFlexEnabled.Value;
        bool bmpOn = _bumpersEnabled.Value;

        // 1. Bancos: pedestal e assento 100% rígidos (acompanhando a flambagem do chão!); ENCOSTO flexiona bem solto pra frente/trás!
        float seatIdleAmp = Mathf.Clamp01((w - 0.55f) / 0.45f) * 0.0038f * g * (engSub * 0.70f + engHigh * 0.30f);
        float seatFwdScale = 0.0115f * loose * g;
        float seatLatCorner = -_outLatLoad * 0.0042f * loose * g;
        Vector3 seatFront = new(
            Mathf.Clamp(_outTorsionDeg * 0.0028f + seatLatCorner + _steerKickOsc.Pos * 0.0014f * loose * g, -0.0085f, 0.0085f),
            0f,
            Mathf.Clamp(_seatBackFrontOsc.Pos * seatFwdScale + seatIdleAmp, -0.028f, 0.028f));
        Vector3 seatRear = new(
            Mathf.Clamp(-_outTorsionDeg * 0.0028f + seatLatCorner, -0.0085f, 0.0085f),
            0f,
            Mathf.Clamp(_seatBackRearOsc.Pos * seatFwdScale + seatIdleAmp * 0.75f, -0.028f, 0.028f));

        // 2. Cofre do motor (base cravada no chão; painel esquerdo 0.000; na lenta bemmm pouquinho, nas pancadas/buracos vibra mais!)
        float hoodLoose = loose * g;
        float hoodIdle = idle * g * (0.35f + 0.65f * loose);
        Vector3 hoodDisp = new(
            Mathf.Clamp((engHigh * 0.00032f + engSub * 0.00022f) * hoodIdle + (_steerKickOsc.Pos * 0.00095f - _outLatLoad * 0.00060f) * hoodLoose, -0.0024f, 0.0024f),
            Mathf.Clamp((engHigh * 0.00038f + engSub * 0.00030f) * hoodIdle + (_frontBumpOsc.Pos * 0.0026f + _doorRattleOsc.Pos * 0.00075f) * hoodLoose, -0.0044f, 0.0044f),
            Mathf.Clamp((engHigh * 0.00020f) * hoodIdle + (_longPitchOsc.Pos * 0.0011f + _frontBumpOsc.Pos * 0.00065f) * hoodLoose, -0.0022f, 0.0022f));

        // 3. Balaústres, junções e botões de parada colados (tubos rígidos e contidos -> ZERO atravessamento entre conexões!)
        float railIdle = Mathf.Clamp01((w - 0.55f) / 0.45f) * 0.0007f * g * (engHigh * 0.60f + engSub * 0.40f);
        float railLatScale = 0.0018f * loose * g;
        float railFwdScale = 0.0016f * loose * g;
        float railLatBase = _railCageLatOsc.Pos * railLatScale;
        float railTwistZ = Mathf.Clamp(_outTorsionDeg * 0.0012f + _steerKickOsc.Pos * 0.0003f * loose * g, -0.0010f, 0.0010f);
        Vector3 railFront = new(
            Mathf.Clamp(railLatBase + _outTorsionDeg * 0.0018f + railIdle, -0.0032f, 0.0032f),
            0f,
            Mathf.Clamp((_railCageFwdOsc.Pos * 0.70f + _frontBumpOsc.Pos * 0.32f) * railFwdScale + railIdle * 0.75f, -0.0028f, 0.0028f));
        Vector3 railRear = new(
            Mathf.Clamp(railLatBase - _outTorsionDeg * 0.0018f - railIdle * 0.70f, -0.0032f, 0.0032f),
            0f,
            Mathf.Clamp((_railCageFwdOsc.Pos * 0.70f + _rearBumpOsc.Pos * 0.32f) * railFwdScale + railIdle * 0.60f, -0.0028f, 0.0028f));

        // Acoplamento banco->balaústre rigidamente limitado (±4.8 mm máx em vez de ±28 mm!):
        // diferencial entre tubo preso no banco e tubo vizinho fica < 1.4 mm (< 5% do diâmetro do tubo -> nunca atravessa!)
        Vector3 seatRailFront = new(
            Mathf.Clamp(seatFront.x * 0.45f, -0.0036f, 0.0036f),
            0f,
            Mathf.Clamp(seatFront.z * 0.24f, -0.0048f, 0.0048f));
        Vector3 seatRailRear = new(
            Mathf.Clamp(seatRear.x * 0.45f, -0.0036f, 0.0036f),
            0f,
            Mathf.Clamp(seatRear.z * 0.24f, -0.0048f, 0.0048f));

        // 4. Espelhos externos + braços (vibração mais fraca, seca e RÁPIDA, cabeça inteira rígida na ponta!)
        float mScale = 0.0022f * loose * g;
        float mIdle = 0.0011f * idle * g;
        float mRoadBuzzL = Mathf.Sin(_roadPhase * 2.65f) * _roadEnergy * 0.00085f * loose * g;
        float mRoadBuzzR = Mathf.Sin(_roadPhase * 2.80f + 1.3f) * _roadEnergy * 0.00085f * loose * g;
        Vector3 mirLeft = new(
            Mathf.Clamp(-_outLatLoad * 0.0011f * loose * g + engHigh * mIdle * 0.85f + mRoadBuzzL * 0.60f, -0.0034f, 0.0034f),
            Mathf.Clamp(_mirrorLeftOsc.Pos * mScale + engHigh * mIdle * 1.15f + engSub * mIdle * 0.45f + mRoadBuzzL, -0.0046f, 0.0046f),
            Mathf.Clamp((_longPitchOsc.Pos * 0.25f + _mirrorLeftOsc.Pos * 0.35f) * mScale + engHigh * mIdle * 0.80f, -0.0036f, 0.0036f));
        Vector3 mirRight = new(
            Mathf.Clamp(-_outLatLoad * 0.0011f * loose * g - engHigh * mIdle * 0.85f + mRoadBuzzR * 0.60f, -0.0034f, 0.0034f),
            Mathf.Clamp(_mirrorRightOsc.Pos * mScale + engHigh * mIdle * 1.15f + engSub * mIdle * 0.45f + mRoadBuzzR, -0.0046f, 0.0046f),
            Mathf.Clamp((_longPitchOsc.Pos * 0.25f + _mirrorRightOsc.Pos * 0.35f) * mScale + engHigh * mIdle * 0.80f, -0.0036f, 0.0036f));

        // 5. Parachoques + ponteiras + placas + faixas refletivas (acompanham a queda das pontas na flambagem!)
        float bumperLoose = Mathf.Clamp01((w - 0.55f) / 0.45f);
        float bumperSag = Mathf.Clamp01((w - 0.74f) / 0.26f);
        bool bumperZoneActive = bmpOn && bumperLoose > 0.01f;

        Vector3 bmpFront = Vector3.zero, bmpRear = Vector3.zero;
        float frontSagTilt = 0f, rearSagTilt = 0f;
        if (bumperZoneActive)
        {
            float bs = bumperLoose * g;
            float bIdle = idle * g * bumperLoose;
            float baseDrop = -0.0055f * bumperSag * Mathf.Min(g, 1.3f);
            frontSagTilt = -0.0085f * bumperSag * Mathf.Min(g, 1.3f);
            rearSagTilt = 0.0085f * bumperSag * Mathf.Min(g, 1.3f);

            bmpFront = new Vector3(
                Mathf.Clamp((-_outLatLoad * 0.0030f + _bumperFrontOsc.Pos * 0.0022f) * bs, -0.0060f, 0.0060f),
                Mathf.Clamp(baseDrop + _bumperFrontOsc.Pos * 0.0058f * bs + engSub * 0.0022f * bIdle + engHigh * 0.0012f * bIdle, -0.022f, 0.012f),
                Mathf.Clamp((-Mathf.Abs(_bumperFrontOsc.Pos) * 0.0018f - _longPitchOsc.Pos * 0.0022f) * bs, -0.0050f, 0.0050f));
            bmpRear = new Vector3(
                Mathf.Clamp((-_outLatLoad * 0.0030f + _bumperRearOsc.Pos * 0.0022f) * bs, -0.0060f, 0.0060f),
                Mathf.Clamp(baseDrop + _bumperRearOsc.Pos * 0.0058f * bs + engSub * 0.0020f * bIdle + engHigh * 0.0010f * bIdle, -0.022f, 0.012f),
                Mathf.Clamp((Mathf.Abs(_bumperRearOsc.Pos) * 0.0018f - _longPitchOsc.Pos * 0.0022f) * bs, -0.0050f, 0.0050f));
        }

        for (int i = 0; i < _deformParts.Count; i++)
        {
            var dp = _deformParts[i];
            switch (dp.Kind)
            {
                case DeformKind.Seat:
                    if (seatOn || Mathf.Abs(bendAmpMeters) > 0.00025f)
                        dp.ApplyTwoEndField(seatOn ? seatRear : Vector3.zero, seatOn ? seatFront : Vector3.zero, bendAmpMeters);
                    else dp.ResetToRest();
                    break;
                case DeformKind.EngineHood:
                    if (seatOn)
                        dp.ApplyTwoEndField(hoodDisp, hoodDisp, 0f);
                    else dp.ResetToRest();
                    break;
                case DeformKind.Handrail:
                    if (railOn || seatOn)
                        dp.ApplyHandrailField(
                            railOn ? railRear : Vector3.zero,
                            railOn ? railFront : Vector3.zero,
                            seatOn ? seatRailRear : (railOn ? railRear : Vector3.zero),
                            seatOn ? seatRailFront : (railOn ? railFront : Vector3.zero),
                            railOn ? railTwistZ : 0f,
                            railOn ? bendAmpMeters : 0f);
                    else dp.ResetToRest();
                    break;
                case DeformKind.Floor:
                    if (railOn && Mathf.Abs(bendAmpMeters) > 0.00025f)
                        dp.ApplyTwoEndField(Vector3.zero, Vector3.zero, bendAmpMeters);
                    else dp.ResetToRest();
                    break;
                case DeformKind.ExternalMirror:
                    if (seatOn) dp.ApplyTwoEndField(mirLeft, mirRight, 0f);
                    else dp.ResetToRest();
                    break;
                case DeformKind.BumperZone:
                    if (bumperZoneActive) dp.ApplyBumperZoneField(bmpRear, bmpFront, rearSagTilt, frontSagTilt);
                    else dp.ResetToRest();
                    break;
            }
        }
    }

    void ApplySteeringWheelOnColumnBase(
        float colPitchDeg,
        float colYawDeg,
        float loose,
        float idle,
        float g,
        float engHigh,
        float engSub)
    {
        if (_wheelTf == null || _wheelTf.WasCollected) return;

        // 1. Captura pose 100% limpa que MEPControlesBus.Update acabou de escrever
        if (!_wheelModifiedThisFrame)
        {
            _cleanWheelRot = _wheelTf.localRotation;
            _cleanWheelPos = _wheelTf.localPosition;

            // Mede o eixo LOCAL real de giro do volante direto do movimento do jogo (ToAngleAxis)!
            // Assim, mesmo em mods com pivô girado no Blender, o tranco gira SEMPRE no eixo certo e NUNCA inclina pra baixo!
            if (_hasPrevCleanWheelRot)
            {
                Quaternion deltaLocal = Quaternion.Inverse(_prevCleanWheelRot) * _cleanWheelRot;
                deltaLocal.ToAngleAxis(out float deltaDeg, out Vector3 axis);
                if (deltaDeg > 180f) { deltaDeg = 360f - deltaDeg; axis = -axis; }
                if (deltaDeg > 0.35f && deltaDeg < 45f && axis.sqrMagnitude > 0.5f)
                {
                    axis.Normalize();
                    if (_wheelSpinAxisVerified)
                    {
                        if (Vector3.Dot(axis, _wheelSpinAxis) < 0f) axis = -axis;
                        _wheelSpinAxis = Vector3.Slerp(_wheelSpinAxis, axis, 0.25f).normalized;
                    }
                    else
                    {
                        _wheelSpinAxis = axis;
                        _wheelSpinAxisVerified = true;
                    }
                }
            }
            _prevCleanWheelRot = _cleanWheelRot;
            _hasPrevCleanWheelRot = true;
        }

        // 2. Recalcula transformação do pai do volante em relação ao ônibus (sempre exata!)
        var raiz = Veiculo.Raiz;
        Quaternion busFromParent = Quaternion.identity;
        Quaternion parentFromBus = Quaternion.identity;
        Vector3 parentScaleInv = Vector3.one;
        if (raiz != null && !raiz.WasCollected && _wheelTf.parent != null && !_wheelTf.parent.WasCollected)
        {
            busFromParent = Quaternion.Inverse(raiz.rotation) * _wheelTf.parent.rotation;
            parentFromBus = Quaternion.Inverse(busFromParent);
            parentScaleInv = SafeInvScale(_wheelTf.parent.lossyScale);
        }

        // 3. Balanço rígido da coluna na base inferior (~1.25x na ponta do volante, ZERO roll estranho!)
        Quaternion wheelColRockBus = Quaternion.Euler(
            Mathf.Clamp(colPitchDeg * 1.25f, -1.7f, 1.7f),
            Mathf.Clamp(colYawDeg * 1.25f, -1.4f, 1.4f),
            0f);

        Vector3 arcOffsetBus = (wheelColRockBus * _wheelArmFromColBaseBus) - _wheelArmFromColBaseBus;
        Vector3 posOffset = Vector3.Scale(parentFromBus * arcOffsetBus, parentScaleInv);

        // 4. Tranco/puxada real em buracos, curvas e tremor de lenta SOMENTE no eixo real de giro do volante!
        float kickDeg = (_steerKickOsc.Pos * 6.0f * loose + engSub * 1.05f * idle + engHigh * 0.55f * idle) * g;
        kickDeg = Mathf.Clamp(kickDeg, -13f, 13f);

        Quaternion spinOffsetLocal = Quaternion.AngleAxis(kickDeg, _wheelSpinAxis);
        Quaternion wheelRockParent = parentFromBus * wheelColRockBus * busFromParent;

        _wheelTf.localRotation = wheelRockParent * _cleanWheelRot * spinOffsetLocal;
        _wheelTf.localPosition = _cleanWheelPos + posOffset;
        _wheelModifiedThisFrame = true;
    }

    void RestoreSteeringWheel()
    {
        if (!_wheelModifiedThisFrame) return;
        _wheelModifiedThisFrame = false;
        if (_wheelTf == null || _wheelTf.WasCollected) return;
        _wheelTf.localRotation = _cleanWheelRot;
        _wheelTf.localPosition = _cleanWheelPos;
    }

    void RestoreRigidCategory(PartCategory cat)
    {
        for (int i = 0; i < _rigidParts.Count; i++)
            if (_rigidParts[i].Category == cat)
                _rigidParts[i].Restore();
    }

    void RestoreDeformCategory(DeformKind kind)
    {
        for (int i = 0; i < _deformParts.Count; i++)
            if (_deformParts[i].Kind == kind)
                _deformParts[i].ResetToRest();
    }

    void RestoreMergedTurnstiles()
    {
        for (int i = 0; i < _mergedTurnstiles.Count; i++)
            _mergedTurnstiles[i].ResetToRest();
    }

    internal void RestoreAllParts(bool destroyDeforms = true)
    {
        RestoreSteeringWheel();
        for (int i = 0; i < _rigidParts.Count; i++)
            _rigidParts[i].Restore();
        if (destroyDeforms)
        {
            for (int i = 0; i < _deformParts.Count; i++)
                _deformParts[i].RestoreAndDestroy();
            _deformParts.Clear();
            for (int i = 0; i < _mergedTurnstiles.Count; i++)
                _mergedTurnstiles[i].RestoreAndDestroy();
            _mergedTurnstiles.Clear();
        }
        else
        {
            for (int i = 0; i < _deformParts.Count; i++)
                _deformParts[i].ResetToRest();
            for (int i = 0; i < _mergedTurnstiles.Count; i++)
                _mergedTurnstiles[i].ResetToRest();
        }
    }

    internal string GetDetectedSummary()
    {
        if (!Veiculo.Existe) return "Entre em um ônibus para detectar as peças.";
        if (!_scannedOnce) return "Detectando peças do veículo...";
        return $"Volante: {(_wheelTf != null ? "OK" : "—")} · Coluna: {_countCol} · Bancos: {_countSeats} · Catraca: {_countTurnstiles} · Retrovisores: {_countExtMirrors + _countIntMirrors} · Balaústres: {_countRails} · Parachoques: {_countBumpers}";
    }

    // Aplica folga mecânica real com histerese (caixa de direção sem-fim/setor gasta):
    // o volante 3D gira livremente pelo input real do jogador, enquanto as rodas dianteiras só
    // engatam quando o volante vence a folga (~90° em falso no modo Sucata), em QUALQUER ângulo!
    void OnBeforeVppSteeringUpdate(Steering steering)
    {
        if (Sdk.ModoSeguro || !_enabled.Value || !_steeringPlayEnabled.Value || !Veiculo.Existe)
        {
            _hasEngagedSteer = false;
            return;
        }

        var vpp = Avancado.VppDirigido;
        if (vpp == null || vpp.WasCollected) return;
        var playerSteering = vpp.m_steering;
        if (playerSteering == null || playerSteering.WasCollected || playerSteering.Pointer != steering.Pointer) return;

        float playDeg = CurrentSteeringPlayDegrees;
        if (playDeg < 0.5f)
        {
            _hasEngagedSteer = false;
            return;
        }

        float rawSteer = steering.steerInput;
        try
        {
            var inp = vpp.data.Get(Channel.Input);
            if (inp != null && inp.Length > InputData.Steer)
                rawSteer = inp[InputData.Steer] / 10000f;
        }
        catch { }
        rawSteer = Mathf.Clamp(rawSteer, -1f, 1f);
        float halfPlay = Mathf.Clamp((playDeg * 0.5f) / Mathf.Max(220f, _cachedWheelHalfLockDeg), 0f, 0.28f);

        if (!_hasEngagedSteer)
        {
            _engagedSteer = rawSteer;
            _hasEngagedSteer = true;
        }

        // Limites físicos da caixa de direção (engrenagem sem-fim/setor):
        // _engagedSteer nunca pode ficar fora de [rawSteer - halfPlay, rawSteer + halfPlay].
        float minEng = rawSteer - halfPlay;
        float maxEng = rawSteer + halfPlay;

        // 1. Por passo físico: força de cáster (alinhamento natural) puxa as rodas de volta para 0
        //    dentro da folga livre, e buracos assimétricos podem dar um leve puxão temporário dentro dela.
        float w = Wear;
        float ft = Time.fixedTime;
        if (ft != _lastPlayFixedTime)
        {
            _lastPlayFixedTime = ft;
            float fdt = Mathf.Clamp(Time.fixedDeltaTime, 0.001f, 0.05f);
            float speedKmh = Mathf.Abs(Veiculo.VelocidadeKmh);

            if (w > 0.45f && speedKmh > 5f)
            {
                float bumpWander = _lastFixedFrontDeltaForPlay * 0.0030f * Mathf.Clamp01((w - 0.45f) / 0.55f);
                _engagedSteer += bumpWander;
            }

            // Cáster real: nulo com o ônibus parado (0 km/h -> rodas nunca mexem sozinhas paradas!),
            // e progressivo em movimento para auto-centralizar em reta mantendo a histerese real de ~90° ao devolver o volante!
            if (speedKmh > 0.8f)
            {
                float speedFactor = Mathf.Clamp01((speedKmh - 0.8f) / 18f);
                float casterRate = speedFactor * Mathf.Lerp(0.42f, 1.45f, Mathf.Clamp01(speedKmh / 65f));
                _engagedSteer = Mathf.MoveTowards(_engagedSteer, 0f, casterRate * fdt);
            }
        }

        // 2. Engate mecânico nos dentes da caixa de direção:
        //    - Dentro de ±halfPlay (~90° total em Sucata), a roda fica livre/centralizando em 0.
        //    - Assim que passa do fim da folga, começa suavemente do 0 (sem degrau!).
        if (_engagedSteer < minEng)
            _engagedSteer = minEng;
        else if (_engagedSteer > maxEng)
            _engagedSteer = maxEng;

        // 3. Re-escala linear exata de [0 .. 1 - halfPlay] -> [0 .. 1.0]:
        //    - Quando acaba a folga (_engagedSteer = 0): esterço começa exatamente do 0.000!
        //    - No batente do volante (rawSteer = ±1 -> _engagedSteer = ±(1 - halfPlay)): roda atinge 100% do giro (ZERO perda de esterço!).
        float maxEngaged = Mathf.Max(0.25f, 1f - halfPlay);
        steering.steerInput = Mathf.Clamp(_engagedSteer / maxEngaged, -1f, 1f);
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.Update))]
    static class PatchBusUpdatePrefix
    {
        static void Prefix(MEPControlesBus __instance)
        {
            if (__instance != null) _active?.OnBeforeGameBusUpdate(__instance);
        }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.TocaCatraca))]
    static class PatchTocaCatraca
    {
        static void Postfix(MEPControlesBus __instance)
        {
            if (__instance != null) _active?.OnTurnstilePaid(__instance);
        }
    }

    [HarmonyPatch(typeof(MEPControlesBus), nameof(MEPControlesBus.TocaSom))]
    static class PatchTocaSom
    {
        static void Postfix(MEPControlesBus __instance, AudioSource somPraTocar)
        {
            if (__instance != null && somPraTocar != null) _active?.OnBusSoundPlayed(__instance, somPraTocar);
        }
    }

    [HarmonyPatch(typeof(Steering), nameof(Steering.DoUpdate))]
    static class PatchVppSteeringDoUpdate
    {
        static void Prefix(Steering __instance)
        {
            if (__instance != null) _active?.OnBeforeVppSteeringUpdate(__instance);
        }
    }
}
