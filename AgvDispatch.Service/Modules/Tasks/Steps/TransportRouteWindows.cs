using AgvDispatch.Application.Abstractions;
using AgvDispatch.Domain.Maps;
using AgvDispatch.Domain.Tasks;

namespace AgvDispatch.Service;

/// <summary>
/// Splits an already validated route into independently reserved windows ending
/// at stable map nodes. No route is recomputed here; edge orientation and source
/// geometry remain the responsibility of the active route planner.
/// </summary>
public static class TransportRouteWindows
{
    public static IReadOnlyList<AgvTransportRouteWindow> Plan(RoutePlan route, MapDefinition map,
        DispatchTaskStepOptions options, string? navigationCommandMode = null,
        Func<MapNode, bool>? canStageAt = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        var topology = MapCorridorResources.Enrich(map);
        var edgeIndex = topology.Edges.ToDictionary(edge => edge.Id, StringComparer.OrdinalIgnoreCase);
        var nodeIndex = map.Nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        return PlanCore(route, site => nodeIndex.GetValueOrDefault(MapRouteSiteMapper.ResolveLogicalNodeId(map, site)),
            edgeIndex, options, navigationCommandMode, canStageAt);
    }

    public static IReadOnlyList<AgvTransportRouteWindow> Plan(RoutePlan route, ActiveMapRuntimeSnapshot map,
        DispatchTaskStepOptions options, string? navigationCommandMode = null, Func<MapNode, bool>? canStageAt = null,
        bool forceAtomic = false)
    {
        ArgumentNullException.ThrowIfNull(map);
        return PlanCore(route, map.Graph.FindRouteNode, map.Graph.Edges, options, navigationCommandMode, canStageAt, forceAtomic);
    }

    internal static IReadOnlyList<AgvTransportRouteWindow> PlanCandidate(RoutePlan route,
        ActiveMapRuntimeSnapshot map, DispatchTaskStepOptions options, string? navigationCommandMode = null,
        Func<MapNode, bool>? canStageAt = null) =>
        PlanCore(route, map.Graph.FindRouteNode, map.Graph.Edges, options, navigationCommandMode,
            canStageAt, skipOversizedCandidate: true);

