using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace MarqueeDelete
{
    internal struct UndoRestoreCarrier : IComponentData { }

    public sealed class MarqueeDeleteUndoSystem : GameSystemBase
    {
        private static readonly MethodInfo s_ApplyModeSetter =
            typeof(ToolBaseSystem).GetProperty("applyMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);

        private MarqueeDeleteToolSystem m_ToolSystem;
        private ToolSystem m_ToolSystemManager;
        private ToolOutputBarrier m_OutputBarrier;
        private EntityQuery m_OrphanedCarrierQuery;
        private EntityQuery m_TempCarriers;
        private EntityQuery m_TempEntities;
        private EntityQuery m_WarningTemps;
        private EntityQuery m_ErrorTemps;
        private int m_PendingCarrierCleanupFrames;
        private bool m_TempCyclePendingApply;
        private int m_TempEmitFrame = -1;
        private int m_TempApplyFrame = -1;
        private bool m_TempRequireToolRefresh;

        internal bool IsTempGuardActiveForFrame(int frame) => m_TempEmitFrame == frame || m_TempApplyFrame == frame;

        internal bool IsSuppressingGlobalCapture =>
            m_TempCyclePendingApply ||
            m_TempEmitFrame == UnityEngine.Time.frameCount ||
            m_TempApplyFrame == UnityEngine.Time.frameCount ||
            (m_ToolSystem != null && (m_ToolSystem.HasActiveUndo || m_ToolSystem.HasPendingUndoRemaps));

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<MarqueeDeleteToolSystem>();
            m_ToolSystemManager = World.GetOrCreateSystemManaged<ToolSystem>();
            m_OutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            m_OrphanedCarrierQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>(), ComponentType.ReadOnly<CreationDefinition>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Updated>(),
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Temp>(),
                },
            });
            m_TempCarriers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>(), ComponentType.ReadOnly<CreationDefinition>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            m_TempEntities = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadWrite<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            m_WarningTemps = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Warning>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            m_ErrorTemps = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Error>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
        }

        internal void ResetTempState()
        {
            m_TempCyclePendingApply = false;
            m_TempEmitFrame = -1;
            m_TempApplyFrame = -1;
            m_TempRequireToolRefresh = false;
            m_PendingCarrierCleanupFrames = 0;
        }

        protected override void OnUpdate()
        {
            if (m_ToolSystem == null || m_OutputBarrier == null)
            {
                return;
            }

            if (!Mod.RuntimeActive)
            {
                ResetTempState();
                m_ToolSystem.TickUndo(m_OutputBarrier, allowTempBuildingMode: false, out _);
                return;
            }

            int frame = UnityEngine.Time.frameCount;
            if (m_TempCyclePendingApply)
            {
                CompletePendingTempBuildingApply(frame);
                return;
            }

            Dependency.Complete();
            bool hadActive = m_ToolSystem.HasActiveUndo;
            ToolBaseSystem activeTool = m_ToolSystemManager?.activeTool;
            bool allowTempBuildingMode = s_ApplyModeSetter != null && activeTool != null;
            m_ToolSystem.TickUndo(m_OutputBarrier, allowTempBuildingMode, out bool tempBuildingEmitted);
            if (tempBuildingEmitted)
            {
                m_TempCyclePendingApply = true;
                m_TempEmitFrame = frame;
                TrySetToolApplyMode(activeTool, ApplyMode.Clear);
            }

            bool hasActive = m_ToolSystem.HasActiveUndo;
            if (!hasActive && !m_TempCyclePendingApply && m_TempRequireToolRefresh)
            {
                m_TempRequireToolRefresh = false;
                m_ToolSystemManager?.RequireFullUpdate();
            }

            if (hadActive || hasActive)
            {
                m_PendingCarrierCleanupFrames = 4;
            }

            if (m_PendingCarrierCleanupFrames > 0 && !m_TempCyclePendingApply)
            {
                if (!hasActive)
                {
                    m_PendingCarrierCleanupFrames--;
                }

                if (!m_OrphanedCarrierQuery.IsEmptyIgnoreFilter)
                {
                    using (var entities = m_OrphanedCarrierQuery.ToEntityArray(Allocator.Temp))
                    {
                        EntityCommandBuffer ecb = default;
                        bool hasEcb = false;
                        for (int i = 0; i < entities.Length; i++)
                        {
                            Entity e = entities[i];
                            if (e == Entity.Null || !EntityManager.Exists(e))
                            {
                                continue;
                            }
                            if ((EntityManager.GetComponentData<CreationDefinition>(e).m_Flags & CreationFlags.Permanent) != 0)
                            {
                                if (!hasEcb)
                                {
                                    ecb = m_OutputBarrier.CreateCommandBuffer();
                                    hasEcb = true;
                                }
                                ecb.AddComponent<Deleted>(e);
                            }
                        }
                    }
                }
            }
        }

        internal static bool SanitizePendingTemp(ref Temp t, out bool clearedCancel, out bool neutralizedDelete)
        {
            clearedCancel = false;
            neutralizedDelete = false;
            bool modified = false;

            if (t.m_Cost != 0 || t.m_Value != 0)
            {
                t.m_Cost = 0;
                t.m_Value = 0;
                modified = true;
            }

            if (t.m_Original == Entity.Null)
            {
                // ApplyObjectsSystem cancels any created Temp carrying TempFlags.Cancel.
                // Clear it so restored edge buildings are not silently dropped on apply.
                if ((t.m_Flags & TempFlags.Cancel) != 0)
                {
                    t.m_Flags &= ~TempFlags.Cancel;
                    clearedCancel = true;
                    modified = true;
                }
            }
            else if ((t.m_Flags & TempFlags.Delete) != 0)
            {
                // Never let a restored building's Temp overlap check bulldoze a surviving edge neighbor.
                t.m_Flags = (t.m_Flags & ~TempFlags.Delete) | TempFlags.Cancel;
                neutralizedDelete = true;
                modified = true;
            }

            return modified;
        }

        private void CompletePendingTempBuildingApply(int frame)
        {
            Dependency.Complete();
            m_TempCyclePendingApply = false;
            m_TempApplyFrame = frame;

            // Zero Temp cost & value so ToolApplySystem deducts $0 and does not credit/penalize PlayerMoney,
            // clear accidental TempFlags.Cancel on newly created Temp buildings, and prevent overlap checks
            // from deleting surviving edge neighbors.
            int clearedCancels = 0;
            int neutralizedDeletes = 0;
            if (!m_TempEntities.IsEmptyIgnoreFilter)
            {
                using (NativeArray<Entity> temps = m_TempEntities.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < temps.Length; i++)
                    {
                        Entity e = temps[i];
                        Temp t = EntityManager.GetComponentData<Temp>(e);
                        if (SanitizePendingTemp(ref t, out bool clearedCancel, out bool neutralizedDelete))
                        {
                            EntityManager.SetComponentData(e, t);
                            if (clearedCancel) clearedCancels++;
                            if (neutralizedDelete) neutralizedDeletes++;
                        }
                    }
                }
            }
            if (clearedCancels > 0 || neutralizedDeletes > 0)
            {
                MarqueeDeleteToolSystem.AppendStatusLine($"[State: undo-temp-sanitized, Frame: {frame}, ClearedCancel: {clearedCancels}, NeutralizedDelete: {neutralizedDeletes}]");
            }

            // Strip Warning & Error directly before ToolOutputSystem runs ApplyTool so ToolApplySystem
            // never deletes warning-tagged Temp entities during promotion.
            if (!m_WarningTemps.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Warning>(m_WarningTemps);
            }
            if (!m_ErrorTemps.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Error>(m_ErrorTemps);
            }

            // Clean up Frame F's UndoRestoreCarrier CreationDefinitions safely via Deleted and strip Updated.
            if (!m_TempCarriers.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Updated>(m_TempCarriers);
                EntityManager.AddComponent<Deleted>(m_TempCarriers);
            }

            ToolBaseSystem activeTool = m_ToolSystemManager?.activeTool;
            if (!m_TempEntities.IsEmptyIgnoreFilter && activeTool != null && TrySetToolApplyMode(activeTool, ApplyMode.Apply))
            {
                m_TempRequireToolRefresh = true;
                return;
            }

            if (activeTool != null)
            {
                TrySetToolApplyMode(activeTool, ApplyMode.Clear);
            }
            MarqueeDeleteToolSystem.AppendStatusLine($"[State: undo-temp-apply-skipped, Frame: {frame}, HasTemps: {!m_TempEntities.IsEmptyIgnoreFilter}, HasTool: {activeTool != null}]");
        }

        private static bool TrySetToolApplyMode(ToolBaseSystem tool, ApplyMode mode)
        {
            if (tool == null || s_ApplyModeSetter == null) return false;
            try
            {
                s_ApplyModeSetter.Invoke(tool, new object[] { mode });
                return true;
            }
            catch (Exception ex)
            {
                MarqueeDeleteToolSystem.AppendStatusLine($"[State: undo-temp-applymode-error, Mode: {mode}, Error: {ex.GetType().Name}]");
                return false;
            }
        }
    }

    internal readonly struct UndoBuildingRefreshTarget
    {
        public readonly Entity Prefab;
        public readonly float3 Position;
        public readonly quaternion Rotation;
        public readonly string OperationId;
        public readonly Entity OriginalRoadEdge;
        public readonly bool RestoredViaTempApply;

        public UndoBuildingRefreshTarget(
            Entity prefab,
            float3 position,
            quaternion rotation,
            string operationId,
            Entity originalRoadEdge,
            bool restoredViaTempApply = false)
        {
            Prefab = prefab;
            Position = position;
            Rotation = rotation;
            OperationId = operationId;
            OriginalRoadEdge = originalRoadEdge;
            RestoredViaTempApply = restoredViaTempApply;
        }

        public bool Matches(Entity prefab, float3 position, quaternion rotation)
        {
            return prefab == Prefab &&
                   math.distancesq(position, Position) <= 0.25f &&
                   math.abs(math.dot(rotation.value, Rotation.value)) >= 0.99f;
        }

        public bool ExpectsRoad(EntityManager em)
        {
            return OriginalRoadEdge != Entity.Null ||
                   (em.Exists(Prefab) && em.HasComponent<BuildingData>(Prefab) &&
                    (em.GetComponentData<BuildingData>(Prefab).m_Flags & Game.Prefabs.BuildingFlags.RequireRoad) != 0);
        }
    }

    internal readonly struct UndoNetRefreshTarget
    {
        public const float HorizontalTolerance = 2.5f;
        private const float HeightTolerance = 2f;

        public readonly Entity Prefab;
        public readonly Bezier4x3 Curve;

        public UndoNetRefreshTarget(Entity prefab, Bezier4x3 curve)
        {
            Prefab = prefab;
            Curve = curve;
        }

        // The game may split a submitted course into multiple live edges, or join it to a neighbor.
        internal bool Matches(Entity prefab, Bezier4x3 liveCurve)
        {
            return prefab == Prefab &&
                   (FollowsCurve(liveCurve, Curve) || FollowsCurve(Curve, liveCurve));
        }

        private static bool FollowsCurve(Bezier4x3 candidate, Bezier4x3 reference)
        {
            // Interior samples avoid the shared ends of neighboring segments and reject crossings.
            return IsNearCurve(MathUtils.Position(candidate, 0.5f), reference) &&
                   IsNearCurve(MathUtils.Position(candidate, 0.2f), reference) &&
                   IsNearCurve(MathUtils.Position(candidate, 0.8f), reference);
        }

        private static bool IsNearCurve(float3 point, Bezier4x3 curve)
        {
            float distance = MathUtils.Distance(curve.xz, point.xz, out float t);
            return distance <= HorizontalTolerance &&
                   math.abs(MathUtils.Position(curve, t).y - point.y) <= HeightTolerance;
        }
    }

    internal sealed class DeletionUndoManager
    {
        private static Entity CreateUndoCarrier(EntityCommandBuffer buffer)
        {
            Entity carrier = buffer.CreateEntity();
            buffer.AddComponent<UndoRestoreCarrier>(carrier);
            return carrier;
        }

        public const int MaxUndoSnapshots = 10;
        public const int MaxEntitiesPerSnapshot = 8000;
        private const int MaxRequestsPerStep = 16;
        private const double StepTimeBudgetMs = 3.0;

        /// <summary>
        /// How far a restored segment's length may drift from the recorded one and still be recognised
        /// as this undo's own work. The game rebuilds the same course, so the drift is rounding; a player's
        /// road between the same junctions with the same prefab is not going to land inside this by chance.
        /// </summary>
        private const float OwnEdgeLengthTolerance = 0.05f;
        private const float ExactEndpointLengthTolerance = 0.5f;
        private const float RecordedNodeDriftTolerance = 4.0f;
        private const float UninterruptedBoundaryDriftTolerance = 12.0f;

        private enum UndoOperationKind { Boundary, Net, Area, Building, Upgrade, Object, BuildingUnit, SubObjectUnit }
        private struct UndoOperation
        {
            public UndoOperationKind Kind;
            public UndoNetRecord Net;
            public UndoAreaRecord Area;
            public UndoBuildingRecord Building;
            public UndoUpgradeRecord Upgrade;
            public UndoObjectRecord Object;
            public UndoSubObjectSubs SubObjectSubs;

            /// <summary>Position of this Net operation among all Net operations, for the verdict cache.</summary>
            public int NetIndex;
            public bool HasOwner;
            public Entity AncestorPrefab;
            public OwnerDefinition Ancestor;
            public OwnerDefinition Owner;
        }

        private struct UndoAttachedRef
        {
            public Entity OriginalEntity;
            public Entity Prefab;
            public float3 Position;
            public bool IsNetEdge;
            public bool IsNetNode;
            public bool HasOwner;
        }

        private struct UndoSubObjectSubs
        {
            public OwnerDefinition OwnerDef;
            public int Seed;
            public int PrefabSubNetCount;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
        }

        private struct UndoNetRecord
        {
            public Entity Original;
            public Entity Prefab;
            public Entity StartNode;
            public Entity EndNode;
            public float3 StartPos;
            public quaternion StartRot;
            public float2 StartElevation;
            public float3 EndPos;
            public quaternion EndRot;
            public float2 EndElevation;
            public Bezier4x3 Curve;
            public float Length;
            public float2 EdgeElevation;
            public bool HasUpgraded;
            public CompositionFlags UpgradedFlags;
            public bool HasCustomColor;
            public ColorSet CustomColor;
            public int Seed;
            /// <summary>Edges meeting the recorded start node when the segment was captured (-1 unknown).</summary>
            public int StartLinks;
            /// <summary>Edges meeting the recorded end node when the segment was captured (-1 unknown).</summary>
            public int EndLinks;
            /// <summary>
            /// Identities (index+version) of the edges meeting the start node at capture, the segment's
            /// own edge excluded. Null means the junction could not be read, which is not the same as an
            /// empty set: null refuses the rebuild, an empty set says the junction really had nothing.
            /// </summary>
            public Entity[] StartLinkIds;
            /// <summary>Identities of the edges meeting the end node at capture. Null means unreadable.</summary>
            public Entity[] EndLinkIds;
            /// <summary>Lanes the segment carried at capture (-1 when unreadable). See <see cref="LaneOwnershipPolicy"/>.</summary>
            public int LaneCount;
            /// <summary>Lanes of those that named this segment as their owner at capture.</summary>
            public int LaneOwned;
            /// <summary>Lanes of those that named another road as their owner at capture.</summary>
            public int LaneForeign;
            public bool IsNodeOnly;
            public int StartParentMesh;
            public int EndParentMesh;
            public bool StartNodeOwnedByParent;
            public bool EndNodeOwnedByParent;
        }

        private struct UndoAreaRecord
        {
            public Entity Original;
            public Entity Prefab;
            public Game.Areas.Node[] Nodes;
            public bool HasSurfaceLayer;
            public SurfaceLayer SurfaceLayer;
            public Entity LiveOwner;
            public int Seed;
        }

        private struct UndoUpgradeRecord
        {
            public Entity Prefab;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public int Seed;
            public bool IsPhysical;
            public bool HasOwnerSubBuffer;
            public int ParentMesh;
            public int PrefabSubNetCount;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
        }

        private struct UndoBuildingRecord
        {
            public Entity Original;
            public Entity Prefab;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public Entity AttachedParent;
            public UndoAttachedRef AttachedInfo;
            public bool HasOwnerSubBuffer;
            public Entity OriginalRoadEdge;
            public int Seed;
            public bool HasColorVariation;
            public byte ColorVariationNumber;
            public int PrefabSubNetCount;
            public List<UndoUpgradeRecord> Upgrades;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
            public List<UndoSubObjectSubs> SubObjectSubs;
        }

        private struct UndoObjectRecord
        {
            public Entity Original;
            public Entity Prefab;
            public SelectionCategory Category;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public bool IsDecoration;
            public bool IsTree;
            public TreeState TreeState;
            public byte TreeGrowth;
            public bool HasColorVariation;
            public byte ColorVariationNumber;
            public Entity AttachedParent;
            public UndoAttachedRef AttachedInfo;
            public int Seed;
        }

        /// <summary>
        /// What a segment record actually submitted, which is not the same as the junctions it was
        /// recorded against: when the old junction is already gone, <see cref="EmitNetRecord"/> submits
        /// <c>Entity.Null</c> and the game builds a fresh junction there. Recognition of one's own
        /// restored edge has to be made on the submitted endpoints for that reason.
        /// </summary>
        private struct EmittedNet
        {
            public Entity Prefab;
            public float Length;
            public Entity SubmittedStart;
            public Entity SubmittedEnd;

            // Positions identify the ends that the game creates during playback.
            public float3 SubmittedStartPos;
            public float3 SubmittedEndPos;
        }

        internal sealed class DetachedSnapshot
        {
            internal readonly IUndoSnapshotMeta Meta;
            internal readonly object RawSnapshot;

            internal DetachedSnapshot(IUndoSnapshotMeta meta, object rawSnapshot)
            {
                Meta = meta;
                RawSnapshot = rawSnapshot;
            }

            public UndoCategoryCounts Counts => Meta != null ? Meta.Counts : default;
            public UndoCategoryCounts NotCaptured => Meta != null ? Meta.NotCaptured : default;
            public int TotalCount => Meta != null ? Meta.TotalCount : 0;
            public string OperationId
            {
                get => (RawSnapshot as UndoSnapshot)?.OperationId;
                set
                {
                    if (RawSnapshot is UndoSnapshot snapshot) snapshot.OperationId = value;
                }
            }

            public bool Truncated => Meta != null && Meta.Truncated;
            public bool HasOwnerTimeout => Meta != null && Meta.HasOwnerTimeout;
        }

        private sealed class UndoSnapshot : IUndoSnapshotMeta
        {
            public readonly List<UndoNetRecord> Nets = new List<UndoNetRecord>();
            public readonly List<UndoAreaRecord> Areas = new List<UndoAreaRecord>();
            public readonly List<UndoBuildingRecord> Buildings = new List<UndoBuildingRecord>();
            public readonly List<UndoObjectRecord> Objects = new List<UndoObjectRecord>();
            public string OperationId;
            public readonly List<UndoBuildingRefreshTarget> SubmittedBuildings = new List<UndoBuildingRefreshTarget>();
            public readonly List<UndoNetRefreshTarget> SubmittedNets = new List<UndoNetRefreshTarget>();

            public UndoCategoryCounts Counts;
            public UndoCategoryCounts NotCaptured;
            public int TotalCount;
            public int SkippedCount;
            public bool HasOwnerTimeout;
            public IEnumerator<UndoOperation> Operations;

            /// <summary>
            /// Junction verdicts decided before a resumed snapshot emits anything. Null on every batch
            /// that is not a resume. Live connectivity is checked at emission. A resume sets
            /// <see cref="IdentityGate"/> and the next Step decides again against the city as it is
            /// then, tolerating only the segments this snapshot emitted itself.
            /// </summary>
            public NetVerdictCache Verdicts;

            /// <summary>
            /// True when this snapshot needs the history-wide resume preflight.
            /// </summary>
            public bool IdentityGate;

            /// <summary>The mask this undo is running with: the verdict pass must walk the same operations.</summary>
            public UndoAssetMask ActiveMask;

            /// <summary>
            /// One segment this snapshot actually emitted. A pause lets the city change, so a resumed
            /// snapshot predicts its junction verdicts again; these records are how the undo tells its
            /// own restored edges apart from roads the player added meanwhile.
            /// </summary>
            public readonly List<EmittedNet> EmittedNets = new List<EmittedNet>();

            /// <summary>
            /// The <c>NetIndex</c> of every segment this snapshot emitted. The verdict pass skips them:
            /// they were already accepted, and re-judging a segment against a junction that now holds
            /// its own rebuilt edge would only ask the recognition heuristic again.
            /// </summary>
            public readonly HashSet<int> EmittedNetIndices = new HashSet<int>();

            /// <summary>
            /// The edge entity each submitted record holds, indexed like <see cref="EmittedNets"/>, or
            /// <c>Entity.Null</c> while the record has excused nothing. It lives on the snapshot rather
            /// than in the verdict pass so that pausing and resuming again cannot hand the record back
            /// its allowance: a splice refused before a pause stays refused after it. A fresh start
            /// clears the list because the history slot is reused and those claims belong to the run
            /// that made them.
            /// </summary>
            public Entity[] EmittedNetClaims;
            public bool Truncated;

            public int RestoredCount;

            UndoCategoryCounts IUndoSnapshotMeta.Counts => Counts;
            UndoCategoryCounts IUndoSnapshotMeta.NotCaptured => NotCaptured;
            int IUndoSnapshotMeta.TotalCount => TotalCount;
            bool IUndoSnapshotMeta.Truncated => Truncated;
            bool IUndoSnapshotMeta.HasOwnerTimeout => HasOwnerTimeout;
            int IUndoSnapshotMeta.RestoredCount => RestoredCount;
            int IUndoSnapshotMeta.SkippedCount => SkippedCount;
        }

        private UndoSnapshot m_DeletionCapture;
        private FrozenBatchCapture m_FrozenBatchCapture;
        private readonly SelectiveUndoTracker<UndoSnapshot> m_Tracker = new SelectiveUndoTracker<UndoSnapshot>(MaxUndoSnapshots);

        private sealed class FrozenRootRecord
        {
            public UndoOperationKind Kind;
            public SelectionCategory ObjCategory;
            public UndoNetRecord Net;
            public UndoAreaRecord Area;
            public UndoBuildingRecord Building;
            public UndoObjectRecord Object;
            public int Weight;
            public bool Failed;
            public int BuildingChildNotCaptured;
            public bool Truncated;
        }

        private sealed class FrozenBatchCapture
        {
            public readonly Dictionary<Entity, FrozenRootRecord> Roots = new Dictionary<Entity, FrozenRootRecord>();
            public readonly HashSet<Entity> RecordedRoots = new HashSet<Entity>();
            public readonly Dictionary<Entity, SelectionCategory> SkippedByBudget = new Dictionary<Entity, SelectionCategory>();
            public readonly List<FrozenRootRecord> SubmittedNets = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedBuildings = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedAreas = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedObjects = new List<FrozenRootRecord>();
            public int NetWeight;
            public int BuildingWeight;
            public int AreaWeight;
            public int ObjectWeight;
            public int FrozenTotalWeight;
            public bool FrozenTruncated;
            public UndoCategoryCounts SubmittedSkippedByBudget;

            public int SubmittedWeightUpToTier(int tier) => tier switch
            {
                0 => NetWeight,
                1 => NetWeight + BuildingWeight,
                2 => NetWeight + BuildingWeight + AreaWeight,
                _ => NetWeight + BuildingWeight + AreaWeight + ObjectWeight,
            };

            public void AddSubmitted(FrozenRootRecord rec)
            {
                if (rec == null) return;
                switch (rec.Kind)
                {
                    case UndoOperationKind.Net:
                        SubmittedNets.Add(rec);
                        NetWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Building:
                        SubmittedBuildings.Add(rec);
                        BuildingWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Area:
                        SubmittedAreas.Add(rec);
                        AreaWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Object:
                        SubmittedObjects.Add(rec);
                        ObjectWeight += rec.Weight;
                        break;
                }
            }
        }

        internal EntityRemapTable Remaps { get; set; }
        internal bool UseTempModeForBuildingUnits { get; set; }
        internal bool EnableSpatialBuildingBatching { get; set; }
        private bool m_TempBuildingEmittedThisStep;

        internal bool ConsumeTempBuildingEmitted()
        {
            if (!m_TempBuildingEmittedThisStep) return false;
            m_TempBuildingEmittedThisStep = false;
            return true;
        }

        internal int FrozenCaptureRootsForTest => m_FrozenBatchCapture?.Roots.Count ?? 0;
        internal int FrozenCaptureWeightForTest => m_FrozenBatchCapture?.FrozenTotalWeight ?? 0;
        private int m_NextAllowedFrame;
        private int m_LastStepFrame = -1;
        private int m_LastObservedFrame = -1;
        private readonly List<UndoBuildingRefreshTarget> m_PendingRefreshBuildings = new List<UndoBuildingRefreshTarget>();
        private readonly List<UndoNetRefreshTarget> m_PendingRefreshNets = new List<UndoNetRefreshTarget>();

        private UndoOperation? m_WaitingOperation;
        private int m_OwnerWaitStarted = -1;
        private readonly HashSet<OwnerDefinition> m_FailedOwners = new HashSet<OwnerDefinition>();
        private readonly Dictionary<OwnerDefinition, Entity> m_ResolvedOwners = new Dictionary<OwnerDefinition, Entity>();
        private readonly Dictionary<Entity, List<Entity>> m_OwnerIndex = new Dictionary<Entity, List<Entity>>();
        private OwnerCandidate[] m_OwnerCandidates = new OwnerCandidate[32];
        private readonly HashSet<Entity> m_OwnerPrefabs = new HashSet<Entity>();
        private int m_OwnerIndexFrame = -1;

        private struct LivePosEntry
        {
            public Entity Entity;
            public float3 Position;
            public Layer ConnectLayers;
            public bool HasNetData;
        }

        private struct LivePrefabPosEntry
        {
            public Entity Entity;
            public Entity Prefab;
            public float3 Position;
        }

        private struct LiveAttachedEdgeEntry
        {
            public Entity Entity;
            public Entity Prefab;
            public Bezier4x3 Curve;
            public float3 Midpoint;
            public bool HasOwner;
        }

        private const float LiveSpatialCellSize = 16f;
        private int m_LiveNetNodeGridFrame = -1;
        private readonly Dictionary<long, List<LivePosEntry>> m_LiveNetNodeGrid = new Dictionary<long, List<LivePosEntry>>();
        private int m_LiveAttachedEdgeGridFrame = -1;
        private readonly Dictionary<long, List<LiveAttachedEdgeEntry>> m_LiveAttachedEdgeGrid = new Dictionary<long, List<LiveAttachedEdgeEntry>>();
        private int m_LiveAttachedNodeGridFrame = -1;
        private readonly Dictionary<long, List<LivePrefabPosEntry>> m_LiveAttachedNodeGrid = new Dictionary<long, List<LivePrefabPosEntry>>();
        private int m_LiveAttachedObjGridFrame = -1;
        private readonly Dictionary<long, List<LivePrefabPosEntry>> m_LiveAttachedObjGrid = new Dictionary<long, List<LivePrefabPosEntry>>();

        private static long SpatialCellKey(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        private static int SpatialCellCoord(float v) => (int)math.floor(v / LiveSpatialCellSize);

        private void InvalidateLiveSpatialCaches()
        {
            m_LiveNetNodeGridFrame = -1;
            m_LiveNetNodeGrid.Clear();
            m_LiveAttachedEdgeGridFrame = -1;
            m_LiveAttachedEdgeGrid.Clear();
            m_LiveAttachedNodeGridFrame = -1;
            m_LiveAttachedNodeGrid.Clear();
            m_LiveAttachedObjGridFrame = -1;
            m_LiveAttachedObjGrid.Clear();
        }

        /// <summary>
        /// A same-model building that already stood somewhere before this undo started. Matching one
        /// of these means the host we found is not the one this undo created, so children are not
        /// attached to it and a building is not rebuilt on top of it.
        /// </summary>
        private struct PreExistingOwner
        {
            public Entity Prefab;
            public float3 Position;
            public bool IsBuilding;
        }

        private readonly List<PreExistingOwner> m_PreExistingOwners = new List<PreExistingOwner>();
        private readonly Dictionary<long, List<int>> m_PreExistingOwnerGrid = new Dictionary<long, List<int>>();
        private bool m_NeedPreExistingSnapshot;
        private int m_AmbiguousOwners;
        private int m_ConnectivitySkips;
        private int m_OccupiedRestores;
        private int m_LaneUnconfirmed;
        private int m_NetIdentityRejected;
        private int m_NetVerdictMisses;
        private int m_NetPositionRejected;
        private float m_MaxNetPosDrift;

        // Junction-lookup accounting for the resume pre-pass: one snapshot of the city's junctions per
        // pass, and one array walk per distinct recorded position (see EnsureNetVerdicts).
        private int m_JunctionSnapshotBuilds;
        private int m_JunctionLookups;
        private int m_JunctionScans;
        private int m_JunctionSnapshotNodes;

        internal int JunctionSnapshotBuilds => m_JunctionSnapshotBuilds;
        internal int JunctionLookups => m_JunctionLookups;
        internal int JunctionScans => m_JunctionScans;
        internal int JunctionSnapshotNodes => m_JunctionSnapshotNodes;

        /// <summary>Segments refused because a recorded junction was no longer where it was recorded.</summary>
        internal int NetPositionRejected => m_NetPositionRejected;

        /// <summary>Segments refused because a junction's edges are not the edges it had when captured.</summary>
        internal int NetIdentityRejected => m_NetIdentityRejected;

        private UndoBatchPolicy m_BatchPolicy = new UndoBatchPolicy();

        public bool HasActiveUndo => m_Tracker.HasActiveUndo;
        public bool IsInProgress => m_Tracker.IsInProgress;
        public SelectiveUndoUiSnapshot GetUiSnapshot(UndoAssetMask mask) => m_Tracker.GetUiSnapshot(mask);

        public void ClearFinishedNotice()
        {
            m_Tracker.ClearFinishedNotice();
        }

        public void ClearNonAlertFinishedNotice()
        {
            m_Tracker.ClearNonAlertFinishedNotice();
        }

        public bool HasPendingConnectionRefresh => m_PendingRefreshBuildings.Count > 0 || m_PendingRefreshNets.Count > 0;

        public bool TryConsumeConnectionRefresh(List<UndoBuildingRefreshTarget> buildings, List<UndoNetRefreshTarget> nets)
        {
            if (!HasPendingConnectionRefresh) return false;
            if (buildings != null) buildings.AddRange(m_PendingRefreshBuildings);
            if (nets != null) nets.AddRange(m_PendingRefreshNets);
            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            return true;
        }

        private void QueueConnectionRefresh(UndoSnapshot snap)
        {
            if (snap == null) return;
            m_PendingRefreshBuildings.AddRange(snap.SubmittedBuildings);
            m_PendingRefreshNets.AddRange(snap.SubmittedNets);
        }

        public bool DismissFinishedNotice()
        {
            return m_Tracker.DismissNotices();
        }

        public bool StopActiveUndo()
        {
            if (!HasActiveUndo) return false;

            UndoSnapshot snapshot = m_Tracker.ActiveSnapshot;
            snapshot?.Operations?.Dispose();
            QueueConnectionRefresh(snapshot);
            m_Tracker.FailActive("UndoStopped");
            m_FrozenBatchCapture = null;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_OwnerWaitStarted = -1;
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerPrefabs.Clear();
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = false;
            return true;
        }

        public void ClearHistory()
        {
            m_Tracker.ActiveSnapshot?.Operations?.Dispose();
            m_Tracker.ClearAll();
            m_DeletionCapture = null;
            m_FrozenBatchCapture = null;
            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_NextAllowedFrame = 0;
            m_LastStepFrame = -1;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = false;
        }

        private static int GetCapturePriorityTier(EntityManager em, Entity entity)
        {
            if (em.HasComponent<Edge>(entity)) return 0;
            if (em.HasComponent<Building>(entity)) return 1;
            if (em.HasComponent<Area>(entity)) return 2;
            return 3;
        }

        private static List<Entity> CollectPrioritizedCaptureRoots(EntityManager em, IEnumerable<Entity> source)
        {
            var nets = new List<Entity>();
            var buildings = new List<Entity>();
            var areas = new List<Entity>();
            var objects = new List<Entity>();
            var seen = new HashSet<Entity>();

            foreach (Entity entity in source)
            {
                if (entity == Entity.Null || !seen.Add(entity) || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }

                if (em.HasComponent<Vehicle>(entity) || em.HasComponent<Creature>(entity) ||
                    (em.HasComponent<NetNode>(entity) && !em.HasComponent<Edge>(entity)))
                {
                    continue;
                }

                switch (GetCapturePriorityTier(em, entity))
                {
                    case 0: nets.Add(entity); break;
                    case 1: buildings.Add(entity); break;
                    case 2: areas.Add(entity); break;
                    default: objects.Add(entity); break;
                }
            }

            if (nets.Count > 1) nets.Sort(EntityOrder.ByIndex);
            if (buildings.Count > 1) buildings.Sort(EntityOrder.ByIndex);
            if (areas.Count > 1) areas.Sort(EntityOrder.ByIndex);
            if (objects.Count > 1) objects.Sort(EntityOrder.ByIndex);

            var ordered = new List<Entity>(nets.Count + buildings.Count + areas.Count + objects.Count);
            ordered.AddRange(nets);
            ordered.AddRange(buildings);
            ordered.AddRange(areas);
            ordered.AddRange(objects);
            return ordered;
        }

        private static SelectionCategory BudgetCategory(EntityManager em, Entity entity)
        {
            if (em.HasComponent<Edge>(entity)) return SelectionCategory.Network;
            if (em.HasComponent<Building>(entity)) return SelectionCategory.Building;
            if (em.HasComponent<Area>(entity)) return SelectionCategory.Area;
            return ClassifyObjectCategory(em, entity);
        }

        public bool PrepareBatchedCapture(EntityManager em, DeletionPlan fullPlan)
        {
            m_FrozenBatchCapture = null;
            m_DeletionCapture = null;
            if (HasActiveUndo || fullPlan == null || fullPlan.Submitted.Count == 0)
            {
                return false;
            }

            var frozen = new FrozenBatchCapture();
            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, fullPlan.Roots ?? fullPlan.Submitted);
            int totalWeight = 0;

            for (int i = 0; i < ordered.Count; i++)
            {
                Entity entity = ordered[i];
                if (totalWeight >= MaxEntitiesPerSnapshot)
                {
                    frozen.FrozenTruncated = true;
                    frozen.SkippedByBudget.Add(entity, BudgetCategory(em, entity));
                    continue;
                }

                int cursor = totalWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, fullPlan, ref cursor, ref localTruncated, out FrozenRootRecord record))
                {
                    record.Truncated = localTruncated;
                    frozen.Roots[entity] = record;
                    totalWeight = cursor;
                    if (localTruncated)
                    {
                        frozen.FrozenTruncated = true;
                    }
                }
            }

            frozen.FrozenTotalWeight = totalWeight;
            m_FrozenBatchCapture = frozen;
            return frozen.FrozenTruncated;
        }

        public void DiscardPreparedCapture()
        {
            m_FrozenBatchCapture = null;
        }

        public void RecordSubmittedBatch(EntityManager em, DeletionPlan submittedPlan)
        {
            if (HasActiveUndo || submittedPlan == null || submittedPlan.Submitted.Count == 0)
            {
                return;
            }

            if (m_FrozenBatchCapture == null)
            {
                CaptureBeforeDelete(em, submittedPlan, deferCommit: true);
                return;
            }

            var frozen = m_FrozenBatchCapture;
            var roots = submittedPlan.Roots ?? submittedPlan.Submitted;

            foreach (Entity entity in roots)
            {
                if (entity == Entity.Null || !frozen.RecordedRoots.Add(entity))
                {
                    continue;
                }

                if (frozen.Roots.TryGetValue(entity, out FrozenRootRecord frozenRec))
                {
                    frozen.AddSubmitted(frozenRec);
                    continue;
                }

                if (frozen.SkippedByBudget.TryGetValue(entity, out SelectionCategory category))
                {
                    frozen.SubmittedSkippedByBudget.Add(category, 1);
                    continue;
                }

                int tier = GetCapturePriorityTier(em, entity);
                if (frozen.SubmittedWeightUpToTier(tier) >= MaxEntitiesPerSnapshot)
                {
                    frozen.SubmittedSkippedByBudget.Add(BudgetCategory(em, entity), 1);
                    continue;
                }

                int cursor = 0;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, submittedPlan, ref cursor, ref localTruncated, out FrozenRootRecord fallbackRec))
                {
                    fallbackRec.Truncated = localTruncated;
                    frozen.AddSubmitted(fallbackRec);
                }
            }
        }

        public void CaptureBeforeDelete(EntityManager em, DeletionPlan plan, bool deferCommit = false)
        {
            if (plan == null || plan.Submitted.Count == 0)
            {
                return;
            }

            if (HasActiveUndo) return;
            var snapshot = m_DeletionCapture ?? new UndoSnapshot();
            int recordedWeight = snapshot.TotalCount;

            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, plan.Roots ?? plan.Submitted);
            for (int i = 0; i < ordered.Count; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(BudgetCategory(em, ordered[i]), 1);
                    continue;
                }

                Entity entity = ordered[i];
                int tempWeight = recordedWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, plan, ref tempWeight, ref localTruncated, out FrozenRootRecord record))
                {
                    if (localTruncated) snapshot.Truncated = true;
                    AppendCapturedRoot(snapshot, record, ref recordedWeight);
                }
            }

            snapshot.TotalCount = recordedWeight;

            if (deferCommit)
                m_DeletionCapture = snapshot;
            else
            {
                m_FrozenBatchCapture = null;
                if (Mod.Settings != null) m_Tracker.MaxHistory = Mod.Settings.MaxUndoHistorySteps;
                m_Tracker.OnCaptureCompleted(snapshot);
            }
        }

        private static bool TryCaptureSingleRoot(
            EntityManager em,
            Entity entity,
            DeletionPlan plan,
            ref int weightCursor,
            ref bool truncated,
            out FrozenRootRecord record)
        {
            record = null;
            if (!em.Exists(entity) || em.HasComponent<Deleted>(entity))
            {
                return false;
            }

            // Never recreate transient simulation entities (vehicles, citizens, animals).
            if (em.HasComponent<Vehicle>(entity) || em.HasComponent<Creature>(entity))
            {
                return false;
            }

            // Root nodes are recreated automatically from restored Edge NetCourse records.
            if (em.HasComponent<NetNode>(entity) && !em.HasComponent<Edge>(entity))
            {
                return false;
            }

            if (em.HasComponent<Edge>(entity))
            {
                bool hasOwner = em.HasComponent<Owner>(entity);
                bool ownerInPlan = false;
                if (hasOwner)
                {
                    Entity owner = em.GetComponentData<Owner>(entity).m_Owner;
                    ownerInPlan = owner != Entity.Null && (plan.Submitted.Contains(owner) || (plan.Roots != null && plan.Roots.Contains(owner)));
                }

                if (!ownerInPlan && em.HasComponent<Attached>(entity))
                {
                    Entity parent = em.GetComponentData<Attached>(entity).m_Parent;
                    if (parent != Entity.Null &&
                        (plan.Submitted.Contains(parent) || (plan.Roots != null && plan.Roots.Contains(parent))) &&
                        IsSubNetOf(em, parent, entity))
                    {
                        return false;
                    }
                }

                if (!SelectiveUndoLogic.ShouldCaptureEdgeAsStandalone(hasOwner, ownerInPlan))
                {
                    return false;
                }

                if (TryCaptureNetRecord(em, entity, out UndoNetRecord netRec))
                {
                    weightCursor++;
                    record = new FrozenRootRecord { Kind = UndoOperationKind.Net, Net = netRec, Weight = 1 };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Net, Failed = true };
                return true;
            }

            if (em.HasComponent<Area>(entity))
            {
                if (em.HasComponent<MapTile>(entity) || em.HasComponent<District>(entity) || em.HasComponent<OverlayDistrict>(entity))
                {
                    return false;
                }

                Entity liveOwner = Entity.Null;
                if (em.HasComponent<Owner>(entity))
                {
                    Entity areaOwner = em.GetComponentData<Owner>(entity).m_Owner;
                    if (areaOwner == Entity.Null || !em.Exists(areaOwner) || em.HasComponent<Deleted>(areaOwner) ||
                        (plan != null && (plan.Submitted.Contains(areaOwner) || (plan.Roots != null && plan.Roots.Contains(areaOwner)))))
                    {
                        return false;
                    }
                    liveOwner = areaOwner;
                }

                if (TryCaptureAreaRecord(em, entity, out UndoAreaRecord areaRec, liveOwner))
                {
                    weightCursor++;
                    record = new FrozenRootRecord { Kind = UndoOperationKind.Area, Area = areaRec, Weight = 1 };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Area, Failed = true };
                return true;
            }

            if (em.HasComponent<Building>(entity))
            {
                if (em.HasComponent<Owner>(entity))
                {
                    return false;
                }

                int weightBefore = weightCursor;
                int childNotCaptured = 0;
                if (TryCaptureBuildingRecord(em, entity, ref weightCursor, ref truncated, ref childNotCaptured, out UndoBuildingRecord bldRec))
                {
                    record = new FrozenRootRecord
                    {
                        Kind = UndoOperationKind.Building,
                        Building = bldRec,
                        Weight = weightCursor - weightBefore,
                        BuildingChildNotCaptured = childNotCaptured,
                    };
                    return true;
                }

                record = new FrozenRootRecord
                {
                    Kind = UndoOperationKind.Building,
                    Failed = true,
                    BuildingChildNotCaptured = childNotCaptured,
                };
                return true;
            }

            if (em.HasComponent<GameObject>(entity) && !em.HasComponent<Owner>(entity))
            {
                SelectionCategory objCategory = ClassifyObjectCategory(em, entity);
                if (SelectiveUndoClassifier.ToMaskBit(objCategory) == UndoAssetMask.None)
                {
                    return false;
                }

                if (TryCaptureObjectRecord(em, entity, objCategory, out UndoObjectRecord objRec))
                {
                    weightCursor++;
                    record = new FrozenRootRecord
                    {
                        Kind = UndoOperationKind.Object,
                        ObjCategory = objCategory,
                        Object = objRec,
                        Weight = 1,
                    };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Object, ObjCategory = objCategory, Failed = true };
                return true;
            }

            return false;
        }

        private static void AppendCapturedRoot(UndoSnapshot snapshot, FrozenRootRecord rec, ref int recordedWeight)
        {
            if (rec == null) return;
            switch (rec.Kind)
            {
                case UndoOperationKind.Net:
                    if (rec.Failed) snapshot.NotCaptured.Networks++;
                    else
                    {
                        snapshot.Nets.Add(rec.Net);
                        snapshot.Counts.Networks += rec.Weight;
                        recordedWeight += rec.Weight;
                    }
                    break;
                case UndoOperationKind.Area:
                    if (rec.Failed) snapshot.NotCaptured.Areas++;
                    else
                    {
                        snapshot.Areas.Add(rec.Area);
                        snapshot.Counts.Areas += rec.Weight;
                        recordedWeight += rec.Weight;
                    }
                    break;
                case UndoOperationKind.Building:
                    snapshot.NotCaptured.Buildings += rec.BuildingChildNotCaptured;
                    if (rec.Failed) snapshot.NotCaptured.Buildings++;
                    else
                    {
                        snapshot.Buildings.Add(rec.Building);
                        snapshot.Counts.Buildings += rec.Weight;
                        recordedWeight += rec.Weight;
                    }
                    break;
                case UndoOperationKind.Object:
                    if (rec.Failed) snapshot.NotCaptured.Add(rec.ObjCategory, 1);
                    else
                    {
                        snapshot.Objects.Add(rec.Object);
                        snapshot.Counts.Add(rec.ObjCategory, rec.Weight);
                        recordedWeight += rec.Weight;
                    }
                    break;
            }
        }

        private static void AppendSubmittedTier(UndoSnapshot snapshot, List<FrozenRootRecord> records, ref int recordedWeight)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    FrozenRootRecord omitted = records[i];
                    switch (omitted.Kind)
                    {
                        case UndoOperationKind.Net: snapshot.NotCaptured.Networks++; break;
                        case UndoOperationKind.Building: snapshot.NotCaptured.Buildings += 1 + omitted.BuildingChildNotCaptured; break;
                        case UndoOperationKind.Area: snapshot.NotCaptured.Areas++; break;
                        case UndoOperationKind.Object: snapshot.NotCaptured.Add(omitted.ObjCategory, 1); break;
                    }
                    continue;
                }

                FrozenRootRecord rec = records[i];
                if (rec.Truncated) snapshot.Truncated = true;
                AppendCapturedRoot(snapshot, rec, ref recordedWeight);
            }
        }

        internal DetachedSnapshot CaptureDetachedSnapshot(EntityManager em, DeletionPlan plan)
        {
            return MergeIntoDetachedSnapshot(em, null, plan, null);
        }

        internal DetachedSnapshot MergeIntoDetachedSnapshot(
            EntityManager em,
            DetachedSnapshot target,
            DeletionPlan plan,
            HashSet<Entity> seenOriginals)
        {
            if (plan == null || plan.Submitted.Count == 0)
            {
                return target;
            }

            UndoSnapshot snapshot = (target?.RawSnapshot as UndoSnapshot) ?? new UndoSnapshot();
            int recordedWeight = snapshot.TotalCount;

            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, plan.Roots ?? plan.Submitted);
            for (int i = 0; i < ordered.Count; i++)
            {
                Entity entity = ordered[i];
                if (seenOriginals != null && !seenOriginals.Add(entity))
                {
                    continue;
                }

                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(BudgetCategory(em, entity), 1);
                    continue;
                }

                int tempWeight = recordedWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, plan, ref tempWeight, ref localTruncated, out FrozenRootRecord record))
                {
                    if (localTruncated) snapshot.Truncated = true;
                    AppendCapturedRoot(snapshot, record, ref recordedWeight);
                }
            }

            snapshot.TotalCount = recordedWeight;
            return target != null && ReferenceEquals(target.RawSnapshot, snapshot)
                ? target
                : new DetachedSnapshot(snapshot, snapshot);
        }

        internal static DetachedSnapshot MergeDetachedSnapshots(DetachedSnapshot dstWrap, DetachedSnapshot srcWrap)
        {
            UndoSnapshot src = srcWrap?.RawSnapshot as UndoSnapshot;
            if (src == null || (src.TotalCount <= 0 && src.NotCaptured.Total <= 0))
            {
                return dstWrap;
            }
            UndoSnapshot dst = dstWrap?.RawSnapshot as UndoSnapshot;
            if (dst == null)
            {
                return srcWrap;
            }

            if (dst.TotalCount + src.TotalCount > MaxEntitiesPerSnapshot)
            {
                dst.Truncated = true;
                dst.NotCaptured.Add(src.Counts);
                dst.NotCaptured.Add(src.NotCaptured);
                return dstWrap;
            }

            dst.Nets.AddRange(src.Nets);
            dst.Areas.AddRange(src.Areas);
            dst.Buildings.AddRange(src.Buildings);
            dst.Objects.AddRange(src.Objects);
            dst.Counts.Buildings += src.Counts.Buildings;
            dst.Counts.Networks += src.Counts.Networks;
            dst.Counts.Areas += src.Counts.Areas;
            dst.Counts.Trees += src.Counts.Trees;
            dst.Counts.Props += src.Counts.Props;
            dst.Counts.Decals += src.Counts.Decals;
            dst.NotCaptured.Add(src.NotCaptured);
            dst.TotalCount += src.TotalCount;
            dst.Truncated |= src.Truncated;
            return dstWrap;
        }

        internal DetachedSnapshot FinalizeDeferredCaptureDetached()
        {
            UndoSnapshot snapshot = FinalizeDeferredCaptureInternal(default, salvageDeadRoots: false);
            return snapshot != null ? new DetachedSnapshot(snapshot, snapshot) : null;
        }

        internal DetachedSnapshot FinalizeDeferredCaptureDetached(EntityManager em)
        {
            UndoSnapshot snapshot = FinalizeDeferredCaptureInternal(em, salvageDeadRoots: true);
            return snapshot != null ? new DetachedSnapshot(snapshot, snapshot) : null;
        }

        private UndoSnapshot FinalizeDeferredCaptureInternal(EntityManager em, bool salvageDeadRoots)
        {
            FrozenBatchCapture frozen = m_FrozenBatchCapture;
            m_FrozenBatchCapture = null;

            UndoSnapshot snapshot = m_DeletionCapture;
            m_DeletionCapture = null;

            if (frozen != null && salvageDeadRoots)
            {
                // Batched deletion may cause CS2 to auto-destroy edge roots as collateral during an
                // earlier batch (e.g., an Attached building/object or dependent edge) before their own
                // batch runs Revalidate. Salvage any pre-frozen root that is now dead while never
                // capturing unsubmitted roots that remain alive.
                List<Entity> salvagedRoots = null;
                foreach (var kv in frozen.Roots)
                {
                    Entity entity = kv.Key;
                    if (entity == Entity.Null || frozen.RecordedRoots.Contains(entity)) continue;
                    if (!em.Exists(entity) || em.HasComponent<Deleted>(entity))
                    {
                        salvagedRoots ??= new List<Entity>();
                        salvagedRoots.Add(entity);
                    }
                }
                if (salvagedRoots != null)
                {
                    if (salvagedRoots.Count > 1) salvagedRoots.Sort(EntityOrder.ByIndex);
                    for (int i = 0; i < salvagedRoots.Count; i++)
                    {
                        Entity entity = salvagedRoots[i];
                        if (frozen.RecordedRoots.Add(entity) && frozen.Roots.TryGetValue(entity, out FrozenRootRecord rec))
                        {
                            frozen.AddSubmitted(rec);
                        }
                    }
                }

                List<Entity> salvagedSkipped = null;
                foreach (var kv in frozen.SkippedByBudget)
                {
                    Entity entity = kv.Key;
                    if (entity == Entity.Null || frozen.RecordedRoots.Contains(entity)) continue;
                    if (!em.Exists(entity) || em.HasComponent<Deleted>(entity))
                    {
                        salvagedSkipped ??= new List<Entity>();
                        salvagedSkipped.Add(entity);
                    }
                }
                if (salvagedSkipped != null)
                {
                    if (salvagedSkipped.Count > 1) salvagedSkipped.Sort(EntityOrder.ByIndex);
                    for (int i = 0; i < salvagedSkipped.Count; i++)
                    {
                        Entity entity = salvagedSkipped[i];
                        if (frozen.RecordedRoots.Add(entity) && frozen.SkippedByBudget.TryGetValue(entity, out SelectionCategory cat))
                        {
                            frozen.SubmittedSkippedByBudget.Add(cat, 1);
                        }
                    }
                }
            }

            if (frozen != null && frozen.RecordedRoots.Count > 0)
            {
                snapshot ??= new UndoSnapshot();
                int recordedWeight = snapshot.TotalCount;
                if (frozen.SubmittedSkippedByBudget.Total > 0)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(frozen.SubmittedSkippedByBudget);
                }

                AppendSubmittedTier(snapshot, frozen.SubmittedNets, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedBuildings, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedAreas, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedObjects, ref recordedWeight);
                snapshot.TotalCount = recordedWeight;
            }

            return snapshot;
        }

        public void CommitDeletionCapture()
        {
            UndoSnapshot snapshot = FinalizeDeferredCaptureInternal(default, salvageDeadRoots: false);
            if (snapshot != null)
            {
                if (Mod.Settings != null) m_Tracker.MaxHistory = Mod.Settings.MaxUndoHistorySteps;
                m_Tracker.OnCaptureCompleted(snapshot);
            }
        }

        internal static DetachedSnapshot KeepDetachedCategories(DetachedSnapshot wrap, UndoAssetMask mask)
        {
            if (!(wrap?.RawSnapshot is UndoSnapshot original)) return null;
            UndoCategoryCounts counts = original.Counts.Filter(mask);
            if (counts.Total == 0) return null;

            var remainder = new UndoSnapshot
            {
                Counts = counts,
                OperationId = original.OperationId,
                NotCaptured = original.NotCaptured.Filter(mask),
                TotalCount = counts.Total,
                Truncated = original.Truncated,
            };
            if ((mask & UndoAssetMask.Networks) != 0) remainder.Nets.AddRange(original.Nets);
            if ((mask & UndoAssetMask.Areas) != 0) remainder.Areas.AddRange(original.Areas);
            if ((mask & UndoAssetMask.Buildings) != 0) remainder.Buildings.AddRange(original.Buildings);
            foreach (var entity in original.Objects)
            {
                if ((SelectiveUndoClassifier.ToMaskBit(entity.Category) & mask) != 0)
                    remainder.Objects.Add(entity);
            }
            return new DetachedSnapshot(remainder, remainder);
        }

        internal bool StartDetachedUndo(DetachedSnapshot wrap, UndoAssetMask mask)
        {
            UndoSnapshot snap = wrap?.RawSnapshot as UndoSnapshot;
            if (snap == null || !m_Tracker.TryStartExternal(snap, mask))
            {
                return false;
            }

            m_JunctionSnapshotBuilds = 0;
            m_JunctionLookups = 0;
            m_JunctionScans = 0;
            m_JunctionSnapshotNodes = 0;

            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_BatchPolicy = new UndoBatchPolicy(snap.TotalCount);
            m_OwnerPrefabs.Clear();
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = true;
            m_AmbiguousOwners = 0;
            m_ConnectivitySkips = 0;
            m_OccupiedRestores = 0;
            m_LaneUnconfirmed = 0;
            m_NetIdentityRejected = 0;
            m_NetVerdictMisses = 0;
            m_NetPositionRejected = 0;
            m_MaxNetPosDrift = 0f;

            snap.Verdicts = null;
            snap.IdentityGate = false;
            snap.EmittedNets.Clear();
            snap.EmittedNetIndices.Clear();
            snap.EmittedNetClaims = null;
            if ((mask & UndoAssetMask.Buildings) != 0)
            {
                foreach (var building in snap.Buildings)
                {
                    m_OwnerPrefabs.Add(building.Prefab);
                    if (building.Upgrades != null) foreach (var upgrade in building.Upgrades) m_OwnerPrefabs.Add(upgrade.Prefab);
                    if (building.SubObjectSubs != null) foreach (var sub in building.SubObjectSubs) m_OwnerPrefabs.Add(sub.OwnerDef.m_Prefab);
                }
            }
            snap.Operations = EnumerateOperations(snap, mask).GetEnumerator();
            snap.ActiveMask = mask;
            m_NextAllowedFrame = UnityEngine.Time.frameCount;
            return true;
        }

        public bool StartUndo(UndoAssetMask mask)
        {
            if (!m_Tracker.TryStartOrResume(mask, out UndoSnapshot snap, out UndoAssetMask activeMask, out bool isResume))
            {
                return false;
            }

            m_JunctionSnapshotBuilds = 0;
            m_JunctionLookups = 0;
            m_JunctionScans = 0;
            m_JunctionSnapshotNodes = 0;

            if (isResume)
            {
                // A pause is when the city can change: the player may link a new road into a junction
                // this undo judged safe before pausing. Dropping the cache and raising the identity
                // gate makes the next Step decide by identity again; its own emitted segments are told
                // apart by <see cref="UndoSnapshot.EmittedNets"/>, so re-deciding cannot turn this
                // undo's own work into a foreign newcomer.
                snap.Verdicts = null;
                snap.IdentityGate = true;
                snap.ActiveMask = activeMask;
                if (m_WaitingOperation.HasValue) m_OwnerWaitStarted = UnityEngine.Time.frameCount;
                return true;
            }

            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_BatchPolicy = new UndoBatchPolicy(snap.TotalCount);
            m_OwnerPrefabs.Clear();
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = true;
            m_AmbiguousOwners = 0;
            m_ConnectivitySkips = 0;
            m_OccupiedRestores = 0;
            m_LaneUnconfirmed = 0;
            m_NetIdentityRejected = 0;
            m_NetVerdictMisses = 0;
            m_NetPositionRejected = 0;
            m_MaxNetPosDrift = 0f;

            // A snapshot object is reused as history moves, so a fresh start must clear what the
            // previous use of this snapshot left behind: a stale gate would make identity checks run
            // on a batch that is not a resume, and stale emitted records would excuse edges this run
            // never built.
            snap.Verdicts = null;
            snap.IdentityGate = false;
            snap.EmittedNets.Clear();
            snap.EmittedNetIndices.Clear();
            snap.EmittedNetClaims = null;
            if ((activeMask & UndoAssetMask.Buildings) != 0)
            {
                foreach (var building in snap.Buildings)
                {
                    m_OwnerPrefabs.Add(building.Prefab);
                    if (building.Upgrades != null) foreach (var upgrade in building.Upgrades) m_OwnerPrefabs.Add(upgrade.Prefab);
                    if (building.SubObjectSubs != null) foreach (var sub in building.SubObjectSubs) m_OwnerPrefabs.Add(sub.OwnerDef.m_Prefab);
                }
            }
            snap.Operations = EnumerateOperations(snap, activeMask).GetEnumerator();
            snap.ActiveMask = activeMask;
            m_NextAllowedFrame = UnityEngine.Time.frameCount;
            return true;
        }

        public bool CancelActiveUndo()
        {
            return m_Tracker.Pause();
        }

        private struct PrefabSubNetEnv
        {
            public TerrainSystem TerrainSystem;
            public WaterSystem WaterSystem;
            public bool IsLeftHandTraffic;
            public bool TerrainAttempted;
            public bool TerrainAcquired;
            public bool HasTerrain;
            public TerrainHeightData TerrainData;
            public bool WaterAttempted;
            public bool WaterAcquired;
            public bool HasWater;
            public WaterSurfaceData<SurfaceWater> WaterData;
        }

        // Counts successful creation requests, never claims that simulation state was restored.
        public bool Step(EntityManager em, EntityCommandBuffer ecb, out bool completed)
        {
            return Step(em, ecb, null, null, false, out completed);
        }

        public bool Step(
            EntityManager em,
            EntityCommandBuffer ecb,
            TerrainSystem terrainSystem,
            WaterSystem waterSystem,
            bool isLeftHandTraffic,
            out bool completed)
        {
            completed = false;
            m_TempBuildingEmittedThisStep = false;
            if (!IsInProgress) return false;
            int frame = UnityEngine.Time.frameCount;
            if (frame != m_LastObservedFrame)
            {
                m_BatchPolicy.ObserveFrame(UnityEngine.Time.unscaledDeltaTime);
                m_LastObservedFrame = frame;
            }
            if (frame == m_LastStepFrame || frame < m_NextAllowedFrame) return false;

            // Hard gate at the actual write boundary: this is the only place that emits rebuilt
            // entities, so no path can restore into a build that was not verified for rebuilding.
            if (!MarqueeDeleteToolSystem.CanRebuildNow)
            {
                MarqueeDeleteToolSystem.AppendStatusLine("[State: undo-blocked, Reason: UndoRebuild " + MarqueeDeleteToolSystem.TierFor(CompatibilityGroup.UndoRebuild) + ", Stage: emit]");
                m_WaitingOperation = null;
                UndoSnapshot blockedSnapshot = m_Tracker.ActiveSnapshot;
                blockedSnapshot?.Operations?.Dispose();
                QueueConnectionRefresh(blockedSnapshot);
                m_Tracker.FailActive("UndoUnavailable");
                completed = true;
                return true;
            }

            m_LastStepFrame = frame;
            long started = Stopwatch.GetTimestamp();
            EnsurePreExistingSnapshot(em);
            var snap = m_Tracker.ActiveSnapshot;

            // Resume preflight additionally matches rebuilt edges across all remaining segments.
            // Every emission also checks the live endpoints it resolves.
            EnsureNetVerdicts(em, snap);
            double budget = StepTimeBudgetMs * Stopwatch.Frequency / 1000.0;
            int attempted = 0, buildings = 0, networks = 0;
            bool waiting = false, saturated = false, hitBoundary = false;
            const float SubNetBuildingIsolationRadiusSq = 48f * 48f;
            List<float3> emittedSubNetBuildingPositions = null;
            bool allowSpatialTempBatch = UseTempModeForBuildingUnits && EnableSpatialBuildingBatching &&
                                         snap.Buildings.Count >= SpatialBuildingBatcher.MinBatchBuildingCount;
            List<SpatialBuildingBatcher.SpatialBuildingSlot> tempBuildingBatch = null;
            var env = new PrefabSubNetEnv
            {
                TerrainSystem = terrainSystem,
                WaterSystem = waterSystem,
                IsLeftHandTraffic = isLeftHandTraffic,
            };
            try
            {
                while (attempted < MaxRequestsPerStep)
                {
                    if (!m_WaitingOperation.HasValue && !snap.Operations.MoveNext())
                    {
                        if (m_TempBuildingEmittedThisStep)
                        {
                            // Wait for Frame F+1 ApplyTool to promote the emitted Temp building(s)
                            // before completing the snapshot and scheduling ConnectionRefresh on Frame F+2.
                            break;
                        }
                        snap.Operations.Dispose();
                        QueueConnectionRefresh(snap);
                        InvalidateLiveSpatialCaches();
                        m_Tracker.CompleteActive();
                        LogRestoreAudit(snap);
                        completed = true;
                        return true;
                    }
                    UndoOperation op = m_WaitingOperation ?? snap.Operations.Current;
                    if (op.Kind == UndoOperationKind.Boundary)
                    {
                        hitBoundary = true;
                        break;
                    }
                    bool buildingRequest = op.Kind == UndoOperationKind.Building || op.Kind == UndoOperationKind.Upgrade || op.Kind == UndoOperationKind.BuildingUnit || op.Kind == UndoOperationKind.SubObjectUnit;
                    bool networkRequest = op.Kind == UndoOperationKind.Net || op.Kind == UndoOperationKind.Area;

                    // Keep adjacent buildings with SubNets (<=48m XZ) in separate frames so their LocalConnect
                    // nodes never cross-wire, while allowing distant buildings (>48m) to batch in the same frame.
                    bool nearEmittedSubNetBuilding = false;
                    if (emittedSubNetBuildingPositions != null &&
                        (op.Kind == UndoOperationKind.BuildingUnit || op.Kind == UndoOperationKind.SubObjectUnit))
                    {
                        float3 candidatePos = op.Kind == UndoOperationKind.BuildingUnit
                            ? op.Building.Position
                            : op.SubObjectSubs.OwnerDef.m_Position;
                        for (int p = 0; p < emittedSubNetBuildingPositions.Count; p++)
                        {
                            float dx = candidatePos.x - emittedSubNetBuildingPositions[p].x;
                            float dz = candidatePos.z - emittedSubNetBuildingPositions[p].z;
                            if (dx * dx + dz * dz <= SubNetBuildingIsolationRadiusSq)
                            {
                                nearEmittedSubNetBuilding = true;
                                break;
                            }
                        }
                    }

                    bool tempBuildingRequest = UseTempModeForBuildingUnits && op.Kind == UndoOperationKind.BuildingUnit;
                    if (m_TempBuildingEmittedThisStep && !tempBuildingRequest)
                    {
                        // Never mix non-BuildingUnit ops into an active Temp building wave.
                        m_WaitingOperation = op;
                        m_OwnerWaitStarted = -1;
                        saturated = true;
                        break;
                    }
                    if (tempBuildingRequest && attempted > 0)
                    {
                        if (!allowSpatialTempBatch || tempBuildingBatch == null)
                        {
                            // Give each whole-building Temp -> ApplyTool cycle its own clean frame so
                            // unrelated roads/areas/other buildings never mix into the Temp batch.
                            m_WaitingOperation = op;
                            m_OwnerWaitStarted = -1;
                            saturated = true;
                            break;
                        }

                        var candidateSlot = new SpatialBuildingBatcher.SpatialBuildingSlot
                        {
                            Position = op.Building.Position,
                            OriginalRoadEdge = op.Building.OriginalRoadEdge,
                        };
                        if (!SpatialBuildingBatcher.CanJoinCurrentTempBatch(tempBuildingBatch, in candidateSlot))
                        {
                            m_WaitingOperation = op;
                            m_OwnerWaitStarted = -1;
                            saturated = true;
                            break;
                        }
                    }

                    int effectiveBuildingLimit = allowSpatialTempBatch
                        ? Math.Max(m_BatchPolicy.BuildingLimit, SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle)
                        : m_BatchPolicy.BuildingLimit;
                    if (nearEmittedSubNetBuilding ||
                        attempted >= m_BatchPolicy.SimpleLimit ||
                        (attempted > 0 && Stopwatch.GetTimestamp() - started >= budget) ||
                        (buildingRequest && buildings >= effectiveBuildingLimit) ||
                        (networkRequest && networks >= m_BatchPolicy.NetworkLimit))
                    {
                        m_WaitingOperation = op;
                        m_OwnerWaitStarted = -1;
                        saturated = true;
                        break;
                    }
                    Entity owner = Entity.Null;
                    bool ownerValid = !op.HasOwner || TryResolveOwner(em, op.Owner, out owner);
                    if (ownerValid && op.AncestorPrefab != Entity.Null)
                        ownerValid = TryResolveOwner(em, op.Ancestor, out _);
                    bool knownFailure = op.HasOwner && (m_FailedOwners.Contains(op.Owner) ||
                        (op.AncestorPrefab != Entity.Null && m_FailedOwners.Contains(op.Ancestor)));
                    if (!ownerValid && !knownFailure && (m_OwnerWaitStarted < 0 || frame - m_OwnerWaitStarted < 120))
                    {
                        if (m_OwnerWaitStarted < 0) m_OwnerWaitStarted = frame;
                        if (frame - m_OwnerWaitStarted >= 30) m_Tracker.SetNotice("UndoWaitingOwner");
                        m_WaitingOperation = op;
                        waiting = true;
                        break;
                    }
                    if (m_Tracker.Notice == "UndoWaitingOwner")
                    {
                        m_Tracker.RestoreActiveNotice();
                    }
                    m_WaitingOperation = null;
                    m_OwnerWaitStarted = -1;
                    if (!ownerValid && op.HasOwner)
                    {
                        // An owner that could not be proven is not a timeout; the UI must not report it as
                        // one, because waiting longer would never resolve it.
                        if (!m_FailedOwners.Contains(op.Owner))
                        {
                            snap.HasOwnerTimeout = true;
                        }
                        m_FailedOwners.Add(op.Owner);
                    }
                    bool valid = false;
                    bool handledCounts = false;
                    if (op.Kind == UndoOperationKind.SubObjectUnit)
                    {
                        handledCounts = true;
                        if (!ownerValid)
                        {
                            snap.SkippedCount += CountSubObjectUnitItems(op.SubObjectSubs);
                        }
                        else
                        {
                            valid = EmitSubObjectUnit(em, ecb, snap, op.SubObjectSubs, owner, ref env, out bool subEmittedSubNets);
                            if (subEmittedSubNets)
                            {
                                emittedSubNetBuildingPositions ??= new List<float3>(4);
                                emittedSubNetBuildingPositions.Add(op.SubObjectSubs.OwnerDef.m_Position);
                            }
                        }
                    }
                    else if (ownerValid) switch (op.Kind)
                    {
                        case UndoOperationKind.Net:
                            valid = ValidPrefab<Game.Prefabs.NetData>(em, op.Net.Prefab) &&
                                    (op.Net.IsNodeOnly || IsBezierFinite(op.Net.Curve)) &&
                                    (op.HasOwner || (NetLinksIntact(em, op.Net, op.NetIndex, snap) && LaneEvidenceConfirmed(op.Net)));
                            if (valid)
                            {
                                if (EmitNetRecord(em, ecb, op.Net, op.HasOwner, owner, 2.0f, out NetCourse submitted, snap))
                                {
                                    if (!op.HasOwner)
                                    {
                                        // The submitted course may have snapped to a surviving junction.
                                        // Use its shape when later batches check who built this edge.
                                        snap.EmittedNets.Add(new EmittedNet
                                        {
                                            Prefab = op.Net.Prefab,
                                            Length = submitted.m_Length,
                                            SubmittedStart = submitted.m_StartPosition.m_Entity,
                                            SubmittedEnd = submitted.m_EndPosition.m_Entity,
                                            SubmittedStartPos = submitted.m_StartPosition.m_Position,
                                            SubmittedEndPos = submitted.m_EndPosition.m_Position,
                                        });
                                        snap.EmittedNetIndices.Add(op.NetIndex);
                                        if (!op.Net.IsNodeOnly)
                                        {
                                            snap.SubmittedNets.Add(new UndoNetRefreshTarget(op.Net.Prefab, submitted.m_Curve));
                                            Remaps?.ExpectNet(op.Net.Original, op.Net.Prefab, op.Net.Seed, submitted.m_Curve);
                                        }
                                    }
                                }
                                else
                                {
                                    valid = false;
                                }
                            }
                            break;
                        case UndoOperationKind.Area:
                            valid = ValidPrefab<Game.Prefabs.AreaData>(em, op.Area.Prefab) &&
                                    EmitAreaRecord(em, ecb, op.Area, op.HasOwner, owner);
                            if (valid && !op.HasOwner && op.Area.LiveOwner == Entity.Null && op.Area.Original != Entity.Null &&
                                op.Area.Nodes != null && op.Area.Nodes.Length > 0)
                            {
                                Remaps?.ExpectArea(op.Area.Original, op.Area.Prefab, op.Area.Seed, op.Area.Nodes[0].m_Position);
                            }
                            break;
                        case UndoOperationKind.Building:
                            valid = ValidObject(em, op.Building.Prefab, op.Building.Position, op.Building.Rotation) &&
                                    !OccupiedBeforeRestore(op.Building.Prefab, op.Building.Position) &&
                                    EmitBuildingRoot(em, ecb, snap, op.Building);
                            break;
                        case UndoOperationKind.Upgrade:
                            valid = ValidObject(em, op.Upgrade.Prefab, op.Upgrade.Position, op.Upgrade.Rotation);
                            if (valid) EmitUpgrade(em, ecb, op.Upgrade, owner);
                            break;
                        case UndoOperationKind.Object:
                            valid = ValidObject(em, op.Object.Prefab, op.Object.Position, op.Object.Rotation) &&
                                    EmitObjectRecord(em, ecb, op.Object);
                            break;
                        case UndoOperationKind.BuildingUnit:
                            handledCounts = true;
                            valid = EmitBuildingUnit(em, ecb, snap, op.Building, ref env, UseTempModeForBuildingUnits, out bool emittedSubNets);
                            if (emittedSubNets)
                            {
                                emittedSubNetBuildingPositions ??= new List<float3>(4);
                                emittedSubNetBuildingPositions.Add(op.Building.Position);
                            }
                            if (valid && UseTempModeForBuildingUnits)
                            {
                                m_TempBuildingEmittedThisStep = true;
                                if (allowSpatialTempBatch)
                                {
                                    tempBuildingBatch ??= new List<SpatialBuildingBatcher.SpatialBuildingSlot>(SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle);
                                    tempBuildingBatch.Add(new SpatialBuildingBatcher.SpatialBuildingSlot
                                    {
                                        Position = op.Building.Position,
                                        OriginalRoadEdge = op.Building.OriginalRoadEdge,
                                    });
                                }
                            }
                            break;
                    }
                    if (!handledCounts)
                    {
                        if (valid) snap.RestoredCount++;
                        else
                        {
                            snap.SkippedCount++;
                            if (op.Kind == UndoOperationKind.Building) m_FailedOwners.Add(new OwnerDefinition { m_Prefab = op.Building.Prefab, m_Position = op.Building.Position, m_Rotation = op.Building.Rotation });
                            if (op.Kind == UndoOperationKind.Upgrade) m_FailedOwners.Add(new OwnerDefinition { m_Prefab = op.Upgrade.Prefab, m_Position = op.Upgrade.Position, m_Rotation = op.Upgrade.Rotation });
                        }
                    }
                    attempted++;
                    if (buildingRequest) buildings++;
                    if (networkRequest) networks++;
                    if (m_TempBuildingEmittedThisStep &&
                        (!allowSpatialTempBatch ||
                         (tempBuildingBatch != null && tempBuildingBatch.Count >= SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle)))
                    {
                        // Strictly one whole building per Temp -> ApplyTool cycle (or up to 8 spatially isolated buildings when enabled); Frame F+1 runs ApplyTool.
                        break;
                    }
                }
            }
            finally
            {
                if (env.TerrainAcquired && env.TerrainSystem != null)
                {
                    env.TerrainSystem.AddCPUHeightReader(default(JobHandle));
                }
                if (env.WaterAcquired && env.WaterSystem != null)
                {
                    env.WaterSystem.AddSurfaceReader(default(JobHandle));
                }
            }
            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            m_BatchPolicy.FinishBatch(elapsedMs, saturated || attempted == MaxRequestsPerStep, waiting);
            int stepWait = m_TempBuildingEmittedThisStep ? 2 : m_BatchPolicy.FrameGap;
            if (!m_TempBuildingEmittedThisStep && hitBoundary && (snap.ActiveMask & UndoAssetMask.Buildings) != 0 && snap.Nets.Count > 0 && snap.Buildings.Count > 0)
            {
                stepWait = Math.Max(stepWait, 5);
            }
            m_NextAllowedFrame = frame + stepWait;
            return true;
        }

        private static bool HasDeferredUpgrades(in UndoBuildingRecord building)
        {
            if (building.Upgrades == null || building.Upgrades.Count == 0) return false;
            if (!building.HasOwnerSubBuffer) return true;
            for (int i = 0; i < building.Upgrades.Count; i++)
            {
                if (!building.Upgrades[i].IsPhysical) return true;
            }
            return false;
        }

        private static bool HasDeferredSubObjectSubs(in UndoBuildingRecord building)
        {
            return building.SubObjectSubs != null && building.SubObjectSubs.Count > 0;
        }

        private IEnumerable<UndoOperation> EnumerateOperations(UndoSnapshot snap, UndoAssetMask mask)
        {
            int netIndex = 0;
            bool emittedNetsOrBuildings = false;
            if ((mask & UndoAssetMask.Networks) != 0)
            {
                foreach (var net in snap.Nets)
                {
                    emittedNetsOrBuildings = true;
                    yield return new UndoOperation { Kind = UndoOperationKind.Net, Net = net, NetIndex = netIndex++ };
                }
            }
            if ((mask & UndoAssetMask.Areas) != 0)
            {
                foreach (var area in snap.Areas) yield return new UndoOperation { Kind = UndoOperationKind.Area, Area = area };
            }
            if ((mask & UndoAssetMask.Buildings) != 0)
            {
                if ((mask & UndoAssetMask.Networks) != 0 && snap.Nets.Count > 0 && snap.Buildings.Count > 0)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                }

                bool anyDeferredUpgrades = false;
                bool anyDeferredSubObjectSubs = false;
                if (UseTempModeForBuildingUnits && EnableSpatialBuildingBatching &&
                    snap.Buildings.Count >= SpatialBuildingBatcher.MinBatchBuildingCount)
                {
                    var slots = new SpatialBuildingBatcher.SpatialBuildingSlot[snap.Buildings.Count];
                    for (int i = 0; i < snap.Buildings.Count; i++)
                    {
                        slots[i] = new SpatialBuildingBatcher.SpatialBuildingSlot
                        {
                            Position = snap.Buildings[i].Position,
                            OriginalRoadEdge = snap.Buildings[i].OriginalRoadEdge,
                        };
                    }
                    List<List<int>> waves = SpatialBuildingBatcher.PartitionIndicesIntoSpatialBatches(slots);
                    for (int w = 0; w < waves.Count; w++)
                    {
                        List<int> wave = waves[w];
                        for (int k = 0; k < wave.Count; k++)
                        {
                            UndoBuildingRecord building = snap.Buildings[wave[k]];
                            emittedNetsOrBuildings = true;
                            if (!anyDeferredUpgrades && HasDeferredUpgrades(building)) anyDeferredUpgrades = true;
                            if (!anyDeferredSubObjectSubs && HasDeferredSubObjectSubs(building)) anyDeferredSubObjectSubs = true;
                            yield return new UndoOperation { Kind = UndoOperationKind.BuildingUnit, Building = building };
                        }
                    }
                }
                else
                {
                    foreach (var building in snap.Buildings)
                    {
                        emittedNetsOrBuildings = true;
                        if (!anyDeferredUpgrades && HasDeferredUpgrades(building)) anyDeferredUpgrades = true;
                        if (!anyDeferredSubObjectSubs && HasDeferredSubObjectSubs(building)) anyDeferredSubObjectSubs = true;
                        yield return new UndoOperation { Kind = UndoOperationKind.BuildingUnit, Building = building };
                    }
                }

                // FindOwnersSystem2 runs BEFORE SubObjectSystem in Modification2B and unconditionally
                // strips OwnerDefinition, so SubObject-owned SubNets/SubAreas MUST wait until after a
                // Boundary when SubObjectSystem has spawned the live SubObject entities.
                if (anyDeferredSubObjectSubs || anyDeferredUpgrades)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                    if (anyDeferredSubObjectSubs)
                    {
                        foreach (var building in snap.Buildings)
                        {
                            if (!HasDeferredSubObjectSubs(building)) continue;
                            var bldOwner = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
                            for (int s = 0; s < building.SubObjectSubs.Count; s++)
                            {
                                UndoSubObjectSubs sub = building.SubObjectSubs[s];
                                yield return new UndoOperation
                                {
                                    Kind = UndoOperationKind.SubObjectUnit,
                                    SubObjectSubs = sub,
                                    HasOwner = true,
                                    AncestorPrefab = building.Prefab,
                                    Ancestor = bldOwner,
                                    Owner = sub.OwnerDef,
                                };
                            }
                        }
                    }
                    if (anyDeferredUpgrades)
                    {
                        foreach (var building in snap.Buildings)
                        {
                            if (!HasDeferredUpgrades(building)) continue;
                            var owner = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
                            foreach (var upgrade in building.Upgrades)
                            {
                                if (building.HasOwnerSubBuffer && upgrade.IsPhysical) continue;
                                yield return new UndoOperation { Kind = UndoOperationKind.Upgrade, Upgrade = upgrade, HasOwner = true, Owner = owner };
                                bool hasUpgradeChildren = (upgrade.SubAreas != null && upgrade.SubAreas.Count > 0) ||
                                                          upgrade.PrefabSubNetCount > 0 ||
                                                          (upgrade.SubNets != null && upgrade.SubNets.Count > 0);
                                if (hasUpgradeChildren)
                                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                                var upgradeOwner = new OwnerDefinition { m_Prefab = upgrade.Prefab, m_Position = upgrade.Position, m_Rotation = upgrade.Rotation };
                                if (upgrade.SubAreas != null) foreach (var area in upgrade.SubAreas) yield return new UndoOperation { Kind = UndoOperationKind.Area, Area = area, HasOwner = true, AncestorPrefab = building.Prefab, Ancestor = owner, Owner = upgradeOwner };
                                if (upgrade.PrefabSubNetCount > 0)
                                {
                                    yield return new UndoOperation
                                    {
                                        Kind = UndoOperationKind.SubObjectUnit,
                                        SubObjectSubs = new UndoSubObjectSubs
                                        {
                                            OwnerDef = upgradeOwner,
                                            Seed = upgrade.Seed,
                                            PrefabSubNetCount = upgrade.PrefabSubNetCount,
                                        },
                                        HasOwner = true,
                                        AncestorPrefab = building.Prefab,
                                        Ancestor = owner,
                                        Owner = upgradeOwner,
                                    };
                                }
                                else if (upgrade.SubNets != null)
                                {
                                    foreach (var net in upgrade.SubNets) yield return new UndoOperation { Kind = UndoOperationKind.Net, Net = net, NetIndex = netIndex++, HasOwner = true, AncestorPrefab = building.Prefab, Ancestor = owner, Owner = upgradeOwner };
                                }
                            }
                        }
                    }
                }
            }

            bool needObjectBoundary = false;
            if (emittedNetsOrBuildings)
            {
                foreach (var obj in snap.Objects)
                {
                    UndoAssetMask bit = SelectiveUndoClassifier.ToMaskBit(obj.Category);
                    if ((mask & bit) != 0 && obj.AttachedInfo.OriginalEntity != Entity.Null)
                    {
                        needObjectBoundary = true;
                        break;
                    }
                }
            }
            if (needObjectBoundary)
            {
                yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
            }

            foreach (var obj in snap.Objects)
            {
                UndoAssetMask bit = SelectiveUndoClassifier.ToMaskBit(obj.Category);
                if ((mask & bit) != 0)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Object, Object = obj };
                }
            }
        }

        private static bool ValidPrefab<T>(EntityManager em, Entity prefab) where T : unmanaged, IComponentData =>
            prefab != Entity.Null && em.Exists(prefab) && !em.HasComponent<Deleted>(prefab) && em.HasComponent<T>(prefab);

        private static bool ValidObject(EntityManager em, Entity prefab, float3 position, quaternion rotation) =>
            ValidPrefab<ObjectData>(em, prefab) && em.GetComponentData<ObjectData>(prefab).m_Archetype.Valid &&
            IsFinite(position) && IsFinite(rotation) && math.lengthsq(rotation.value) > 0.5f;

        /// <summary>
        /// Records the same-model buildings that already stand before this undo creates anything, so a
        /// later match can tell "the game kept a building there" from "this undo just built it".
        /// </summary>
        private void EnsurePreExistingSnapshot(EntityManager em)
        {
            if (!m_NeedPreExistingSnapshot) return;
            m_NeedPreExistingSnapshot = false;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            if (m_OwnerPrefabs.Count == 0) return;

            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Objects.Transform>()))
            using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                foreach (Entity candidate in entities)
                {
                    if (em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate)) continue;
                    Entity prefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                    bool isBuilding = em.HasComponent<Building>(candidate);
                    if (!isBuilding && !m_OwnerPrefabs.Contains(prefab)) continue;
                    var transform = em.GetComponentData<Game.Objects.Transform>(candidate);
                    int idx = m_PreExistingOwners.Count;
                    m_PreExistingOwners.Add(new PreExistingOwner { Prefab = prefab, Position = transform.m_Position, IsBuilding = isBuilding });
                    long cellKey = SpatialCellKey(SpatialCellCoord(transform.m_Position.x), SpatialCellCoord(transform.m_Position.z));
                    if (!m_PreExistingOwnerGrid.TryGetValue(cellKey, out List<int> bucket))
                    {
                        bucket = new List<int>(4);
                        m_PreExistingOwnerGrid[cellKey] = bucket;
                    }
                    bucket.Add(idx);
                }
            }
        }

        private bool IsPreExisting(Entity prefab, float3 position)
        {
            if (m_PreExistingOwnerGrid.Count == 0) return false;
            float limit = OccupancyPolicy.OverlapRadius * OccupancyPolicy.OverlapRadius;
            int baseCx = SpatialCellCoord(position.x);
            int baseCz = SpatialCellCoord(position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_PreExistingOwnerGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out List<int> bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        PreExistingOwner existing = m_PreExistingOwners[bucket[i]];
                        if (existing.Prefab != prefab) continue;
                        if (math.distancesq(existing.Position, position) <= limit) return true;
                    }
                }
            }
            return false;
        }

        private bool HasPreExistingBuildingAt(float3 position)
        {
            if (m_PreExistingOwnerGrid.Count == 0) return false;
            int baseCx = SpatialCellCoord(position.x);
            int baseCz = SpatialCellCoord(position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_PreExistingOwnerGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out List<int> bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        PreExistingOwner existing = m_PreExistingOwners[bucket[i]];
                        if (existing.IsBuilding && math.distancesq(existing.Position, position) <= 0.01f) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// A building is not rebuilt where a same-model building already stands: the lot is taken, and
        /// attaching this record's upgrades to that unrelated building would be worse than skipping it.
        /// </summary>
        private bool OccupiedBeforeRestore(Entity prefab, float3 position)
        {
            if (!IsPreExisting(prefab, position) && !HasPreExistingBuildingAt(position))
                return false;
            m_OccupiedRestores++;
            return true;
        }

        private bool TryResolveOwner(EntityManager em, OwnerDefinition definition, out Entity owner)
        {
            owner = Entity.Null;
            if (m_FailedOwners.Contains(definition)) return false;
            if (m_ResolvedOwners.TryGetValue(definition, out owner))
            {
                if (OwnerMatches(em, owner, definition)) return true;
                m_ResolvedOwners.Remove(definition);
            }

            if (m_OwnerIndexFrame != UnityEngine.Time.frameCount)
            {
                m_OwnerIndex.Clear();
                using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Objects.Transform>()))
                using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    foreach (Entity candidate in entities)
                    {
                        if (em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate)) continue;
                        Entity prefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                        if (!m_OwnerPrefabs.Contains(prefab)) continue;
                        if (!m_OwnerIndex.TryGetValue(prefab, out var matches)) m_OwnerIndex[prefab] = matches = new List<Entity>();
                        matches.Add(candidate);
                    }
                }
                m_OwnerIndexFrame = UnityEngine.Time.frameCount;
            }

            OwnerMatchStatus status = MatchOwner(em, definition, out owner);
            if (status == OwnerMatchStatus.Unique && owner != Entity.Null && em.Exists(owner))
            {
                m_ResolvedOwners[definition] = owner;
                return true;
            }

            // Unique without a live entity is a wiring fault, not a host: never let it through.
            if (status == OwnerMatchStatus.Unique) status = OwnerMatchStatus.NotFound;

            owner = Entity.Null;
            if (status == OwnerMatchStatus.NotFound) return false;

            // Ambiguous, or the only match stood there before this undo: the host cannot be proven to be
            // the object this undo created, so its children are not attached. Recording the failure also
            // stops the wait loop straight away instead of waiting for a host that will never appear.
            m_AmbiguousOwners++;
            m_FailedOwners.Add(definition);
            return false;
        }

        private OwnerMatchStatus MatchOwner(EntityManager em, OwnerDefinition definition, out Entity owner)
        {
            owner = Entity.Null;
            if (!m_OwnerIndex.TryGetValue(definition.m_Prefab, out var candidates) || candidates == null || candidates.Count == 0)
            {
                return OwnerMatchStatus.NotFound;
            }

            // A coarse radius keeps the policy input small; the policy itself applies the exact position
            // and rotation tolerances.
            const float coarseRadiusSq = 16f;
            if (m_OwnerCandidates.Length < candidates.Count)
            {
                m_OwnerCandidates = new OwnerCandidate[candidates.Count];
            }

            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Entity candidate = candidates[i];
                if (!em.Exists(candidate) || em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate) ||
                    !em.HasComponent<Game.Objects.Transform>(candidate))
                {
                    continue;
                }

                var transform = em.GetComponentData<Game.Objects.Transform>(candidate);
                if (math.distancesq(transform.m_Position, definition.m_Position) > coarseRadiusSq) continue;

                m_OwnerCandidates[count++] = new OwnerCandidate
                {
                    Slot = i,
                    X = transform.m_Position.x,
                    Y = transform.m_Position.y,
                    Z = transform.m_Position.z,
                    QX = transform.m_Rotation.value.x,
                    QY = transform.m_Rotation.value.y,
                    QZ = transform.m_Rotation.value.z,
                    QW = transform.m_Rotation.value.w,
                    PreExisting = IsPreExisting(definition.m_Prefab, transform.m_Position),
                };
            }

            OwnerMatchStatus status = OwnerMatchPolicy.Resolve(m_OwnerCandidates, count,
                definition.m_Position.x, definition.m_Position.y, definition.m_Position.z,
                definition.m_Rotation.value.x, definition.m_Rotation.value.y, definition.m_Rotation.value.z, definition.m_Rotation.value.w,
                out int slot, out _);

            if (status != OwnerMatchStatus.Unique) return status;

            // The slot indexes the compacted array, whose payload is the source index, so the entity
            // must come from the source list. A resolution that cannot produce a live entity is not a
            // success: attaching children to Entity.Null is exactly the silent mis-binding this guards.
            if (slot < 0 || slot >= count)
            {
                MarqueeDeleteToolSystem.AppendStatusLine("[State: undo-owner-slot-invalid, Slot: " + slot + ", Count: " + count + "]");
                return OwnerMatchStatus.NotFound;
            }

            int sourceIndex = m_OwnerCandidates[slot].Slot;
            if (sourceIndex < 0 || sourceIndex >= candidates.Count)
            {
                MarqueeDeleteToolSystem.AppendStatusLine("[State: undo-owner-source-invalid, Source: " + sourceIndex + ", Count: " + candidates.Count + "]");
                return OwnerMatchStatus.NotFound;
            }

            owner = candidates[sourceIndex];
            if (owner == Entity.Null || !em.Exists(owner))
            {
                MarqueeDeleteToolSystem.AppendStatusLine("[State: undo-owner-dead, Source: " + sourceIndex + "]");
                owner = Entity.Null;
                return OwnerMatchStatus.NotFound;
            }

            return OwnerMatchStatus.Unique;
        }

        /// <summary>
        /// One read of the city's junctions, taken once per resume pre-pass: the live junction
        /// entities, their positions, and the answers already found for recorded positions.
        /// </summary>
        private sealed class JunctionSnapshot
        {
            public Entity[] Nodes;
            public float3[] Positions;
            public readonly Dictionary<JunctionKey, Entity> Near = new Dictionary<JunctionKey, Entity>();
        }

        /// <summary>
        /// A recorded junction position used as a dictionary key. All three components take part,
        /// because the lookup itself is three-dimensional: keying on XZ alone would hand the answer
        /// found for a junction at height 0 to a junction at height 8 standing in the same spot, cache
        /// included, so the second one would never be searched for at its own height. The value's bits
        /// are used unchanged, so two positions share an answer only when they are the same floats.
        /// Rounding them into a bucket would let the junction found for one position be reused for
        /// another position farther from it, which would change verdicts; -0 is folded into +0, which
        /// compares equal anyway.
        /// </summary>
        private struct JunctionKey : IEquatable<JunctionKey>
        {
            public long X;
            public long Y;
            public long Z;

            public static JunctionKey Of(float3 position)
            {
                float x = position.x == 0f ? 0f : position.x;
                float y = position.y == 0f ? 0f : position.y;
                float z = position.z == 0f ? 0f : position.z;
                return new JunctionKey
                {
                    X = BitConverter.DoubleToInt64Bits(x),
                    Y = BitConverter.DoubleToInt64Bits(y),
                    Z = BitConverter.DoubleToInt64Bits(z),
                };
            }

            public bool Equals(JunctionKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object obj) => obj is JunctionKey other && Equals(other);
            public override int GetHashCode() => unchecked((int)(X ^ (X >> 32) ^ (Y * 397) ^ (Y >> 31) ^ (Z * 7919) ^ (Z >> 29)));
        }

        /// <summary>
        /// Decides every junction verdict for a resumed snapshot and stores it. It does nothing on a
        /// snapshot that is not a resume. Live connectivity is checked separately at emission.
        ///
        /// The pass walks the very same operation stream the restore loop walks, so a verdict's index
        /// is the operation's <c>NetIndex</c>. Segments this snapshot already emitted are skipped -
        /// they were accepted once, and the junction now holds their own rebuilt edge.
        /// </summary>
        private void EnsureNetVerdicts(EntityManager em, UndoSnapshot snap)
        {
            if (!snap.IdentityGate) return;
            if (snap.Verdicts != null) return;

            int count = 0;
            foreach (var op in EnumerateOperations(snap, snap.ActiveMask))
            {
                if (op.Kind != UndoOperationKind.Net || op.NetIndex < 0) continue;
                if (op.NetIndex + 1 > count) count = op.NetIndex + 1;
            }

            var verdicts = new NetVerdictCache(count);

            // Claims live on the snapshot, not in this pass. A pause ends the pass but not the undo:
            // rebuilding the allowance every resume would hand a record back its claim, and a splice
            // refused before the pause could be excused after it. Only a fresh start clears them.
            Entity[] claims = EnsureEmittedClaims(snap);

            // One read of the city's junctions serves the whole pass. Adjacent segments commonly share
            // the junction that died with them, so a position is looked up once and its answer reused;
            // without that, every dead endpoint would walk the whole city again. The pass emits
            // nothing, so the live set cannot change while the snapshot is in use.
            m_JunctionSnapshotBuilds++;
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>()))
            using (var nodes = query.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                // The array's own type is left to inference: this compiles against the game's
                // NativeArray and against the harness stand-in alike.
                var junctions = new JunctionSnapshot
                {
                    Nodes = new Entity[nodes.Length],
                    Positions = new float3[nodes.Length],
                };

                int live = 0;
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity candidate = nodes[i];
                    if (!em.Exists(candidate) || em.HasComponent<Deleted>(candidate)) continue;
                    junctions.Nodes[live] = candidate;
                    junctions.Positions[live] = em.GetComponentData<NetNode>(candidate).m_Position;
                    live++;
                }

                if (live < junctions.Nodes.Length)
                {
                    System.Array.Resize(ref junctions.Nodes, live);
                    System.Array.Resize(ref junctions.Positions, live);
                }

                m_JunctionSnapshotNodes = junctions.Nodes.Length;

                // Two phases, because recognition is a competition for one allowance per record.
                // Collecting every endpoint before awarding anything makes the outcome depend on what
                // the city holds and on how strict a match is, not on the order the segments happen to
                // be walked: swapping two segments cannot change the result.
                var probes = new List<EndpointProbe>();
                foreach (var op in EnumerateOperations(snap, snap.ActiveMask))
                {
                    if (op.Kind != UndoOperationKind.Net || op.NetIndex < 0) continue;
                    if (snap.EmittedNetIndices.Contains(op.NetIndex)) continue;
                    probes.Add(ProbeEndpoint(em, junctions, op.Net, op.NetIndex, true));
                    probes.Add(ProbeEndpoint(em, junctions, op.Net, op.NetIndex, false));
                }

                ClaimEmittedEdges(em, snap, claims, probes);

                for (int i = 0; i + 1 < probes.Count; i += 2)
                {
                    verdicts.Set(
                        probes[i].NetIndex,
                        JudgeProbe(em, probes[i], claims),
                        JudgeProbe(em, probes[i + 1], claims));
                }
            }

            snap.Verdicts = verdicts;
        }


        /// <summary>
        /// Returns the snapshot's claim list, growing it only when the snapshot emitted more segments
        /// since the last resume. Entries already awarded are carried over untouched.
        /// </summary>
        private static bool LiveNetLinksIntact(EntityManager em, in UndoNetRecord rec, Entity start,
            Entity end, UndoSnapshot snapshot)
        {
            if (start == Entity.Null && end == Entity.Null) return true;

            Entity[] claims = EnsureEmittedClaims(snapshot);
            var startProbe = ReadLiveEndpoint(em, start, rec.StartLinkIds);
            var endProbe = ReadLiveEndpoint(em, end, rec.EndLinkIds);
            if (snapshot.EmittedNets.Count > 0 &&
                (!AllowsLiveEndpoint(startProbe, rec.StartNode, claims) ||
                 !AllowsLiveEndpoint(endProbe, rec.EndNode, claims)))
            {
                ClaimEmittedEdges(em, snapshot, claims, new List<EndpointProbe> { startProbe, endProbe });
            }

            return AllowsLiveEndpoint(startProbe, rec.StartNode, claims) &&
                   AllowsLiveEndpoint(endProbe, rec.EndNode, claims);
        }

        private static EndpointProbe ReadLiveEndpoint(EntityManager em, Entity node, Entity[] recorded)
        {
            return new EndpointProbe
            {
                Junction = node,
                HasNetNode = node != Entity.Null && em.HasComponent<NetNode>(node),
                RecordedIds = recorded,
                ActualIds = node != Entity.Null ? ReadLinkIdentities(em, node, Entity.Null) : null,
            };
        }

        private static bool AllowsLiveEndpoint(in EndpointProbe probe, Entity recordedNode, Entity[] claims)
        {
            if (probe.Junction == Entity.Null) return true;
            if (!probe.HasNetNode || probe.RecordedIds == null || probe.ActualIds == null) return false;

            foreach (Entity edge in probe.ActualIds)
            {
                if (!IsRecordedLink(probe.RecordedIds, edge) && !IsClaimed(claims, edge))
                    return false;
            }
            // A different entity needs a connecting edge as evidence, even at the exact same position.
            return probe.Junction == recordedNode || probe.ActualIds.Length > 0;
        }

        private static Entity[] EnsureEmittedClaims(UndoSnapshot snap)
        {
            Entity[] claims = snap.EmittedNetClaims;
            if (claims != null && claims.Length == snap.EmittedNets.Count) return claims;

            Entity[] grown = new Entity[snap.EmittedNets.Count];
            if (claims != null) System.Array.Copy(claims, grown, System.Math.Min(claims.Length, grown.Length));
            snap.EmittedNetClaims = grown;
            return grown;
        }

        /// <summary>What one end of a not-yet-emitted segment finds at its junction.</summary>
        private struct EndpointProbe
        {
            public int NetIndex;
            public float3 RecordedPos;
            public int RecordedLinks;
            public Entity[] RecordedIds;
            public bool JunctionFound;
            public bool HasNetNode;
            public Entity Junction;
            public Entity RecordedNode;
            public Entity[] ActualIds;
            public int ActualLinks;
        }

        /// <summary>
        /// Resolves one endpoint of a pending segment to the junction it would be spliced against and
        /// reads that junction's edges once. A recorded junction that is gone falls back to a live
        /// junction at the recorded position, and only an empty spot stays empty.
        /// </summary>
        private EndpointProbe ProbeEndpoint(EntityManager em, JunctionSnapshot junctions, in UndoNetRecord rec, int netIndex, bool isStart)
        {
            var probe = new EndpointProbe
            {
                NetIndex = netIndex,
                RecordedPos = isStart ? rec.StartPos : rec.EndPos,
                RecordedLinks = isStart ? rec.StartLinks : rec.EndLinks,
                RecordedIds = isStart ? rec.StartLinkIds : rec.EndLinkIds,
            };

            Entity node = isStart ? rec.StartNode : rec.EndNode;
            probe.RecordedNode = node;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node))
            {
                Entity replacement;
                if (!TryFindJunctionNear(junctions, probe.RecordedPos, out replacement)) return probe;
                node = replacement;
            }

            probe.JunctionFound = true;
            probe.Junction = node;
            if (!em.HasComponent<NetNode>(node)) return probe;

            probe.HasNetNode = true;
            probe.ActualIds = ReadLinkIdentities(em, node, Entity.Null);
            probe.ActualLinks = probe.ActualIds?.Length ?? -1;
            return probe;
        }

        /// <summary>
        /// Turns one probed endpoint into a verdict. Pure: the identity work happened in the claim
        /// phase, so this reads the junction position and compares the edge lists that are left.
        /// </summary>
        private static NetLinkStatus JudgeProbe(EntityManager em, in EndpointProbe probe, Entity[] claims)
        {
            if (!probe.JunctionFound) return NetLinkStatus.Reconnected;
            if (!probe.HasNetNode) return NetLinkStatus.IdentityChanged;

            Entity[] actualIds = probe.ActualIds;
            int actualLinks = probe.ActualLinks;
            if (actualIds != null && claims.Length > 0)
            {
                actualIds = WithoutClaimed(probe.RecordedIds, actualIds, claims);
                actualLinks = actualIds.Length;
            }

            NetNode netNode = em.GetComponentData<NetNode>(probe.Junction);
            return NetConnectivityPolicy.EvaluateEndpoint(
                probe.RecordedPos.x, probe.RecordedPos.z, netNode.m_Position.x, netNode.m_Position.z,
                probe.RecordedIds, actualIds,
                probe.RecordedLinks, actualLinks, probe.Junction == probe.RecordedNode
                    ? RecordedNodeDriftTolerance : NetConnectivityPolicy.EndpointTolerance);
        }

        /// <summary>
        /// Says whether the segment may be emitted. Two paths, and which one runs is decided by the
        /// snapshot, never by the batch:
        ///
        /// This check handles endpoint drift and cached resume decisions. EmitNetRecord rechecks
        /// the live connectivity of the exact endpoints before adding a creation command.
        ///
        /// A resumed snapshot has a cache taken by <see cref="EnsureNetVerdicts"/> and reads it. A
        /// missing entry, or an index outside the cache, is an internal invariant failure and not a
        /// licence to look at the junction again: by then earlier batches have landed and their
        /// rebuilt edges meet the same junctions, so a live read would refuse segments that are in
        /// fact safe to restore. Such a segment is skipped and counted.
        ///
        /// The cache is not enough on its own. It answers whether the junction is still the recorded
        /// one, not whether it is still where it was, and it is filled once per resume while the
        /// batches that follow can still see the city move. So both ends are position-checked on the
        /// resume path too, before the cache is consulted. That is two component reads, not an
        /// identity read, and it is what stops a segment from being submitted against a junction the
        /// player has since moved.
        /// </summary>
        private static float EffectiveNodeDriftTolerance(UndoSnapshot snap)
        {
            // On an unpaused, uninterrupted undo, CS2's GenerateNodesSystem can shift a surviving
            // boundary junction (wide avenue / roundabout / curve) by >4m when regenerating its
            // remaining connections. Allow up to 12m while LiveNetLinksIntact still enforces zero
            // foreign links. Keep the strict 4m guard on paused/resumed undos.
            return (snap != null && snap.Verdicts == null && !snap.IdentityGate)
                ? UninterruptedBoundaryDriftTolerance
                : RecordedNodeDriftTolerance;
        }

        private bool NetLinksIntact(EntityManager em, in UndoNetRecord rec, int netIndex, UndoSnapshot snap)
        {
            float driftTolerance = EffectiveNodeDriftTolerance(snap);
            bool startOk = PositionAllowsRebuild(em, rec.StartNode, rec.StartPos, driftTolerance, out float startDrift);
            bool endOk = PositionAllowsRebuild(em, rec.EndNode, rec.EndPos, driftTolerance, out float endDrift);
            float maxDrift = startDrift > endDrift ? startDrift : endDrift;
            if (maxDrift > m_MaxNetPosDrift) m_MaxNetPosDrift = maxDrift;
            if (!startOk || !endOk)
            {
                m_NetPositionRejected++;
                return false;
            }
            if (snap.Verdicts == null) return true;

            NetLinkStatus start, end;
            if (!snap.Verdicts.TryGet(netIndex, out start, out end))
            {
                m_NetVerdictMisses++;
                return false;
            }

            if (NetVerdictCache.AllowsRebuild(start) && NetVerdictCache.AllowsRebuild(end))
            {
                return true;
            }

            if (NetVerdictCache.IsIdentityRefusal(start) || NetVerdictCache.IsIdentityRefusal(end))
            {
                m_NetIdentityRejected++;
            }
            else
            {
                m_ConnectivitySkips++;
            }

            return false;
        }

        /// <summary>
        /// The game can shift a surviving boundary node when it regenerates a junction.
        /// Reuse its live position only after checking both its identity and live neighbors.
        /// </summary>
        private static bool PositionAllowsRebuild(EntityManager em, Entity node, float3 recorded, float tolerance, out float drift)
        {
            drift = 0f;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node)) return true;
            if (!em.HasComponent<NetNode>(node)) return true;

            NetNode netNode = em.GetComponentData<NetNode>(node);
            float dx = netNode.m_Position.x - recorded.x;
            float dz = netNode.m_Position.z - recorded.z;
            float distSq = dx * dx + dz * dz;
            if (distSq > 0f) drift = math.sqrt(distSq);
            return distSq <= tolerance * tolerance;
        }

        /// <summary>
        /// Refuses a segment whose lanes were claimed by another road. The game has no lane identity to
        /// compare against — lanes die with the road and come back as new entities — so the only thing
        /// that can be checked is the one relation it does record: which road a lane names as its
        /// <c>Owner</c>. A lane naming another road is a competing claim and the segment is skipped;
        /// lanes naming nobody are the normal case for most networks and are not held against the
        /// segment, which leaves the junction evidence to decide. Unreadable counts refuse as well.
        /// </summary>
        private bool LaneEvidenceConfirmed(in UndoNetRecord rec)
        {
            if (LaneOwnershipPolicy.AllowsRebuild(rec.LaneCount, rec.LaneOwned, rec.LaneForeign))
            {
                return true;
            }

            m_LaneUnconfirmed++;
            return false;
        }

        /// Finds a live junction standing within
        /// <see cref="NetConnectivityPolicy.EndpointTolerance"/> of a recorded position, nearest first.
        /// The distance is three-dimensional: junctions at the same XZ but a different height are
        /// different places (an interchange stacks them), and a flat comparison would pick the wrong one.
        /// Used only when the recorded junction entity is gone: a new junction at that spot is not the
        /// one this segment was recorded against, but it is where the segment would be spliced, so its
        /// edges decide.
        ///
        /// The city's junctions are read once per resume pre-pass by <see cref="EnsureNetVerdicts"/>;
        /// this method never builds a query of its own, it only walks that snapshot. Answers are cached
        /// per recorded position for the rest of the pass, because adjacent segments commonly record
        /// the same dead junction. The cost is one array walk per distinct dead-junction position: with
        /// N junctions and U distinct dead positions it is O(N) component reads plus O(U x N)
        /// comparisons, instead of one query, one array copy and a component read per candidate for
        /// every dead endpoint.
        /// </summary>
        private bool TryFindJunctionNear(JunctionSnapshot junctions, float3 recorded, out Entity found)
        {
            m_JunctionLookups++;
            JunctionKey key = JunctionKey.Of(recorded);
            if (junctions.Near.TryGetValue(key, out found))
            {
                return found != Entity.Null;
            }

            m_JunctionScans++;
            found = Entity.Null;
            float best = NetConnectivityPolicy.EndpointTolerance * NetConnectivityPolicy.EndpointTolerance;
            for (int i = 0; i < junctions.Nodes.Length; i++)
            {
                // Height is part of the distance on purpose: an interchange stacks several junctions on
                // the same XZ, and a flat comparison would settle on whichever one happens to be listed
                // first instead of the one on the recorded ground.
                float distance = math.distancesq(junctions.Positions[i], recorded);
                if (distance <= best)
                {
                    best = distance;
                    found = junctions.Nodes[i];
                }
            }

            junctions.Near[key] = found;
            return found != Entity.Null;
        }

        /// <summary>

        /// <summary>True when the recording already knew this edge at the junction being judged.</summary>
        private static bool IsRecordedLink(Entity[] recordedIds, Entity edge)
        {
            if (recordedIds == null) return false;
            for (int i = 0; i < recordedIds.Length; i++)
            {
                if (recordedIds[i].Index == edge.Index && recordedIds[i].Version == edge.Version) return true;
            }

            return false;
        }

        /// <summary>
        /// <summary>
        /// The shape of an edge as the game stores it, read once and reused by every tier of the
        /// fingerprint: the prefab, the length, and the two junctions it meets.
        /// </summary>
        private struct EdgeShape
        {
            public Entity Prefab;
            public float Length;
            public Entity Start;
            public Entity End;
        }

        /// <summary>One pairing of a submitted record with an edge actually standing at a judged junction.</summary>
        private struct ClaimCandidate
        {
            public int Tier;
            public int Record;
            public Entity Edge;
            public int Sequence;
        }

        /// <summary>
        /// Grants each submitted record at most one edge entity for the whole prejudge, choosing
        /// strictly before loosely.
        ///
        /// The old shape matched inside the per-junction walk and claimed on the spot, which made the
        /// answer depend on the order segments happened to be visited: a record could be taken by a
        /// loose one-end match before a second junction offered the exact edge that match was for.
        /// Nothing in the city changed between those two orders, yet the outcome did. So every pairing
        /// is collected first, sorted by tier and then by record and edge identity, and only then
        /// awarded. An exact match of both submitted junctions therefore always precedes a one-ended
        /// match, which always precedes a geometric one, whatever the operation order is.
        ///
        /// An edge the recording already listed at a judged junction is a neighbour the deletion left
        /// behind, not something this undo built: it never competes for an allowance.
        /// </summary>
        private static void ClaimEmittedEdges(EntityManager em, UndoSnapshot snap, Entity[] claims, List<EndpointProbe> probes)
        {
            if (snap.EmittedNets.Count == 0) return;

            var candidates = new List<ClaimCandidate>();
            int sequence = 0;
            for (int p = 0; p < probes.Count; p++)
            {
                EndpointProbe probe = probes[p];
                if (!probe.HasNetNode || probe.ActualIds == null) continue;

                for (int e = 0; e < probe.ActualIds.Length; e++)
                {
                    Entity edge = probe.ActualIds[e];
                    if (IsRecordedLink(probe.RecordedIds, edge)) continue;
                    if (IsClaimed(claims, edge)) continue;

                    EdgeShape shape;
                    if (!TryReadEdgeShape(em, edge, out shape)) continue;

                    for (int i = 0; i < snap.EmittedNets.Count; i++)
                    {
                        if (claims[i] != Entity.Null) continue;
                        int tier = ClaimTier(em, shape, snap.EmittedNets[i]);
                        if (tier == 0) continue;
                        candidates.Add(new ClaimCandidate { Tier = tier, Record = i, Edge = edge, Sequence = sequence++ });
                    }
                }
            }

            candidates.Sort(CompareCandidates);

            for (int c = 0; c < candidates.Count; c++)
            {
                ClaimCandidate candidate = candidates[c];
                if (claims[candidate.Record] != Entity.Null) continue;
                if (IsClaimed(claims, candidate.Edge)) continue;
                claims[candidate.Record] = candidate.Edge;
            }
        }

        private static int CompareCandidates(ClaimCandidate a, ClaimCandidate b)
        {
            if (a.Tier != b.Tier) return a.Tier < b.Tier ? -1 : 1;
            if (a.Record != b.Record) return a.Record < b.Record ? -1 : 1;
            if (a.Edge.Index != b.Edge.Index) return a.Edge.Index < b.Edge.Index ? -1 : 1;
            if (a.Edge.Version != b.Edge.Version) return a.Edge.Version < b.Edge.Version ? -1 : 1;
            if (a.Sequence != b.Sequence) return a.Sequence < b.Sequence ? -1 : 1;
            return 0;
        }

        private static bool TryReadEdgeShape(EntityManager em, Entity edge, out EdgeShape shape)
        {
            shape = default;
            if (edge == Entity.Null || !em.Exists(edge) || !em.HasComponent<Edge>(edge) ||
                !em.HasComponent<Curve>(edge) || !em.HasComponent<PrefabRef>(edge))
            {
                return false;
            }

            float length = em.GetComponentData<Curve>(edge).m_Length;
            if (!math.isfinite(length)) return false;

            Game.Net.Edge links = em.GetComponentData<Edge>(edge);
            shape.Prefab = em.GetComponentData<PrefabRef>(edge).m_Prefab;
            shape.Length = length;
            shape.Start = links.m_Start;
            shape.End = links.m_End;
            return true;
        }

        /// <summary>
        /// Which widening of the fingerprint an edge satisfies for one record, or 0 for none. 1 is the
        /// exact pair of submitted junctions, 2 is the single submitted junction, 3 is the geometry of
        /// a record that submitted no junction at all. Strictness is a number here so that the award
        /// can be ordered by it; the matching itself is the same evidence the restore documents.
        /// </summary>
        private static int ClaimTier(EntityManager em, in EdgeShape shape, in EmittedNet emitted)
        {
            if (emitted.Prefab != shape.Prefab) return 0;

            bool startUnknown = emitted.SubmittedStart == Entity.Null;
            bool endUnknown = emitted.SubmittedEnd == Entity.Null;
            float lengthDelta = math.abs(shape.Length - emitted.Length);

            if (!startUnknown && !endUnknown)
            {
                if (lengthDelta > ExactEndpointLengthTolerance) return 0;
                bool forward = shape.Start == emitted.SubmittedStart && shape.End == emitted.SubmittedEnd;
                bool reverse = shape.Start == emitted.SubmittedEnd && shape.End == emitted.SubmittedStart;
                return (forward || reverse) ? 1 : 0;
            }

            if (startUnknown ^ endUnknown)
            {
                if (lengthDelta > ExactEndpointLengthTolerance) return 0;
                Entity known = startUnknown ? emitted.SubmittedEnd : emitted.SubmittedStart;
                Entity farEnd = shape.Start == known ? shape.End :
                    shape.End == known ? shape.Start : Entity.Null;
                float3 submittedFarEnd = startUnknown ? emitted.SubmittedStartPos : emitted.SubmittedEndPos;
                return TryReadJunctionPosition(em, farEnd, out float3 position) &&
                       Distance3(position, submittedFarEnd) <= RecordedNodeDriftTolerance ? 2 : 0;
            }

            if (lengthDelta > OwnEdgeLengthTolerance) return 0;
            return EdgeMeetsSubmittedEndpoints(em, shape, emitted) ? 3 : 0;
        }

        /// <summary>
        /// Drops the edges a submitted record has already excused. Null in, null out: an unreadable
        /// junction stays unreadable.
        ///
        /// An edge that <paramref name="recordedIds"/> already lists met this junction when the segment
        /// was captured, so it is a neighbour the deletion left in place: it is kept, and it never took
        /// part in a claim either. Everything the submitted records hold is excused; everything else is
        /// the player's and stays in the list for the comparison to refuse.
        /// </summary>
        private static Entity[] WithoutClaimed(Entity[] recordedIds, Entity[] actualIds, Entity[] claims)
        {
            int kept = 0;
            for (int i = 0; i < actualIds.Length; i++)
            {
                Entity edge = actualIds[i];
                if (IsRecordedLink(recordedIds, edge) || !IsClaimed(claims, edge))
                {
                    actualIds[kept++] = edge;
                }
            }

            if (kept == actualIds.Length) return actualIds;
            if (kept == 0) return System.Array.Empty<Entity>();

            Entity[] trimmed = new Entity[kept];
            System.Array.Copy(actualIds, trimmed, kept);
            return trimmed;
        }

        /// <summary>True when some submitted record already holds this edge.</summary>
        private static bool IsClaimed(Entity[] claims, Entity edge)
        {
            if (claims == null) return false;
            for (int i = 0; i < claims.Length; i++)
            {
                if (claims[i] == Entity.Null) continue;
                if (claims[i].Index == edge.Index && claims[i].Version == edge.Version) return true;
            }

            return false;
        }

        /// <summary>
        /// Requires both ends to match the submitted positions in three dimensions, in either direction.
        /// One end alone is not enough because several roads can leave the same junction. Including
        /// height distinguishes junctions at different levels of an interchange.
        ///
        /// Both ends inside the tolerance still says nothing about the road between them: the curve is
        /// not compared, so a road the player built over the same ground, leaving the same two rebuilt
        /// junctions with the same prefab and a near-identical length, is accepted as this undo's own.
        /// This case narrows the earlier single-ended test; it does not remove the misidentification.
        /// </summary>
        private static bool EdgeMeetsSubmittedEndpoints(EntityManager em, in EdgeShape shape, in EmittedNet emitted)
        {
            if (!TryReadJunctionPosition(em, shape.Start, out float3 start)) return false;
            if (!TryReadJunctionPosition(em, shape.End, out float3 end)) return false;

            float tolerance = NetConnectivityPolicy.EndpointTolerance;
            bool forward = Distance3(start, emitted.SubmittedStartPos) <= tolerance &&
                           Distance3(end, emitted.SubmittedEndPos) <= tolerance;
            bool reverse = Distance3(start, emitted.SubmittedEndPos) <= tolerance &&
                           Distance3(end, emitted.SubmittedStartPos) <= tolerance;
            return forward || reverse;
        }

        private static bool TryReadJunctionPosition(EntityManager em, Entity node, out float3 position)
        {
            position = default;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node) ||
                !em.HasComponent<NetNode>(node)) return false;
            position = em.GetComponentData<NetNode>(node).m_Position;
            return true;
        }

        private static float Distance3(float3 a, float3 b)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            float dz = a.z - b.z;
            return math.sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static bool OwnerMatches(EntityManager em, Entity entity, OwnerDefinition definition)
        {
            if (!em.Exists(entity) || em.HasComponent<Deleted>(entity) || em.HasComponent<Temp>(entity) ||
                !em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity) ||
                em.GetComponentData<PrefabRef>(entity).m_Prefab != definition.m_Prefab) return false;
            var transform = em.GetComponentData<Game.Objects.Transform>(entity);
            return math.distancesq(transform.m_Position, definition.m_Position) <= OwnerMatchPolicy.PositionTolerance * OwnerMatchPolicy.PositionTolerance &&
                math.abs(math.dot(transform.m_Rotation.value, definition.m_Rotation.value)) >= OwnerMatchPolicy.RotationTolerance;
        }

        private static int ReadSeed(EntityManager em, Entity entity, Entity prefab)
        {
            if (em.HasComponent<PseudoRandomSeed>(entity))
            {
                return em.GetComponentData<PseudoRandomSeed>(entity).m_Seed;
            }
            unchecked
            {
                int h = (entity.Index * 73856093) ^ (prefab.Index * 19349663) ^ 0x51F3A1;
                return h == 0 ? 1 : h;
            }
        }

        private static bool IsFinite(float3 v) => math.all(math.isfinite(v));
        private static bool IsFinite(float2 v) => math.all(math.isfinite(v));
        private static bool IsFinite(quaternion q) => math.all(math.isfinite(q.value));

        internal static bool IsBezierFinite(Bezier4x3 b) =>
            IsFinite(b.a) && IsFinite(b.b) && IsFinite(b.c) && IsFinite(b.d);

        private static bool IsSubNetOf(EntityManager em, Entity parent, Entity edge)
        {
            if (parent == Entity.Null || edge == Entity.Null || !em.Exists(parent) || !em.HasBuffer<Game.Net.SubNet>(parent))
            {
                return false;
            }

            DynamicBuffer<Game.Net.SubNet> buf = em.GetBuffer<Game.Net.SubNet>(parent, true);
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].m_SubNet == edge) return true;
            }
            return false;
        }

        private static int ReadParentMesh(EntityManager em, Entity entity, int fallback)
        {
            if (entity != Entity.Null && em.Exists(entity) && em.HasComponent<LocalTransformCache>(entity))
            {
                return em.GetComponentData<LocalTransformCache>(entity).m_ParentMesh;
            }
            return fallback;
        }

        private static UndoAttachedRef CaptureAttachedRef(EntityManager em, Entity attachedParent)
        {
            if (attachedParent == Entity.Null || !em.Exists(attachedParent) || em.HasComponent<Deleted>(attachedParent))
            {
                return default;
            }

            Entity prefab = em.HasComponent<PrefabRef>(attachedParent)
                ? em.GetComponentData<PrefabRef>(attachedParent).m_Prefab
                : Entity.Null;

            if (em.HasComponent<Edge>(attachedParent) && em.HasComponent<Curve>(attachedParent))
            {
                Bezier4x3 b = em.GetComponentData<Curve>(attachedParent).m_Bezier;
                float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(mid) ? mid : float3.zero,
                    IsNetEdge = true,
                    HasOwner = em.HasComponent<Owner>(attachedParent),
                };
            }

            if (em.HasComponent<NetNode>(attachedParent))
            {
                float3 pos = em.GetComponentData<NetNode>(attachedParent).m_Position;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(pos) ? pos : float3.zero,
                    IsNetNode = true,
                };
            }

            if (em.HasComponent<Game.Objects.Transform>(attachedParent))
            {
                float3 pos = em.GetComponentData<Game.Objects.Transform>(attachedParent).m_Position;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(pos) ? pos : float3.zero,
                };
            }

            return new UndoAttachedRef { OriginalEntity = attachedParent, Prefab = prefab };
        }

        private static bool IsNodeOwnedBy(EntityManager em, Entity node, Entity expectedOwner)
        {
            if (expectedOwner == Entity.Null || node == Entity.Null || !em.Exists(node) || !em.HasComponent<Owner>(node))
            {
                return false;
            }
            return em.GetComponentData<Owner>(node).m_Owner == expectedOwner;
        }

        /// <summary>
        /// Outside Editor mode, live building SubNet nodes do not carry LocalTransformCache, so
        /// ReadParentMesh falls back to -1. CourseSplitSystem.CalculateElevation zeroes elevation on
        /// owned SubNets whenever m_ParentMesh &lt; 0. Recover exact m_ParentMesh from the owner
        /// prefab's Game.Prefabs.SubNet buffer by matching world endpoints (forward or LHT-inverted).
        /// </summary>
        private static void ResolveSubNetParentMeshes(
            EntityManager em,
            Entity owner,
            Entity subNetPrefab,
            float3 startPos,
            float3 endPos,
            ref int startParentMesh,
            ref int endParentMesh)
        {
            if (owner == Entity.Null || !em.Exists(owner) ||
                !em.HasComponent<PrefabRef>(owner) || !em.HasComponent<Game.Objects.Transform>(owner))
            {
                return;
            }

            Entity ownerPrefab = em.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (ownerPrefab == Entity.Null || !em.Exists(ownerPrefab) ||
                !em.HasBuffer<Game.Prefabs.SubNet>(ownerPrefab))
            {
                return;
            }

            var ownerTr = em.GetComponentData<Game.Objects.Transform>(owner);
            if (!IsFinite(ownerTr.m_Position) || !IsFinite(ownerTr.m_Rotation))
            {
                return;
            }

            DynamicBuffer<Game.Prefabs.SubNet> prefabSubNets = em.GetBuffer<Game.Prefabs.SubNet>(ownerPrefab, true);
            const float maxEndpointDistSq = 1.0f; // 1.0m XZ tolerance per endpoint
            float bestScore = float.MaxValue;
            int matchedStart = startParentMesh;
            int matchedEnd = endParentMesh;

            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet psn = prefabSubNets[i];
                if (psn.m_Prefab != subNetPrefab) continue;

                float3 wa = ownerTr.m_Position + math.rotate(ownerTr.m_Rotation, psn.m_Curve.a);
                float3 wd = ownerTr.m_Position + math.rotate(ownerTr.m_Rotation, psn.m_Curve.d);

                float2 dsa = new float2(wa.x - startPos.x, wa.z - startPos.z);
                float2 deb = new float2(wd.x - endPos.x, wd.z - endPos.z);
                float fwdA = math.lengthsq(dsa);
                float fwdD = math.lengthsq(deb);
                if (fwdA <= maxEndpointDistSq && fwdD <= maxEndpointDistSq)
                {
                    float score = fwdA + fwdD;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        matchedStart = psn.m_ParentMesh.x;
                        matchedEnd = psn.m_ParentMesh.y;
                    }
                }

                float2 rds = new float2(wd.x - startPos.x, wd.z - startPos.z);
                float2 rde = new float2(wa.x - endPos.x, wa.z - endPos.z);
                float revA = math.lengthsq(rds);
                float revD = math.lengthsq(rde);
                if (revA <= maxEndpointDistSq && revD <= maxEndpointDistSq)
                {
                    float score = revA + revD;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        matchedStart = psn.m_ParentMesh.y;
                        matchedEnd = psn.m_ParentMesh.x;
                    }
                }
            }

            if (bestScore < float.MaxValue)
            {
                if (startParentMesh < 0) startParentMesh = matchedStart;
                if (endParentMesh < 0) endParentMesh = matchedEnd;
            }
        }

        private static bool TryCaptureNetRecord(EntityManager em, Entity entity, out UndoNetRecord rec, Entity expectedOwner = default)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Edge>(entity) || !em.HasComponent<Curve>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            Edge edge = em.GetComponentData<Edge>(entity);
            Curve curve = em.GetComponentData<Curve>(entity);
            if (edge.m_Start == Entity.Null || edge.m_End == Entity.Null ||
                !em.Exists(edge.m_Start) || !em.Exists(edge.m_End) ||
                !em.HasComponent<NetNode>(edge.m_Start) || !em.HasComponent<NetNode>(edge.m_End) ||
                !IsBezierFinite(curve.m_Bezier) || !math.isfinite(curve.m_Length) || curve.m_Length <= 0.01f)
            {
                return false;
            }

            NetNode startNode = em.GetComponentData<NetNode>(edge.m_Start);
            NetNode endNode = em.GetComponentData<NetNode>(edge.m_End);
            if (!IsFinite(startNode.m_Position) || !IsFinite(startNode.m_Rotation) ||
                !IsFinite(endNode.m_Position) || !IsFinite(endNode.m_Rotation))
            {
                return false;
            }

            float2 edgeElev = em.HasComponent<NetElevation>(entity)
                ? em.GetComponentData<NetElevation>(entity).m_Elevation
                : float2.zero;
            float2 startElev = em.HasComponent<NetElevation>(edge.m_Start)
                ? em.GetComponentData<NetElevation>(edge.m_Start).m_Elevation
                : float2.zero;
            float2 endElev = em.HasComponent<NetElevation>(edge.m_End)
                ? em.GetComponentData<NetElevation>(edge.m_End).m_Elevation
                : float2.zero;

            if (!IsFinite(edgeElev)) edgeElev = float2.zero;
            if (!IsFinite(startElev)) startElev = float2.zero;
            if (!IsFinite(endElev)) endElev = float2.zero;

            bool hasUpgraded = em.HasComponent<Upgraded>(entity);
            CompositionFlags upgFlags = hasUpgraded ? em.GetComponentData<Upgraded>(entity).m_Flags : default;
            if (em.HasComponent<Game.Net.Composition>(entity))
            {
                Entity compEdge = em.GetComponentData<Game.Net.Composition>(entity).m_Edge;
                if (compEdge != Entity.Null && em.Exists(compEdge) && em.HasComponent<NetCompositionData>(compEdge))
                {
                    CompositionFlags.General compGen = em.GetComponentData<NetCompositionData>(compEdge).m_Flags.m_General;
                    CompositionFlags.General extra = compGen & (CompositionFlags.General.Elevated | CompositionFlags.General.Invert);
                    if (extra != 0)
                    {
                        upgFlags.m_General |= extra;
                        hasUpgraded = true;
                    }
                }
            }

            bool startOwned = IsNodeOwnedBy(em, edge.m_Start, expectedOwner);
            bool endOwned = IsNodeOwnedBy(em, edge.m_End, expectedOwner);
            int startParentMesh = ReadParentMesh(em, edge.m_Start, -1);
            int endParentMesh = ReadParentMesh(em, edge.m_End, -1);
            if (expectedOwner != Entity.Null && (startParentMesh < 0 || endParentMesh < 0))
            {
                ResolveSubNetParentMeshes(em, expectedOwner, prefab, startNode.m_Position, endNode.m_Position, ref startParentMesh, ref endParentMesh);
            }

            bool hasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            ColorSet customColor = hasCustomColor ? em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet : default;

            rec = new UndoNetRecord
            {
                Original = entity,
                Prefab = prefab,
                StartNode = edge.m_Start,
                EndNode = edge.m_End,
                StartPos = startNode.m_Position,
                StartRot = startNode.m_Rotation,
                StartElevation = startElev,
                EndPos = endNode.m_Position,
                EndRot = endNode.m_Rotation,
                EndElevation = endElev,
                Curve = curve.m_Bezier,
                Length = curve.m_Length,
                EdgeElevation = edgeElev,
                HasUpgraded = hasUpgraded,
                UpgradedFlags = upgFlags,
                HasCustomColor = hasCustomColor,
                CustomColor = customColor,
                Seed = ReadSeed(em, entity, prefab),
                IsNodeOnly = false,
                StartParentMesh = startParentMesh,
                EndParentMesh = endParentMesh,
                StartNodeOwnedByParent = startOwned,
                EndNodeOwnedByParent = endOwned,
            };
            rec.StartLinkIds = ReadLinkIdentities(em, edge.m_Start, entity);
            rec.EndLinkIds = ReadLinkIdentities(em, edge.m_End, entity);
            rec.StartLinks = rec.StartLinkIds?.Length ?? -1;
            rec.EndLinks = rec.EndLinkIds?.Length ?? -1;
            ReadLaneEvidence(em, entity, out rec.LaneCount, out rec.LaneOwned, out rec.LaneForeign);
            return true;
        }

        private static bool TryCaptureNodeOnlySubNet(EntityManager em, Entity nodeEntity, Entity expectedOwner, out UndoNetRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(nodeEntity) || !em.HasComponent<NetNode>(nodeEntity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(nodeEntity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            NetNode node = em.GetComponentData<NetNode>(nodeEntity);
            if (!IsFinite(node.m_Position) || !IsFinite(node.m_Rotation))
            {
                return false;
            }

            float2 nodeElev = em.HasComponent<NetElevation>(nodeEntity)
                ? em.GetComponentData<NetElevation>(nodeEntity).m_Elevation
                : float2.zero;
            if (!IsFinite(nodeElev)) nodeElev = float2.zero;

            int parentMesh = ReadParentMesh(em, nodeEntity, -1);
            if (expectedOwner != Entity.Null && parentMesh < 0)
            {
                int endMesh = parentMesh;
                ResolveSubNetParentMeshes(em, expectedOwner, prefab, node.m_Position, node.m_Position, ref parentMesh, ref endMesh);
            }
            bool hasUpgraded = em.HasComponent<Upgraded>(nodeEntity);
            CompositionFlags upgFlags = hasUpgraded ? em.GetComponentData<Upgraded>(nodeEntity).m_Flags : default;

            rec = new UndoNetRecord
            {
                Original = nodeEntity,
                Prefab = prefab,
                StartNode = nodeEntity,
                EndNode = nodeEntity,
                StartPos = node.m_Position,
                StartRot = node.m_Rotation,
                StartElevation = nodeElev,
                EndPos = node.m_Position,
                EndRot = node.m_Rotation,
                EndElevation = nodeElev,
                Curve = new Bezier4x3(node.m_Position, node.m_Position, node.m_Position, node.m_Position),
                Length = 0f,
                EdgeElevation = nodeElev,
                HasUpgraded = hasUpgraded,
                UpgradedFlags = upgFlags,
                Seed = ReadSeed(em, nodeEntity, prefab),
                IsNodeOnly = true,
                StartParentMesh = parentMesh,
                EndParentMesh = parentMesh,
                StartNodeOwnedByParent = expectedOwner == Entity.Null || !em.HasComponent<Owner>(nodeEntity) || em.GetComponentData<Owner>(nodeEntity).m_Owner == expectedOwner,
                EndNodeOwnedByParent = expectedOwner == Entity.Null || !em.HasComponent<Owner>(nodeEntity) || em.GetComponentData<Owner>(nodeEntity).m_Owner == expectedOwner,
            };
            return true;
        }

        /// <summary>
        /// Counts the lanes the segment carries and how many of them name an owner. The lane entities
        /// themselves are not recorded: they die with the road and the game creates new ones when it
        /// comes back, so a reference would only be a number that can never be matched again.
        /// A segment with no lane buffer is recorded as zero lanes, which is an answer, not a failure.
        /// </summary>
        private static void ReadLaneEvidence(EntityManager em, Entity edge, out int laneCount, out int laneOwned, out int laneForeign)
        {
            // "Could not read" and "genuinely had no lanes" are different answers: the first must
            // refuse the rebuild, the second is a complete observation. Starting from the unknown
            // sentinel keeps that distinction; starting from zero would silently turn every read
            // failure into "this road carried no lanes".
            laneCount = LaneOwnershipPolicy.UnknownLaneCount;
            laneOwned = LaneOwnershipPolicy.UnknownLaneCount;
            laneForeign = LaneOwnershipPolicy.UnknownLaneCount;
            if (edge == Entity.Null || !em.Exists(edge) || !em.HasBuffer<NetSubLane>(edge))
            {
                return;
            }

            DynamicBuffer<NetSubLane> lanes = em.GetBuffer<NetSubLane>(edge, true);
            laneCount = lanes.Length;
            int owned = 0;
            int foreign = 0;
            for (int i = 0; i < lanes.Length; i++)
            {
                Entity lane = lanes[i].m_SubLane;
                if (lane == Entity.Null || !em.Exists(lane) || !em.HasComponent<Owner>(lane))
                {
                    continue;
                }

                Entity owner = em.GetComponentData<Owner>(lane).m_Owner;
                if (owner == edge)
                {
                    owned++;
                }
                else if (owner != Entity.Null && em.Exists(owner) && em.HasComponent<Edge>(owner))
                {
                    // Only another road counts as a competing claim; an owner of any other kind says
                    // nothing about which segment these lanes belong to.
                    foreign++;
                }
            }

            laneOwned = owned;
            laneForeign = foreign;
        }

        /// <summary>
        /// Records which edges met a junction, by index and version, leaving out the segment being
        /// captured. Returns null when the junction cannot be read at all: an unreadable junction is
        /// missing evidence, while an empty array would claim the junction held nothing, which is a
        /// far stronger statement. The two must not collapse into each other.
        /// Sorted so equal junctions always produce equal arrays, which keeps captured records
        /// comparable and the snapshot deterministic.
        /// </summary>
        private static Entity[] ReadLinkIdentities(EntityManager em, Entity node, Entity self)
        {
            if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node))
            {
                return null;
            }

            DynamicBuffer<ConnectedEdge> links = em.GetBuffer<ConnectedEdge>(node, true);
            int count = 0;
            for (int i = 0; i < links.Length; i++)
            {
                if (IsLinkCandidate(em, links[i].m_Edge, self))
                {
                    count++;
                }
            }

            if (count == 0)
            {
                return System.Array.Empty<Entity>();
            }

            var ids = new Entity[count];
            int at = 0;
            for (int i = 0; i < links.Length; i++)
            {
                Entity edge = links[i].m_Edge;
                if (IsLinkCandidate(em, edge, self))
                {
                    ids[at++] = edge;
                }
            }

            System.Array.Sort(ids, CompareLinkIdentity);
            return ids;
        }

        private static bool IsLinkCandidate(EntityManager em, Entity edge, Entity self)
        {
            return edge != Entity.Null && edge != self && em.Exists(edge) &&
                   em.HasComponent<Edge>(edge) && !em.HasComponent<Deleted>(edge) && !em.HasComponent<Temp>(edge);
        }

        private static int CompareLinkIdentity(Entity a, Entity b)
        {
            if (a.Index != b.Index) return a.Index < b.Index ? -1 : 1;
            if (a.Version != b.Version) return a.Version < b.Version ? -1 : 1;
            return 0;
        }

        /// <summary>
        /// Writes what the restore actually managed and what it refused, so the save/reload check has
        /// the same numbers the player was shown.
        /// </summary>
        private void LogRestoreAudit(UndoSnapshot snap)
        {
            if (snap == null) return;
            string driftSuffix = m_MaxNetPosDrift > 0.05f ? $", MaxPosDrift: {m_MaxNetPosDrift:F2}m" : string.Empty;
            MarqueeDeleteToolSystem.AppendStatusLine(
                $"[State: undo-restore, Operation: {snap.OperationId ?? "native"}, Submitted: {snap.RestoredCount}, Restored: {snap.RestoredCount}, Skipped: {snap.SkippedCount}, Total: {snap.TotalCount}, NotCaptured: {snap.NotCaptured.Total}, " +
                $"AmbiguousOwners: {m_AmbiguousOwners}, ConnectivitySkips: {m_ConnectivitySkips}, OccupiedLots: {m_OccupiedRestores}, " +
                $"LaneUnconfirmed: {m_LaneUnconfirmed}, NetIdentityRejected: {m_NetIdentityRejected}, " +
                $"NetPositionRejected: {m_NetPositionRejected}, NetVerdictMiss: {m_NetVerdictMisses}{driftSuffix}]");
        }

        private static bool TryCaptureAreaRecord(EntityManager em, Entity entity, out UndoAreaRecord rec, Entity liveOwner = default)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasBuffer<Game.Areas.Node>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            DynamicBuffer<Game.Areas.Node> buf = em.GetBuffer<Game.Areas.Node>(entity, true);
            if (buf.Length < 3)
            {
                return false;
            }

            var nodes = new Game.Areas.Node[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                Game.Areas.Node n = buf[i];
                if (!IsFinite(n.m_Position) || !math.isfinite(n.m_Elevation))
                {
                    return false;
                }
                nodes[i] = n;
            }

            bool hasSurfaceLayer = em.HasComponent<SurfaceLayerData>(entity);
            SurfaceLayer surfaceLayer = hasSurfaceLayer ? em.GetComponentData<SurfaceLayerData>(entity).m_Layer : SurfaceLayer.None;

            rec = new UndoAreaRecord
            {
                Original = entity,
                Prefab = prefab,
                Nodes = nodes,
                HasSurfaceLayer = hasSurfaceLayer,
                SurfaceLayer = surfaceLayer,
                LiveOwner = liveOwner,
                Seed = ReadSeed(em, entity, prefab),
            };
            return true;
        }

        private static int GetPrefabSubNetCount(EntityManager em, Entity prefab)
        {
            return prefab != Entity.Null && em.Exists(prefab) && em.HasBuffer<Game.Prefabs.SubNet>(prefab)
                ? em.GetBuffer<Game.Prefabs.SubNet>(prefab, true).Length
                : 0;
        }

        private static bool TryCaptureBuildingRecord(
            EntityManager em,
            Entity entity,
            ref int recordedWeight,
            ref bool truncated,
            ref int notCaptured,
            out UndoBuildingRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            var tr = em.GetComponentData<Game.Objects.Transform>(entity);
            if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
            {
                return false;
            }

            bool hasElev = em.HasComponent<ObjElevation>(entity);
            ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(entity) : default;
            if (hasElev && !math.isfinite(elev.m_Elevation))
            {
                elev.m_Elevation = 0f;
            }

            Entity attachedParent = em.HasComponent<Attached>(entity)
                ? em.GetComponentData<Attached>(entity).m_Parent
                : Entity.Null;

            recordedWeight++;
            List<UndoAreaRecord> subAreas = CaptureSubAreas(em, entity, ref recordedWeight, ref truncated, ref notCaptured);
            int prefabSubNetCount = GetPrefabSubNetCount(em, prefab);
            List<UndoNetRecord> subNets = null;
            if (prefabSubNetCount > 0)
            {
                recordedWeight += prefabSubNetCount;
                if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
            }
            else
            {
                subNets = CaptureSubNets(em, entity, ref recordedWeight, ref truncated, ref notCaptured);
            }
            List<UndoUpgradeRecord> upgrades = CaptureInstalledUpgrades(em, entity, tr, ref recordedWeight, ref truncated, ref notCaptured, out HashSet<Entity> upgradeSet);
            List<UndoSubObjectSubs> subObjectSubs = CaptureSubObjectSubs(em, entity, upgradeSet, ref recordedWeight, ref truncated, ref notCaptured);

            bool hasOwnerSubBuffer = em.HasBuffer<Game.Net.SubNet>(entity) ||
                                     em.HasBuffer<Game.Areas.SubArea>(entity) ||
                                     em.HasBuffer<Game.Objects.SubObject>(entity);

            bool hasColorVar = em.HasComponent<MeshColorVariation>(entity);
            byte colorVarNum = hasColorVar ? em.GetComponentData<MeshColorVariation>(entity).m_Number : (byte)0;

            rec = new UndoBuildingRecord
            {
                Original = entity,
                Prefab = prefab,
                Position = tr.m_Position,
                Rotation = tr.m_Rotation,
                HasElevation = hasElev,
                Elevation = hasElev ? elev.m_Elevation : 0f,
                ElevationFlags = hasElev ? elev.m_Flags : 0,
                AttachedParent = attachedParent,
                AttachedInfo = CaptureAttachedRef(em, attachedParent),
                HasOwnerSubBuffer = hasOwnerSubBuffer,
                OriginalRoadEdge = em.HasComponent<Building>(entity)
                    ? em.GetComponentData<Building>(entity).m_RoadEdge
                    : Entity.Null,
                Seed = ReadSeed(em, entity, prefab),
                HasColorVariation = hasColorVar,
                ColorVariationNumber = colorVarNum,
                PrefabSubNetCount = prefabSubNetCount,
                Upgrades = upgrades,
                SubAreas = subAreas,
                SubNets = subNets,
                SubObjectSubs = subObjectSubs,
            };
            return true;
        }

        private static void EnqueueSubObjectChildren(
            EntityManager em,
            Entity owner,
            HashSet<Entity> upgradeSet,
            HashSet<Entity> visited,
            Queue<Entity> queue)
        {
            if (!em.HasBuffer<Game.Objects.SubObject>(owner)) return;
            DynamicBuffer<Game.Objects.SubObject> children = em.GetBuffer<Game.Objects.SubObject>(owner, true);
            for (int i = 0; i < children.Length; i++)
            {
                Entity child = children[i].m_SubObject;
                if (child == Entity.Null || !visited.Add(child)) continue;
                if (upgradeSet != null && upgradeSet.Contains(child)) continue;
                queue.Enqueue(child);
            }
        }

        private static List<UndoSubObjectSubs> CaptureSubObjectSubs(
            EntityManager em,
            Entity rootOwner,
            HashSet<Entity> upgradeSet,
            ref int recordedWeight,
            ref bool truncated,
            ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Objects.SubObject>(rootOwner))
            {
                return null;
            }

            List<UndoSubObjectSubs> results = null;
            var visited = new HashSet<Entity> { rootOwner };
            var queue = new Queue<Entity>();

            EnqueueSubObjectChildren(em, rootOwner, upgradeSet, visited, queue);
            while (queue.Count > 0)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }
                Entity subObj = queue.Dequeue();
                if (!em.Exists(subObj) || em.HasComponent<Deleted>(subObj)) continue;

                EnqueueSubObjectChildren(em, subObj, upgradeSet, visited, queue);

                if (!em.HasComponent<PrefabRef>(subObj) || !em.HasComponent<Game.Objects.Transform>(subObj)) continue;
                bool hasSubBuffers = em.HasBuffer<Game.Net.SubNet>(subObj) || em.HasBuffer<Game.Areas.SubArea>(subObj);
                if (!hasSubBuffers) continue;

                Entity subPrefab = em.GetComponentData<PrefabRef>(subObj).m_Prefab;
                if (subPrefab == Entity.Null || !em.Exists(subPrefab)) continue;
                var subTr = em.GetComponentData<Game.Objects.Transform>(subObj);
                if (!IsFinite(subTr.m_Position) || !IsFinite(subTr.m_Rotation)) continue;

                int prefabSubNetCount = GetPrefabSubNetCount(em, subPrefab);
                List<UndoAreaRecord> subAreas = CaptureSubAreas(em, subObj, ref recordedWeight, ref truncated, ref notCaptured);
                List<UndoNetRecord> subNets = null;
                if (prefabSubNetCount > 0)
                {
                    recordedWeight += prefabSubNetCount;
                    if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
                }
                else
                {
                    subNets = CaptureSubNets(em, subObj, ref recordedWeight, ref truncated, ref notCaptured);
                }
                if ((subAreas != null && subAreas.Count > 0) || prefabSubNetCount > 0 || (subNets != null && subNets.Count > 0))
                {
                    results ??= new List<UndoSubObjectSubs>();
                    results.Add(new UndoSubObjectSubs
                    {
                        OwnerDef = new OwnerDefinition { m_Prefab = subPrefab, m_Position = subTr.m_Position, m_Rotation = subTr.m_Rotation },
                        Seed = ReadSeed(em, subObj, subPrefab),
                        PrefabSubNetCount = prefabSubNetCount,
                        SubAreas = subAreas,
                        SubNets = subNets,
                    });
                }
            }

            return results;
        }

        private static List<UndoUpgradeRecord> CaptureInstalledUpgrades(
            EntityManager em,
            Entity owner,
            Game.Objects.Transform ownerTr,
            ref int recordedWeight, ref bool truncated, ref int notCaptured,
            out HashSet<Entity> upgradeSet)
        {
            upgradeSet = null;
            if (!em.HasBuffer<InstalledUpgrade>(owner))
            {
                return null;
            }

            DynamicBuffer<InstalledUpgrade> buf = em.GetBuffer<InstalledUpgrade>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoUpgradeRecord> list = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity upg = buf[i].m_Upgrade;
                if (upg == Entity.Null || !em.Exists(upg) || em.HasComponent<Deleted>(upg))
                {
                    continue;
                }

                if (!em.HasComponent<PrefabRef>(upg))
                {
                    notCaptured++;
                    continue;
                }

                Entity prefab = em.GetComponentData<PrefabRef>(upg).m_Prefab;
                if (prefab == Entity.Null || !em.Exists(prefab))
                {
                    notCaptured++;
                    continue;
                }

                bool hasTransform = em.HasComponent<Game.Objects.Transform>(upg);
                bool isPhysical;
                float3 pos;
                quaternion rot;
                int parentMesh;
                bool hasOwnerSubBuffer = false;

                if (hasTransform)
                {
                    var tr = em.GetComponentData<Game.Objects.Transform>(upg);
                    if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
                    {
                        notCaptured++;
                        continue;
                    }
                    isPhysical = em.HasComponent<GameObject>(upg);
                    pos = tr.m_Position;
                    rot = tr.m_Rotation;
                    parentMesh = ReadParentMesh(em, upg, em.HasComponent<Building>(upg) ? -1 : 0);
                    hasOwnerSubBuffer = em.HasBuffer<Game.Net.SubNet>(upg) ||
                                        em.HasBuffer<Game.Areas.SubArea>(upg) ||
                                        em.HasBuffer<Game.Objects.SubObject>(upg);
                }
                else if (em.HasComponent<Game.Buildings.ServiceUpgrade>(upg))
                {
                    isPhysical = false;
                    pos = ownerTr.m_Position;
                    rot = ownerTr.m_Rotation;
                    parentMesh = 0;
                    hasOwnerSubBuffer = false;
                }
                else
                {
                    notCaptured++;
                    continue;
                }

                bool hasElev = em.HasComponent<ObjElevation>(upg);
                ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(upg) : default;
                if (hasElev && !math.isfinite(elev.m_Elevation))
                {
                    elev.m_Elevation = 0f;
                }

                recordedWeight++;
                upgradeSet ??= new HashSet<Entity>();
                upgradeSet.Add(upg);
                int upgPrefabSubNetCount = hasTransform ? GetPrefabSubNetCount(em, prefab) : 0;
                List<UndoAreaRecord> upgSubAreas = hasTransform ? CaptureSubAreas(em, upg, ref recordedWeight, ref truncated, ref notCaptured) : null;
                List<UndoNetRecord> upgSubNets = null;
                if (hasTransform)
                {
                    if (upgPrefabSubNetCount > 0)
                    {
                        recordedWeight += upgPrefabSubNetCount;
                        if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
                    }
                    else
                    {
                        upgSubNets = CaptureSubNets(em, upg, ref recordedWeight, ref truncated, ref notCaptured);
                    }
                }
                list ??= new List<UndoUpgradeRecord>(buf.Length);
                list.Add(new UndoUpgradeRecord
                {
                    Prefab = prefab,
                    Position = pos,
                    Rotation = rot,
                    HasElevation = hasElev,
                    Elevation = hasElev ? elev.m_Elevation : 0f,
                    ElevationFlags = hasElev ? elev.m_Flags : 0,
                    Seed = ReadSeed(em, upg, prefab),
                    IsPhysical = isPhysical,
                    HasOwnerSubBuffer = hasOwnerSubBuffer,
                    ParentMesh = parentMesh,
                    PrefabSubNetCount = upgPrefabSubNetCount,
                    SubAreas = upgSubAreas,
                    SubNets = upgSubNets,
                });
            }

            return list;
        }

        private static List<UndoAreaRecord> CaptureSubAreas(EntityManager em, Entity owner, ref int recordedWeight, ref bool truncated, ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Areas.SubArea>(owner))
            {
                return null;
            }

            DynamicBuffer<Game.Areas.SubArea> buf = em.GetBuffer<Game.Areas.SubArea>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoAreaRecord> list = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity area = buf[i].m_Area;
                if (area == Entity.Null || !em.Exists(area) || em.HasComponent<Deleted>(area) ||
                    em.HasComponent<MapTile>(area) || em.HasComponent<District>(area) || em.HasComponent<OverlayDistrict>(area))
                {
                    continue;
                }

                if (TryCaptureAreaRecord(em, area, out UndoAreaRecord areaRec))
                {
                    recordedWeight++;
                    list ??= new List<UndoAreaRecord>(buf.Length);
                    list.Add(areaRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            return list;
        }

        private static List<UndoNetRecord> CaptureSubNets(EntityManager em, Entity owner, ref int recordedWeight, ref bool truncated, ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Net.SubNet>(owner))
            {
                return null;
            }

            DynamicBuffer<Game.Net.SubNet> buf = em.GetBuffer<Game.Net.SubNet>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoNetRecord> list = null;
            HashSet<Entity> usedNodes = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity subNet = buf[i].m_SubNet;
                if (subNet == Entity.Null || !em.Exists(subNet) || em.HasComponent<Deleted>(subNet) ||
                    !em.HasComponent<Edge>(subNet))
                {
                    continue;
                }

                Edge e = em.GetComponentData<Edge>(subNet);
                if (e.m_Start != Entity.Null) (usedNodes ??= new HashSet<Entity>()).Add(e.m_Start);
                if (e.m_End != Entity.Null) (usedNodes ??= new HashSet<Entity>()).Add(e.m_End);

                if (TryCaptureNetRecord(em, subNet, out UndoNetRecord netRec, owner))
                {
                    recordedWeight++;
                    list ??= new List<UndoNetRecord>(buf.Length);
                    list.Add(netRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity subNet = buf[i].m_SubNet;
                if (subNet == Entity.Null || !em.Exists(subNet) || em.HasComponent<Deleted>(subNet) ||
                    em.HasComponent<Edge>(subNet) || !em.HasComponent<NetNode>(subNet))
                {
                    continue;
                }

                if (usedNodes != null && usedNodes.Contains(subNet))
                {
                    continue;
                }

                if (TryCaptureNodeOnlySubNet(em, subNet, owner, out UndoNetRecord nodeRec))
                {
                    recordedWeight++;
                    list ??= new List<UndoNetRecord>(buf.Length);
                    list.Add(nodeRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            return list;
        }

        private static SelectionCategory ClassifyObjectCategory(EntityManager em, Entity entity)
        {
            bool isPlant = em.HasComponent<Game.Objects.Plant>(entity) || em.HasComponent<Tree>(entity);
            bool isPillar = em.HasComponent<Game.Objects.Pillar>(entity);
            bool hasSurface = em.HasComponent<Game.Objects.Surface>(entity);
            bool hasNetObj = em.HasComponent<Game.Objects.NetObject>(entity) ||
                             em.HasComponent<Game.Objects.UtilityObject>(entity) ||
                             em.HasComponent<Game.Objects.AssetStamp>(entity);
            return SelectionClassifier.ClassifyNonBuildingObject(isPlant, isPillar, hasSurface, hasNetObj);
        }

        private static bool TryCaptureObjectRecord(EntityManager em, Entity entity, SelectionCategory category, out UndoObjectRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            var tr = em.GetComponentData<Game.Objects.Transform>(entity);
            if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
            {
                return false;
            }

            bool hasElev = em.HasComponent<ObjElevation>(entity);
            ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(entity) : default;
            if (hasElev && !math.isfinite(elev.m_Elevation))
            {
                elev.m_Elevation = 0f;
            }

            bool isTree = em.HasComponent<Tree>(entity);
            Tree tree = isTree ? em.GetComponentData<Tree>(entity) : default;
            bool hasColorVar = em.HasComponent<MeshColorVariation>(entity);
            byte colorVarNum = hasColorVar ? em.GetComponentData<MeshColorVariation>(entity).m_Number : (byte)0;
            Entity attachedParent = em.HasComponent<Attached>(entity)
                ? em.GetComponentData<Attached>(entity).m_Parent
                : Entity.Null;

            rec = new UndoObjectRecord
            {
                Original = entity,
                Prefab = prefab,
                Category = category,
                Position = tr.m_Position,
                Rotation = tr.m_Rotation,
                HasElevation = hasElev,
                Elevation = hasElev ? elev.m_Elevation : 0f,
                ElevationFlags = hasElev ? elev.m_Flags : 0,
                IsDecoration = em.HasComponent<Decoration>(entity),
                IsTree = isTree,
                TreeState = isTree ? tree.m_State : 0,
                TreeGrowth = isTree ? tree.m_Growth : (byte)0,
                HasColorVariation = hasColorVar,
                ColorVariationNumber = colorVarNum,
                AttachedParent = attachedParent,
                AttachedInfo = CaptureAttachedRef(em, attachedParent),
                Seed = ReadSeed(em, entity, prefab),
            };
            return true;
        }

        private bool EmitNetRecord(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoNetRecord rec,
            bool hasOwner,
            Entity ownerEntity,
            float liveNodeTolerance,
            out NetCourse submitted,
            UndoSnapshot snapshot = null)
        {
            submitted = default;
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            if (rec.IsNodeOnly)
            {
                if (!IsFinite(rec.StartPos) || !IsFinite(rec.StartRot)) return false;
                CoursePosFlags nodeFlags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast;
                if (!hasOwner && HasSignificantElevation(rec.StartElevation, rec.EdgeElevation)) nodeFlags |= CoursePosFlags.FreeHeight;

                var nodeCourse = new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = nodeFlags,
                        m_ParentMesh = rec.StartParentMesh,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = nodeFlags,
                        m_ParentMesh = rec.EndParentMesh,
                    },
                    m_Curve = new Bezier4x3(rec.StartPos, rec.StartPos, rec.StartPos, rec.StartPos),
                    m_Elevation = rec.EdgeElevation,
                    m_Length = 0f,
                    m_FixedIndex = -1,
                };

                Entity nodeCarrier = CreateUndoCarrier(ecb);
                ecb.AddComponent(nodeCarrier, new CreationDefinition
                {
                    m_Prefab = rec.Prefab,
                    m_Owner = hasOwner ? ownerEntity : Entity.Null,
                    m_Flags = CreationFlags.Permanent,
                    m_RandomSeed = rec.Seed,
                });
                ecb.AddComponent(nodeCarrier, nodeCourse);
                if (rec.HasUpgraded) ecb.AddComponent(nodeCarrier, new Upgraded { m_Flags = rec.UpgradedFlags });
                ecb.AddComponent<Updated>(nodeCarrier);
                ecb.AddComponent<Deleted>(nodeCarrier);
                submitted = nodeCourse;
                return true;
            }

            Entity startEntity = Entity.Null;
            bool startWideFallback = false;
            if (!hasOwner || !rec.StartNodeOwnedByParent)
            {
                if (rec.StartNode != Entity.Null && em.Exists(rec.StartNode) && !em.HasComponent<Deleted>(rec.StartNode))
                {
                    startEntity = rec.StartNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.Prefab, rec.StartPos, rec.EndPos, liveNodeTolerance, out Entity liveStart, out startWideFallback))
                {
                    startEntity = liveStart;
                }
            }

            Entity endEntity = Entity.Null;
            bool endWideFallback = false;
            if (!hasOwner || !rec.EndNodeOwnedByParent)
            {
                if (rec.EndNode != Entity.Null && em.Exists(rec.EndNode) && !em.HasComponent<Deleted>(rec.EndNode))
                {
                    endEntity = rec.EndNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.Prefab, rec.EndPos, rec.StartPos, liveNodeTolerance, out Entity liveEnd, out endWideFallback))
                {
                    endEntity = liveEnd;
                }
            }

            // Check the exact junctions this command would reuse, including changes since a resume.
            if (snapshot != null && !hasOwner && !LiveNetLinksIntact(em, rec, startEntity, endEntity, snapshot))
            {
                // If a speculative wide fallback (0.5m..2.0m) snapped onto an unrelated nearby junction
                // during bulk undo, drop that speculative snap instead of rejecting the road. Strict
                // matches (<= 0.5m) are never dropped so foreign splices and replaced junctions stay blocked.
                bool retried = false;
                if (startWideFallback && startEntity != Entity.Null)
                {
                    startEntity = Entity.Null;
                    retried = true;
                }
                if (endWideFallback && endEntity != Entity.Null)
                {
                    endEntity = Entity.Null;
                    retried = true;
                }
                if (!retried || !LiveNetLinksIntact(em, rec, startEntity, endEntity, snapshot))
                {
                    m_NetIdentityRejected++;
                    return false;
                }
            }

            if (startEntity != Entity.Null && startEntity == endEntity)
            {
                endEntity = Entity.Null;
            }

            float3 startPos = rec.StartPos;
            float3 endPos = rec.EndPos;
            Bezier4x3 curve = rec.Curve;
            float length = rec.Length;
            bool curveAdjusted = false;

            if (startEntity != Entity.Null && em.HasComponent<NetNode>(startEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(startEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, startPos) > 1e-6f)
                {
                    float3 delta = livePos - startPos;
                    startPos = livePos;
                    curve.a += delta;
                    curve.b += delta;
                    curveAdjusted = true;
                }
            }

            if (endEntity != Entity.Null && em.HasComponent<NetNode>(endEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(endEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, endPos) > 1e-6f)
                {
                    float3 delta = livePos - endPos;
                    endPos = livePos;
                    curve.d += delta;
                    curve.c += delta;
                    curveAdjusted = true;
                }
            }

            if (curveAdjusted)
            {
                float recomputed = MathUtils.Length(curve);
                if (math.isfinite(recomputed) && recomputed > 0.01f)
                {
                    length = recomputed;
                }
            }

            CoursePosFlags startFlags = CoursePosFlags.IsFirst;
            CoursePosFlags endFlags = CoursePosFlags.IsLast;
            if (!hasOwner)
            {
                if (HasSignificantElevation(rec.StartElevation, rec.EdgeElevation))
                {
                    startFlags |= CoursePosFlags.FreeHeight;
                }
                if (HasSignificantElevation(rec.EndElevation, rec.EdgeElevation))
                {
                    endFlags |= CoursePosFlags.FreeHeight;
                }
            }

            var course = new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = startEntity,
                    m_Position = startPos,
                    m_Rotation = rec.StartRot,
                    m_Elevation = rec.StartElevation,
                    m_CourseDelta = 0f,
                    m_SplitPosition = 0f,
                    m_Flags = startFlags,
                    m_ParentMesh = rec.IsNodeOnly ? rec.StartParentMesh : (hasOwner ? rec.StartParentMesh : -1),
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = endEntity,
                    m_Position = endPos,
                    m_Rotation = rec.EndRot,
                    m_Elevation = rec.EndElevation,
                    m_CourseDelta = 1f,
                    m_SplitPosition = 0f,
                    m_Flags = endFlags,
                    m_ParentMesh = rec.IsNodeOnly ? rec.EndParentMesh : (hasOwner ? rec.EndParentMesh : -1),
                },
                m_Curve = curve,
                m_Elevation = rec.EdgeElevation,
                m_Length = length,
                m_FixedIndex = -1,
            };

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = hasOwner ? ownerEntity : Entity.Null,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, course);
            if (rec.HasUpgraded)
            {
                ecb.AddComponent(carrier, new Upgraded { m_Flags = rec.UpgradedFlags });
            }
            if (rec.HasCustomColor)
            {
                ecb.AddComponent(carrier, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
            }
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            submitted = course;
            return true;
        }

        private bool TryFindLiveNetNodeNear(
            EntityManager em,
            Entity recPrefab,
            float3 recordedPos,
            float3 oppositePos,
            float maxTolerance,
            out Entity found,
            out bool usedWideFallback)
        {
            found = Entity.Null;
            usedWideFallback = false;
            int frame = UnityEngine.Time.frameCount;
            if (m_LiveNetNodeGridFrame != frame)
            {
                m_LiveNetNodeGrid.Clear();
                using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>()))
                using (var nodes = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        Entity candidate = nodes[i];
                        if (candidate == Entity.Null || !em.Exists(candidate) ||
                            em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate) ||
                            em.HasComponent<Owner>(candidate)) continue;
                        float3 pos = em.GetComponentData<NetNode>(candidate).m_Position;
                        if (!IsFinite(pos)) continue;

                        Layer connectLayers = Layer.None;
                        bool hasNetData = false;
                        if (em.HasComponent<PrefabRef>(candidate))
                        {
                            Entity candPrefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                            if (candPrefab != Entity.Null && em.Exists(candPrefab) && em.HasComponent<NetData>(candPrefab))
                            {
                                connectLayers = em.GetComponentData<NetData>(candPrefab).m_ConnectLayers;
                                hasNetData = true;
                            }
                        }

                        long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                        if (!m_LiveNetNodeGrid.TryGetValue(key, out var bucket))
                        {
                            bucket = new List<LivePosEntry>(4);
                            m_LiveNetNodeGrid[key] = bucket;
                        }
                        bucket.Add(new LivePosEntry
                        {
                            Entity = candidate,
                            Position = pos,
                            ConnectLayers = connectLayers,
                            HasNetData = hasNetData,
                        });
                    }
                }
                m_LiveNetNodeGridFrame = frame;
            }

            Layer recLayers = Layer.None;
            if (recPrefab != Entity.Null && em.Exists(recPrefab) && em.HasComponent<NetData>(recPrefab))
            {
                recLayers = em.GetComponentData<NetData>(recPrefab).m_ConnectLayers;
            }

            float strictSq = NetConnectivityPolicy.EndpointTolerance * NetConnectivityPolicy.EndpointTolerance;
            float wideTol = maxTolerance > NetConnectivityPolicy.EndpointTolerance ? maxTolerance : NetConnectivityPolicy.EndpointTolerance;
            float wideSq = wideTol * wideTol;
            float bestStrict = strictSq;
            Entity foundStrict = Entity.Null;
            float bestWide = wideSq;
            Entity foundWide = Entity.Null;

            int baseCx = SpatialCellCoord(recordedPos.x);
            int baseCz = SpatialCellCoord(recordedPos.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_LiveNetNodeGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        LivePosEntry entry = bucket[i];
                        if (recLayers != Layer.None && entry.HasNetData && entry.ConnectLayers != Layer.None &&
                            (recLayers & entry.ConnectLayers) == 0)
                        {
                            continue;
                        }

                        float distSq = math.distancesq(entry.Position, recordedPos);
                        if (distSq <= bestStrict)
                        {
                            bestStrict = distSq;
                            foundStrict = entry.Entity;
                        }
                        else if (distSq <= bestWide && distSq < math.distancesq(entry.Position, oppositePos))
                        {
                            bestWide = distSq;
                            foundWide = entry.Entity;
                        }
                    }
                }
            }

            if (foundStrict != Entity.Null)
            {
                found = foundStrict;
                usedWideFallback = false;
                return true;
            }
            if (foundWide != Entity.Null)
            {
                found = foundWide;
                usedWideFallback = true;
                return true;
            }
            return false;
        }

        private Entity ResolveAttachedParent(EntityManager em, in UndoAttachedRef info, Entity legacyParent, float3? childPosition = null)
        {
            if (legacyParent != Entity.Null && em.Exists(legacyParent) && !em.HasComponent<Deleted>(legacyParent))
            {
                return legacyParent;
            }
            Entity replacement = Remaps?.Resolve(em, info.OriginalEntity, info.Prefab) ?? Entity.Null;
            if (replacement != Entity.Null && replacement != info.OriginalEntity &&
                em.Exists(replacement) && !em.HasComponent<Deleted>(replacement))
                return replacement;
            if (info.OriginalEntity == Entity.Null || info.Prefab == Entity.Null || !em.Exists(info.Prefab))
            {
                return Entity.Null;
            }

            int frame = UnityEngine.Time.frameCount;
            if (info.IsNetEdge)
            {
                if (m_LiveAttachedEdgeGridFrame != frame)
                {
                    m_LiveAttachedEdgeGrid.Clear();
                    using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < entities.Length; i++)
                        {
                            Entity c = entities[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            Bezier4x3 b = em.GetComponentData<Curve>(c).m_Bezier;
                            if (!IsBezierFinite(b)) continue;
                            float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                            var entry = new LiveAttachedEdgeEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Curve = b,
                                Midpoint = mid,
                                HasOwner = em.HasComponent<Owner>(c),
                            };
                            Bounds2 xzBounds = MathUtils.Bounds(b.xz);
                            int minCx = SpatialCellCoord(xzBounds.min.x - 4.0f);
                            int maxCx = SpatialCellCoord(xzBounds.max.x + 4.0f);
                            int minCz = SpatialCellCoord(xzBounds.min.y - 4.0f);
                            int maxCz = SpatialCellCoord(xzBounds.max.y + 4.0f);
                            if ((long)(maxCx - minCx + 1) * (maxCz - minCz + 1) > 256)
                            {
                                minCx = maxCx = SpatialCellCoord(mid.x);
                                minCz = maxCz = SpatialCellCoord(mid.z);
                            }
                            for (int cx = minCx; cx <= maxCx; cx++)
                            {
                                for (int cz = minCz; cz <= maxCz; cz++)
                                {
                                    long key = SpatialCellKey(cx, cz);
                                    if (!m_LiveAttachedEdgeGrid.TryGetValue(key, out var bucket))
                                    {
                                        bucket = new List<LiveAttachedEdgeEntry>(4);
                                        m_LiveAttachedEdgeGrid[key] = bucket;
                                    }
                                    bucket.Add(entry);
                                }
                            }
                        }
                    }
                    m_LiveAttachedEdgeGridFrame = frame;
                }

                long cellKey = SpatialCellKey(SpatialCellCoord(info.Position.x), SpatialCellCoord(info.Position.z));
                if (!m_LiveAttachedEdgeGrid.TryGetValue(cellKey, out var edgeBucket))
                {
                    return Entity.Null;
                }

                Entity bestEdge = Entity.Null;
                float bestEdgeDistSq = 16.0f;
                float bestMidDistSq = float.MaxValue;
                float bestChildDist = float.MaxValue;
                bool edgeAmbiguous = false;
                for (int i = 0; i < edgeBucket.Count; i++)
                {
                    LiveAttachedEdgeEntry entry = edgeBucket[i];
                    if (entry.Prefab != info.Prefab || entry.HasOwner != info.HasOwner) continue;
                    float distXZ = MathUtils.Distance(entry.Curve.xz, info.Position.xz, out float t);
                    if (!math.isfinite(distXZ) || distXZ > 4.0f) continue;
                    float3 nearest = MathUtils.Position(entry.Curve, t);
                    float dy = math.abs(nearest.y - info.Position.y);
                    if (dy > 3.0f) continue;
                    float dSq = distXZ * distXZ + dy * dy;
                    if (dSq > 16.0f) continue;

                    float midDistSq = math.distancesq(entry.Midpoint, info.Position);
                    float childDist = childPosition.HasValue
                        ? MathUtils.Distance(entry.Curve.xz, childPosition.Value.xz, out _)
                        : float.MaxValue;
                    if (bestEdge != Entity.Null && bestEdge != entry.Entity && math.abs(dSq - bestEdgeDistSq) <= 0.0025f)
                    {
                        // Tie-break 1: exact/closer midpoint wins over a branch touching at an endpoint.
                        if (math.abs(midDistSq - bestMidDistSq) > 0.05f)
                        {
                            if (midDistSq < bestMidDistSq)
                            {
                                bestEdgeDistSq = dSq;
                                bestMidDistSq = midDistSq;
                                bestChildDist = childDist;
                                bestEdge = entry.Entity;
                                edgeAmbiguous = false;
                            }
                        }
                        // Tie-break 2: symmetric split at the old midpoint — pick the half facing the child entity.
                        else if (childPosition.HasValue && math.abs(childDist - bestChildDist) > 0.05f)
                        {
                            if (childDist < bestChildDist)
                            {
                                bestEdgeDistSq = dSq;
                                bestMidDistSq = midDistSq;
                                bestChildDist = childDist;
                                bestEdge = entry.Entity;
                                edgeAmbiguous = false;
                            }
                        }
                        else
                        {
                            edgeAmbiguous = true;
                        }
                    }
                    else if (bestEdge == Entity.Null || dSq < bestEdgeDistSq)
                    {
                        bestEdgeDistSq = dSq;
                        bestMidDistSq = midDistSq;
                        bestChildDist = childDist;
                        bestEdge = entry.Entity;
                        edgeAmbiguous = false;
                    }
                }
                return edgeAmbiguous ? Entity.Null : bestEdge;
            }

            Dictionary<long, List<LivePrefabPosEntry>> grid;
            if (info.IsNetNode)
            {
                if (m_LiveAttachedNodeGridFrame != frame)
                {
                    m_LiveAttachedNodeGrid.Clear();
                    using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < entities.Length; i++)
                        {
                            Entity c = entities[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            float3 pos = em.GetComponentData<NetNode>(c).m_Position;
                            if (!IsFinite(pos)) continue;
                            long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                            if (!m_LiveAttachedNodeGrid.TryGetValue(key, out var bucket))
                            {
                                bucket = new List<LivePrefabPosEntry>(4);
                                m_LiveAttachedNodeGrid[key] = bucket;
                            }
                            bucket.Add(new LivePrefabPosEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Position = pos,
                            });
                        }
                    }
                    m_LiveAttachedNodeGridFrame = frame;
                }
                grid = m_LiveAttachedNodeGrid;
            }
            else
            {
                if (m_LiveAttachedObjGridFrame != frame)
                {
                    m_LiveAttachedObjGrid.Clear();
                    using (var objQuery = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var objects = objQuery.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < objects.Length; i++)
                        {
                            Entity c = objects[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            float3 pos = em.GetComponentData<Game.Objects.Transform>(c).m_Position;
                            if (!IsFinite(pos)) continue;
                            long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                            if (!m_LiveAttachedObjGrid.TryGetValue(key, out var bucket))
                            {
                                bucket = new List<LivePrefabPosEntry>(4);
                                m_LiveAttachedObjGrid[key] = bucket;
                            }
                            bucket.Add(new LivePrefabPosEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Position = pos,
                            });
                        }
                    }
                    m_LiveAttachedObjGridFrame = frame;
                }
                grid = m_LiveAttachedObjGrid;
            }

            float maxDistSq = (info.IsNetEdge || info.IsNetNode) ? 16.0f : 1.0f;
            Entity bestEntity = Entity.Null;
            float bestDistSq = maxDistSq;
            bool ambiguous = false;
            int baseCx = SpatialCellCoord(info.Position.x);
            int baseCz = SpatialCellCoord(info.Position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!grid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        LivePrefabPosEntry entry = bucket[i];
                        if (entry.Prefab != info.Prefab) continue;
                        float dSq = math.distancesq(entry.Position, info.Position);
                        if (dSq > maxDistSq) continue;
                        if (bestEntity != Entity.Null && math.abs(dSq - bestDistSq) <= 0.0025f)
                        {
                            ambiguous = true;
                        }
                        else if (bestEntity == Entity.Null || dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestEntity = entry.Entity;
                            ambiguous = false;
                        }
                    }
                }
            }
            return ambiguous ? Entity.Null : bestEntity;
        }

        private static bool HasSignificantElevation(float2 a, float2 b)
        {
            const float threshold = 0.05f;
            return math.any(math.abs(a) > threshold) || math.any(math.abs(b) > threshold);
        }

        private bool EmitSubNetWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoNetRecord rec,
            in OwnerDefinition ownerDef,
            bool useTempMode = false,
            float nodeDriftTolerance = RecordedNodeDriftTolerance)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) || !em.HasComponent<Game.Prefabs.NetData>(rec.Prefab))
            {
                return false;
            }

            if (rec.IsNodeOnly)
            {
                if (!IsFinite(rec.StartPos) || !IsFinite(rec.StartRot)) return false;
                CoursePosFlags flags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast;

                var nodeCourse = new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = flags,
                        m_ParentMesh = rec.StartParentMesh,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = flags,
                        m_ParentMesh = rec.EndParentMesh,
                    },
                    m_Curve = new Bezier4x3(rec.StartPos, rec.StartPos, rec.StartPos, rec.StartPos),
                    m_Elevation = rec.EdgeElevation,
                    m_Length = 0f,
                    m_FixedIndex = -1,
                };

                Entity nodeCarrier = CreateUndoCarrier(ecb);
                ecb.AddComponent(nodeCarrier, new CreationDefinition
                {
                    m_Prefab = rec.Prefab,
                    m_Owner = Entity.Null,
                    m_Flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent,
                    m_RandomSeed = rec.Seed,
                });
                ecb.AddComponent(nodeCarrier, ownerDef);
                ecb.AddComponent(nodeCarrier, nodeCourse);
                if (rec.HasUpgraded) ecb.AddComponent(nodeCarrier, new Upgraded { m_Flags = rec.UpgradedFlags });
                ecb.AddComponent<Updated>(nodeCarrier);
                if (!useTempMode) ecb.AddComponent<Deleted>(nodeCarrier);
                return true;
            }

            if (!IsBezierFinite(rec.Curve)) return false;

            Entity startEntity = Entity.Null;
            if (!rec.StartNodeOwnedByParent)
            {
                if (rec.StartNode != Entity.Null && em.Exists(rec.StartNode) && !em.HasComponent<Deleted>(rec.StartNode) &&
                    PositionAllowsRebuild(em, rec.StartNode, rec.StartPos, nodeDriftTolerance, out _))
                {
                    startEntity = rec.StartNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.Prefab, rec.StartPos, rec.EndPos, 2.0f, out Entity liveStart, out _))
                {
                    startEntity = liveStart;
                }
            }

            Entity endEntity = Entity.Null;
            if (!rec.EndNodeOwnedByParent)
            {
                if (rec.EndNode != Entity.Null && em.Exists(rec.EndNode) && !em.HasComponent<Deleted>(rec.EndNode) &&
                    PositionAllowsRebuild(em, rec.EndNode, rec.EndPos, nodeDriftTolerance, out _))
                {
                    endEntity = rec.EndNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.Prefab, rec.EndPos, rec.StartPos, 2.0f, out Entity liveEnd, out _))
                {
                    endEntity = liveEnd;
                }
            }

            CoursePosFlags startFlags = CoursePosFlags.IsFirst;
            CoursePosFlags endFlags = CoursePosFlags.IsLast;

            float3 startPos = rec.StartPos;
            float3 endPos = rec.EndPos;
            Bezier4x3 curve = rec.Curve;
            float length = rec.Length;
            bool curveAdjusted = false;

            if (startEntity != Entity.Null && em.HasComponent<NetNode>(startEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(startEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, startPos) > 1e-6f)
                {
                    float3 delta = livePos - startPos;
                    startPos = livePos;
                    curve.a += delta;
                    curve.b += delta;
                    curveAdjusted = true;
                }
            }

            if (endEntity != Entity.Null && em.HasComponent<NetNode>(endEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(endEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, endPos) > 1e-6f)
                {
                    float3 delta = livePos - endPos;
                    endPos = livePos;
                    curve.d += delta;
                    curve.c += delta;
                    curveAdjusted = true;
                }
            }

            if (curveAdjusted)
            {
                float recomputed = MathUtils.Length(curve);
                if (math.isfinite(recomputed) && recomputed > 0.01f)
                {
                    length = recomputed;
                }
            }

            var course = new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = startEntity,
                    m_Position = startPos,
                    m_Rotation = rec.StartRot,
                    m_Elevation = rec.StartElevation,
                    m_CourseDelta = 0f,
                    m_SplitPosition = 0f,
                    m_Flags = startFlags,
                    m_ParentMesh = rec.StartParentMesh,
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = endEntity,
                    m_Position = endPos,
                    m_Rotation = rec.EndRot,
                    m_Elevation = rec.EndElevation,
                    m_CourseDelta = 1f,
                    m_SplitPosition = 0f,
                    m_Flags = endFlags,
                    m_ParentMesh = rec.EndParentMesh,
                },
                m_Curve = curve,
                m_Elevation = rec.EdgeElevation,
                m_Length = length,
                m_FixedIndex = -1,
            };

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = Entity.Null,
                m_Flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, ownerDef);
            ecb.AddComponent(carrier, course);
            if (rec.HasUpgraded) ecb.AddComponent(carrier, new Upgraded { m_Flags = rec.UpgradedFlags });
            if (rec.HasCustomColor) ecb.AddComponent(carrier, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
            ecb.AddComponent<Updated>(carrier);
            if (!useTempMode) ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private static bool EmitAreaRecordWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoAreaRecord rec,
            in OwnerDefinition ownerDef,
            bool useTempMode = false)
        {
            if (!ValidPrefab<Game.Prefabs.AreaData>(em, rec.Prefab) || rec.Nodes == null || rec.Nodes.Length < 3)
            {
                return false;
            }

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = Entity.Null,
                m_Flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, ownerDef);
            if (rec.HasSurfaceLayer)
            {
                ecb.AddComponent(carrier, new SurfaceLayerData(rec.SurfaceLayer));
            }
            DynamicBuffer<Game.Areas.Node> nodes = ecb.AddBuffer<Game.Areas.Node>(carrier);
            for (int i = 0; i < rec.Nodes.Length; i++)
            {
                nodes.Add(rec.Nodes[i]);
            }
            ecb.AddComponent<Updated>(carrier);
            if (!useTempMode) ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private static bool EmitUpgradeWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoUpgradeRecord upg,
            in UndoBuildingRecord parentBld,
            in OwnerDefinition ownerDef,
            bool useTempMode = false)
        {
            if (!ValidObject(em, upg.Prefab, upg.Position, upg.Rotation))
            {
                return false;
            }

            CreationFlags upgFlags = useTempMode ? CreationFlags.Upgrade : (CreationFlags.Permanent | CreationFlags.Upgrade);
            if (upg.HasElevation && (upg.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                upgFlags |= CreationFlags.Lowered;
            }

            quaternion inverse = math.inverse(parentBld.Rotation);
            Entity upgCarrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(upgCarrier, new CreationDefinition
            {
                m_Prefab = upg.Prefab,
                m_Owner = Entity.Null,
                m_Flags = upgFlags,
                m_RandomSeed = upg.Seed,
            });
            ecb.AddComponent(upgCarrier, ownerDef);
            ecb.AddComponent(upgCarrier, new ObjectDefinition
            {
                m_Position = upg.Position,
                m_Rotation = upg.Rotation,
                m_LocalPosition = math.rotate(inverse, upg.Position - parentBld.Position),
                m_LocalRotation = math.mul(inverse, upg.Rotation),
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = upg.HasElevation ? upg.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = upg.ParentMesh,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
            });
            ecb.AddComponent<Updated>(upgCarrier);
            if (!useTempMode) ecb.AddComponent<Deleted>(upgCarrier);
            return true;
        }

        private static int CountInlineBuildingUnitItems(in UndoBuildingRecord building)
        {
            int count = 1;
            if (building.SubAreas != null) count += building.SubAreas.Count;
            count += building.PrefabSubNetCount > 0 ? building.PrefabSubNetCount : (building.SubNets?.Count ?? 0);
            if (building.Upgrades != null && building.HasOwnerSubBuffer)
            {
                for (int i = 0; i < building.Upgrades.Count; i++)
                {
                    UndoUpgradeRecord upg = building.Upgrades[i];
                    if (!upg.IsPhysical) continue;
                    count++;
                    if (upg.SubAreas != null) count += upg.SubAreas.Count;
                    count += upg.PrefabSubNetCount > 0 ? upg.PrefabSubNetCount : (upg.SubNets?.Count ?? 0);
                }
            }
            return count;
        }

        private static int CountSubObjectUnitItems(in UndoSubObjectSubs sub)
        {
            int count = sub.SubAreas != null ? sub.SubAreas.Count : 0;
            count += sub.PrefabSubNetCount > 0 ? sub.PrefabSubNetCount : (sub.SubNets?.Count ?? 0);
            return count;
        }

        private static void EmitPrefabSubNets(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity ownerPrefab,
            Game.Objects.Transform ownerTransform,
            in OwnerDefinition ownerDef,
            Entity liveOwnerEntity,
            int baseSeed,
            int expectedCount,
            ref PrefabSubNetEnv env,
            out int emittedCount,
            out int skippedCount,
            bool useTempMode = false)
        {
            emittedCount = 0;
            skippedCount = 0;
            if (ownerPrefab == Entity.Null || !em.Exists(ownerPrefab) || !em.HasBuffer<Game.Prefabs.SubNet>(ownerPrefab) ||
                !IsFinite(ownerTransform.m_Position) || !IsFinite(ownerTransform.m_Rotation))
            {
                skippedCount = expectedCount;
                return;
            }

            DynamicBuffer<Game.Prefabs.SubNet> prefabSubNets = em.GetBuffer<Game.Prefabs.SubNet>(ownerPrefab, true);
            if (prefabSubNets.Length == 0)
            {
                skippedCount = expectedCount;
                return;
            }

            if (!env.TerrainAttempted)
            {
                env.TerrainAttempted = true;
                if (env.TerrainSystem != null)
                {
                    env.TerrainData = env.TerrainSystem.GetHeightData(waitForPending: true);
                    env.TerrainAcquired = true;
                    env.HasTerrain = env.TerrainData.isCreated;
                }
            }

            // Pass 1: accumulate shared node local positions and track fixed-height anchors
            // (ParentMesh >= 0 or FlattenTerrain SubNets set the canonical height of shared nodes).
            var nodePositions = new Dictionary<int, float4>(prefabSubNets.Length * 2);
            var fixedHeightNodes = new HashSet<int>();
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet subnet = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, subnet.m_Prefab) ||
                    !IsBezierFinite(subnet.m_Curve))
                    continue;

                bool flattenTerrain = em.HasComponent<NetGeometryData>(subnet.m_Prefab) &&
                    (em.GetComponentData<NetGeometryData>(subnet.m_Prefab).m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                AddPrefabNodePosition(nodePositions, fixedHeightNodes, subnet.m_NodeIndex.x,
                    subnet.m_Curve.a, flattenTerrain || subnet.m_ParentMesh.x >= 0);
                AddPrefabNodePosition(nodePositions, fixedHeightNodes, subnet.m_NodeIndex.y,
                    subnet.m_Curve.d, flattenTerrain || subnet.m_ParentMesh.y >= 0);
            }

            // Precompute canonical local & world positions per shared m_NodeIndex so every edge
            // referencing the same node index emits bit-identical endpoint coordinates.
            var canonicalLocal = new Dictionary<int, float3>(nodePositions.Count);
            var canonicalWorld = new Dictionary<int, float3>(nodePositions.Count);
            foreach (var kv in nodePositions)
            {
                float3 avgLocal = kv.Value.xyz / math.max(1f, kv.Value.w);
                canonicalLocal[kv.Key] = avgLocal;

                float3 worldPos = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, avgLocal);
                if (!fixedHeightNodes.Contains(kv.Key) && env.HasTerrain)
                {
                    float groundY = TerrainUtils.SampleHeight(ref env.TerrainData, worldPos);
                    if (math.isfinite(groundY))
                    {
                        worldPos.y = groundY + avgLocal.y;
                    }
                }
                canonicalWorld[kv.Key] = worldPos;
            }

            // Pass 2: emit each prefab SubNet course aligned to canonical shared node positions.
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet sn = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, sn.m_Prefab))
                {
                    skippedCount++;
                    continue;
                }

                bool hasNetGeo = em.HasComponent<NetGeometryData>(sn.m_Prefab);
                NetGeometryData netGeo = hasNetGeo ? em.GetComponentData<NetGeometryData>(sn.m_Prefab) : default;

                if (NetUtils.ShouldInvert(sn.m_InvertMode, env.IsLeftHandTraffic))
                {
                    if (hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlipTrafficHandedness) != 0)
                    {
                        sn.m_Curve = MathUtils.Invert(sn.m_Curve);
                        sn.m_NodeIndex = sn.m_NodeIndex.yx;
                        sn.m_ParentMesh = sn.m_ParentMesh.yx;
                        NetUtils.FixInvertedUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                    else
                    {
                        NetUtils.FlipUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                }

                Bezier4x3 localCurve = sn.m_Curve;
                if (!IsBezierFinite(localCurve))
                {
                    skippedCount++;
                    continue;
                }

                if (sn.m_NodeIndex.x >= 0 && canonicalLocal.TryGetValue(sn.m_NodeIndex.x, out float3 sharedLocalStart))
                {
                    float3 delta = sharedLocalStart - localCurve.a;
                    localCurve.a += delta;
                    localCurve.b += delta;
                }
                if (sn.m_NodeIndex.y >= 0 && canonicalLocal.TryGetValue(sn.m_NodeIndex.y, out float3 sharedLocalEnd))
                {
                    float3 delta = sharedLocalEnd - localCurve.d;
                    localCurve.d += delta;
                    localCurve.c += delta;
                }

                bool onWater = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.OnWater) != 0;
                bool flattenTerrain = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                bool startFixed = sn.m_ParentMesh.x >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.x);
                bool endFixed = sn.m_ParentMesh.y >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.y);
                Bezier4x3 worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                if (onWater)
                {
                    if (!env.WaterAttempted)
                    {
                        env.WaterAttempted = true;
                        if (env.WaterSystem != null)
                        {
                            env.WaterData = env.WaterSystem.GetSurfaceData(out JobHandle waterDeps);
                            waterDeps.Complete();
                            env.WaterAcquired = true;
                            env.HasWater = env.WaterData.isCreated;
                        }
                    }

                    if (env.HasTerrain && env.HasWater)
                    {
                        localCurve.y = default(Bezier4x1);
                        worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                        worldCurve = NetUtils.AdjustPosition(
                            new Game.Net.Curve { m_Bezier = worldCurve },
                            false, false, false,
                            ref env.TerrainData, ref env.WaterData).m_Bezier;
                        float startY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.a);
                        float endY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.d);
                        worldCurve.b.y += startY - worldCurve.a.y;
                        worldCurve.c.y += endY - worldCurve.d.y;
                        worldCurve.a.y = startY;
                        worldCurve.d.y = endY;
                    }
                }
                else if (!flattenTerrain && env.HasTerrain && (!startFixed || !endFixed))
                {
                    bool linearMiddle = startFixed || endFixed;
                    worldCurve = NetUtils.AdjustPosition(
                        new Game.Net.Curve { m_Bezier = worldCurve },
                        startFixed, linearMiddle, endFixed,
                        ref env.TerrainData).m_Bezier;

                    float fixedStartOffset = startFixed ? localCurve.a.y : 0f;
                    float fixedEndOffset = endFixed ? localCurve.d.y : 0f;
                    if (!startFixed) worldCurve.a.y += localCurve.a.y;
                    if (!endFixed) worldCurve.d.y += localCurve.d.y;
                    if (linearMiddle)
                    {
                        worldCurve.b.y += localCurve.b.y - math.lerp(fixedStartOffset, fixedEndOffset, 1f / 3f);
                        worldCurve.c.y += localCurve.c.y - math.lerp(fixedStartOffset, fixedEndOffset, 2f / 3f);
                    }
                    else
                    {
                        worldCurve.b.y += localCurve.b.y;
                        worldCurve.c.y += localCurve.c.y;
                    }
                }

                // Snap shared node endpoints to canonicalWorld so GenerateNodesSystem merges them cleanly.
                if (!onWater)
                {
                    if (sn.m_NodeIndex.x >= 0 && canonicalWorld.TryGetValue(sn.m_NodeIndex.x, out float3 cwStart))
                    {
                        float dy = cwStart.y - worldCurve.a.y;
                        worldCurve.a = cwStart;
                        worldCurve.b.y += dy * (2f / 3f);
                        worldCurve.c.y += dy * (1f / 3f);
                    }
                    if (sn.m_NodeIndex.y >= 0 && canonicalWorld.TryGetValue(sn.m_NodeIndex.y, out float3 cwEnd))
                    {
                        float dy = cwEnd.y - worldCurve.d.y;
                        worldCurve.d = cwEnd;
                        worldCurve.c.y += dy * (2f / 3f);
                        worldCurve.b.y += dy * (1f / 3f);
                    }
                }

                if (!IsBezierFinite(worldCurve))
                {
                    skippedCount++;
                    continue;
                }

                float3 startPos = worldCurve.a;
                float3 endPos = worldCurve.d;
                CoursePosFlags startFlags = CoursePosFlags.IsFirst;
                CoursePosFlags endFlags = CoursePosFlags.IsLast;
                if (startPos.Equals(endPos))
                {
                    startFlags |= CoursePosFlags.IsLast;
                    endFlags |= CoursePosFlags.IsFirst;
                }
                if (liveOwnerEntity != Entity.Null && ownerDef.m_Prefab == Entity.Null)
                {
                    startFlags |= CoursePosFlags.FreeHeight;
                    endFlags |= CoursePosFlags.FreeHeight;
                }

                int seed = unchecked((baseSeed * 397) ^ (i + 1) ^ sn.m_Prefab.Index);
                if (seed == 0) seed = i + 1;

                Entity carrier = CreateUndoCarrier(ecb);
                ecb.AddComponent(carrier, new CreationDefinition
                {
                    m_Prefab = sn.m_Prefab,
                    m_Owner = liveOwnerEntity,
                    m_Flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent,
                    m_RandomSeed = seed,
                });
                if (liveOwnerEntity == Entity.Null)
                {
                    ecb.AddComponent(carrier, ownerDef);
                }
                ecb.AddComponent(carrier, new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = startPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.a.y),
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = startFlags,
                        m_ParentMesh = sn.m_ParentMesh.x,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = endPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.d.y),
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = endFlags,
                        m_ParentMesh = sn.m_ParentMesh.y,
                    },
                    m_Curve = worldCurve,
                    m_Elevation = float2.zero,
                    m_Length = MathUtils.Length(worldCurve),
                    m_FixedIndex = -1,
                });
                if (sn.m_Upgrades != default(CompositionFlags))
                {
                    ecb.AddComponent(carrier, new Upgraded { m_Flags = sn.m_Upgrades });
                }
                ecb.AddComponent<Updated>(carrier);
                if (!useTempMode) ecb.AddComponent<Deleted>(carrier);
                emittedCount++;
            }

            if (emittedCount + skippedCount < expectedCount)
            {
                skippedCount += expectedCount - (emittedCount + skippedCount);
            }
        }

        private static void AddPrefabNodePosition(Dictionary<int, float4> positions, HashSet<int> fixedNodes,
            int index, float3 position, bool fixedHeight)
        {
            if (index < 0) return;

            // For a shared node with a building-mesh or flattening anchor, discard the
            // terrain-following contributions and let the anchored side set the height.
            if (fixedHeight && fixedNodes.Add(index))
                positions.Remove(index);
            if (!fixedHeight && fixedNodes.Contains(index))
                return;

            positions.TryGetValue(index, out float4 total);
            positions[index] = total + new float4(position, 1f);
        }

        private bool EmitSubObjectUnit(
            EntityManager em,
            EntityCommandBuffer ecb,
            UndoSnapshot snap,
            in UndoSubObjectSubs sub,
            Entity liveOwner,
            ref PrefabSubNetEnv env,
            out bool emittedSubNets)
        {
            emittedSubNets = false;
            int restored = 0;
            int skipped = 0;

            if (sub.SubAreas != null)
            {
                for (int i = 0; i < sub.SubAreas.Count; i++)
                {
                    UndoAreaRecord area = sub.SubAreas[i];
                    if (ValidPrefab<Game.Prefabs.AreaData>(em, area.Prefab) && area.Nodes != null && area.Nodes.Length >= 3)
                    {
                        EmitAreaRecord(em, ecb, area, true, liveOwner);
                        restored++;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }

            if (sub.PrefabSubNetCount > 0)
            {
                int seed = sub.Seed != 0 ? sub.Seed : 1;
                Game.Objects.Transform ownerTr = new Game.Objects.Transform
                {
                    m_Position = sub.OwnerDef.m_Position,
                    m_Rotation = sub.OwnerDef.m_Rotation,
                };
                if (liveOwner != Entity.Null && em.Exists(liveOwner) && em.HasComponent<Game.Objects.Transform>(liveOwner))
                {
                    Game.Objects.Transform liveTr = em.GetComponentData<Game.Objects.Transform>(liveOwner);
                    if (IsFinite(liveTr.m_Position) && IsFinite(liveTr.m_Rotation))
                    {
                        ownerTr = liveTr;
                    }
                }
                EmitPrefabSubNets(
                    em,
                    ecb,
                    sub.OwnerDef.m_Prefab,
                    ownerTr,
                    default(OwnerDefinition),
                    liveOwner,
                    seed,
                    sub.PrefabSubNetCount,
                    ref env,
                    out int subRestored,
                    out int subSkipped);
                restored += subRestored;
                skipped += subSkipped;
                if (subRestored > 0) emittedSubNets = true;
            }
            else if (sub.SubNets != null)
            {
                for (int i = 0; i < sub.SubNets.Count; i++)
                {
                    UndoNetRecord net = sub.SubNets[i];
                    if (ValidPrefab<Game.Prefabs.NetData>(em, net.Prefab) &&
                        (net.IsNodeOnly || IsBezierFinite(net.Curve)) &&
                        EmitNetRecord(em, ecb, net, true, liveOwner, 2.0f, out _))
                    {
                        restored++;
                        emittedSubNets = true;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }

            snap.RestoredCount += restored;
            snap.SkippedCount += skipped;
            return restored > 0;
        }

        private bool EmitBuildingUnit(
            EntityManager em,
            EntityCommandBuffer ecb,
            UndoSnapshot snap,
            in UndoBuildingRecord building,
            ref PrefabSubNetEnv env,
            bool useTempMode,
            out bool emittedSubNets)
        {
            emittedSubNets = false;
            int unitTotal = CountInlineBuildingUnitItems(building);
            bool rootValid = ValidObject(em, building.Prefab, building.Position, building.Rotation) &&
                             !OccupiedBeforeRestore(building.Prefab, building.Position) &&
                             EmitBuildingRoot(em, ecb, snap, building, useTempMode);
            if (!rootValid)
            {
                snap.SkippedCount += unitTotal;
                m_FailedOwners.Add(new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation });
                return false;
            }

            int restored = 1;
            int skipped = 0;

            var bldOwnerDef = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
            if (building.SubAreas != null)
            {
                for (int i = 0; i < building.SubAreas.Count; i++)
                {
                    if (EmitAreaRecordWithOwnerDef(em, ecb, building.SubAreas[i], bldOwnerDef, useTempMode)) restored++;
                    else skipped++;
                }
            }
            if (building.PrefabSubNetCount > 0)
            {
                var bldTr = new Game.Objects.Transform { m_Position = building.Position, m_Rotation = building.Rotation };
                EmitPrefabSubNets(
                    em,
                    ecb,
                    building.Prefab,
                    bldTr,
                    bldOwnerDef,
                    Entity.Null,
                    building.Seed,
                    building.PrefabSubNetCount,
                    ref env,
                    out int subRestored,
                    out int subSkipped,
                    useTempMode);
                restored += subRestored;
                skipped += subSkipped;
                if (subRestored > 0) emittedSubNets = true;
            }
            else if (building.SubNets != null)
            {
                float subNetDriftTolerance = EffectiveNodeDriftTolerance(snap);
                for (int i = 0; i < building.SubNets.Count; i++)
                {
                    if (EmitSubNetWithOwnerDef(em, ecb, building.SubNets[i], bldOwnerDef, useTempMode, subNetDriftTolerance))
                    {
                        restored++;
                        emittedSubNets = true;
                    }
                    else skipped++;
                }
            }
            if (building.Upgrades != null && building.HasOwnerSubBuffer)
            {
                for (int u = 0; u < building.Upgrades.Count; u++)
                {
                    UndoUpgradeRecord upg = building.Upgrades[u];
                    if (!upg.IsPhysical) continue;
                    if (!EmitUpgradeWithOwnerDef(em, ecb, upg, building, bldOwnerDef, useTempMode))
                    {
                        skipped += 1 + (upg.SubAreas != null ? upg.SubAreas.Count : 0) +
                                   (upg.PrefabSubNetCount > 0 ? upg.PrefabSubNetCount : (upg.SubNets != null ? upg.SubNets.Count : 0));
                        continue;
                    }

                    restored++;
                    var upgOwnerDef = new OwnerDefinition { m_Prefab = upg.Prefab, m_Position = upg.Position, m_Rotation = upg.Rotation };
                    if (upg.SubAreas != null)
                    {
                        for (int i = 0; i < upg.SubAreas.Count; i++)
                        {
                            if (EmitAreaRecordWithOwnerDef(em, ecb, upg.SubAreas[i], upgOwnerDef, useTempMode)) restored++;
                            else skipped++;
                        }
                    }
                    if (upg.PrefabSubNetCount > 0)
                    {
                        var upgTr = new Game.Objects.Transform { m_Position = upg.Position, m_Rotation = upg.Rotation };
                        EmitPrefabSubNets(
                            em,
                            ecb,
                            upg.Prefab,
                            upgTr,
                            upgOwnerDef,
                            Entity.Null,
                            upg.Seed,
                            upg.PrefabSubNetCount,
                            ref env,
                            out int upgRestored,
                            out int upgSkipped,
                            useTempMode);
                        restored += upgRestored;
                        skipped += upgSkipped;
                        if (upgRestored > 0) emittedSubNets = true;
                    }
                    else if (upg.SubNets != null)
                    {
                        float subNetDriftTolerance = EffectiveNodeDriftTolerance(snap);
                        for (int i = 0; i < upg.SubNets.Count; i++)
                        {
                            if (EmitSubNetWithOwnerDef(em, ecb, upg.SubNets[i], upgOwnerDef, useTempMode, subNetDriftTolerance))
                            {
                                restored++;
                                emittedSubNets = true;
                            }
                            else skipped++;
                        }
                    }
                }
            }

            snap.RestoredCount += restored;
            snap.SkippedCount += skipped;
            return true;
        }

        private static bool EmitAreaRecord(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoAreaRecord rec,
            bool hasOwner,
            Entity ownerEntity)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) || rec.Nodes == null || rec.Nodes.Length < 3)
            {
                return false;
            }

            Entity effectiveOwner = hasOwner ? ownerEntity : Entity.Null;
            if (!hasOwner && rec.LiveOwner != Entity.Null)
            {
                if (!em.Exists(rec.LiveOwner) || em.HasComponent<Deleted>(rec.LiveOwner) ||
                    em.HasComponent<Temp>(rec.LiveOwner)) return false;
                effectiveOwner = rec.LiveOwner;
            }

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = effectiveOwner,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            if (rec.HasSurfaceLayer)
            {
                ecb.AddComponent(carrier, new SurfaceLayerData(rec.SurfaceLayer));
            }
            DynamicBuffer<Game.Areas.Node> nodes = ecb.AddBuffer<Game.Areas.Node>(carrier);
            for (int i = 0; i < rec.Nodes.Length; i++)
            {
                nodes.Add(rec.Nodes[i]);
            }
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private bool EmitBuildingRoot(EntityManager em, EntityCommandBuffer ecb, UndoSnapshot snapshot, in UndoBuildingRecord rec, bool useTempMode = false)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            CreationFlags flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent;
            if (rec.HasElevation && (rec.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                flags |= CreationFlags.Lowered;
            }

            Entity attached = ResolveAttachedParent(em, rec.AttachedInfo, rec.AttachedParent, rec.Position);
            if (attached == Entity.Null && rec.AttachedParent != Entity.Null) return false;
            if (attached != Entity.Null)
            {
                flags |= CreationFlags.Attach;
            }

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Attached = attached,
                m_Flags = flags,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, new ObjectDefinition
            {
                m_Position = rec.Position,
                m_Rotation = rec.Rotation,
                m_LocalPosition = rec.Position,
                m_LocalRotation = rec.Rotation,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = rec.HasElevation ? rec.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = -1,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_ColorVariationNumber = rec.HasColorVariation ? rec.ColorVariationNumber : (byte)0,
            });
            ecb.AddComponent<Updated>(carrier);
            if (!useTempMode) ecb.AddComponent<Deleted>(carrier);
            Remaps?.ExpectObject(rec.Original, rec.Prefab, rec.Seed, rec.Position, rec.Rotation);
            snapshot.SubmittedBuildings.Add(new UndoBuildingRefreshTarget(rec.Prefab, rec.Position, rec.Rotation, snapshot.OperationId, rec.OriginalRoadEdge, useTempMode));
            return true;
        }

        private static void EmitUpgrade(EntityManager em, EntityCommandBuffer ecb, in UndoUpgradeRecord upg, Entity owner)
        {
            CreationFlags upgFlags = CreationFlags.Permanent | CreationFlags.Upgrade;
            if (upg.HasElevation && (upg.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                upgFlags |= CreationFlags.Lowered;
            }

            var parent = em.GetComponentData<Game.Objects.Transform>(owner);
            float3 pos = upg.IsPhysical ? upg.Position : parent.m_Position;
            quaternion rot = upg.IsPhysical ? upg.Rotation : parent.m_Rotation;
            float3 localPos;
            quaternion localRot;
            if (upg.IsPhysical)
            {
                quaternion inverse = math.inverse(parent.m_Rotation);
                localPos = math.rotate(inverse, upg.Position - parent.m_Position);
                localRot = math.mul(inverse, upg.Rotation);
            }
            else
            {
                localPos = float3.zero;
                localRot = quaternion.identity;
            }

            Entity upgCarrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(upgCarrier, new CreationDefinition
            {
                m_Prefab = upg.Prefab,
                m_Owner = owner,
                m_Flags = upgFlags,
                m_RandomSeed = upg.Seed,
            });
            ecb.AddComponent(upgCarrier, new ObjectDefinition
            {
                m_Position = pos,
                m_Rotation = rot,
                m_LocalPosition = localPos,
                m_LocalRotation = localRot,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = upg.HasElevation ? upg.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = upg.IsPhysical ? upg.ParentMesh : 0,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
            });
            ecb.AddComponent<Updated>(upgCarrier);
            ecb.AddComponent<Deleted>(upgCarrier);

        }

        private bool EmitObjectRecord(EntityManager em, EntityCommandBuffer ecb, in UndoObjectRecord rec)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            CreationFlags flags = CreationFlags.Permanent;
            if (rec.HasElevation && (rec.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                flags |= CreationFlags.Lowered;
            }

            Entity attached = ResolveAttachedParent(em, rec.AttachedInfo, rec.AttachedParent, rec.Position);
            if (attached == Entity.Null && rec.AttachedParent != Entity.Null) return false;
            if (attached != Entity.Null)
            {
                flags |= CreationFlags.Attach;
            }

            float age = rec.IsTree
                ? UndoMath.TreeToDefinitionAge((byte)rec.TreeState, rec.TreeGrowth)
                : 0f;

            Entity carrier = CreateUndoCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Attached = attached,
                m_Flags = flags,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, new ObjectDefinition
            {
                m_Position = rec.Position,
                m_Rotation = rec.Rotation,
                m_LocalPosition = rec.Position,
                m_LocalRotation = rec.Rotation,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = rec.HasElevation ? rec.Elevation : 0f,
                m_Intensity = 1f,
                m_Age = age,
                m_IsDecoration = rec.IsDecoration,
                m_ParentMesh = -1,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_ColorVariationNumber = rec.HasColorVariation ? rec.ColorVariationNumber : (byte)0,
            });
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            Remaps?.ExpectObject(rec.Original, rec.Prefab, rec.Seed, rec.Position, rec.Rotation);
            return true;
        }
    }
}
