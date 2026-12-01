using AgvDispatch.Domain.Maps;
using AgvDispatch.Application.Abstractions;
using AgvDispatch.Connectors.Agv;
using AgvDispatch.Domain.Tasks;
using AgvDispatch.Service;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var nodes = new[]
{
    new MapNode("A", 0, 0, MapNodeType.Station, true, []),
    new MapNode("B", 1, 0, MapNodeType.Waypoint, true, []),
    new MapNode("C", 2, 0, MapNodeType.Intersection, true, []),
    new MapNode("D", 3, 0, MapNodeType.Waypoint, true, []),
    new MapNode("E", 4, 0, MapNodeType.WaitingPoint, true, ["WAIT-E"])
};
var edges = new[]
{
    new MapEdge("AB", "A", "B", 1, 1, false, true, ["R1"]),
    new MapEdge("BC", "B", "C", 1, 1, false, true, ["R2"]),
    new MapEdge("CD", "C", "D", 1, 1, false, true, ["R3"]),
    new MapEdge("DE", "D", "E", 1, 1, false, true, ["R4"])
};
var resources = new[]
{
    new TrafficResourceDefinition("R1", TrafficResourceType.SingleLane),
    new TrafficResourceDefinition("R2", TrafficResourceType.Intersection),
    new TrafficResourceDefinition("R3", TrafficResourceType.SingleLane),
    new TrafficResourceDefinition("R4", TrafficResourceType.Station)
};
var options = new DispatchTaskStepOptions
{
    RollingReservationEnabled = true,
    RollingWindowMinimumEdges = 2,
    RollingWindowMaximumEdges = 12
};
var plan = TransportRouteWindows.Plan(
    new RoutePlan(["A", "B", "C", "D", "E"], ["AB", "BC", "CD", "DE"],
        ["R1", "R2", "R3", "R4", "WAIT-E"], 4),
    new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources), options);

Check(plan.Count == 2, "路线应在中间安全路口拆成两个窗口。");
Check(plan[0].Path.SequenceEqual(["A", "B", "C"]), "首个窗口必须止于安全路口 C。");
Check(plan[0].ResourceIds.Contains("R1") && plan[0].ResourceIds.Contains("R2") &&
      !plan[0].ResourceIds.Contains("R3") && !plan[0].ResourceIds.Contains("R4") &&
      !plan[0].ResourceIds.Contains("WAIT-E"),
    "首个窗口只应占用已覆盖路段及安全点资源。");
Check(plan[0].Final == false && plan[1].Final, "只有末窗口可以在终点执行车辆动作。");
Check(plan[1].Path.SequenceEqual(["C", "D", "E"]), "后续窗口必须从安全停靠点连续接续。");
Check(plan[1].ResourceIds.Contains("WAIT-E"), "末窗口应保留目标等待位资源。");
var normalizationMap = new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources);
var normalized = TransportRouteWindows.NormalizeResources(
    [plan[0] with { ResourceIds = [.. plan[0].ResourceIds, "R3", "R4", "WAIT-E"] }, plan[1]],
    normalizationMap);
Check(!normalized[0].ResourceIds.Contains("R3") &&
      !normalized[0].ResourceIds.Contains("R4") &&
      !normalized[0].ResourceIds.Contains("WAIT-E"),
    "发送准备必须从窗口自身几何重算资源，不能被整条路线混入的后续资源污染。");
Check(normalized.Zip(plan).All(pair => pair.First.Path.SequenceEqual(pair.Second.Path) &&
        pair.First.EdgeIds.SequenceEqual(pair.Second.EdgeIds)),
    "资源归一化不能改变窗口路径或路段顺序。");
var automaticCorridors = MapCorridorResources.Enrich(
        new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources))
    .Resources.Where(resource => MapCorridorResources.IsAutomatic(resource.Id))
    .Select(resource => resource.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
Check(automaticCorridors.Count > 0 &&
      plan.SelectMany(window => window.ResourceIds).Any(automaticCorridors.Contains),
    "滚动窗口必须携带运行时自动路段资源，不能只保留显式站点资源。");
var protectedExit = TransportRouteWindows.IncludeDumperExitClearance(
    plan, new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources), "A");
Check(protectedExit.Count == 1 && protectedExit[0].Source == "A" && protectedExit[0].Destination == "E" &&
      protectedExit[0].Path.SequenceEqual(["A", "B", "C", "D", "E"]) &&
      protectedExit[0].ResourceIds.Contains("R1") && protectedExit[0].ResourceIds.Contains("R4"),
    "倒料返程首窗必须合并下一安全窗，原子保留出口走廊且不改变完整路线。");
Check(ReferenceEquals(plan, TransportRouteWindows.IncludeDumperExitClearance(
          plan, new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources), "OTHER")),
    "非倒料起点不能触发出口清空合并。");

var disabled = TransportRouteWindows.Plan(
    new RoutePlan(["A", "B", "C", "D", "E"], ["AB", "BC", "CD", "DE"], ["R1", "R2", "R3", "R4"], 4),
    new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources),
    new DispatchTaskStepOptions { RollingReservationEnabled = false });
Check(disabled.Count == 1 && disabled[0].Final, "关闭滚动窗口后必须保持兼容的整条路线命令。");

var longNodes = new[]
{
    new MapNode("A", 0, 0, MapNodeType.Station, true, []),
    new MapNode("B", 1, 0, MapNodeType.Waypoint, true, []),
    new MapNode("C", 2, 0, MapNodeType.Waypoint, true, []),
    new MapNode("D", 3, 0, MapNodeType.Waypoint, true, []),
    new MapNode("E", 4, 0, MapNodeType.Waypoint, true, []),
    new MapNode("F", 5, 0, MapNodeType.Intersection, true, []),
    new MapNode("G", 6, 0, MapNodeType.Station, true, [])
};
var longEdges = new[]
{
    new MapEdge("AB", "A", "B", 1, 1, false, true, ["R1"]),
    new MapEdge("BC", "B", "C", 1, 1, false, true, ["R2"]),
    new MapEdge("CD", "C", "D", 1, 1, false, true, ["R3"]),
    new MapEdge("DE", "D", "E", 1, 1, false, true, ["R4"]),
    new MapEdge("EF", "E", "F", 1, 1, false, true, ["R5"]),
    new MapEdge("FG", "F", "G", 1, 1, false, true, ["R6"])
};
var longMap = new MapDefinition("LONG", "", "RobotWorld", "m", longNodes, longEdges,
    new[] { "R1", "R2", "R3", "R4", "R5", "R6" }.Select(id =>
        new TrafficResourceDefinition(id, TrafficResourceType.SingleLane)).ToArray());
var beyondPreferredMaximum = TransportRouteWindows.Plan(
    new RoutePlan(longNodes.Select(node => node.Id).ToArray(), longEdges.Select(edge => edge.Id).ToArray(),
        ["R1", "R2", "R3", "R4", "R5", "R6"], 6),
    longMap,
    new DispatchTaskStepOptions
    {
        RollingReservationEnabled = true,
        RollingWindowMinimumEdges = 2,
        RollingWindowMaximumEdges = 3
    });
