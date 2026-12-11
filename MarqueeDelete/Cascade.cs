using System.Collections.Generic;
using System.Text;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Routes;
using Game.Vehicles;
using Unity.Entities;

namespace MarqueeDelete
{
    /// <summary>
    /// Deterministic entity order. An index alone is not a stable identity: the game reuses the index
    /// of a destroyed entity, so index plus version is the pair that identifies one entity, and ordering
    /// by both turns every hash-set walk into a repeatable sequence: the same selection produces the
    /// same plan, the same command buffer and the same interrupted remainder every time.
    /// </summary>
    internal static class EntityOrder
    {
        internal sealed class IndexComparer : IComparer<Entity>
        {
            public int Compare(Entity a, Entity b)
            {
                int byIndex = a.Index.CompareTo(b.Index);
                return byIndex != 0 ? byIndex : a.Version.CompareTo(b.Version);
            }
        }

        internal static readonly IComparer<Entity> ByIndex = new IndexComparer();

        internal static List<Entity> Sorted(IEnumerable<Entity> source)
        {
            var list = new List<Entity>();
            if (source == null)
            {
                return list;
            }

            foreach (Entity entity in source)
            {
                list.Add(entity);
            }

            list.Sort(ByIndex);
            return list;
        }
    }

    /// <summary>
    /// One facility: the root the player targeted together with the objects that must be removed or
    /// restored with it. Batching and reporting work in units, not in loose entities, because a
    /// half-submitted facility is what leaves a torn network or an orphaned upgrade behind.
    /// </summary>
    internal sealed class DeletionUnit
    {
        internal readonly Entity Root;
        internal readonly List<Entity> Members = new List<Entity>();

        internal DeletionUnit(Entity root)
        {
            Root = root;
        }

        internal int Count => Members.Count;
    }

    internal sealed class DeferredNodeProvenance
    {
        internal readonly Entity Node;
        internal readonly bool IndependentlySelected;
        internal readonly IReadOnlyCollection<Entity> ApprovingHosts;

        internal DeferredNodeProvenance(Entity node, bool independentlySelected, HashSet<Entity> approvingHosts)
        {
            Node = node;
            IndependentlySelected = independentlySelected;
            ApprovingHosts = approvingHosts;
        }
    }

    internal sealed class DeletionPlan
    {
        internal readonly HashSet<Entity> Roots;
        internal readonly HashSet<Entity> Submitted;
        internal readonly HashSet<Entity> Neighbors;
        internal readonly HashSet<Entity> Affected;
        internal readonly HashSet<Entity> StructuralAffected;
        internal readonly IReadOnlyDictionary<Entity, DeferredNodeProvenance> DeferredNodes;
        internal readonly List<Entity> SubmittedNodes;
        private readonly Dictionary<Entity, Entity> m_GeneratedChildOwners;

        // NOTE: only the five-argument constructor is defined on purpose.
        // Convenience overloads that defaulted Roots to Submitted were removed: they made
        // Roots == Submitted, which re-introduced the undo double-capture regression
        // (structural sub-nets captured both as top-level networks and under their owner).

        internal DeletionPlan(
            HashSet<Entity> roots,
            HashSet<Entity> submitted,
            HashSet<Entity> neighbors,
            HashSet<Entity> affected,
            HashSet<Entity> structuralAffected,
            Dictionary<Entity, Entity> generatedChildOwners = null,
            Dictionary<Entity, DeferredNodeProvenance> deferredNodes = null,
            List<Entity> submittedNodes = null)
        {
            Roots = roots ?? submitted;
            Submitted = submitted;
            Neighbors = neighbors;
            Affected = affected;
            StructuralAffected = structuralAffected;
            m_GeneratedChildOwners = generatedChildOwners;
            DeferredNodes = deferredNodes;
            SubmittedNodes = submittedNodes;
        }

        internal bool Expands(DeletionPlan reviewed) =>
            !Submitted.IsSubsetOf(reviewed.Submitted) || !Affected.IsSubsetOf(reviewed.Affected);

        /// <summary>
        /// Checks expansion of the approved demolition. Lanes, native secondary road objects, and
        /// building-owned generated sub-objects (e.g. company signs, renter props, utility fixtures)
        /// stay under their approved owner when the game rebuilds them between batches.
        /// </summary>
        internal bool ExpandsConfirmation(DeletionPlan reviewed) =>
            TryFindConfirmationExpansion(reviewed, out _);

        internal bool TryFindConfirmationExpansion(DeletionPlan reviewed, out Entity target) =>
            TryFindUnapprovedTarget(Submitted, reviewed.Submitted, reviewed, out target) ||
            TryFindUnapprovedTarget(StructuralAffected, reviewed.StructuralAffected, reviewed, out target);

