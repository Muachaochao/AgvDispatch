"""Build the B07 one-way circulation map and window-3 engineering scheme.

Transforms a B07 dual-lane CAD simulation map into a one-way loop topology:
- main corridors (eastbound/westbound/northbound/southbound) become one-way
  with explicit capacity-2 LANE-* resources, permitting controlled following
  while envelope and spacing checks prevent physical overlap;
- short crossovers, outer vertical bridge connectors, and CNC access remain
  bidirectional so the entire 305-station workshop forms a directed circuit;
- the legacy WAIT-01..WAIT-05 waiting area is removed;
- the dumper and both chargers share the west access stem in both directions,
  guarded by one capacity-one segment resource;
- three external bays immediately west of the terminal stem become shared
  dumper-waiting, charging-waiting, and charger-exit bays, while superfluous
  SIM-ROAD-HOLD-* lay-by pockets are pruned;
- non-CNC, non-terminal main-lane junctions (clear of terminal mouths and bay
  anchors) are marked as Intersection rolling-window cut points so a 2-3 edge
  rolling window takes effect along every corridor.
"""

from __future__ import annotations

import argparse
import copy
import hashlib
import heapq
import json
import math
import time
import uuid
from collections import Counter, defaultdict
from pathlib import Path

MAIN_LANE_ROLES = ("eastbound", "westbound", "northbound", "southbound")
MAIN_SPEED_ROLES = frozenset((*MAIN_LANE_ROLES, "northbound-two-way", "southbound-two-way"))
DUAL_LANE_MARKER = "DUAL-LANE-B07-V5"
STOP_TYPES = {"Station", "WaitingPoint", "ChargingPoint", "Intersection"}

EXTERNAL_SAFETY_BAYS = (
    "SIM-ROAD-HOLD-CAD2-J0608",
    "SIM-ROAD-HOLD-CAD2-J0552",
    "SIM-ROAD-HOLD-CAD2-J0476",
)

LEGACY_WAIT_NODES = frozenset({
    "WAIT-01",
    "WAIT-02",
    "WAIT-03",
    "WAIT-04",
    "WAIT-05",
    "CAD2-J0663",
    "CAD2-J0679",
    "CAD2-J0696",
})

TERMINAL_WEST_STEM_EDGES = ("CAD2-E01832-S1", "CAD2-E01832-S2", "CAD2-E01833")
REMOVED_TERMINAL_EDGES = frozenset({
    "CAD2-E01835",
    "CAD2-E01836",
    "CAD2-E01837",
    "CAD2-E01840",
})
REMOVED_TERMINAL_NODES = frozenset({"CAD2-J0653", "CAD2-J0673"})
TERMINAL_CONNECTOR_EDGES = ("CAD2-E01839",)
TERMINAL_MOUTH = "CAD2-J0633"
TERMINAL_RESOURCE = "SEG-TERM-WEST"
TERMINAL_DEVICES = ("DUMPER-001", "CHARGE-01", "CHARGE-02")

FORBIDDEN_CUTPOINT_ROLES = frozenset({
    "cnc-access",
    "terminal-in",
    "terminal-out",
    "terminal-connector",
    "dumper-access",
    "charging-access",
    "waiting-bay",
})

DEFAULT_ROLLING_WINDOW = {
    "minimumEdges": 2,
    "maximumEdges": 3,
    "boundary": "FarthestWithinMaximum",
    "mergeMaximumEdges": 0,
    "appendWhileMoving": True,
}

PDF_DC48V_CURVE = (
    {"percent": 0.0, "voltage": 44.0},
    {"percent": 25.0, "voltage": 47.0},
    {"percent": 100.0, "voltage": 54.0},
)


def _box_resource(
    resource_id: str,
    points: list[dict],
    padding: float = 0.6,
    *,
    capacity: int = 1,
) -> dict:
    min_x = min(float(p["x"]) for p in points) - padding
    max_x = max(float(p["x"]) for p in points) + padding
    min_y = min(float(p["y"]) for p in points) - padding
    max_y = max(float(p["y"]) for p in points) + padding
    return {
        "id": resource_id,
        "type": "Intersection",
        "capacity": capacity,
        "layerId": "navigation",
        "boundary": [
            {"x": min_x, "y": min_y},
            {"x": max_x, "y": min_y},
            {"x": max_x, "y": max_y},
            {"x": min_x, "y": max_y},
        ],
    }


def _add_unique(values: list[str], item: str) -> None:
    if item not in values:
        values.append(item)