Check(beyondPreferredMaximum.Count == 2 &&
      beyondPreferredMaximum[0].Destination == "F" &&
      beyondPreferredMaximum[0].Final == false,
    "最大窗口内没有安全点时必须继续搜索到最近安全点，不能在普通路径点截断。");

var unsafeNodes = longNodes.Take(6).Select(node => node with { Type = MapNodeType.Waypoint }).ToArray();
var unsafeMap = longMap with { Nodes = unsafeNodes, Edges = longEdges.Take(5).ToArray() };
var noSafeInterior = TransportRouteWindows.Plan(
    new RoutePlan(["A", "B", "C", "D", "E", "F"], ["AB", "BC", "CD", "DE", "EF"],
        ["R1", "R2", "R3", "R4", "R5"], 5),
    unsafeMap, options);
Check(noSafeInterior.Count == 1 && noSafeInterior[0].Final,
    "道路中段没有安全点时不得停在任意普通路径点，必须保持整条路线单窗口。");

var pocketNodes = new[]
{
    new MapNode("P-START", 0, 0, MapNodeType.Station, true, []),
    new MapNode("P-B", 2, 0, MapNodeType.Waypoint, true, []),
    new MapNode("P-C", 4, 0, MapNodeType.Intersection, true, []) { AllowTrafficStop = false },
    new MapNode("SIM-ROAD-HOLD-P-C", 4, 1.8, MapNodeType.WaitingPoint, true, ["P-LOCK"])
    {
        AllowTrafficStop = true, AllowDumperWaiting = false, AllowChargingWaiting = false,
        AllowTransitThrough = false
    },
    new MapNode("P-D", 6, 0, MapNodeType.Waypoint, true, []),
    new MapNode("P-END", 8, 0, MapNodeType.Station, true, [])
};
var pocketEdges = new[]
{
    new MapEdge("PB", "P-START", "P-B", 2, 1, false, true, ["P-R1"]),
    new MapEdge("BC", "P-B", "P-C", 2, 1, false, true, ["P-R2"]),
    new MapEdge("CD", "P-C", "P-D", 2, 1, false, true, ["P-R3"]),
    new MapEdge("DE", "P-D", "P-END", 2, 1, false, true, ["P-R4"]),
    new MapEdge("P-IN", "P-C", "SIM-ROAD-HOLD-P-C", 1.8, .4, false, true, ["P-LOCK"]),
    new MapEdge("P-OUT", "SIM-ROAD-HOLD-P-C", "P-C", 1.8, .4, false, true, ["P-LOCK"])
};
var pocketMap = new MapDefinition("POCKET", "", "RobotWorld", "m", pocketNodes, pocketEdges,
    [new("P-R1", TrafficResourceType.SingleLane), new("P-R2", TrafficResourceType.SingleLane),
        new("P-R3", TrafficResourceType.SingleLane), new("P-R4", TrafficResourceType.SingleLane),
        new("P-LOCK", TrafficResourceType.Station)]);
var pocketPlan = TransportRouteWindows.Plan(
    new RoutePlan(["P-START", "P-B", "P-C", "P-D", "P-END"], ["PB", "BC", "CD", "DE"], [], 8),
    pocketMap, new DispatchTaskStepOptions
    {
        RollingReservationEnabled = true, RollingWindowMinimumEdges = 2, RollingWindowMaximumEdges = 3
    });
Check(pocketPlan.Count == 2 && !pocketPlan[0].Final &&
      pocketPlan[0].Destination == "SIM-ROAD-HOLD-P-C" &&
      pocketPlan[0].Path.SequenceEqual(["P-START", "P-B", "P-C", "SIM-ROAD-HOLD-P-C"]) &&
      pocketPlan[0].EdgeIds[^1] == "P-IN" &&
      pocketPlan[1].Path.SequenceEqual(["SIM-ROAD-HOLD-P-C", "P-C", "P-D", "P-END"]) &&
      pocketPlan[1].EdgeIds[0] == "P-OUT" &&
      pocketPlan[0].ResourceIds.Contains("P-R2") && pocketPlan[0].ResourceIds.Contains("P-LOCK") &&
      !pocketPlan[0].ResourceIds.Contains("P-R3") && pocketPlan[1].ResourceIds.Contains("P-R3") &&
      pocketPlan[1].ResourceIds.Contains("P-R4"),
    "主干道旁停位应成为可续租窗口终点，停入旁停位并核减前一窗的后段资源。");
var invalidPocketMap = pocketMap with
{
    Nodes = pocketNodes.Select(node => node.Id == "SIM-ROAD-HOLD-P-C"
        ? node with { AllowChargingWaiting = true }
        : node).ToArray()
};
var invalidPocketPlan = TransportRouteWindows.Plan(
    new RoutePlan(["P-START", "P-B", "P-C", "P-D", "P-END"], ["PB", "BC", "CD", "DE"], [], 8),
    invalidPocketMap, options);
Check(invalidPocketPlan.Count == 1 && invalidPocketPlan[0].Final,
    "充电候车或可穿行属性不合规的旁停位不得被当作停车窗口终点。");

// B07-R9 look-ahead merge: a free following window is taken in one go and the pocket detour is cut out.
var pocketNodeIndex = pocketNodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
var pocketEdgeIndex = pocketEdges.ToDictionary(edge => edge.Id, StringComparer.OrdinalIgnoreCase);
MapNode? FindPocketNode(string id) => pocketNodeIndex.GetValueOrDefault(id);
var mergedPocket = TransportRouteWindows.MergeAhead(pocketPlan, 0, 24, FindPocketNode, pocketEdgeIndex, _ => true);
Check(mergedPocket.Absorbed == 1 && mergedPocket.PocketsSkipped == 1 && mergedPocket.Windows.Count == 1 &&
      mergedPocket.Windows[0].Final && mergedPocket.Windows[0].Index == 0 &&
      mergedPocket.Windows[0].Path.SequenceEqual(["P-START", "P-B", "P-C", "P-D", "P-END"]) &&
      mergedPocket.Windows[0].EdgeIds.SequenceEqual(["PB", "BC", "CD", "DE"]) &&
      !mergedPocket.Windows[0].ResourceIds.Contains("P-LOCK") &&
      mergedPocket.Windows[0].ResourceIds.Contains("P-R4"),
    "后续窗口空闲时应合并为一个窗口直行通过，跳过旁停位进出且不占旁停位资源。");
var refusedMerge = TransportRouteWindows.MergeAhead(pocketPlan, 0, 24, FindPocketNode, pocketEdgeIndex,
    candidate => !candidate.ResourceIds.Contains("P-R4"));
Check(refusedMerge.Absorbed == 0 && ReferenceEquals(refusedMerge.Windows, pocketPlan),
    "后续窗口资源不可用时不得合并，保持原旁停位窗口。");