        internal bool ChangesConfirmation(DeletionPlan reviewed) =>
            ExpandsConfirmation(reviewed) || LosesStructuralApproval(reviewed);

        internal bool LosesStructuralApproval(DeletionPlan reviewed) =>
            reviewed.TryFindUnapprovedTarget(reviewed.StructuralAffected, StructuralAffected, this, out _);

        private bool TryFindUnapprovedTarget(
            HashSet<Entity> current, HashSet<Entity> approved, DeletionPlan reviewed, out Entity target)
        {
            foreach (Entity entity in current)
            {
                if (approved.Contains(entity)) continue;

                if (HasApprovedGeneratedOwner(entity, reviewed))
                {
                    continue;
                }

                target = entity;
                return true;
            }

            target = Entity.Null;
            return false;
        }

        private bool HasApprovedGeneratedOwner(Entity entity, DeletionPlan reviewed)
        {
            if (m_GeneratedChildOwners == null || Roots.Contains(entity)) return false;

            Entity current = entity;
            for (int depth = 0; depth < 8; depth++)
            {
                if (!m_GeneratedChildOwners.TryGetValue(current, out Entity owner) ||
                    owner == Entity.Null || owner == current)
                {
                    return false;
                }

                if (Submitted.Contains(owner) && reviewed.Submitted.Contains(owner))
                {
                    return true;
                }

                if (Roots.Contains(owner))
                {
                    return false;
                }

                current = owner;
            }

            return false;
        }

        /// <summary>
        /// Facilities this plan removes. Computed on demand by <see cref="Cascade.BuildUnits"/> so
        /// planning itself stays free of relation walks; null until then.
        /// </summary>
        internal List<DeletionUnit> Units { get; private set; }

        internal void AdoptUnits(List<DeletionUnit> units)
        {
            Units = units;
        }

        /// <summary>
        /// Stable text form of the plan. Two runs over the same selection must produce the same
        /// fingerprint regardless of the order the roots were handed in or hashed.
        /// Scope: this promises determinism for one entity set with one relation snapshot — the same
        /// game state reached twice from the same inputs. It does not promise that a save, a reload or
        /// a re-created entity keeps a fingerprint, because the game may hand out different indices
        /// and versions the second time.
        /// </summary>
        internal string Fingerprint()
        {
            var text = new StringBuilder(64);
            text.Append("R:");
            AppendSet(text, Roots);
            text.Append("|S:");
            AppendSet(text, Submitted);
            text.Append("|N:");
            AppendSet(text, Neighbors);
            text.Append("|A:");
            AppendSet(text, Affected);
            text.Append("|T:");
            AppendSet(text, StructuralAffected);
            return text.ToString();
        }