def build_oneway_loop_map(
    source_map: dict,
    *,
    name: str = "B07单向循环三安全位窗口3地图",
    keep_extra_laybys: bool = False,
    mouth_clearance_meters: float = 1.2,
    main_lane_speed_limit: float | None = None,
) -> tuple[dict, dict]:
    """Transform a B07 dual-lane map into the one-way loop map and return (map, metadata)."""
    result = copy.deepcopy(source_map)
    result["name"] = name

    node_by_id = {n["id"]: n for n in result["nodes"]}
    missing_bays = [bay for bay in EXTERNAL_SAFETY_BAYS if bay not in node_by_id]
    if missing_bays:
        raise ValueError(f"源地图缺少外侧安全位节点: {missing_bays}")

    removed_nodes = set(LEGACY_WAIT_NODES | REMOVED_TERMINAL_NODES)
    if not keep_extra_laybys:
        for node in result["nodes"]:
            if node["id"].startswith("SIM-ROAD-HOLD-") and node["id"] not in EXTERNAL_SAFETY_BAYS:
                removed_nodes.add(node["id"])

    result["nodes"] = [n for n in result["nodes"] if n["id"] not in removed_nodes]
    result["edges"] = [
        e for e in result["edges"]
        if e["id"] not in REMOVED_TERMINAL_EDGES
        and e["from"] not in removed_nodes and e["to"] not in removed_nodes
    ]

    nodes = {n["id"]: n for n in result["nodes"]}
    resources = {r["id"]: r for r in result.get("resources", [])}

    oneway_edge_count = 0
    upgraded_speed_edge_count = 0
    for edge in result["edges"]:
        role = edge.get("laneRole")
        edge.setdefault("resourceIds", [])
        if edge.get("speedLimit") is None:
            edge["speedLimit"] = 0.75
        if main_lane_speed_limit is not None and role in MAIN_SPEED_ROLES:
            edge["speedLimit"] = float(main_lane_speed_limit)
            upgraded_speed_edge_count += 1
        if role in MAIN_LANE_ROLES:
            edge["bidirectional"] = False
            lane_res = f"LANE-{edge['id']}"
            _add_unique(edge["resourceIds"], lane_res)
            if lane_res in resources:
                resources[lane_res]["capacity"] = 2
            else:
                resources[lane_res] = _box_resource(
                    lane_res,
                    [nodes[edge["from"]], nodes[edge["to"]]],
                    padding=0.6,
                    capacity=2,
                )
            oneway_edge_count += 1

    west_points = []
    for edge in result["edges"]:
        eid = edge["id"]
        if eid in TERMINAL_WEST_STEM_EDGES:
            edge["bidirectional"] = True
            _add_unique(edge["resourceIds"], TERMINAL_RESOURCE)
            west_points.extend([nodes[edge["from"]], nodes[edge["to"]]])
        elif eid in TERMINAL_CONNECTOR_EDGES:
            edge["laneRole"] = "terminal-connector"
            edge["bidirectional"] = True

    if west_points:
        resources[TERMINAL_RESOURCE] = _box_resource(TERMINAL_RESOURCE, west_points, padding=0.5)

    for node in result["nodes"]:
        if node["id"] in {"SIM-SAFE-CAD2-E01832", "CAD2-J0632", "CAD2-J0631"}:
            node["type"] = "Waypoint"
            node["allowTrafficStop"] = False
        if node["id"] == "SIM-SAFE-CAD2-E01832":
            node["resourceIds"] = []

    bay_anchors: dict[str, str] = {}
    for bay_id in EXTERNAL_SAFETY_BAYS:
        bay = nodes[bay_id]
        stop_res = f"SIM-STOP-{bay_id}"
        bay.update(
            type="WaitingPoint",
            enabled=True,
            allowTrafficStop=True,
            allowDumperWaiting=True,
            allowChargingWaiting=True,
            allowTransitThrough=False,
        )
        bay["resourceIds"] = [stop_res]
        bx, by = float(bay["x"]), float(bay["y"])
        resources[stop_res] = {
            "id": stop_res,
            "type": "Station",
            "capacity": 1,
            "layerId": "navigation",
            "boundary": [
                {"x": bx - 0.55, "y": by - 0.65},
                {"x": bx + 0.55, "y": by - 0.65},
                {"x": bx + 0.55, "y": by + 0.65},
                {"x": bx - 0.55, "y": by + 0.65},
            ],
        }

    for edge in result["edges"]:
        bay_id = None
        anchor_id = None
        if edge["to"] in EXTERNAL_SAFETY_BAYS:
            bay_id, anchor_id = edge["to"], edge["from"]
        elif edge["from"] in EXTERNAL_SAFETY_BAYS:
            bay_id, anchor_id = edge["from"], edge["to"]
        if bay_id and anchor_id:
            bay_anchors[bay_id] = anchor_id
            edge["laneRole"] = "waiting-bay"
            edge["bidirectional"] = False
            stop_res = f"SIM-STOP-{bay_id}"
            anchor_res = f"X-{anchor_id}"
            _add_unique(edge["resourceIds"], stop_res)
            if anchor_res in resources:
                _add_unique(edge["resourceIds"], anchor_res)

    incident_roles: dict[str, set[str]] = defaultdict(set)
    for edge in result["edges"]:
        if not edge.get("enabled", True):
            continue
        role = edge.get("laneRole") or ""
        incident_roles[edge["from"]].add(role)
        incident_roles[edge["to"]].add(role)

    protected_points = [
        nodes[nid]
        for nid in (TERMINAL_MOUTH, *bay_anchors.values())
        if nid in nodes
    ]

    promoted_cutpoints: list[str] = []
    for node in result["nodes"]:
        if not node.get("enabled", True) or node.get("type") != "Waypoint":
            continue
        roles = incident_roles[node["id"]]
        if not (roles & set(MAIN_LANE_ROLES)):
            continue
        if roles & FORBIDDEN_CUTPOINT_ROLES:
            continue
        if any(
            math.hypot(node["x"] - p["x"], node["y"] - p["y"]) < mouth_clearance_meters
            for p in protected_points
        ):
            continue
        node["type"] = "Intersection"
        node["allowTrafficStop"] = True
        node["allowTransitThrough"] = True
        promoted_cutpoints.append(node["id"])

    used_resources = {DUAL_LANE_MARKER}
    for node in result["nodes"]:
        used_resources.update(node.get("resourceIds") or ())
    for edge in result["edges"]:
        used_resources.update(edge.get("resourceIds") or ())
    result["resources"] = [r for rid, r in resources.items() if rid in used_resources]

    annotations = [
        a for a in result.get("areaAnnotations", [])
        if a.get("id") not in ("SIM-AREA-WAIT", "SIM-AREA-EXTERNAL-SAFE")
    ]
    bay_xs = [nodes[b]["x"] for b in EXTERNAL_SAFETY_BAYS]
    bay_ys = [nodes[b]["y"] for b in EXTERNAL_SAFETY_BAYS]
    annotations.append({
        "id": "SIM-AREA-EXTERNAL-SAFE",
        "sourceType": "CadSimulationEvidence",
        "text": "外侧三安全停靠位（共享候车/等桩/出口）",
        "boundary": [
            {"x": min(bay_xs) - 1.2, "y": min(bay_ys) - 0.9},
            {"x": max(bay_xs) + 1.2, "y": min(bay_ys) - 0.9},
            {"x": max(bay_xs) + 1.2, "y": max(bay_ys) + 1.1},
            {"x": min(bay_xs) - 1.2, "y": max(bay_ys) + 1.1},
        ],
        "strokeColor": "#10b981",
        "fillColor": "#059669",
        "fillOpacity": 0.12,
        "layerId": "terminal-zones",
        "sourceJson": "",
    })
    result["areaAnnotations"] = annotations

    meta = {
        "onewayMainEdgeCount": oneway_edge_count,
        "upgradedSpeedEdgeCount": upgraded_speed_edge_count,
        "mainLaneSpeedLimit": main_lane_speed_limit,
        "removedNodeCount": len(removed_nodes),
        "externalSafetyBays": list(EXTERNAL_SAFETY_BAYS),
        "externalSafetyBayAnchors": bay_anchors,
        "promotedCutpointCount": len(promoted_cutpoints),
        "nodeCount": len(result["nodes"]),
        "edgeCount": len(result["edges"]),
        "resourceCount": len(result["resources"]),
    }
    return result, meta