var cappedMerge = TransportRouteWindows.MergeAhead(pocketPlan, 0, 3, FindPocketNode, pocketEdgeIndex, _ => true);
Check(cappedMerge.BlockedBy == "超过窗口段数上限", "pocket fallback identifies the configured edge cap");
Check(refusedMerge.BlockedBy == "后续路权或车辆净空不满足", "pocket fallback identifies a blocked candidate");
Check(cappedMerge.Absorbed == 0, "合并后超过合并上限时不得合并。");
var lastMerge = TransportRouteWindows.MergeAhead(pocketPlan, 1, 24, FindPocketNode, pocketEdgeIndex, _ => true);
Check(lastMerge.Absorbed == 0, "末窗口无可合并的后续窗口。");
Check(new DispatchTaskStepOptions { RollingWindowMergeMaximumEdges = 50, RollingWindowHardMaximumEdges = 40,
          RollingWindowMaximumEdges = 12 }.GetConfigurationError() is not null &&
      new DispatchTaskStepOptions { RollingWindowMergeMode = "Bogus" }.GetConfigurationError() is not null &&
      new DispatchTaskStepOptions().GetConfigurationError() is null,
    "合并上限不得超过硬上限，合并模式必须有效，默认配置有效。");
var legacyHardCap = new DispatchTaskStepOptions { RollingWindowHardMaximumEdges = 12 };
Check(legacyHardCap.RollingWindowMergeMaximumEdges == 12 && legacyHardCap.GetConfigurationError() is null,
    "未配置合并上限的旧实例应沿用较小的硬上限。");
try
{
    TransportRouteWindows.Plan(
        new RoutePlan(["A", "B", "C", "D", "E", "F"], ["AB", "BC", "CD", "DE", "EF"],
            ["R1", "R2", "R3", "R4", "R5"], 5),
        unsafeMap, new DispatchTaskStepOptions
        {
            RollingReservationEnabled = true,
            RollingWindowMinimumEdges = 2,
            RollingWindowMaximumEdges = 12,
            RollingWindowHardMaximumEdges = 4
        });
    throw new InvalidOperationException("R17 has no safe point but did not refuse the oversized atomic window.");
}
catch (InvalidOperationException error) when (error.Message.Contains("硬上限", StringComparison.Ordinal)) { }

var legacy3051 = TransportRouteWindows.Plan(
    new RoutePlan(["A", "B", "C", "D", "E"], ["AB", "BC", "CD", "DE"],
        ["R1", "R2", "R3", "R4"], 4),
    new MapDefinition("TEST", "", "RobotWorld", "m", nodes, edges, resources), options,
    "GotargetCommissioning");
Check(legacy3051.Count == 1 && legacy3051[0].Final,
    "3051两点任务必须保持单窗口，不能发送中间停靠任务。");

Console.WriteLine("PASS rolling reservation windows: safe-only boundaries, dumper exit clearance, forward fallback, single-window fallback, 3051 compatibility.");

var transitOnlyMap = new MapDefinition("TRANSIT", "", "RobotWorld", "m",
    nodes.Select(n => n.Id == "C" ? n with { AllowTrafficStop = false } : n).ToArray(), edges, resources);
var transitOnlyPlan = TransportRouteWindows.Plan(
    new RoutePlan(["A", "B", "C", "D", "E"], ["AB", "BC", "CD", "DE"], [], 4), transitOnlyMap, options);
Check(transitOnlyPlan.Count == 1 && transitOnlyPlan[0].Destination == "E",
    "共用通道路口即使标为Intersection，也不能在明确禁止停车时拆窗；必须取得到下一个可停点的完整路权。");
var bypassUnsafeJunction = TransportRouteWindows.Plan(
    new RoutePlan(longNodes.Select(n => n.Id).ToArray(), longEdges.Select(e => e.Id).ToArray(), [], 6),
    longMap with { Nodes = longNodes.Select(n => n.Id == "C" ? n with { Type = MapNodeType.Intersection, AllowTrafficStop = false } : n).ToArray() }, options);
Check(bypassUnsafeJunction.Count == 2 && bypassUnsafeJunction[0].Destination == "F",
    "禁止停车的中途路口不能成为窗口终点，应继续搜索真正允许停车的后续站点。");
Console.WriteLine("PASS explicit transit-only intersections: no unsafe stop, forward search, existing-map compatibility.");

var stagingNodes = new[]
{
    new MapNode("START", 0, 0, MapNodeType.Station, true, []),
    new MapNode("PASS", 3, 0, MapNodeType.Intersection, true, []),
    new MapNode("BAY", 6, 0, MapNodeType.WaitingPoint, true, ["BAY-LOCK"]) { AllowTrafficStop = true },
    new MapNode("PICK", 10, 0, MapNodeType.Station, true, [])
};
var stagingEdges = new[]
{
    new MapEdge("E1", "START", "PASS", 3, 1, false, true, ["ENTRY"]),
    new MapEdge("E2", "PASS", "BAY", 3, 1, false, true, []),
    new MapEdge("E3", "BAY", "PICK", 4, 1, false, true, ["DOWNSTREAM"])
};
var stagingMap = new MapDefinition("STAGING", "", "RobotWorld", "m", stagingNodes, stagingEdges,
    [new("BAY-LOCK", TrafficResourceType.Station), new("ENTRY", TrafficResourceType.Intersection),
        new("DOWNSTREAM", TrafficResourceType.Intersection)]);
var stagingRoute = new RoutePlan(stagingNodes.Select(n => n.Id).ToArray(), stagingEdges.Select(e => e.Id).ToArray(),
    ["BAY-LOCK", "ENTRY", "DOWNSTREAM"], 10);
var handshake = new HandshakeExecutionOptions();
handshake.DumperExit.BodyProfiles = [new("body", "V", .49, .05, true, true)];
var staging = new GlobalPickupRoutePlanner(options, new AgvOptions { NavigationCommandMode = "SpecifiedPath" }, handshake);
var blockedDownstream = new HashSet<string> { "DOWNSTREAM" };
ActiveMapRuntimeSnapshot Activate(MapDefinition map) => new(map.Name, "v1", map, DateTimeOffset.UtcNow);
var activeStaging = Activate(stagingMap);
Check(staging.SafeHoldingSites(activeStaging, ["V"]).SequenceEqual(["BAY"]),
    "活动地图中满足容量和净空的独立等待点可自动补充为候车候选。");
Check(staging.SafeHoldingSites(activeStaging, ["UNKNOWN"]).Count == 0,
    "缺少任何车队成员核定包络时不得产生地图候车候选。");
handshake.DumperExit.BodyProfiles = [new("body", "V", 2, .05, true, true)];
Check(staging.SafeHoldingSites(activeStaging, ["V"]).Count == 0,
    "同一地图的满载尺寸变化后，应重新判断候车净空。");