        private static void AppendSet(StringBuilder text, HashSet<Entity> entities)
        {
            if (entities == null)
            {
                text.Append("-");
                return;
            }

            List<Entity> ordered = EntityOrder.Sorted(entities);
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0) text.Append(',');
                // Index alone can be reused by a different entity, so the fingerprint carries the pair.
                text.Append(ordered[i].Index);
                text.Append(':');
                text.Append(ordered[i].Version);
            }
        }
    }

    internal static class Cascade
    {
        /// <summary>
        /// Plans cascade deletion while ensuring no entity in <paramref name="excluded"/>
        /// appears in <see cref="DeletionPlan.Affected"/>, culling any root that would pull
        /// an excluded entity in directly or indirectly.
        /// </summary>
        internal static DeletionPlan PlanExcluding(
            EntityManager em,
            List<Entity> roots,
            HashSet<Entity> excluded,
            HashSet<Entity> culledRoots = null,
            DeletionPlan reviewed = null,
            IReadOnlyCollection<Entity> deferredNodes = null,
            bool recordApprovals = true)
        {
            Dictionary<Entity, DeferredNodeProvenance> deferred = PendingNodeApprovals(reviewed, deferredNodes);
            if (excluded == null || excluded.Count == 0)
            {
                return Plan(em, roots, excluded, deferred, recordApprovals: recordApprovals);
            }

            var surviving = new List<Entity>(roots?.Count ?? 0);
            if (roots != null)
            {
                for (int i = 0; i < roots.Count; i++)
                {
                    Entity root = roots[i];
                    if (root == Entity.Null) continue;
                    if (excluded.Contains(root)) culledRoots?.Add(root);
                    else surviving.Add(root);
                }
            }

            surviving.Sort(EntityOrder.ByIndex);
            DeletionPlan plan = Plan(em, surviving, excluded, deferred, recordApprovals: recordApprovals);
            if (!Overlaps(plan.Affected, excluded))
            {
                return plan;
            }

            // A deferred node can bring a descendant back just as a direct root can. Recheck
            // both kinds of target and keep independent work that doesn't affect the exclusion.
            var candidates = new List<(Entity Entity, bool Deferred)>(surviving.Count + (deferred?.Count ?? 0));
            foreach (Entity root in surviving) candidates.Add((root, false));
            if (deferred != null)
            {
                foreach (Entity node in EntityOrder.Sorted(deferred.Keys)) candidates.Add((node, true));
            }

            var singleTarget = new (Entity Entity, bool Deferred)[1];
            var roundCulled = new HashSet<(Entity Entity, bool Deferred)>();
            while (candidates.Count > 0 && Overlaps(plan.Affected, excluded))
            {
                roundCulled.Clear();
                foreach (var candidate in candidates)
                {
                    singleTarget[0] = candidate;
                    DeletionPlan singlePlan = PlanCandidateSubset(em, singleTarget, excluded, deferred, recordApprovals: false);
                    if (Overlaps(singlePlan.Affected, excluded))
                    {
                        roundCulled.Add(candidate);
                    }
                }

                if (roundCulled.Count == 0)
                {
                    int culpritIndex = FindJointCulpritIndex(em, candidates, excluded, deferred);
                    roundCulled.Add(candidates[culpritIndex]);
                }

                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    var item = candidates[i];
                    if (!roundCulled.Contains(item)) continue;
                    if (!item.Deferred) culledRoots?.Add(item.Entity);
                    candidates.RemoveAt(i);
                }

                plan = PlanCandidateSubset(em, candidates, excluded, deferred, recordApprovals);
            }

            return plan;
        }

        private static DeletionPlan PlanCandidateSubset(EntityManager em,
            IReadOnlyList<(Entity Entity, bool Deferred)> candidates, HashSet<Entity> excluded,
            Dictionary<Entity, DeferredNodeProvenance> deferred, bool recordApprovals)
        {
            var roots = new List<Entity>();
            var carried = deferred == null ? null : new HashSet<Entity>();
            foreach (var candidate in candidates)
            {
                if (candidate.Deferred) carried.Add(candidate.Entity);
                else roots.Add(candidate.Entity);
            }
            return Plan(em, roots, excluded, deferred, carried, recordApprovals);
        }

        private static bool Overlaps(HashSet<Entity> affected, HashSet<Entity> excluded)
        {
            if (affected == null || affected.Count == 0 || excluded == null || excluded.Count == 0)
            {
                return false;
            }

            foreach (Entity e in excluded)
            {
                if (affected.Contains(e))
                {
                    return true;
                }
            }

            return false;
        }

        private static int FindJointCulpritIndex(
            EntityManager em,
            List<(Entity Entity, bool Deferred)> candidates,
            HashSet<Entity> excluded,
            Dictionary<Entity, DeferredNodeProvenance> deferred)
        {
            int low = 0;
            int high = candidates.Count - 1;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                DeletionPlan prefixPlan = PlanCandidateSubset(em, candidates.GetRange(0, mid + 1), excluded, deferred,
                    recordApprovals: false);
                if (Overlaps(prefixPlan.Affected, excluded))
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }

            return low;
        }

        internal static DeletionPlan Plan(EntityManager em, IReadOnlyList<Entity> roots) =>
            Plan(em, roots, null, null);

        private static DeletionPlan Plan(EntityManager em, IReadOnlyList<Entity> roots,
            HashSet<Entity> excluded, Dictionary<Entity, DeferredNodeProvenance> deferred,
            IReadOnlyCollection<Entity> carried = null, bool recordApprovals = true)
        {
            // The game expands owned networks and lanes in PostTool and Modification.
            // The closure below is monotone, so the submitted set does not depend on the order the
            // roots arrive in; sorting keeps the command buffer order stable as well, which is what
            // makes two identically shaped selections yield the same demolition plan.
            List<Entity> orderedRoots = EntityOrder.Sorted(roots);
            var toDelete = new HashSet<Entity>();
            var queue = new Queue<Entity>();
            for (int i = 0; i < orderedRoots.Count; i++)
            {
                TryEnqueueInitialRoot(em, orderedRoots[i], toDelete, queue);
            }
            while (queue.Count > 0)
            {
                Entity vehicle = queue.Dequeue();
                if (!em.HasBuffer<LayoutElement>(vehicle)) continue;
                DynamicBuffer<LayoutElement> layout = em.GetBuffer<LayoutElement>(vehicle, true);
                for (int i = 0; i < layout.Length; i++)
                    EnqueueIfEligible(em, layout[i].m_Vehicle, toDelete, queue);
            }
            var independentNodes = new HashSet<Entity>();
            foreach (Entity entity in toDelete)
            {
                if (em.HasComponent<Game.Net.Node>(entity)) independentNodes.Add(entity);
            }
            toDelete.ExceptWith(independentNodes);

            var nodeCandidates = new HashSet<Entity>(independentNodes);
            if (deferred != null)
            {
                foreach (Entity node in carried ?? (IReadOnlyCollection<Entity>)deferred.Keys)
                {
                    DeferredNodeProvenance approval = deferred[node];
                    if (excluded?.Contains(node) == true ||
                        !IsLive(em, node) || !em.HasComponent<Game.Net.Node>(node) ||
                        !CanCarryDeferredNode(em, approval, toDelete))
                    {
                        continue;
                    }

                    nodeCandidates.Add(node);
                    if (approval.IndependentlySelected) independentNodes.Add(node);
                }
            }

            var closure = new CascadeClosure(em, toDelete, nodeCandidates, recordApprovals);
            closure.Discover();
            HashSet<Entity> affected = closure.Affected;
            HashSet<Entity> structuralAffected = closure.StructuralAffected;
            var protectedNodes = new List<Entity>();
            foreach (Entity node in nodeCandidates)
            {
                if (!affected.Contains(node)) protectedNodes.Add(node);
                else if (independentNodes.Contains(node)) toDelete.Add(node);
            }
            var submitted = new HashSet<Entity>(toDelete);
            List<Entity> structuralOrder = EntityOrder.Sorted(structuralAffected);
            for (int i = 0; i < structuralOrder.Count; i++)
            {
                Entity entity = structuralOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }

                if (em.HasComponent<Route>(entity))
                {
                    continue;
                }

                submitted.Add(entity);
            }

            var toUpdate = new HashSet<Entity>(protectedNodes);
            var nodesToScan = new HashSet<Entity>(protectedNodes);
            var submittedNodes = new List<Entity>();
            List<Entity> submittedOrder = EntityOrder.Sorted(submitted);
            for (int i = 0; i < submittedOrder.Count; i++)
            {
                Entity entity = submittedOrder[i];
                if (em.HasComponent<Edge>(entity))
                {
                    Edge edge = em.GetComponentData<Edge>(entity);
                    toUpdate.Add(edge.m_Start);
                    toUpdate.Add(edge.m_End);
                    nodesToScan.Add(edge.m_Start);
                    nodesToScan.Add(edge.m_End);
                }
                if (em.HasComponent<Game.Net.Node>(entity))
                {
                    // Node-only SubNets or LocalConnect nodes may be referenced by a surviving
                    // passing road's ConnectedNode buffer even when none of that road's edges
                    // are in submitted. Walk ConnectedEdge so the surviving road gets Updated.
                    nodesToScan.Add(entity);
                    submittedNodes.Add(entity);
                }
                if (em.HasComponent<Attached>(entity))
                    toUpdate.Add(em.GetComponentData<Attached>(entity).m_Parent);
                if (em.HasComponent<Game.Areas.Area>(entity) && em.HasComponent<Owner>(entity))
                {
                    Entity areaOwner = em.GetComponentData<Owner>(entity).m_Owner;
                    if (areaOwner != Entity.Null && em.Exists(areaOwner) &&
                        !em.HasComponent<Deleted>(areaOwner) && !submitted.Contains(areaOwner))
                    {
                        toUpdate.Add(areaOwner);
                    }
                }
            }
            var neighbors = EntityOrder.Sorted(nodesToScan);
            foreach (Entity node in neighbors)
            {
                if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node)) continue;
                DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity adjacent = edges[i].m_Edge;
                    if (adjacent != Entity.Null && em.Exists(adjacent) && !em.HasComponent<Deleted>(adjacent) && !submitted.Contains(adjacent))
                        toUpdate.Add(adjacent);
                }
            }

            return new DeletionPlan(toDelete, submitted, toUpdate, affected, structuralAffected,
                closure.GeneratedChildOwners,
                recordApprovals ? BuildNodeApprovals(submitted, toDelete, deferred, closure) : null,
                submittedNodes);
        }

        internal static List<Entity> GetApprovedNodes(EntityManager em, DeletionPlan approved)
        {
            var nodes = new List<Entity>();
            List<Entity> ordered = approved.SubmittedNodes ?? EntityOrder.Sorted(approved.Submitted);
            for (int i = 0; i < ordered.Count; i++)
            {
                Entity entity = ordered[i];
                if (approved.Submitted.Contains(entity) && em.HasComponent<Game.Net.Node>(entity))
                    nodes.Add(entity);
            }
            return nodes;
        }

        private static Dictionary<Entity, DeferredNodeProvenance> PendingNodeApprovals(DeletionPlan reviewed,
            IReadOnlyCollection<Entity> nodes)
        {
            if (reviewed?.DeferredNodes == null || nodes == null || nodes.Count == 0) return null;

            Dictionary<Entity, DeferredNodeProvenance> approvals = null;
            foreach (Entity node in nodes)
            {
                if (reviewed.DeferredNodes.TryGetValue(node, out DeferredNodeProvenance approval))
                {
                    (approvals ??= new Dictionary<Entity, DeferredNodeProvenance>())[node] = approval;
                }
            }
            return approvals;
        }

        private static bool CanCarryDeferredNode(EntityManager em, DeferredNodeProvenance approval,
            HashSet<Entity> retainedRoots)
        {
            if (approval.IndependentlySelected) return true;

            bool hasLiveApprovingHost = false;
            foreach (Entity host in approval.ApprovingHosts)
            {
                if (retainedRoots.Contains(host)) return true;
                hasLiveApprovingHost |= IsLive(em, host);
            }

            return approval.ApprovingHosts.Count > 0 && !hasLiveApprovingHost && !HasLiveNodeOwner(em, approval.Node);
        }

        private static bool HasLiveNodeOwner(EntityManager em, Entity node)
        {
            if (em.HasComponent<Owner>(node))
            {
                Entity owner = em.GetComponentData<Owner>(node).m_Owner;
                if (owner != node && IsLive(em, owner)) return true;
            }
            if (em.HasComponent<Attached>(node))
            {
                Entity parent = em.GetComponentData<Attached>(node).m_Parent;
                if (parent != node && IsLive(em, parent)) return true;
            }
            return false;
        }

        private static bool IsLive(EntityManager em, Entity entity) =>
            entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Deleted>(entity);

        private static Dictionary<Entity, DeferredNodeProvenance> BuildNodeApprovals(
            HashSet<Entity> submitted, HashSet<Entity> planRoots,
            Dictionary<Entity, DeferredNodeProvenance> prior, CascadeClosure closure)
        {
            Dictionary<Entity, DeferredNodeProvenance> approvals = null;
            if (prior != null)
            {
                approvals = new Dictionary<Entity, DeferredNodeProvenance>(prior);
            }

            HashSet<Entity> visited = null;
            Stack<Entity> pending = null;
            foreach (Entity node in closure.Nodes)
            {
                if (!submitted.Contains(node)) continue;

                DeferredNodeProvenance earlier = null;
                prior?.TryGetValue(node, out earlier);
                var hosts = earlier == null ? new HashSet<Entity>() : new HashSet<Entity>(earlier.ApprovingHosts);

                (visited ??= new HashSet<Entity>()).Clear();
                (pending ??= new Stack<Entity>()).Push(node);
                while (pending.Count > 0)
                {
                    Entity child = pending.Pop();
                    if (!visited.Add(child)) continue;
                    if (child != node && planRoots.Contains(child)) hosts.Add(child);
                    closure.PushParents(child, pending);
                }

                bool independent = planRoots.Contains(node) || earlier?.IndependentlySelected == true;
                (approvals ??= new Dictionary<Entity, DeferredNodeProvenance>())[node] =
                    new DeferredNodeProvenance(node, independent, hosts);
            }

            return approvals;
        }

        /// <summary>
        /// Groups the plan into facilities. A member is owned by the root it hangs off through
        /// Attached/Owner; anything that cannot be traced back to a root becomes its own unit, so a
        /// loose object is still never reported as part of somebody else's building.
        /// </summary>
        internal static List<DeletionUnit> BuildUnits(EntityManager em, DeletionPlan plan)
        {
            var units = new Dictionary<Entity, DeletionUnit>();
            if (plan != null && plan.Submitted.Count > 0)
            {
                var roots = new HashSet<Entity>(plan.Roots);
                Dictionary<Entity, Entity> parentOf = BuildParentIndex(em, plan);
                List<Entity> ordered = EntityOrder.Sorted(plan.Submitted);
                for (int i = 0; i < ordered.Count; i++)
                {
                    Entity entity = ordered[i];
                    Entity root = FindUnitRoot(em, entity, roots, parentOf);
                    if (!units.TryGetValue(root, out DeletionUnit unit))
                    {
                        unit = new DeletionUnit(root);
                        units.Add(root, unit);
                    }
                    unit.Members.Add(entity);
                }
            }

            var result = new List<DeletionUnit>(units.Count);
            foreach (var pair in units) result.Add(pair.Value);
            result.Sort((a, b) => EntityOrder.ByIndex.Compare(a.Root, b.Root));
            if (plan != null) plan.AdoptUnits(result);
            return result;
        }

        /// <summary>
        /// Child-to-parent index. Most facility relations are stored on the parent (an installed
        /// upgrade, a sub-object, a sub-network), so grouping needs the reverse edge as well.
        /// First parent in sorted order wins, which keeps the index deterministic when a child is
        /// listed twice.
        /// </summary>
        private static Dictionary<Entity, Entity> BuildParentIndex(EntityManager em, DeletionPlan plan)
        {
            var parentOf = new Dictionary<Entity, Entity>();
            var parents = new HashSet<Entity>(plan.Roots);
            parents.UnionWith(plan.Submitted);
            List<Entity> ordered = EntityOrder.Sorted(parents);
            for (int i = 0; i < ordered.Count; i++)
            {
                Entity parent = ordered[i];
                if (!em.Exists(parent)) continue;

                if (em.HasBuffer<InstalledUpgrade>(parent))
                {
                    var upgrades = em.GetBuffer<InstalledUpgrade>(parent, true);
                    for (int j = 0; j < upgrades.Length; j++) Link(parentOf, upgrades[j].m_Upgrade, parent);
                }
                if (em.HasBuffer<SubObject>(parent))
                {
                    var subObjects = em.GetBuffer<SubObject>(parent, true);
                    for (int j = 0; j < subObjects.Length; j++) Link(parentOf, subObjects[j].m_SubObject, parent);
                }
                if (em.HasBuffer<SubArea>(parent))
                {
                    var subAreas = em.GetBuffer<SubArea>(parent, true);
                    for (int j = 0; j < subAreas.Length; j++) Link(parentOf, subAreas[j].m_Area, parent);
                }
                if (em.HasBuffer<SubLane>(parent))
                {
                    var subLanes = em.GetBuffer<SubLane>(parent, true);
                    for (int j = 0; j < subLanes.Length; j++) Link(parentOf, subLanes[j].m_SubLane, parent);
                }
                if (em.HasBuffer<SubNet>(parent))
                {
                    var subNets = em.GetBuffer<SubNet>(parent, true);
                    for (int j = 0; j < subNets.Length; j++) Link(parentOf, subNets[j].m_SubNet, parent);
                }
            }
            return parentOf;
        }

        private static void Link(Dictionary<Entity, Entity> parentOf, Entity child, Entity parent)
        {
            if (child == Entity.Null || child == parent || parentOf.ContainsKey(child)) return;
            parentOf.Add(child, parent);
        }

        private static Entity FindUnitRoot(
            EntityManager em,
            Entity entity,
            HashSet<Entity> roots,
            Dictionary<Entity, Entity> parentOf)
        {
            if (roots.Contains(entity)) return entity;

            Entity current = entity;
            for (int depth = 0; depth < 4; depth++)
            {
                Entity parent = Entity.Null;
                if (em.HasComponent<Attached>(current))
                {
                    parent = em.GetComponentData<Attached>(current).m_Parent;
                }
                if ((parent == Entity.Null || !em.Exists(parent)) && em.HasComponent<Owner>(current))
                {
                    parent = em.GetComponentData<Owner>(current).m_Owner;
                }
                if (parent == Entity.Null || !em.Exists(parent))
                {
                    parentOf.TryGetValue(current, out parent);
                }
                if (parent == Entity.Null || !em.Exists(parent) || parent == current)
                {
                    break;
                }
                if (roots.Contains(parent))
                {
                    return parent;
                }
                current = parent;
            }

            return entity;
        }

        internal static void Submit(EntityManager em, EntityCommandBuffer commands, DeletionPlan plan, out int updatedCount)
        {
            List<Entity> submittedOrder = EntityOrder.Sorted(plan.Submitted);
            for (int i = 0; i < submittedOrder.Count; i++)
            {
                Entity entity = submittedOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }
                commands.RemoveComponent<Applied>(entity);
                commands.RemoveComponent<Created>(entity);
                commands.RemoveComponent<Updated>(entity);
                commands.AddComponent<Deleted>(entity);
            }

            updatedCount = 0;
            List<Entity> neighborOrder = EntityOrder.Sorted(plan.Neighbors);
            for (int i = 0; i < neighborOrder.Count; i++)
            {
                Entity entity = neighborOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || plan.Submitted.Contains(entity)
                    || em.HasComponent<Deleted>(entity) || em.HasComponent<Updated>(entity))
                    continue;

                commands.AddComponent<Updated>(entity);
                updatedCount++;
            }
        }

        private sealed class CascadeClosure
        {
            private readonly EntityManager m_Entities;
            private readonly Dictionary<Entity, bool> m_NodeCandidates = new Dictionary<Entity, bool>();
            private readonly Queue<(Entity Entity, bool Structural)> m_Pending;
            private readonly Dictionary<Entity, (Entity First, List<Entity> Others)> m_ParentsOf;

            internal readonly HashSet<Entity> Affected;
            internal readonly HashSet<Entity> StructuralAffected = new HashSet<Entity>();
            internal Dictionary<Entity, Entity> GeneratedChildOwners { get; private set; }
            internal IEnumerable<Entity> Nodes => m_NodeCandidates.Keys;

            internal CascadeClosure(EntityManager entities, HashSet<Entity> seeds, HashSet<Entity> nodeCandidates,
                bool recordApprovals)
            {
                m_Entities = entities;
                Affected = new HashSet<Entity>(seeds);
                m_Pending = new Queue<(Entity, bool)>(seeds.Count);
                if (recordApprovals)
                {
                    m_ParentsOf = new Dictionary<Entity, (Entity, List<Entity>)>();
                }
                foreach (Entity node in nodeCandidates)
                {
                    m_NodeCandidates.Add(node, true);
                }

                foreach (Entity root in EntityOrder.Sorted(seeds))
                {
                    bool structural = !entities.HasComponent<Moving>(root) &&
                                      !entities.HasComponent<Vehicle>(root) &&
                                      !entities.HasComponent<Creature>(root);
                    if (structural) StructuralAffected.Add(root);
                    m_Pending.Enqueue((root, structural));
                }
            }

            internal void PushParents(Entity entity, Stack<Entity> parents)
            {
                if (m_ParentsOf == null || !m_ParentsOf.TryGetValue(entity, out var recorded)) return;
                parents.Push(recorded.First);
                if (recorded.Others == null) return;
                foreach (Entity parent in recorded.Others) parents.Push(parent);
            }

            internal void Discover()
            {
                while (m_Pending.Count > 0 || AdmitDisconnectedNodes())
                {
                    (Entity current, bool structural) = m_Pending.Dequeue();
                    if (m_Entities.HasBuffer<LayoutElement>(current))
                    {
                        var layout = m_Entities.GetBuffer<LayoutElement>(current, true);
                        for (int i = 0; i < layout.Length; i++)
                        {
                            EnqueueDependency(current, layout[i].m_Vehicle, structural);
                        }
                    }

                    if (m_Entities.HasBuffer<SubRoute>(current))
                    {
                        var routes = m_Entities.GetBuffer<SubRoute>(current, true);
                        for (int i = 0; i < routes.Length; i++)
                        {
                            EnqueueDependency(current, routes[i].m_Route, false);
                        }
                    }
                    if (m_Entities.HasBuffer<OwnedVehicle>(current))
                    {
                        var vehicles = m_Entities.GetBuffer<OwnedVehicle>(current, true);
                        for (int i = 0; i < vehicles.Length; i++)
                        {
                            EnqueueDependency(current, vehicles[i].m_Vehicle, false);
                        }
                    }

                    if (m_Entities.HasBuffer<InstalledUpgrade>(current))
                    {
                        var upgrades = m_Entities.GetBuffer<InstalledUpgrade>(current, true);
                        for (int i = 0; i < upgrades.Length; i++)
                        {
                            EnqueueDependency(current, upgrades[i].m_Upgrade, structural);
                        }
                    }

                    if (m_Entities.HasBuffer<SubObject>(current))
                    {
                        DiscoverSubObjects(current, structural);
                    }

                    if (m_Entities.HasBuffer<SubArea>(current))
                    {
                        var subAreas = m_Entities.GetBuffer<SubArea>(current, true);
                        for (int i = 0; i < subAreas.Length; i++)
                        {
                            EnqueueDependency(current, subAreas[i].m_Area, structural);
                        }
                    }

                    if (m_Entities.HasBuffer<SubLane>(current))
                    {
                        var subLanes = m_Entities.GetBuffer<SubLane>(current, true);
                        for (int i = 0; i < subLanes.Length; i++)
                        {
                            Entity lane = subLanes[i].m_SubLane;
                            EnqueueDependency(current, lane, structural);
                            if (structural && Affected.Contains(lane) && m_Entities.HasComponent<Lane>(lane))
                            {
                                RecordGeneratedOwner(lane, current);
                            }
                        }
                    }

                    if (m_Entities.HasBuffer<SubNet>(current))
                    {
                        var subNets = m_Entities.GetBuffer<SubNet>(current, true);
                        for (int i = 0; i < subNets.Length; i++)
                        {
                            EnqueueDependency(current, subNets[i].m_SubNet, structural);
                        }
                    }
                }
            }

            private void DiscoverSubObjects(Entity current, bool structural)
            {
                var subObjects = m_Entities.GetBuffer<SubObject>(current, true);
                bool isNetworkOwner = structural &&
                    (m_Entities.HasComponent<Edge>(current) || m_Entities.HasComponent<Game.Net.Node>(current));
                bool isBuildingOrGeneratedOwner = structural &&
                    (m_Entities.HasComponent<Building>(current) || m_Entities.HasComponent<ServiceUpgrade>(current) ||
                     m_Entities.HasComponent<Extension>(current) || GeneratedChildOwners?.ContainsKey(current) == true);
                for (int i = 0; i < subObjects.Length; i++)
                {
                    Entity child = subObjects[i].m_SubObject;
                    EnqueueDependency(current, child, structural);
                    if (!Affected.Contains(child)) continue;

                    if ((isNetworkOwner && m_Entities.HasComponent<Secondary>(child)) ||
                        (isBuildingOrGeneratedOwner && IsGeneratedBuildingSubObject(m_Entities, child)))
                    {
                        RecordGeneratedOwner(child, current);
                    }
                }
            }

            private void EnqueueDependency(Entity parent, Entity child, bool structural)
            {
                if (!IsLive(m_Entities, child)) return;

                if (m_ParentsOf != null && structural && child != parent)
                {
                    RecordParent(child, parent);
                }

                if (m_Entities.HasComponent<Game.Net.Node>(child))
                {
                    m_NodeCandidates.TryGetValue(child, out bool alreadyStructural);
                    m_NodeCandidates[child] = alreadyStructural || structural;
                }
                else
                {
                    EnqueueAffected(child, structural);
                }
            }

            private void RecordParent(Entity child, Entity parent)
            {
                if (!m_ParentsOf.TryGetValue(child, out var recorded))
                {
                    m_ParentsOf.Add(child, (parent, null));
                }
                else if (parent != recorded.First)
                {
                    if (recorded.Others == null) m_ParentsOf[child] = (recorded.First, new List<Entity>(1) { parent });
                    else if (!recorded.Others.Contains(parent)) recorded.Others.Add(parent);
                }
            }

            private bool AdmitDisconnectedNodes()
            {
                foreach (Entity node in EntityOrder.Sorted(m_NodeCandidates.Keys))
                {
                    bool structural = m_NodeCandidates[node];
                    if ((!Affected.Contains(node) || (structural && !StructuralAffected.Contains(node))) &&
                        CanSafelyDeleteNode(m_Entities, node, Affected))
                    {
                        EnqueueAffected(node, structural);
                    }
                }
                return m_Pending.Count > 0;
            }

            private void EnqueueAffected(Entity entity, bool structural)
            {
                bool added = Affected.Add(entity);
                bool promoted = structural && StructuralAffected.Add(entity);
                if (added || promoted)
                {
                    m_Pending.Enqueue((entity, structural));
                }
            }

            private void RecordGeneratedOwner(Entity child, Entity owner)
            {
                if (child != owner && m_Entities.HasComponent<Owner>(child) &&
                    m_Entities.GetComponentData<Owner>(child).m_Owner == owner)
                {
                    (GeneratedChildOwners ??= new Dictionary<Entity, Entity>())[child] = owner;
                }
            }

            private static bool IsGeneratedBuildingSubObject(EntityManager em, Entity child) =>
                !em.HasComponent<Edge>(child) &&
                !em.HasComponent<Game.Net.Node>(child) &&
                !em.HasComponent<Game.Areas.Area>(child) &&
                !em.HasComponent<Building>(child) &&
                !em.HasComponent<ServiceUpgrade>(child) &&
                !em.HasComponent<Extension>(child) &&
                !em.HasComponent<Game.Objects.UniqueObject>(child) &&
                !em.HasComponent<Game.Objects.OutsideConnection>(child) &&
                !em.HasComponent<Game.Net.OutsideConnection>(child) &&
                !em.HasComponent<Game.Objects.ElectricityOutsideConnection>(child) &&
                !em.HasComponent<Game.Objects.WaterPipeOutsideConnection>(child);
        }

        private static Entity ResolveController(EntityManager em, Entity root)
        {
            if (root != Entity.Null && em.Exists(root) && em.HasComponent<Controller>(root))
            {
                Entity controller = em.GetComponentData<Controller>(root).m_Controller;
                if (controller != Entity.Null && em.Exists(controller) && !em.HasComponent<Deleted>(controller)) return controller;
            }
            return root;
        }

        private static void TryEnqueueInitialRoot(
            EntityManager em,
            Entity root,
            HashSet<Entity> toDelete,
            Queue<Entity> queue)
        {
            if (root == Entity.Null || !em.Exists(root) || em.HasComponent<Deleted>(root))
            {
                return;
            }

            root = ResolveController(em, root);

            if (toDelete.Add(root))
            {
                queue.Enqueue(root);
            }
        }

        private static void EnqueueIfEligible(
            EntityManager em,
            Entity entity,
            HashSet<Entity> toDelete,
            Queue<Entity> queue)
        {
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
            {
                return;
            }

            if (toDelete.Add(entity))
            {
                queue.Enqueue(entity);
            }
        }

        private static bool CanSafelyDeleteNode(
            EntityManager em,
            Entity node,
            HashSet<Entity> toDelete)
        {
            if (!em.HasBuffer<ConnectedEdge>(node))
            {
                return true;
            }

            DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (edge == Entity.Null || !em.Exists(edge))
                {
                    continue;
                }

                if (em.HasComponent<Deleted>(edge) || toDelete.Contains(edge))
                {
                    continue;
                }

                if (em.HasComponent<Edge>(edge))
                {
                    Edge edgeComp = em.GetComponentData<Edge>(edge);
                    if (edgeComp.m_Start == node || edgeComp.m_End == node)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

    }
}