def _directed_graph(map_definition: dict) -> dict[str, list[tuple[str, float, str]]]:
    adj: dict[str, list[tuple[str, float, str]]] = defaultdict(list)
    for edge in map_definition["edges"]:
        if not edge.get("enabled", True):
            continue
        dist = float(edge.get("distance") or 1.0)
        adj[edge["from"]].append((edge["to"], dist, edge["id"]))
        if edge.get("bidirectional"):
            adj[edge["to"]].append((edge["from"], dist, edge["id"]))
    return adj


def _dijkstra(adj: dict[str, list[tuple[str, float, str]]], source: str) -> tuple[dict[str, float], dict[str, str]]:
    dist = {source: 0.0}
    prev: dict[str, str] = {}
    queue = [(0.0, source)]
    while queue:
        cost, u = heapq.heappop(queue)
        if cost > dist.get(u, float("inf")):
            continue
        for v, weight, _ in adj.get(u, ()):
            candidate = cost + weight
            if candidate < dist.get(v, float("inf")):
                dist[v] = candidate
                prev[v] = u
                heapq.heappush(queue, (candidate, v))
    return dist, prev


def _reconstruct_path(prev: dict[str, str], source: str, target: str) -> list[str]:
    path = [target]
    while path[-1] != source:
        path.append(prev[path[-1]])
    return path[::-1]


def _is_stable_stop(node: dict) -> bool:
    return (
        node.get("enabled", True)
        and node.get("allowTrafficStop") is not False
        and node.get("type") in STOP_TYPES
    )


def _split_route_windows(
    path: list[str],
    nodes: dict[str, dict],
    *,
    minimum_edges: int = 2,
    maximum_edges: int = 3,
    boundary: str = "FarthestWithinMaximum",
) -> list[int]:
    windows: list[int] = []
    start = 0
    farthest = boundary == "FarthestWithinMaximum"
    while start < len(path) - 1:
        remaining = len(path) - 1 - start
        if remaining <= minimum_edges or (farthest and remaining <= maximum_edges):
            windows.append(remaining)
            break
        lower = start + minimum_edges
        cut = -1
        if farthest:
            for idx in range(min(start + maximum_edges, len(path) - 2), lower - 1, -1):
                if _is_stable_stop(nodes[path[idx]]):
                    cut = idx
                    break
            if cut < 0:
                for idx in range(start + maximum_edges + 1, len(path) - 1):
                    if _is_stable_stop(nodes[path[idx]]):
                        cut = idx
                        break
        else:
            for idx in range(lower, len(path) - 1):
                if _is_stable_stop(nodes[path[idx]]):
                    cut = idx
                    break
        if cut < 0:
            windows.append(remaining)
            break
        windows.append(cut - start)
        start = cut
    return windows