handshake.DumperExit.BodyProfiles = [new("body", "V", .49, .05, true, true)];
Check(staging.SafeHoldingSites(Activate(stagingMap with
    { Edges = [stagingEdges[0], stagingEdges[1], stagingEdges[2] with { Bidirectional = true }] }), ["V"]).Count == 0,
    "重新激活的地图即使沿用编号和版本，也应根据当前几何判断。");
var partial = staging.TryStage(stagingRoute, activeStaging, blockedDownstream, ["V"]);
Check(partial is not null && partial.Windows.Count == 2 &&
      partial.Windows[0].Destination == "BAY" && !partial.Windows[0].ResourceIds.Contains("DOWNSTREAM") &&
      partial.Windows[1].ResourceIds.Contains("DOWNSTREAM") && partial.DeferredSeconds > 0,
    "后段有租约时，只申请到合格停点的首窗，保留后窗并计入等待成本。");
var bayApproach = TransportRouteWindows.NormalizeResources(
    TransportRouteWindows.Plan(stagingRoute, activeStaging, options), activeStaging);
var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var directBayApproach = TaskWaitingBayRouter.PreferBayWindow(bayApproach, activeStaging, options, empty, empty);
Check(bayApproach.Count == 2 && directBayApproach is [var direct] && direct.Final && direct.Destination == "PICK" &&
      direct.Path.SequenceEqual(stagingRoute.Nodes) && direct.EdgeIds.SequenceEqual(stagingRoute.EdgeIds) &&
      direct.ResourceIds.ToHashSet().SetEquals(bayApproach.SelectMany(window => window.ResourceIds)),
    "实际候车位末段全通时直达，保留全路径和全部必需资源。");
Check(ReferenceEquals(TaskWaitingBayRouter.PreferBayWindow(bayApproach, activeStaging, options, blockedDownstream, empty), bayApproach) &&
      ReferenceEquals(TaskWaitingBayRouter.PreferBayWindow(bayApproach, activeStaging, options, empty, new HashSet<string> { "E3" }), bayApproach),
    "候车入口有租约或实体占位时保留原分段窗口。");
Check(ReferenceEquals(TaskWaitingBayRouter.PreferBayWindow(bayApproach, activeStaging,
        new DispatchTaskStepOptions { RollingWindowHardMaximumEdges = 2 }, empty, empty), bayApproach),
    "直达候车位的合并窗口也必须遵守硬上限。");
var trafficOnlyStaging = Activate(stagingMap with
{
    Nodes = stagingNodes.Select(node => node.Id == "BAY" ? node with { AllowDumperWaiting = false } : node).ToArray()
});
Check(staging.SafeHoldingSites(trafficOnlyStaging, ["V"]).Count == 0 &&
      staging.TryStage(stagingRoute, trafficOnlyStaging, blockedDownstream, ["V"])?.Windows[0].Destination == "BAY",
    "禁止倒料等待的节点仍可作为交通窗口终点。");

var junctionNodes = new[]
{
    new MapNode("JSTART", 0, 0, MapNodeType.Station, true, []),
    new MapNode("J1", 3, 0, MapNodeType.Intersection, true, []) { AllowTrafficStop = true },
    new MapNode("J2", 6, 0, MapNodeType.Intersection, true, []) { AllowTrafficStop = true },
    new MapNode("JPICK", 9, 0, MapNodeType.Station, true, [])
};
var junctionEdges = new[]
{
    new MapEdge("JE1", "JSTART", "J1", 3, 1, false, true, ["JENTRY"]),
    new MapEdge("JE2", "J1", "J2", 3, 1, false, true, ["JMID"]),
    new MapEdge("JE3", "J2", "JPICK", 3, 1, false, true, ["JFAR"])
};
var junctionMap = new MapDefinition("JUNCTION", "", "RobotWorld", "m", junctionNodes, junctionEdges,
    [new("JENTRY", TrafficResourceType.Intersection), new("JMID", TrafficResourceType.Intersection),
        new("JFAR", TrafficResourceType.Intersection)]);
var junctionRoute = new RoutePlan(["JSTART", "J1", "J2", "JPICK"], ["JE1", "JE2", "JE3"],
    ["JENTRY", "JMID", "JFAR"], 9);
var upstreamOptions = new DispatchTaskStepOptions
    { RollingWindowMinimumEdges = 1, RollingWindowMaximumEdges = 2, RollingWindowHardMaximumEdges = 4 };
var upstreamMap = Activate(junctionMap);
var upstream = TransportRouteWindows.NormalizeResources(
    TransportRouteWindows.Plan(junctionRoute, upstreamMap, upstreamOptions), upstreamMap);
var nearer = TaskWaitingBayRouter.PreferBayWindow(upstream, upstreamMap, upstreamOptions,
    new HashSet<string> { "JFAR" }, empty);
Check(upstream.Count == 3 && nearer.Count == 2 && nearer[0].Destination == "J2" && !nearer[0].Final &&
      nearer[1].Index == 1 && nearer[1].Source == "J2" && nearer[1].Final &&
      !nearer[0].ResourceIds.Contains("JFAR"),
    "候车区上游合并连续可用窗，止于已有安全点并保留受阻末窗。");
var arrivedVia = TaskWaitingBayRouter.PreferBayWindow(upstream, upstreamMap, upstreamOptions, empty, empty, start: 1);
Check(ReferenceEquals(arrivedVia[0], upstream[0]) && arrivedVia[1].Index == 1 && arrivedVia[1].Final,
    "合并后续窗口保留已下发窗口和下一条指令编号。");
var junctionStage = staging.TryStage(junctionRoute, Activate(junctionMap), new HashSet<string> { "JFAR" }, ["V"]);
Check(junctionStage is { Windows.Count: 2 } &&
      junctionStage.Windows[0].Destination == "J2" && !junctionStage.Windows[0].ResourceIds.Contains("JFAR") &&
      junctionStage.Windows[1].ResourceIds.Contains("JFAR"),
    "R5: 冲突分段时，地图明确允许停车的 Intersection 也可作为窗口终点，不能因不是独立候车位而退回整条原子窗口。");

Check(staging.TryStage(stagingRoute, activeStaging, new HashSet<string> { "DOWNSTREAM", "ENTRY" }, ["V"]) is null,
    "首窗资源被占时不能派车。");
Check(staging.TryStage(stagingRoute, Activate(stagingMap with
    { Edges = [stagingEdges[0], stagingEdges[1], stagingEdges[2] with { Bidirectional = true }] }),
    blockedDownstream, ["V"]) is null, "双向共用路段不能成为提前发车的等待落脚点。");
Check(staging.TryStage(stagingRoute, activeStaging, blockedDownstream, ["V", "UNKNOWN"]) is null,
    "车队缺少核定车体时不得使用提前派车模式。");
var cappedStaging = new GlobalPickupRoutePlanner(new DispatchTaskStepOptions { RollingWindowHardMaximumEdges = 2 },
    new AgvOptions { NavigationCommandMode = "SpecifiedPath" }, handshake);