    /// <summary>
    /// Recomputes each window's resource set from the window's own path and
    /// edges. This is a send-time guard against an upstream route aggregate
    /// accidentally contaminating a short window with later stop resources.
    /// </summary>
    public static IReadOnlyList<AgvTransportRouteWindow> NormalizeResources(
        IReadOnlyList<AgvTransportRouteWindow> windows, MapDefinition map)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(map);
        var topology = MapCorridorResources.Enrich(map);
        var nodes = map.Nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        return NormalizeCore(windows, site =>
            nodes.GetValueOrDefault(MapRouteSiteMapper.ResolveLogicalNodeId(map, site)),
            topology.Edges.ToDictionary(edge => edge.Id, StringComparer.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<AgvTransportRouteWindow> NormalizeResources(
        IReadOnlyList<AgvTransportRouteWindow> windows, ActiveMapRuntimeSnapshot map)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(map);
        return NormalizeCore(windows, map.Graph.FindRouteNode, map.Graph.Edges);
    }

    private static IReadOnlyList<AgvTransportRouteWindow> NormalizeCore(
        IReadOnlyList<AgvTransportRouteWindow> windows,
        Func<string, MapNode?> findNode,
        IReadOnlyDictionary<string, MapEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(findNode);
        ArgumentNullException.ThrowIfNull(edges);
        return windows.Select(window =>
        {
            if (window.Path.Count < 2 || window.EdgeIds.Count != window.Path.Count - 1 ||
                !string.Equals(window.Source, window.Path[0], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(window.Destination, window.Path[^1], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("运输滚动窗口的起终点、节点与路段不连续。");
            var nodes = window.Path.Select(site => findNode(site) ??
                throw new InvalidOperationException($"滚动窗口引用了未知节点{site}。")).ToArray();
            return window with { ResourceIds = Resources(nodes, window.EdgeIds, edges) };
        }).ToArray();
    }

    private static IReadOnlyList<AgvTransportRouteWindow> PlanCore(RoutePlan route, Func<string, MapNode?> findNode,
        IReadOnlyDictionary<string, MapEdge> edges, DispatchTaskStepOptions options, string? navigationCommandMode,
        Func<MapNode, bool>? canStageAt, bool forceAtomic = false, bool skipOversizedCandidate = false)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(options);
        var nodes = route.Nodes.Select(site => findNode(site) ??
            throw new InvalidOperationException($"滚动窗口引用了未知节点{site}。")).ToArray();
        // A 3051 GotargetCommissioning task carries only source and destination in
        // the vendor request. Splitting it into several stops changes the operation
        // contract, so only SpecifiedPath/3066 may use rolling route windows.
        var modeSupportsWindows = navigationCommandMode is null ||
            navigationCommandMode.Equals("SpecifiedPath", StringComparison.OrdinalIgnoreCase);
        if (forceAtomic || !options.RollingReservationEnabled || !modeSupportsWindows || route.Nodes.Count < 3)
            return EnforceHardMaximum(
                [Window(route, nodes, edges, 0, route.Nodes.Count - 1, true)],
                route, options.RollingWindowHardMaximumEdges, skipOversizedCandidate);

        var layBys = FindLayBys(findNode, edges);
        var minimum = Math.Clamp(options.RollingWindowMinimumEdges, 1, 100);
        var maximum = Math.Max(minimum, Math.Clamp(options.RollingWindowMaximumEdges, 1, 1000));
        var hardMaximum = options.RollingWindowHardMaximumEdges;
        var preferMainLane = options.SimulationAppendRollingWindowWhileMoving;
        var farthest = string.Equals(options.RollingWindowBoundary, RollingWindowBoundaries.FarthestWithinMaximum,
            StringComparison.OrdinalIgnoreCase);
        var windows = new List<AgvTransportRouteWindow>();
        var start = 0;
        var startedAtLayBy = false;
        while (start < route.Nodes.Count - 1)
        {
            var remainingEdges = route.Nodes.Count - 1 - start;
            if (remainingEdges <= minimum || farthest && remainingEdges <= maximum)
            {
                windows.Add(Window(route, nodes, edges, start, route.Nodes.Count - 1, true));
                break;
            }

            var lower = start + minimum;
            // MaximumEdges is a planning target, not permission to stop in the
            // middle of a corridor. Search forward for the nearest safe node even
            // when it lies beyond the preferred maximum. If the route contains no
            // interior safe node, keep the whole route as one atomic window.
            var boundary = -1;
            bool CanStop(int index) =>
                IsStableStop(nodes[index], canStageAt) || layBys.ContainsKey(nodes[index].Id);
            if (preferMainLane)
            {
                var startOverhead = startedAtLayBy ? 1 : 0;
                var mainLaneBudget = hardMaximum > 0 ? Math.Max(minimum, hardMaximum - startOverhead) : int.MaxValue;
                var pocketBudget = hardMaximum > 0 ? Math.Max(minimum, hardMaximum - startOverhead - 1) : int.MaxValue;
                if (farthest)
                {
                    for (var index = Math.Min(start + Math.Min(maximum, mainLaneBudget), route.Nodes.Count - 2);
                         index >= lower; index--)
                    {
                        if (!IsStableStop(nodes[index], canStageAt)) continue;
                        boundary = index;
                        break;
                    }
                    if (boundary < 0)
                    {
                        var searchEnd = Math.Min(route.Nodes.Count - 2,
                            mainLaneBudget == int.MaxValue ? route.Nodes.Count - 2 : start + mainLaneBudget);
                        for (var index = Math.Max(lower, start + maximum + 1); index <= searchEnd; index++)
                        {
                            if (!IsStableStop(nodes[index], canStageAt)) continue;
                            boundary = index;
                            break;
                        }
                    }
                }
                else
                {
                    var searchEnd = Math.Min(route.Nodes.Count - 2,
                        mainLaneBudget == int.MaxValue ? route.Nodes.Count - 2 : start + mainLaneBudget);
                    for (var index = lower; index <= searchEnd; index++)
                    {
                        if (!IsStableStop(nodes[index], canStageAt)) continue;
                        boundary = index;
                        break;
                    }
                }
                if (boundary < 0 && remainingEdges > mainLaneBudget)
                {
                    var pocketCap = Math.Min(route.Nodes.Count - 2,
                        pocketBudget == int.MaxValue ? route.Nodes.Count - 2 : start + pocketBudget);
                    for (var index = Math.Min(start + maximum, pocketCap); index >= lower; index--)
                    {
                        if (!layBys.ContainsKey(nodes[index].Id)) continue;
                        boundary = index;
                        break;
                    }
                    if (boundary < 0)
                    {
                        for (var index = Math.Max(lower, start + maximum + 1); index <= pocketCap; index++)
                        {
                            if (!layBys.ContainsKey(nodes[index].Id)) continue;
                            boundary = index;
                            break;
                        }
                    }
                }
            }
            else if (farthest)
            {
                // Each window ends with a full stop and a renewal; with dense safe points the nearest-stop
                // rule stops every few metres. Prefer the farthest safe stop the preferred maximum allows.
                for (var index = Math.Min(start + maximum, route.Nodes.Count - 2); index >= lower; index--)
                {
                    if (!CanStop(index)) continue;
                    boundary = index;
                    break;
                }
            }
            else
            {
                var authored = -1;
                for (var index = lower; index < route.Nodes.Count - 1; index++)
                {
                    if (!IsStableStop(nodes[index], canStageAt)) continue;
                    authored = index;
                    break;
                }
                var pocket = -1;
                for (var index = Math.Min(start + maximum, route.Nodes.Count - 2); index >= lower; index--)
                {
                    if (!layBys.ContainsKey(nodes[index].Id)) continue;
                    pocket = index;
                    break;
                }
                boundary = authored >= 0 && authored <= start + maximum ? authored : pocket;
                if (boundary < 0) boundary = authored;
            }
            if (!preferMainLane)
            {
                for (var index = farthest ? Math.Max(lower, start + maximum + 1) : lower;
                     boundary < 0 && index < route.Nodes.Count - 1; index++)
                {
                    if (!CanStop(index)) continue;
                    boundary = index;
                }
            }

            if (boundary < 0)
            {
                windows.Add(Window(route, nodes, edges, start, route.Nodes.Count - 1, true));
                break;
            }

            windows.Add(Window(route, nodes, edges, start, boundary, false));
            startedAtLayBy = !IsStableStop(nodes[boundary], canStageAt) && layBys.ContainsKey(nodes[boundary].Id);
            start = boundary;
        }

        if (windows.Count == 0 || windows[^1].Final is false)
            windows.Add(Window(route, nodes, edges, start, route.Nodes.Count - 1, true));
        windows = UseLayByStops(windows, findNode, edges, layBys, preferMainLane, canStageAt);
        return EnforceHardMaximum(
            windows.Select((window, index) => window with { Index = index }).ToArray(),
            route, options.RollingWindowHardMaximumEdges, skipOversizedCandidate);
    }

    internal sealed record LayByStop(string Anchor, string Site, string EntryEdge, string ExitEdge);

    internal static IReadOnlyDictionary<string, LayByStop> FindLayBys(
        Func<string, MapNode?> findNode, IReadOnlyDictionary<string, MapEdge> edges)
    {
        var result = new Dictionary<string, LayByStop>(StringComparer.OrdinalIgnoreCase);
        var byEndpoints = edges.Values
            .Where(edge => edge.Enabled && !edge.Bidirectional && edge.VendorPath is null)
            .GroupBy(edge => (edge.From, edge.To), StringTupleComparer.Instance)
            .ToDictionary(group => group.Key, group => group.First(), StringTupleComparer.Instance);
        foreach (var entry in byEndpoints.Values)
        {
            if (!entry.To.StartsWith("SIM-ROAD-HOLD-", StringComparison.OrdinalIgnoreCase)) continue;
            if (findNode(entry.To) is not
                {
                    Enabled: true,
                    Type: MapNodeType.WaitingPoint,
                    AllowTrafficStop: true,
                    AllowDumperWaiting: false,
                    AllowChargingWaiting: false,
                    AllowTransitThrough: false
                } site) continue;
            if (findNode(entry.From) is not { Enabled: true } anchor) continue;
            if (anchor.Id.StartsWith("WAIT-", StringComparison.OrdinalIgnoreCase) ||
                anchor.Id.StartsWith("DUMPER-", StringComparison.OrdinalIgnoreCase) ||
                anchor.Id.StartsWith("CHARGE-", StringComparison.OrdinalIgnoreCase) ||
                anchor.Type is MapNodeType.Station or MapNodeType.ChargingPoint) continue;
            if (anchor.Type == MapNodeType.WaitingPoint &&
                !anchor.Id.StartsWith("SIM-SAFE-", StringComparison.OrdinalIgnoreCase)) continue;
            if (!byEndpoints.TryGetValue((site.Id, anchor.Id), out var exit)) continue;
            result.TryAdd(anchor.Id, new LayByStop(anchor.Id, site.Id, entry.Id, exit.Id));
        }
        return result;
    }

    private static List<AgvTransportRouteWindow> UseLayByStops(
        IReadOnlyList<AgvTransportRouteWindow> windows,
        Func<string, MapNode?> findNode,
        IReadOnlyDictionary<string, MapEdge> edges,
        IReadOnlyDictionary<string, LayByStop> layBys,
        bool preferMainLane,
        Func<MapNode, bool>? canStageAt)
    {
        var result = windows.ToList();
        for (var index = 0; index < result.Count - 1; index++)
        {
            var first = result[index];
            var second = result[index + 1];
            if (first.Final || !string.Equals(first.Destination, second.Source, StringComparison.OrdinalIgnoreCase))
                continue;
            if (findNode(first.Destination) is not { } anchor ||
                (preferMainLane && IsStableStop(anchor, canStageAt)) ||
                !layBys.TryGetValue(anchor.Id, out var layBy) ||
                !edges.ContainsKey(layBy.EntryEdge) || !edges.ContainsKey(layBy.ExitEdge)) continue;
            result[index] = Rebuild(first, index,
                [.. first.Path, layBy.Site], [.. first.EdgeIds, layBy.EntryEdge],
                first.Path[0], layBy.Site, first.Final, findNode, edges);
            result[index + 1] = Rebuild(second, index + 1,
                [layBy.Site, .. second.Path], [layBy.ExitEdge, .. second.EdgeIds],
                layBy.Site, second.Destination, second.Final, findNode, edges);
        }
        return result;
    }

    private static AgvTransportRouteWindow Rebuild(
        AgvTransportRouteWindow source, int index, IReadOnlyList<string> path,
        IReadOnlyList<string> edgeIds, string sourceSite, string destination, bool final,
        Func<string, MapNode?> findNode, IReadOnlyDictionary<string, MapEdge> edges)
    {
        if (path.Count != edgeIds.Count + 1)
            throw new InvalidOperationException("旁停位窗口的节点与路段不连续。");
        var nodes = path.Select(site => findNode(site) ??
            throw new InvalidOperationException($"旁停位窗口引用了未知节点{site}。")).ToArray();
        return source with
        {
            Index = index,
            Source = sourceSite,
            Destination = destination,
            Path = path,
            EdgeIds = edgeIds,
            ResourceIds = Resources(nodes, edgeIds, edges),
            Final = final
        };
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string From, string To)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string From, string To) x, (string From, string To) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.From, y.From) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.To, y.To);
        public int GetHashCode((string From, string To) value) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(value.From),
            StringComparer.OrdinalIgnoreCase.GetHashCode(value.To));
    }

    private static IReadOnlyList<AgvTransportRouteWindow> EnforceHardMaximum(
        IReadOnlyList<AgvTransportRouteWindow> windows, RoutePlan route, int hardMaximum,
        bool skipOversizedCandidate)
    {
        if (hardMaximum <= 0) return windows;
        var oversized = windows.FirstOrDefault(window => window.EdgeIds.Count > hardMaximum);
        if (oversized is null) return windows;
        if (skipOversizedCandidate) return [];
        throw new InvalidOperationException(
            $"运输路线{route.Nodes[0]}至{route.Nodes[^1]}存在{oversized.EdgeIds.Count}段原子窗口，" +
            $"超过硬上限{hardMaximum}段；请在地图长走廊增加可停车安全点，禁止发布整条长链原子路权。");
    }

    /// <summary>
    /// The first return window alone may end in an intersection immediately outside
    /// the dumper. If another vehicle enters the next window while the returning
    /// vehicle is still there, both can block each other. Join the first two safe
    /// windows for the dumper return so its exit corridor is reserved atomically.
    /// The remaining route stays rolling and is still acquired only at the next
    /// verified safe point.
    /// </summary>
    public static IReadOnlyList<AgvTransportRouteWindow> IncludeDumperExitClearance(
        IReadOnlyList<AgvTransportRouteWindow> windows, MapDefinition map, string dumpingSite)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(map);
        if (windows.Count < 2 || windows[0].Final ||
            !MapRouteSiteMapper.IsSameNode(map, windows[0].Source, dumpingSite) ||
            !MapRouteSiteMapper.IsSameNode(map, windows[0].Destination, windows[1].Source))
            return windows;

        var first = windows[0];
        var second = windows[1];
        var merged = new AgvTransportRouteWindow(
            0,
            first.Source,
            second.Destination,
            first.Path.Concat(second.Path.Skip(1)).ToArray(),
            first.EdgeIds.Concat(second.EdgeIds).ToArray(),
            first.ResourceIds.Concat(second.ResourceIds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            second.Final);

        return windows.Skip(2).Prepend(merged)
            .Select((window, index) => window with { Index = index })
            .ToArray();
    }

    /// <summary>
    /// B07-R9 look-ahead merge. <paramref name="windows"/>[<paramref name="nextIndex"/>] is about to be
    /// requested while the vehicle stands at its source. Append the following planned windows one by one
    /// while the merged window stays within <paramref name="maximumEdges"/> and <paramref name="canTake"/>
    /// accepts the merged candidate. A lay-by pocket at a junction (window ends anchor->pocket and the next
    /// starts pocket->anchor) is cut out, so the vehicle drives straight through. The merged window ends at
    /// a stop the planner had already chosen, so no new stop is invented. Returns the input list unchanged
    /// when nothing can be merged; otherwise the re-indexed list and the number of windows absorbed.
    /// </summary>
    public static (IReadOnlyList<AgvTransportRouteWindow> Windows, int Absorbed, int PocketsSkipped, string? BlockedBy) MergeAhead(
        IReadOnlyList<AgvTransportRouteWindow> windows, int nextIndex, int maximumEdges,
        Func<string, MapNode?> findNode, IReadOnlyDictionary<string, MapEdge> edges,
        Func<AgvTransportRouteWindow, bool> canTake)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(findNode);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(canTake);
        if (maximumEdges <= 0 || nextIndex < 0 || nextIndex >= windows.Count - 1) return (windows, 0, 0, null);
        var merged = windows[nextIndex];
        var absorbed = 0;
        var pockets = 0;
        string? blockedBy = null;
        for (var j = nextIndex + 1; j < windows.Count && !merged.Final; j++)
        {
            var following = windows[j];
            if (!string.Equals(merged.Destination, following.Source, StringComparison.OrdinalIgnoreCase)) break;
            IReadOnlyList<string> path;
            IReadOnlyList<string> edgeIds;
            var pocket = IsLayByJunction(merged, following, findNode);
            if (pocket)
            {
                path = [.. merged.Path.Take(merged.Path.Count - 1), .. following.Path.Skip(2)];
                edgeIds = [.. merged.EdgeIds.Take(merged.EdgeIds.Count - 1), .. following.EdgeIds.Skip(1)];
            }
            else
            {
                path = [.. merged.Path, .. following.Path.Skip(1)];
                edgeIds = [.. merged.EdgeIds, .. following.EdgeIds];
            }
            if (edgeIds.Count > maximumEdges)
            {
                blockedBy = "超过窗口段数上限";
                break;
            }
            if (path.Count != edgeIds.Count + 1) break;
            if (string.Equals(merged.Source, following.Destination, StringComparison.OrdinalIgnoreCase) ||
                HasReversalOrDuplicateNode(path))
            {
                blockedBy = "合并后路径存在折返或自环";
                break;
            }
            var nodes = new MapNode[path.Count];
            var known = true;
            for (var i = 0; i < path.Count; i++)
            {
                if (findNode(path[i]) is not { } node) { known = false; break; }
                nodes[i] = node;
            }
            if (!known || edgeIds.Any(id => !edges.ContainsKey(id))) break;
            var candidate = merged with
            {
                Destination = following.Destination,
                Path = path,
                EdgeIds = edgeIds,
                ResourceIds = Resources(nodes, edgeIds, edges),
                Final = following.Final
            };
            if (!canTake(candidate))
            {
                blockedBy = "后续路权或车辆净空不满足";
                break;
            }
            merged = candidate;
            absorbed++;
            if (pocket) pockets++;
        }
        if (absorbed == 0) return (windows, 0, 0, blockedBy);
        var result = windows.Take(nextIndex).Append(merged).Concat(windows.Skip(nextIndex + 1 + absorbed))
            .Select((window, index) => window with { Index = index }).ToArray();
        return (result, absorbed, pockets, blockedBy);
    }

    public static bool IsLayByStop(string site) =>
        site.StartsWith("SIM-ROAD-HOLD-", StringComparison.OrdinalIgnoreCase);

    private static bool HasReversalOrDuplicateNode(IReadOnlyList<string> path)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < path.Count; i++)
        {
            if (!seen.Add(path[i])) return true;
            if (i >= 2 && string.Equals(path[i - 2], path[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static async Task<(IReadOnlyList<AgvTransportRouteWindow> Windows, string? Reason)> MergeFirstLayByAsync(
        IReadOnlyList<AgvTransportRouteWindow> windows, ActiveMapRuntimeSnapshot? map, DispatchTaskStepOptions options,
        IRoutePlanner planner, ITrafficResourceManager traffic, string taskId, string vehicleId, CancellationToken ct,
        string? retainedResource = null)
    {
        if (map is null || windows.Count < 2 || !IsLayByJunction(windows[0], windows[1], map.Graph.FindRouteNode) ||
            options.RollingWindowMergeMaximumEdges <= 0)
            return (windows, null);

        var first = windows[0];
        var occupied = planner.GetVehicleOccupiedEdgeIds(map.Definition, first.Source, vehicleId);
        if (occupied is null) return (windows, "旁停位首窗保留：没有车辆实体占用快照。");
        var unavailable = await traffic.GetUnavailableResourceIdsAsync(taskId, ct);
        var contested = string.Equals(options.RollingWindowMergeMode, RollingWindowMergeModes.Uncontended, StringComparison.OrdinalIgnoreCase)
            ? await traffic.GetOthersNearRouteResourceIdsAsync(taskId, ct)
            : null;
        var baseResources = first.ResourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(retainedResource)) baseResources.Add(retainedResource);
        string? rejection = null;
        var limit = options.RollingWindowHardMaximumEdges > 0
            ? Math.Min(options.RollingWindowMergeMaximumEdges, options.RollingWindowHardMaximumEdges)
            : options.RollingWindowMergeMaximumEdges;
        var merge = MergeAhead(windows, 0, limit, map.Graph.FindRouteNode, map.Graph.Edges, candidate =>
        {
            var blocked = candidate.ResourceIds.FirstOrDefault(unavailable.Contains);
            var bodyEdge = candidate.EdgeIds.FirstOrDefault(occupied.Contains);
            var contention = contested is null ? null :
                candidate.ResourceIds.FirstOrDefault(id => !baseResources.Contains(id) && contested.Contains(id));
            rejection = blocked is not null ? $"资源 {blocked} 不可用" :
                bodyEdge is not null ? $"路段 {bodyEdge} 有车辆实体占用" :
                contention is not null ? $"资源 {contention} 与另一车辆近端路线竞争" : null;
            return rejection is null;
        });
        if (merge.PocketsSkipped <= 0)
            return (windows, $"旁停位首窗保留：{rejection ?? merge.BlockedBy ?? "路径不能连续拼接"}。");
        var mergedWindows = merge.Windows;
        if (!string.IsNullOrWhiteSpace(retainedResource))
        {
            mergedWindows = mergedWindows.Select(window => window with
            {
                ResourceIds = window.ResourceIds.Append(retainedResource)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            }).ToArray();
        }
        return (mergedWindows, $"首窗合并，跳过 {merge.PocketsSkipped} 个旁停位，仍须通过实际路权仲裁。");
    }

    private static bool IsLayByJunction(AgvTransportRouteWindow first, AgvTransportRouteWindow second,
        Func<string, MapNode?> findNode) =>
        first.Path.Count >= 2 && second.Path.Count >= 3 &&
        IsLayByStop(first.Destination) &&
        string.Equals(first.Path[^2], second.Path[1], StringComparison.OrdinalIgnoreCase) &&
        findNode(first.Destination) is { AllowTransitThrough: false };

    internal static bool IsStableStop(MapNode node, Func<MapNode, bool>? canStageAt) =>
        node is { Enabled: true, AllowTrafficStop: not false } &&
            node.Type is MapNodeType.Station or MapNodeType.WaitingPoint or MapNodeType.ChargingPoint or MapNodeType.Intersection &&
            (canStageAt is null || canStageAt(node));

    private static AgvTransportRouteWindow Window(RoutePlan route, MapNode[] routeNodes,
        IReadOnlyDictionary<string, MapEdge> edgeIndex, int start, int end, bool final)
    {
        var nodes = route.Nodes.Skip(start).Take(end - start + 1).ToArray();
        var edges = route.EdgeIds.Skip(start).Take(end - start).ToArray();
        if (nodes.Length < 2 || edges.Length != nodes.Length - 1)
            throw new InvalidOperationException("运输滚动窗口的节点与路段不连续。");

        return new(0, nodes[0], nodes[^1], nodes, edges,
            Resources(routeNodes.Skip(start).Take(end - start + 1).ToArray(), edges, edgeIndex), final);
    }

    private static string[] Resources(IReadOnlyList<MapNode> nodes, IReadOnlyList<string> edges,
        IReadOnlyDictionary<string, MapEdge> edgeIndex)
    {
        var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        resources.UnionWith(nodes[0].ResourceIds);
        for (var offset = 0; offset < edges.Count; offset++)
        {
            var edge = edgeIndex.GetValueOrDefault(edges[offset])
                ?? throw new InvalidOperationException($"滚动窗口引用了未知路段{edges[offset]}。");
            resources.UnionWith(edge.ResourceIds);
            resources.UnionWith(nodes[offset + 1].ResourceIds);
        }
        return resources.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