def audit_oneway_loop_map(
    map_definition: dict,
    *,
    rolling_window: dict | None = None,
    hard_maximum_edges: int = 40,
) -> tuple[dict, dict]:
    """Audit directed reachability, resource integrity, and rolling-window distribution."""
    rw = rolling_window or DEFAULT_ROLLING_WINDOW
    nodes = {n["id"]: n for n in map_definition["nodes"]}
    resources = {r["id"]: r for r in map_definition.get("resources", [])}

    directed_pairs: set[tuple[str, str]] = set()
    duplicate_directed: list[tuple[str, str, str]] = []
    dangling_resources: list[str] = []
    bidirectional_main_lanes: list[str] = []
    main_lanes_missing_resource: list[str] = []

    for node in map_definition["nodes"]:
        for rid in node.get("resourceIds") or ():
            if rid not in resources:
                dangling_resources.append(f"node:{node['id']}->{rid}")

    for edge in map_definition["edges"]:
        if not edge.get("enabled", True):
            continue
        role = edge.get("laneRole")
        if role in MAIN_LANE_ROLES:
            if edge.get("bidirectional"):
                bidirectional_main_lanes.append(edge["id"])
            lane_resource = f"LANE-{edge['id']}"
            if (lane_resource not in (edge.get("resourceIds") or ())
                    or resources.get(lane_resource, {}).get("capacity") != 2):
                main_lanes_missing_resource.append(edge["id"])
        for rid in edge.get("resourceIds") or ():
            if rid not in resources:
                dangling_resources.append(f"edge:{edge['id']}->{rid}")
        pairs = [(edge["from"], edge["to"])]
        if edge.get("bidirectional"):
            pairs.append((edge["to"], edge["from"]))
        for pair in pairs:
            if pair in directed_pairs:
                duplicate_directed.append((edge["id"], pair[0], pair[1]))
            directed_pairs.add(pair)

    legacy_wait_leftovers = [
        nid for nid in nodes if nid.startswith("WAIT-") or nid in LEGACY_WAIT_NODES
    ]
    bay_checks = {}
    for bay_id in EXTERNAL_SAFETY_BAYS:
        bay = nodes.get(bay_id)
        res_id = f"SIM-STOP-{bay_id}"
        bay_checks[bay_id] = bool(
            bay
            and bay.get("enabled", True)
            and bay.get("type") == "WaitingPoint"
            and bay.get("allowTrafficStop") is True
            and bay.get("allowDumperWaiting") is True
            and bay.get("allowChargingWaiting") is True
            and bay.get("allowTransitThrough") is False
            and bay.get("resourceIds") == [res_id]
            and resources.get(res_id, {}).get("capacity") == 1
        )

    adj = _directed_graph(map_definition)
    stem_edges = {e["id"]: e for e in map_definition["edges"] if e.get("enabled", True)}
    outside = {
        origin: [entry for entry in edges if entry[0] != TERMINAL_MOUTH]
        for origin, edges in adj.items() if origin != TERMINAL_MOUTH
    }
    outside_distances, _ = _dijkstra(outside, EXTERNAL_SAFETY_BAYS[0])
    from_mouth, _ = _dijkstra(adj, TERMINAL_MOUTH)
    single_terminal_access = (
        resources.get(TERMINAL_RESOURCE, {}).get("capacity") == 1
        and all(edge_id in stem_edges and stem_edges[edge_id].get("bidirectional")
                and TERMINAL_RESOURCE in stem_edges[edge_id].get("resourceIds", ())
                for edge_id in TERMINAL_WEST_STEM_EDGES)
        and REMOVED_TERMINAL_EDGES.isdisjoint(stem_edges)
        and all(device in from_mouth and device not in outside_distances
                and TERMINAL_MOUTH in _dijkstra(adj, device)[0]
                and EXTERNAL_SAFETY_BAYS[0] not in _dijkstra(outside, device)[0]
                for device in TERMINAL_DEVICES)
    )
    radj: dict[str, list[tuple[str, float, str]]] = defaultdict(list)
    for u, outs in adj.items():
        for v, w, eid in outs:
            radj[v].append((u, w, eid))

    stations = sorted(nid for nid in nodes if nid.startswith("BUS-CNC-"))
    hubs = [
        *EXTERNAL_SAFETY_BAYS,
        "DUMPER-001",
        "CHARGE-01",
        "CHARGE-02",
        "SIM-SAFE-CAD2-E00018",
        "SIM-SAFE-CAD2-E00030",
        "SIM-SAFE-CAD2-E00763",
    ]
    hubs = [h for h in hubs if h in nodes]

    unreachable_forward: list[tuple[str, str]] = []
    unreachable_reverse: list[tuple[str, str]] = []
    window_hist: Counter[int] = Counter()
    max_window = {"edges": 0, "source": None, "target": None}
    routes_checked = 0
    oversized_routes: list[tuple[str, str, int]] = []

    hub_dists: dict[str, tuple[dict[str, float], dict[str, str]]] = {}
    for hub in hubs:
        dist, prev = _dijkstra(adj, hub)
        hub_dists[hub] = (dist, prev)
        for target in stations + hubs:
            if target not in dist:
                unreachable_forward.append((hub, target))
        rdist, _ = _dijkstra(radj, hub)
        for station in stations:
            if station not in rdist:
                unreachable_reverse.append((station, hub))

    for origin in ("DUMPER-001", "CHARGE-01", "CHARGE-02", *EXTERNAL_SAFETY_BAYS):
        if origin not in hub_dists:
            continue
        dist, prev = hub_dists[origin]
        for station in stations:
            if station not in dist:
                continue
            path = _reconstruct_path(prev, origin, station)
            ws = _split_route_windows(
                path,
                nodes,
                minimum_edges=rw["minimumEdges"],
                maximum_edges=rw["maximumEdges"],
                boundary=rw["boundary"],
            )
            routes_checked += 1
            for w in ws:
                window_hist[w] += 1
                if w > max_window["edges"]:
                    max_window = {"edges": w, "source": origin, "target": station}
                if w > hard_maximum_edges:
                    oversized_routes.append((origin, station, w))

    for target in ("DUMPER-001", "CHARGE-01", "CHARGE-02", *EXTERNAL_SAFETY_BAYS):
        if target not in nodes:
            continue
        rdist, rprev = _dijkstra(radj, target)
        for station in stations:
            if station not in rdist:
                continue
            path = [station]
            while path[-1] != target:
                path.append(rprev[path[-1]])
            ws = _split_route_windows(
                path,
                nodes,
                minimum_edges=rw["minimumEdges"],
                maximum_edges=rw["maximumEdges"],
                boundary=rw["boundary"],
            )
            routes_checked += 1
            for w in ws:
                window_hist[w] += 1
                if w > max_window["edges"]:
                    max_window = {"edges": w, "source": station, "target": target}
                if w > hard_maximum_edges:
                    oversized_routes.append((station, target, w))

    bay_distances = {}
    for bay in EXTERNAL_SAFETY_BAYS:
        d_from, p_from = hub_dists[bay]
        d_c1, _ = hub_dists["CHARGE-01"]
        d_c2, _ = hub_dists["CHARGE-02"]
        bay_distances[bay] = {
            "toDumperMeters": round(d_from["DUMPER-001"], 2),
            "toDumperEdges": len(_reconstruct_path(p_from, bay, "DUMPER-001")) - 1,
            "toCharge01Meters": round(d_from["CHARGE-01"], 2),
            "toCharge02Meters": round(d_from["CHARGE-02"], 2),
            "fromCharge01Meters": round(d_c1[bay], 2),
            "fromCharge02Meters": round(d_c2[bay], 2),
        }

    total_windows = sum(window_hist.values())
    within_target = sum(c for edges, c in window_hist.items() if edges <= rw["maximumEdges"])

    map_audit = {
        "passed": (
            not bidirectional_main_lanes
            and not main_lanes_missing_resource
            and not duplicate_directed
            and not dangling_resources
            and not legacy_wait_leftovers
            and single_terminal_access
            and all(bay_checks.values())
            and not unreachable_forward
            and not unreachable_reverse
        ),
        "stationCount": len(stations),
        "hubCount": len(hubs),
        "bidirectionalMainLanes": bidirectional_main_lanes,
        "mainLanesMissingResource": main_lanes_missing_resource,
        "mainLaneCapacity": 2,
        "duplicateDirectedEdgeCount": len(duplicate_directed),
        "duplicateDirectedSample": duplicate_directed[:10],
        "danglingResourceCount": len(dangling_resources),
        "danglingResourceSample": dangling_resources[:10],
        "legacyWaitLeftovers": legacy_wait_leftovers,
        "singleTerminalAccess": single_terminal_access,
        "terminalMouth": TERMINAL_MOUTH,
        "terminalSharedResource": TERMINAL_RESOURCE,
        "externalSafetyBayChecks": bay_checks,
        "externalSafetyBayDistances": bay_distances,
        "unreachableForwardCount": len(unreachable_forward),
        "unreachableReverseCount": len(unreachable_reverse),
    }

    window_audit = {
        "passed": len(oversized_routes) == 0 and max_window["edges"] <= hard_maximum_edges,
        "rollingWindow": rw,
        "hardMaximumEdges": hard_maximum_edges,
        "routesChecked": routes_checked,
        "totalWindows": total_windows,
        "windowsWithinTarget": within_target,
        "withinTargetPercent": round(100.0 * within_target / total_windows, 2) if total_windows else 0.0,
        "maxWindow": max_window,
        "oversizedCount": len(oversized_routes),
        "histogram": {str(k): v for k, v in sorted(window_hist.items())},
    }
    return map_audit, window_audit