var unsafeStaging = Activate(stagingMap with
    { Edges = [stagingEdges[0], stagingEdges[1], stagingEdges[2] with { Bidirectional = true }] });
Check(cappedStaging.TryStage(stagingRoute, unsafeStaging, blockedDownstream, ["V"]) is null &&
      cappedStaging.TryStage(stagingRoute, activeStaging, blockedDownstream, ["V"])?.Windows[0].Destination == "BAY",
    "跳过窗口超限的候选路线后，仍可选用同批合规候选。");
Check(staging.TryStage(stagingRoute, Activate(stagingMap with
    {
        Nodes = [..stagingNodes, new("CROSS1", 6.1, -2, MapNodeType.Waypoint, true, []),
            new("CROSS2", 6.1, 2, MapNodeType.Waypoint, true, [])],
        Edges = [..stagingEdges, new("CROSSING", "CROSS1", "CROSS2", 4, 1, false, true, [])]
    }), blockedDownstream, ["V"]) is null, "停点车体覆盖其他道路时必须留在原位。");

var followup = staging.PlanFollowup(new FollowupPlanner(stagingRoute), activeStaging, "START", "PICK",
    blockedDownstream, ["V"]);
Check(followup?.Windows[0].Destination == "BAY", "已接单送箱也能在合格点分段通行。");
Check(staging.PlanFollowup(new FollowupPlanner(stagingRoute), activeStaging, "START", "PICK",
    blockedDownstream, ["V"], dumperExit: "START") is null,
    "返箱首段合并倒料出口保护后如仍有占用，禁止出区。");

var holdingNodes = new[]
{
    new MapNode("S", 0, 0, MapNodeType.Station, true, []),
    new MapNode("A", 2, 0, MapNodeType.Waypoint, true, []),
    new MapNode("HOLD", 4, 3, MapNodeType.WaitingPoint, true, ["HOLD-LOCK"]) { AllowTrafficStop = true },
    new MapNode("B", 6, 0, MapNodeType.Waypoint, true, []),
    new MapNode("C", 8, 0, MapNodeType.Waypoint, true, []),
    new MapNode("T", 10, 0, MapNodeType.Station, true, [])
};
var holdingEdges = new[]
{
    new MapEdge("SA", "S", "A", 2, 1, false, true, ["ENTRY"]),
    new MapEdge("AH", "A", "HOLD", 4, 1, false, true, []),
    new MapEdge("HB", "HOLD", "B", 4, 1, false, true, []),
    new MapEdge("AB", "A", "B", 4, 1, false, true, []),
    new MapEdge("BC", "B", "C", 2, 1, false, true, []),
    new MapEdge("CT", "C", "T", 2, 1, false, true, ["BLOCKED"])
};
var holdingMap = new MapDefinition("HOLDING", "", "RobotWorld", "m", holdingNodes, holdingEdges,
    [new("ENTRY", TrafficResourceType.Intersection), new("HOLD-LOCK", TrafficResourceType.Station),
        new("BLOCKED", TrafficResourceType.Intersection)]);
var directHoldingRoute = new RoutePlan(["S", "A", "B", "C", "T"], ["SA", "AB", "BC", "CT"],
    ["ENTRY", "BLOCKED"], 10);
var toHoldingRoute = new RoutePlan(["S", "A", "HOLD"], ["SA", "AH"], ["ENTRY"], 6);
var fromHoldingRoute = new RoutePlan(["HOLD", "B", "C", "T"], ["HB", "BC", "CT"],
    ["BLOCKED"], 8);
var holdingPlanner = new KeyedPlanner(
    new Dictionary<(string From, string To), RoutePlan>
    {
        [("S", "T")] = directHoldingRoute,
        [("S", "HOLD")] = toHoldingRoute,
        [("HOLD", "T")] = fromHoldingRoute
    });
var viaHolding = staging.TryStageViaHolding(
    holdingPlanner, Activate(holdingMap), "S", "T", new HashSet<string> { "BLOCKED" }, ["V"]);
Check(viaHolding is not null && viaHolding.Windows.Count == 2 &&
      viaHolding.Windows[0].Destination == "HOLD" &&
      viaHolding.Route.Nodes.SequenceEqual(["S", "A", "HOLD", "B", "C", "T"]) &&
      !viaHolding.Windows[0].ResourceIds.Contains("BLOCKED"),
    "普通路线没有安全停点时，应允许经核定净空的独立候车位先驶离，再等待后段释放。");
Check(staging.TryStageViaHolding(
        holdingPlanner, Activate(holdingMap), "S", "T", new HashSet<string>(), ["V"]) is null,
    "默认规则不会仅因路线经过候车位就拆成多个窗口。");
Check(staging.TryStageViaHolding(
        holdingPlanner, Activate(holdingMap), "S", "T", new HashSet<string>(), ["V"],
        allowClearRoute: true) is { Windows.Count: 2 } proactive &&
      proactive.Windows[0].Destination == "HOLD",
    "资源全空的长路线可主动在核定候车位结束首窗。");

var throughHoldingNodes = holdingNodes
    .Select(node => node.Id == "HOLD" ? node with { Id = "THROUGH" } : node)
    .ToArray();
var throughHoldingEdges = new[]
{
    holdingEdges[0],
    new MapEdge("AH", "A", "THROUGH", 4, 1, false, true, []),
    new MapEdge("HB", "THROUGH", "B", 4, 1, false, true, []),
    holdingEdges[3],
    holdingEdges[4],
    holdingEdges[5]
};
var throughHoldingPlanner = new KeyedPlanner(
    new Dictionary<(string From, string To), RoutePlan>
    {
        [("S", "T")] = directHoldingRoute,
        [("S", "THROUGH")] = toHoldingRoute with { Nodes = ["S", "A", "THROUGH"] },
        [("THROUGH", "T")] = fromHoldingRoute with { Nodes = ["THROUGH", "B", "C", "T"] }
    });
Check(staging.TryStageViaHolding(
        throughHoldingPlanner,
        Activate(holdingMap with { Nodes = throughHoldingNodes, Edges = throughHoldingEdges }),
        "S", "T", new HashSet<string> { "BLOCKED" }, ["V"]) is { Windows.Count: 2 } throughStage &&
      throughStage.Windows[0].Destination == "THROUGH",
    "独立停点位于两个不同交叉点之间时，只要单入口、单出口和净空都满足，也可用于分段续行。");
Check(staging.TryStageViaHolding(
        holdingPlanner, Activate(holdingMap), "S", "T", new HashSet<string> { "BLOCKED" }, ["V"],
        excludedHoldingSites: new HashSet<string> { "HOLD" }) is null,
    "同一轮已经预占的候车点不能继续分配给另一张没有持久绑定关系的任务。");
Check(staging.TryStageViaHolding(
        holdingPlanner, Activate(holdingMap with
        {
            Edges = [..holdingEdges, new MapEdge("CROSS", "X1", "X2", 2, 1, false, true, [])],
            Nodes = [..holdingNodes, new("X1", 4, 1, MapNodeType.Waypoint, true, []),
                new("X2", 4, 5, MapNodeType.Waypoint, true, [])]
        }), "S", "T", new HashSet<string> { "BLOCKED" }, ["V"]) is null,
    "候车位包络覆盖交叉道路时不得成为提前停车点。");

var sent = new AgvTransportCommandPayload("TASK-W01", "V", "START", "BAY", partial!.Windows[0].Path, null)
{
    Windows = partial.Windows
};
Check(GlobalPickupRoutePlanner.IsForwardContinuation(sent,
        new RoutePlan(["BAY", "PICK"], ["E3"], [], 4), stagingMap),
    "从当前候车点继续向前的路线可以参与比较。");
Check(!GlobalPickupRoutePlanner.IsForwardContinuation(sent,
        new RoutePlan(["BAY", "START", "PICK"], ["E2", "E1"], [], 16), stagingMap),
    "动态改线不能绕回同一步骤已经驶离的起点。");

using var wakeup = new DispatchTrafficWakeup();
Check(!await wakeup.WaitAsync(0, default), "没有新提交时保留定时兜底。");
var pending = wakeup.WaitAsync(5000, default);
wakeup.Publish();
Check(await pending, "路权提交能立即唤醒调度。");
Check(await wakeup.WaitForFollowupAsync(0, default), "同一次释放也唤醒后续运输步骤。");
Parallel.For(0, 100, _ => wakeup.Publish());
Check(await wakeup.WaitAsync(0, default) && !await wakeup.WaitAsync(0, default),
    "一批并发释放合并成一次唤醒。");
Console.WriteLine("PASS staged pickup gating, maximum-load clearance, and coalesced release wakeup.");

var aliasMap = stagingMap with
{
    Nodes = stagingNodes.Select(node => node with { AgvSiteId = "ROBOT-" + node.Id }).ToArray()
};
var active = new ActiveMapRuntimeSnapshot("fixture", "v1", aliasMap, DateTimeOffset.UtcNow);
var aliasRoute = stagingRoute with { Nodes = stagingRoute.Nodes.Select(id => "ROBOT-" + id).ToArray() };
var indexed = TransportRouteWindows.Plan(aliasRoute, active, options);
var compatible = TransportRouteWindows.Plan(aliasRoute, aliasMap, options);
Check(indexed.Count == compatible.Count && indexed.Zip(compatible).All(pair =>
    pair.First.Path.SequenceEqual(pair.Second.Path) && pair.First.EdgeIds.SequenceEqual(pair.Second.EdgeIds) &&
    pair.First.ResourceIds.SequenceEqual(pair.Second.ResourceIds)), "snapshot and compatible window paths include the same site aliases and corridor guards");
var changed = new ActiveMapRuntimeSnapshot("fixture", "v2", aliasMap with
{
    Edges = [stagingEdges[0] with { ResourceIds = ["UPDATED"] }, ..stagingEdges.Skip(1)],
    Resources = [..aliasMap.Resources, new("UPDATED", TrafficResourceType.Intersection)]
}, DateTimeOffset.UtcNow);
Check(active.DefinitionHash == EngineeringRuntimeIdentity.MapHash(aliasMap) && active.DefinitionHash != changed.DefinitionHash &&
    TransportRouteWindows.Plan(aliasRoute, changed, options)[0].ResourceIds.Contains("UPDATED") &&
    !indexed[0].ResourceIds.Contains("UPDATED"), "new runtime uses its own map identity and new edge resources");
try
{
    TransportRouteWindows.Plan(aliasRoute with { EdgeIds = ["MISSING", "E2", "E3"] }, active, options);
    throw new Exception("unknown route edge should be rejected");
}
catch (InvalidOperationException error) when (error.Message.Contains("MISSING")) { }
Console.WriteLine("PASS indexed active-map windows, aliases, unknown edge rejection and map replacement.");
// Dense safe points: every second node is a safe intersection (A..K, 10 edges).
var denseNodes = Enumerable.Range(0, 11).Select(i => new MapNode(((char)('A' + i)).ToString(), i, 0,
    i == 0 || i == 10 ? MapNodeType.Station : i % 2 == 0 ? MapNodeType.Intersection : MapNodeType.Waypoint, true, [])).ToArray();
var denseEdges = Enumerable.Range(0, 10).Select(i => new MapEdge(denseNodes[i].Id + denseNodes[i + 1].Id,
    denseNodes[i].Id, denseNodes[i + 1].Id, 1, 1, false, true, ["D" + i])).ToArray();
var denseMap = new MapDefinition("DENSE", "", "RobotWorld", "m", denseNodes, denseEdges,
    Enumerable.Range(0, 10).Select(i => new TrafficResourceDefinition("D" + i, TrafficResourceType.SingleLane)).ToArray());
var denseRoute = new RoutePlan(denseNodes.Select(n => n.Id).ToArray(), denseEdges.Select(e => e.Id).ToArray(),
    Enumerable.Range(0, 10).Select(i => "D" + i).ToArray(), 10);
var nearest = TransportRouteWindows.Plan(denseRoute, denseMap, new DispatchTaskStepOptions
    { RollingReservationEnabled = true, RollingWindowMinimumEdges = 2, RollingWindowMaximumEdges = 6 });
Check(nearest.Count == 5 && nearest.All(w => w.EdgeIds.Count == 2),
    "默认 NearestSafeStop 行为不变：每 2 段在最近安全点切窗。");
var farthestWindows = TransportRouteWindows.Plan(denseRoute, denseMap, new DispatchTaskStepOptions
{
    RollingReservationEnabled = true, RollingWindowMinimumEdges = 2, RollingWindowMaximumEdges = 6,
    RollingWindowBoundary = RollingWindowBoundaries.FarthestWithinMaximum
});
Check(farthestWindows.Count == 2 && farthestWindows[0].Destination == "G" && farthestWindows[0].EdgeIds.Count == 6 &&
      !farthestWindows[0].Final && farthestWindows[1].Final && farthestWindows[1].Source == "G",
    "FarthestWithinMaximum：在最长 6 段内取最远安全点 G，剩余 4 段不超过最大值则直接作为末窗。");
var farthestBeyond = TransportRouteWindows.Plan(new RoutePlan(longNodes.Select(node => node.Id).ToArray(),
        longEdges.Select(edge => edge.Id).ToArray(), ["R1", "R2", "R3", "R4", "R5", "R6"], 6), longMap,
    new DispatchTaskStepOptions
    {
        RollingReservationEnabled = true, RollingWindowMinimumEdges = 2, RollingWindowMaximumEdges = 3,
        RollingWindowBoundary = RollingWindowBoundaries.FarthestWithinMaximum
    });
Check(farthestBeyond.Count == 2 && farthestBeyond[0].Destination == "F",
    "FarthestWithinMaximum 在最大范围内没有安全点时，仍取范围外最近的安全点，不在普通路径点截断。");