def build_oneway_loop_scheme(
    base_scheme: dict,
    *,
    scheme_name: str = "B07单向循环-三安全位-窗口3（五车十单）",
    map_name: str = "B07单向循环三安全位窗口3地图",
    downstream_admission_capacity: int = 5,
    rolling_window: dict | None = None,
    main_lane_speed_limit: float | None = None,
    operation_seconds: float | None = None,
    travel_cost_percent_per_meter: float | None = None,
    voltage_curve: list[dict] | None = None,
    allow_all_vehicles_both_chargers: bool = False,
    initial_batteries: dict[str, float] | None = None,
    output_scheme_id: str | None = None,
) -> tuple[dict, dict, dict, dict]:
    """Derive a complete SimulationCenter scheme from a baseline B07 scheme."""
    base_cfg = base_scheme["configuration"]
    new_map, map_meta = build_oneway_loop_map(
        base_cfg["mapDefinition"],
        name=map_name,
        main_lane_speed_limit=main_lane_speed_limit,
    )
    rw = copy.deepcopy(rolling_window or DEFAULT_ROLLING_WINDOW)
    map_audit, window_audit = audit_oneway_loop_map(new_map, rolling_window=rw)

    cfg = copy.deepcopy(base_cfg)
    cfg["name"] = scheme_name
    cfg["mapDefinition"] = new_map
    cfg["downstreamAdmissionCapacity"] = downstream_admission_capacity
    cfg["rollingWindow"] = rw

    cfg["dumper"] = {
        "dumpingSite": "DUMPER-001",
        "waitingSite": EXTERNAL_SAFETY_BAYS[0],
        "waitingSites": list(EXTERNAL_SAFETY_BAYS),
        "resourceId": "DUMPER-001",
    }

    charging = cfg.get("chargingPriorityTest")
    if charging:
        charging["returnToStandbyAfterCharging"] = False
        charging["defaultStandbySiteId"] = ""
        charging["waitingSiteIds"] = list(EXTERNAL_SAFETY_BAYS)
        all_vehicle_ids = [v["id"] for v in cfg["vehicles"]]
        for index, site in enumerate(charging.get("sites", [])):
            site["exitSiteId"] = EXTERNAL_SAFETY_BAYS[index % len(EXTERNAL_SAFETY_BAYS)]
            if allow_all_vehicles_both_chargers:
                site["allowedVehicleIds"] = list(all_vehicle_ids)

    legacy_start_map = {
        "WAIT-01": EXTERNAL_SAFETY_BAYS[0],
        "WAIT-02": EXTERNAL_SAFETY_BAYS[1],
        "WAIT-03": EXTERNAL_SAFETY_BAYS[2],
    }
    used_starts: set[str] = set()
    for vehicle in cfg["vehicles"]:
        origin = legacy_start_map.get(vehicle["initialSite"], vehicle["initialSite"])
        if origin in used_starts:
            raise ValueError(f"重复的车辆初始位置: {origin}")
        vehicle["initialSite"] = origin
        used_starts.add(origin)
        if operation_seconds is not None:
            vehicle["operationSeconds"] = float(operation_seconds)
        if travel_cost_percent_per_meter is not None:
            vehicle["travelCostPercentPerMeter"] = float(travel_cost_percent_per_meter)
        if voltage_curve is not None:
            vehicle["voltageCurve"] = copy.deepcopy(voltage_curve)
        if initial_batteries and vehicle["id"] in initial_batteries:
            vehicle["batteryPercent"] = float(initial_batteries[vehicle["id"]])

    map_hash = hashlib.sha256(
        json.dumps(new_map, ensure_ascii=False, sort_keys=True).encode("utf-8")
    ).hexdigest().upper()
    cfg["mapIdentity"] = {
        "mapId": "",
        "mapVersionId": "",
        "sourceName": map_name,
        "definitionHash": map_hash,
    }

    if output_scheme_id is not None:
        scheme_id = output_scheme_id
    else:
        config_fingerprint = hashlib.sha256(
            json.dumps(
                {
                    "mapHash": map_hash,
                    "schemeName": scheme_name,
                    "rollingWindow": rw,
                    "admission": downstream_admission_capacity,
                    "vehicles": [
                        (
                            v["id"],
                            v.get("initialSite"),
                            v.get("batteryPercent"),
                            v.get("operationSeconds"),
                            v.get("travelCostPercentPerMeter"),
                        )
                        for v in cfg["vehicles"]
                    ],
                },
                ensure_ascii=False,
                sort_keys=True,
            ).encode("utf-8")
        ).hexdigest()
        scheme_id = uuid.uuid5(uuid.NAMESPACE_URL, f"b07-oneway-loop:{config_fingerprint}").hex
    scheme_record = {
        "id": scheme_id,
        "name": scheme_name,
        "updatedAt": round(time.time(), 3),
        "mapName": map_name,
        "mapId": "",
        "mapVersionId": "",
        "mapDefinitionHash": map_hash,
        "vehicleCount": len(cfg["vehicles"]),
        "stationCount": len(cfg["stations"]),
        "configuration": cfg,
    }
    if isinstance(base_scheme.get("scenario"), dict):
        scheme_record["scenario"] = copy.deepcopy(base_scheme["scenario"])
    return scheme_record, map_meta, map_audit, window_audit