var farthestNoSafe = TransportRouteWindows.Plan(new RoutePlan(["A", "B", "C", "D", "E", "F"], ["AB", "BC", "CD", "DE", "EF"],
        ["R1", "R2", "R3", "R4", "R5"], 5), unsafeMap,
    new DispatchTaskStepOptions { RollingReservationEnabled = true, RollingWindowBoundary = RollingWindowBoundaries.FarthestWithinMaximum });
Check(farthestNoSafe.Count == 1 && farthestNoSafe[0].Final, "FarthestWithinMaximum 无安全点时保持整条路线单窗口。");
Console.WriteLine("PASS rolling window boundary: nearest (default) and farthest-within-maximum.");

// B07-R13: continuous rolling window prefers main-lane authored safe stops over lay-by detours,
// falling back to lay-by pockets only when exceeding the hard edge ceiling.
var continuousMainLane = TransportRouteWindows.Plan(
    new RoutePlan(["P-START", "P-B", "P-C", "P-D", "P-END"], ["PB", "BC", "CD", "DE"], [], 8),
    pocketMap, new DispatchTaskStepOptions
    {
        RollingReservationEnabled = true,
        SimulationAppendRollingWindowWhileMoving = true,
        RollingWindowMinimumEdges = 2,
        RollingWindowMaximumEdges = 3,
        RollingWindowHardMaximumEdges = 10
    });
Check(continuousMainLane.Count == 1 && continuousMainLane[0].Final &&
      continuousMainLane[0].Destination == "P-END" &&
      !continuousMainLane[0].Path.Any(TransportRouteWindows.IsLayByStop),
    "连续滚动窗口模式下，硬上限内直达终点时不主动拐入旁停位。");
var continuousHardCapFallback = TransportRouteWindows.Plan(
    new RoutePlan(["P-START", "P-B", "P-C", "P-D", "P-END"], ["PB", "BC", "CD", "DE"], [], 8),
    pocketMap, new DispatchTaskStepOptions
    {
        RollingReservationEnabled = true,
        SimulationAppendRollingWindowWhileMoving = true,
        RollingWindowMinimumEdges = 2,
        RollingWindowMaximumEdges = 3,
        RollingWindowHardMaximumEdges = 3
    });
Check(continuousHardCapFallback.Count == 2 &&
      continuousHardCapFallback[0].Destination == "SIM-ROAD-HOLD-P-C" &&
      continuousHardCapFallback[1].Source == "SIM-ROAD-HOLD-P-C",
    "连续滚动窗口模式下，主干道区间超过硬上限时仍回退至旁停位切窗。");

// B07-R13: MergeAhead, IsForwardContinuation, and TryStageViaHolding reject self-loop boomerangs.
var boomNodes = new[]
{
    new MapNode("SIM-ROAD-HOLD-P-A", 0, 2, MapNodeType.WaitingPoint, true, ["LOCK-A"])
        { AllowTrafficStop = true, AllowDumperWaiting = false, AllowChargingWaiting = false, AllowTransitThrough = false },
    new MapNode("P-A", 0, 0, MapNodeType.Waypoint, true, []),
    new MapNode("P-M", 2, 0, MapNodeType.Waypoint, true, []),
    new MapNode("P-X", 4, 0, MapNodeType.Waypoint, true, []),
    new MapNode("SIM-ROAD-HOLD-P-X", 4, 2, MapNodeType.WaitingPoint, true, ["LOCK-X"])
        { AllowTrafficStop = true, AllowDumperWaiting = false, AllowChargingWaiting = false, AllowTransitThrough = false }
};
var boomEdges = new[]
{
    new MapEdge("A-OUT", "SIM-ROAD-HOLD-P-A", "P-A", 1.8, .4, false, true, ["LOCK-A"]),
    new MapEdge("A-IN", "P-A", "SIM-ROAD-HOLD-P-A", 1.8, .4, false, true, ["LOCK-A"]),
    new MapEdge("AM", "P-A", "P-M", 2, 1, false, true, ["E-AM"]),
    new MapEdge("MA", "P-M", "P-A", 2, 1, false, true, ["E-MA"]),
    new MapEdge("MX", "P-M", "P-X", 2, 1, false, true, ["E-MX"]),
    new MapEdge("XM", "P-X", "P-M", 2, 1, false, true, ["E-XM"]),
    new MapEdge("X-IN", "P-X", "SIM-ROAD-HOLD-P-X", 1.8, .4, false, true, ["LOCK-X"]),
    new MapEdge("X-OUT", "SIM-ROAD-HOLD-P-X", "P-X", 1.8, .4, false, true, ["LOCK-X"])
};
var boomNodeIdx = boomNodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
var boomEdgeIdx = boomEdges.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
var boomWindows = new[]
{
    new AgvTransportRouteWindow(0, "SIM-ROAD-HOLD-P-A", "SIM-ROAD-HOLD-P-X",
        ["SIM-ROAD-HOLD-P-A", "P-A", "P-M", "P-X", "SIM-ROAD-HOLD-P-X"],
        ["A-OUT", "AM", "MX", "X-IN"], ["LOCK-A", "E-AM", "E-MX", "LOCK-X"], false),
    new AgvTransportRouteWindow(1, "SIM-ROAD-HOLD-P-X", "SIM-ROAD-HOLD-P-A",
        ["SIM-ROAD-HOLD-P-X", "P-X", "P-M", "P-A", "SIM-ROAD-HOLD-P-A"],
        ["X-OUT", "XM", "MA", "A-IN"], ["LOCK-X", "E-XM", "E-MA", "LOCK-A"], false)
};
var boomMerge = TransportRouteWindows.MergeAhead(boomWindows, 0, 36,
    id => boomNodeIdx.GetValueOrDefault(id), boomEdgeIdx, _ => true);
Check(boomMerge.Absorbed == 0 && boomMerge.BlockedBy == "合并后路径存在折返或自环",
    "MergeAhead 禁止合并出起终点相同或原路折返的自环回旋镖。");

var boomMap = new MapDefinition("BOOM", "", "RobotWorld", "m", boomNodes, boomEdges,
    [new("LOCK-A", TrafficResourceType.Station), new("LOCK-X", TrafficResourceType.Station),
        new("E-AM", TrafficResourceType.SingleLane), new("E-MA", TrafficResourceType.SingleLane),
        new("E-MX", TrafficResourceType.SingleLane), new("E-XM", TrafficResourceType.SingleLane)]);
var sentAtLayBy = new AgvTransportCommandPayload("TASK-B01", "V", "P-A", "SIM-ROAD-HOLD-P-A",
    ["P-A", "SIM-ROAD-HOLD-P-A"], null)
{
    Windows = [new AgvTransportRouteWindow(0, "P-A", "SIM-ROAD-HOLD-P-A",
        ["P-A", "SIM-ROAD-HOLD-P-A"], ["A-IN"], ["LOCK-A"], false)]
};
Check(!GlobalPickupRoutePlanner.IsForwardContinuation(sentAtLayBy,
        new RoutePlan(["SIM-ROAD-HOLD-P-A", "P-A", "P-M", "P-A", "SIM-ROAD-HOLD-P-A"],
            ["A-OUT", "AM", "MA", "A-IN"], [], 8), boomMap),
    "IsForwardContinuation 禁止绕回当前停靠旁停位的自环路线。");
Check(!GlobalPickupRoutePlanner.IsForwardContinuation(sentAtLayBy,
        new RoutePlan(["SIM-ROAD-HOLD-P-A", "P-A", "P-M", "P-X", "SIM-ROAD-HOLD-P-X", "P-X", "P-M", "P-A"],
            ["A-OUT", "AM", "MX", "X-IN", "X-OUT", "XM", "MA"], [], 14), boomMap),
    "IsForwardContinuation 禁止经另一旁停位后原路折返的回旋镖路线。");

var backtrackHoldingPlanner = new KeyedPlanner(
    new Dictionary<(string From, string To), RoutePlan>
    {
        [("S", "T")] = directHoldingRoute,
        [("S", "HOLD")] = new RoutePlan(["S", "A", "HOLD"], ["SA", "AH"], ["ENTRY"], 6),
        [("HOLD", "T")] = new RoutePlan(["HOLD", "A", "S", "B", "C", "T"], ["HB", "SA", "AB", "BC", "CT"], ["BLOCKED"], 12)
    });
Check(staging.TryStageViaHolding(backtrackHoldingPlanner, Activate(holdingMap), "S", "T",
        new HashSet<string> { "BLOCKED" }, ["V"]) is null,
    "TryStageViaHolding 禁止经候车位后原路折返重访首段节点。");

// B07-R14: GlobalPickupRoutePlanner must never select a SIM-ROAD-HOLD-* lay-by pocket as a first-window staging site.
var layByHoldingMap = new MapDefinition("layby-holding", "", "CadWorld", "m",
[
    new("S", 0, 0, MapNodeType.Station, true, ["RS"]),
    new("A", 5, 0, MapNodeType.Waypoint, true, ["RA"]),
    new("SIM-ROAD-HOLD-A", 10, 0, MapNodeType.WaitingPoint, true, ["SIM-STOP-A"])
        { AllowTrafficStop = true, AllowDumperWaiting = false, AllowChargingWaiting = false, AllowTransitThrough = false },
    new("T", 15, 0, MapNodeType.Station, true, ["RT"]),
],
[
    new("SA", "S", "A", 5, 1, false, true, ["ESA"]),
    new("AH", "A", "SIM-ROAD-HOLD-A", 5, 1, false, true, ["EAH"]),
    new("HT", "SIM-ROAD-HOLD-A", "T", 5, 1, false, true, ["EHT"]),
    new("AT", "A", "T", 10, 1, false, true, ["EAT"]),
],
[
    new("RS", TrafficResourceType.Station),
    new("RA", TrafficResourceType.Intersection),
    new("SIM-STOP-A", TrafficResourceType.Station),
    new("RT", TrafficResourceType.Station),
    new("ESA", TrafficResourceType.SingleLane),
    new("EAH", TrafficResourceType.SingleLane),
    new("EHT", TrafficResourceType.SingleLane),
    new("EAT", TrafficResourceType.SingleLane),
]);
var layByHoldingPlanner = new KeyedPlanner(
    new Dictionary<(string From, string To), RoutePlan>
    {
        [("S", "T")] = new RoutePlan(["S", "A", "T"], ["SA", "AT"], ["BLOCKED"], 15),
        [("S", "SIM-ROAD-HOLD-A")] = new RoutePlan(["S", "A", "SIM-ROAD-HOLD-A"], ["SA", "AH"], ["ESA", "EAH", "SIM-STOP-A"], 10),
        [("SIM-ROAD-HOLD-A", "T")] = new RoutePlan(["SIM-ROAD-HOLD-A", "T"], ["HT"], ["BLOCKED"], 5),
    });
Check(staging.TryStageViaHolding(layByHoldingPlanner, Activate(layByHoldingMap), "S", "T",
        new HashSet<string> { "BLOCKED" }, ["V"]) is null,
    "TryStageViaHolding 不得选用主干道旁停位 SIM-ROAD-HOLD-* 作为首窗中转候车点。");

var retainedMerge = await TransportRouteWindows.MergeFirstLayByAsync(
    pocketPlan, Activate(pocketMap),
    new DispatchTaskStepOptions { RollingWindowMergeMaximumEdges = 36, RollingWindowHardMaximumEdges = 40 },
    new OccupiedStubPlanner(), new NearVsFarTrafficStub(), "TASK-M1", "AGV-01", default, retainedResource: "BAY-01");
Check(retainedMerge.Windows.Count == 1 && retainedMerge.Windows[0].Destination == "P-END" &&
      retainedMerge.Windows[0].ResourceIds.Contains("BAY-01"),
    "绑定候车位的首窗合并跳过空闲旁停位时保留候车位资源，且不被远端路线误拦。");
Console.WriteLine("PASS B07-R13 continuous main-lane windows, boomerang guards, and retained-bay first-window merge.");


sealed class FollowupPlanner(RoutePlan route) : IRoutePlanner
{
    public RoutePlan? Plan(string source, string destination, IReadOnlySet<string> unavailable) =>
        route.ResourceIds.Any(unavailable.Contains) ? null : route;
}

sealed class KeyedPlanner(IReadOnlyDictionary<(string From, string To), RoutePlan> routes) : IRoutePlanner
{
    public RoutePlan? Plan(string source, string destination, IReadOnlySet<string> unavailable) =>
        routes.GetValueOrDefault((source, destination)) is { } route &&
        !route.ResourceIds.Any(unavailable.Contains) ? route : null;
}

sealed class OccupiedStubPlanner : IRoutePlanner
{
    public RoutePlan? Plan(string source, string destination, IReadOnlySet<string> unavailable) => null;
    public IReadOnlySet<string> GetVehicleOccupiedEdgeIds(MapDefinition map, string site, string vehicleId) =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

sealed class NearVsFarTrafficStub : ITrafficResourceManager
{
    public Task<IReadOnlySet<string>> GetUnavailableResourceIdsAsync(string requestingTaskId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    public Task<IReadOnlySet<string>> GetOthersRemainingRouteResourceIdsAsync(string requestingTaskId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "P-R4" });
    public Task<IReadOnlySet<string>> GetOthersNearRouteResourceIdsAsync(string requestingTaskId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    public Task<TrafficReservationResult> TryAcquireAsync(string ownerStepId, string taskId, string vehicleId,
        IReadOnlyCollection<string> resourceIds, CancellationToken cancellationToken) =>
        Task.FromResult(new TrafficReservationResult(true));
    public Task ReleaseStepAsync(string ownerStepId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseTaskExceptStepAsync(string taskId, string ownerStepId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseTaskAsync(string taskId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RenewTaskAsync(string taskId, CancellationToken cancellationToken) => Task.CompletedTask;
}