def render_oneway_loop_png(map_definition: dict, out_path: Path) -> None:
    """Render an overview + terminal zoom PNG highlighting one-way directions and the 3 external bays."""
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    plt.rcParams["font.sans-serif"] = ["Microsoft YaHei", "SimHei", "DejaVu Sans"]
    plt.rcParams["axes.unicode_minus"] = False

    nodes = {n["id"]: n for n in map_definition["nodes"]}
    edges = [e for e in map_definition["edges"] if e.get("enabled", True)]

    role_colors = {
        "eastbound": "#2563eb",
        "westbound": "#0891b2",
        "northbound": "#7c3aed",
        "southbound": "#db2777",
        "crossover": "#94a3b8",
        "northbound-two-way": "#64748b",
        "southbound-two-way": "#64748b",
        "terminal-in": "#dc2626",
        "terminal-out": "#dc2626",
        "terminal-connector": "#dc2626",
        "dumper-access": "#ea580c",
        "charging-access": "#16a34a",
        "waiting-bay": "#059669",
        "cnc-access": "#cbd5e1",
    }

    fig, (ax1, ax2) = plt.subplots(2, 1, figsize=(16, 11), gridspec_kw={"height_ratios": [1.3, 1.0]})

    def draw(ax, x_range=None, y_range=None, show_arrows=True, show_labels=False):
        for idx, edge in enumerate(edges):
            a, b = nodes[edge["from"]], nodes[edge["to"]]
            if x_range and (max(a["x"], b["x"]) < x_range[0] or min(a["x"], b["x"]) > x_range[1]):
                continue
            if y_range and (max(a["y"], b["y"]) < y_range[0] or min(a["y"], b["y"]) > y_range[1]):
                continue
            role = edge.get("laneRole") or ""
            color = role_colors.get(role, "#64748b")
            lw = 2.0 if role in ("terminal-in", "terminal-out", "terminal-connector", "waiting-bay", "dumper-access", "charging-access") else (1.4 if role in MAIN_LANE_ROLES else 0.8)
            ax.plot([a["x"], b["x"]], [a["y"], b["y"]], color=color, linewidth=lw, alpha=0.9, zorder=2)
            if show_arrows and role in MAIN_LANE_ROLES and (show_labels or idx % 5 == 0):
                mx, my = (a["x"] + b["x"]) / 2, (a["y"] + b["y"]) / 2
                dx, dy = (b["x"] - a["x"]) * 0.25, (b["y"] - a["y"]) * 0.25
                ax.annotate("", xy=(mx + dx, my + dy), xytext=(mx - dx, my - dy),
                            arrowprops=dict(arrowstyle="->", color=color, lw=1.2), zorder=3)
            elif show_arrows and show_labels and edge.get("bidirectional") and role in ("terminal-in", "terminal-out", "dumper-access", "charging-access"):
                mx, my = (a["x"] + b["x"]) / 2, (a["y"] + b["y"]) / 2
                dx, dy = (b["x"] - a["x"]) * 0.22, (b["y"] - a["y"]) * 0.22
                ax.annotate("", xy=(mx + dx, my + dy), xytext=(mx - dx, my - dy),
                            arrowprops=dict(arrowstyle="<->", color=color, lw=1.4), zorder=4)

        for nid, n in nodes.items():
            if x_range and not (x_range[0] <= n["x"] <= x_range[1]):
                continue
            if y_range and not (y_range[0] <= n["y"] <= y_range[1]):
                continue
            if nid in EXTERNAL_SAFETY_BAYS:
                ax.scatter(n["x"], n["y"], s=90, c="#10b981", edgecolors="#064e3b", zorder=6)
                if show_labels:
                    ax.text(n["x"], n["y"] - 0.55, nid.replace("SIM-ROAD-HOLD-", ""), ha="center", va="top", fontsize=8, color="#065f46", weight="bold")
            elif nid == "DUMPER-001":
                ax.scatter(n["x"], n["y"], s=110, c="#ea580c", edgecolors="#7c2d12", zorder=6)
                if show_labels:
                    ax.text(n["x"] + 0.4, n["y"], "DUMPER-001", ha="left", va="center", fontsize=9, color="#9a3412", weight="bold")
            elif nid.startswith("CHARGE-"):
                ax.scatter(n["x"], n["y"], s=100, c="#16a34a", edgecolors="#14532d", zorder=6)
                if show_labels:
                    ax.text(n["x"], n["y"] - 0.5, nid, ha="center", va="top", fontsize=8, color="#166534", weight="bold")
            elif n.get("type") == "Station":
                ax.scatter(n["x"], n["y"], s=12, c="#3b82f6", zorder=4)
            elif show_labels and n.get("type") == "Intersection" and n.get("allowTrafficStop"):
                ax.scatter(n["x"], n["y"], s=18, c="#f59e0b", zorder=5)

        if x_range:
            ax.set_xlim(*x_range)
        if y_range:
            ax.set_ylim(*y_range)
        ax.set_aspect("equal")
        ax.grid(True, linestyle="--", alpha=0.25)

    draw(ax1, show_arrows=True, show_labels=False)
    ax1.set_title("B07 单向循环全厂拓扑（蓝=东向、青=西向、紫=北向、粉=南向、红=终端双向、绿=外侧三安全位）", fontsize=12)

    draw(ax2, x_range=(958, 992), y_range=(-434.5, -422.5), show_arrows=True, show_labels=True)
    ax2.set_title("外侧三安全位与终端单口双向通道（倒料与双桩共口进出）", fontsize=12)

    fig.tight_layout()
    out_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_path, dpi=150)
    plt.close(fig)


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate B07 one-way loop map and window-3 scheme.")
    parser.add_argument("--schemes-file", required=True, help="Path to source schemes-current.json")
    parser.add_argument("--scheme-id", required=True, help="Baseline scheme ID to transform")
    parser.add_argument("--out-dir", required=True, help="Output artifact directory")
    parser.add_argument("--admission", type=int, default=5, help="Downstream admission capacity (default: matches five configured vehicles)")
    parser.add_argument("--main-lane-speed", type=float, default=None, help="Override main-lane speedLimit in m/s (e.g. 1.0)")
    parser.add_argument("--min-edges", type=int, default=DEFAULT_ROLLING_WINDOW["minimumEdges"])
    parser.add_argument("--max-edges", type=int, default=DEFAULT_ROLLING_WINDOW["maximumEdges"])
    parser.add_argument("--merge-max-edges", type=int, default=DEFAULT_ROLLING_WINDOW["mergeMaximumEdges"])
    parser.add_argument("--pdf-aligned", action="store_true", help="Align 48V curve, 56s jack ops (~120s total handover), 0.018%/m battery drain, dual-low initial SoC, and shared dual-charger access")
    parser.add_argument("--scheme-name", default=None)
    parser.add_argument("--map-name", default=None)
    parser.add_argument("--output-scheme-id", default=None, help="Explicit 32-hex scheme ID for output file")
    parser.add_argument("--scheme-filename", default="schemes-b07-oneway-loop-20261202.json")
    args = parser.parse_args()

    schemes_data = json.loads(Path(args.schemes_file).read_text(encoding="utf-8-sig"))
    schemes = schemes_data if isinstance(schemes_data, list) else schemes_data.get("schemes", [])
    base_scheme = next((s for s in schemes if s.get("id") == args.scheme_id), None)
    if base_scheme is None:
        raise SystemExit(f"Scheme not found: {args.scheme_id}")

    rolling_window = {
        "minimumEdges": args.min_edges,
        "maximumEdges": args.max_edges,
        "boundary": "FarthestWithinMaximum",
        "mergeMaximumEdges": args.merge_max_edges,
        "appendWhileMoving": True,
    }
    kwargs = dict(
        downstream_admission_capacity=args.admission,
        rolling_window=rolling_window,
        main_lane_speed_limit=args.main_lane_speed,
    )
    if args.scheme_name:
        kwargs["scheme_name"] = args.scheme_name
    if args.map_name:
        kwargs["map_name"] = args.map_name
    if args.output_scheme_id:
        kwargs["output_scheme_id"] = args.output_scheme_id
    if args.pdf_aligned:
        kwargs.update(
            operation_seconds=56.0,
            travel_cost_percent_per_meter=0.018,
            voltage_curve=[dict(p) for p in PDF_DC48V_CURVE],
            allow_all_vehicles_both_chargers=True,
            initial_batteries={
                "AGV-01": 68.0,
                "AGV-02": 85.0,
                "AGV-03": 23.0,
                "AGV-04": 24.0,
                "AGV-05": 32.0,
            },
        )
    scheme_record, map_meta, map_audit, window_audit = build_oneway_loop_scheme(
        base_scheme,
        **kwargs,
    )

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    cfg = scheme_record["configuration"]
    (out_dir / "navigation.agvmap.json").write_text(
        json.dumps(cfg["mapDefinition"], ensure_ascii=False), encoding="utf-8"
    )
    (out_dir / "configuration.json").write_text(
        json.dumps(cfg, ensure_ascii=False), encoding="utf-8"
    )
    (out_dir / args.scheme_filename).write_text(
        json.dumps(
            {
                "version": 1,
                "selectedRoot": None,
                "selectedSchemeId": None,
                "recentInstances": [],
                "schemes": [scheme_record],
                "deletedSchemeIds": [],
            },
            ensure_ascii=False,
        ),
        encoding="utf-8",
    )
    (out_dir / "map-audit.json").write_text(
        json.dumps({"meta": map_meta, "audit": map_audit}, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    (out_dir / "window-audit.json").write_text(
        json.dumps(window_audit, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    render_oneway_loop_png(cfg["mapDefinition"], out_dir / "b07-oneway-loop-directions.png")

    print(json.dumps({
        "schemeId": scheme_record["id"],
        "mapPassed": map_audit["passed"],
        "windowPassed": window_audit["passed"],
        "withinTargetPercent": window_audit["withinTargetPercent"],
        "maxWindow": window_audit["maxWindow"],
        "outDir": str(out_dir),
    }, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
