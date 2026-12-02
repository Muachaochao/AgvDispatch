"""Regression tests for B07 one-way circulation map and window-3 engineering scheme."""

from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

CAD_MAP_DIR = Path(__file__).resolve().parent
SIM_LAB_DIR = CAD_MAP_DIR.parent / "SimulationLab"
WEB_LAB_DIR = CAD_MAP_DIR.parent / "WebSingleVehicleLab"
for _p in (str(CAD_MAP_DIR), str(SIM_LAB_DIR), str(WEB_LAB_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import build_oneway_loop as builder
from controller import Runtime
from schemes import SchemeStore


def _synthetic_b07_scheme() -> dict:
    """Minimal B07-shaped dual-lane topology + terminal + legacy WAIT + 3 external bays."""
    nodes = [
        {"id": "CAD2-J0001", "agvSiteId": "CAD2-J0001", "x": 950.0, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0001"]},
        {"id": "CAD2-J0002", "agvSiteId": "CAD2-J0002", "x": 950.0, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0002"]},
        {"id": "CAD2-J0477", "agvSiteId": "CAD2-J0477", "x": 963.55, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0477"]},
        {"id": "CAD2-J0476", "agvSiteId": "CAD2-J0476", "x": 963.55, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0476"]},
        {"id": "CAD2-J0553", "agvSiteId": "CAD2-J0553", "x": 972.87, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0553"]},
        {"id": "CAD2-J0552", "agvSiteId": "CAD2-J0552", "x": 972.87, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0552"]},
        {"id": "CAD2-J0609", "agvSiteId": "CAD2-J0609", "x": 979.10, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0609"]},
        {"id": "CAD2-J0608", "agvSiteId": "CAD2-J0608", "x": 979.10, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0608"]},
        {"id": "CAD2-J0633", "agvSiteId": "CAD2-J0633", "x": 981.86, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0633"]},
        {"id": "CAD2-J0640", "agvSiteId": "CAD2-J0640", "x": 982.21, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0640"]},
        {"id": "CAD2-J0641", "agvSiteId": "CAD2-J0641", "x": 982.21, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0641"]},
        {"id": "CAD2-J0674", "agvSiteId": "CAD2-J0674", "x": 985.30, "y": -425.45, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0674"]},
        {"id": "CAD2-J0675", "agvSiteId": "CAD2-J0675", "x": 985.30, "y": -424.38, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0675"]},
        {"id": "BUS-CNC-001", "agvSiteId": "BUS-CNC-001", "x": 963.55, "y": -422.50, "type": "Station", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": False, "resourceIds": ["CNC-001"]},
        {"id": "SIM-SAFE-CAD2-E00018", "agvSiteId": "SIM-SAFE-CAD2-E00018", "x": 955.0, "y": -424.38, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": True, "resourceIds": ["SIM-STOP-SIM-SAFE-CAD2-E00018"]},
        {"id": "SIM-SAFE-CAD2-E00030", "agvSiteId": "SIM-SAFE-CAD2-E00030", "x": 968.0, "y": -424.38, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": True, "resourceIds": ["SIM-STOP-SIM-SAFE-CAD2-E00030"]},
        {"id": "SIM-SAFE-CAD2-E00763", "agvSiteId": "SIM-SAFE-CAD2-E00763", "x": 955.0, "y": -425.45, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": True, "resourceIds": ["SIM-STOP-SIM-SAFE-CAD2-E00763"]},
        # 3 external bays + 1 superfluous lay-by to be pruned
        {"id": "SIM-ROAD-HOLD-CAD2-J0476", "agvSiteId": "SIM-ROAD-HOLD-CAD2-J0476", "x": 963.55, "y": -427.25, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowDumperWaiting": False, "allowChargingWaiting": False, "allowTransitThrough": False, "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0476"]},
        {"id": "SIM-ROAD-HOLD-CAD2-J0552", "agvSiteId": "SIM-ROAD-HOLD-CAD2-J0552", "x": 972.87, "y": -427.25, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowDumperWaiting": False, "allowChargingWaiting": False, "allowTransitThrough": False, "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0552"]},
        {"id": "SIM-ROAD-HOLD-CAD2-J0608", "agvSiteId": "SIM-ROAD-HOLD-CAD2-J0608", "x": 979.10, "y": -427.25, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowDumperWaiting": False, "allowChargingWaiting": False, "allowTransitThrough": False, "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0608"]},
        {"id": "SIM-ROAD-HOLD-CAD2-J0012", "agvSiteId": "SIM-ROAD-HOLD-CAD2-J0012", "x": 950.0, "y": -427.25, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowDumperWaiting": False, "allowChargingWaiting": False, "allowTransitThrough": False, "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0012"]},
        # Terminal interior
        {"id": "SIM-SAFE-CAD2-E01832", "agvSiteId": "SIM-SAFE-CAD2-E01832", "x": 981.86, "y": -427.35, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": False, "allowDumperWaiting": False, "allowTransitThrough": True, "resourceIds": ["SIM-STOP-SIM-SAFE-CAD2-E01832"]},
        {"id": "CAD2-J0632", "agvSiteId": "CAD2-J0632", "x": 981.86, "y": -429.20, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0632"]},
        {"id": "CAD2-J0631", "agvSiteId": "CAD2-J0631", "x": 981.86, "y": -431.33, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0631"]},
        {"id": "CAD2-J0652", "agvSiteId": "CAD2-J0652", "x": 983.50, "y": -429.20, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0652"]},
        {"id": "CAD2-J0651", "agvSiteId": "CAD2-J0651", "x": 983.50, "y": -431.33, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0651"]},
        {"id": "CAD2-J0653", "agvSiteId": "CAD2-J0653", "x": 983.50, "y": -426.35, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0653"]},
        {"id": "CAD2-J0673", "agvSiteId": "CAD2-J0673", "x": 985.30, "y": -426.35, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0673"]},
        {"id": "DUMPER-001", "agvSiteId": "DUMPER-001", "x": 984.40, "y": -431.33, "type": "Station", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": False, "resourceIds": ["DUMPER-001"]},
        {"id": "CHARGE-01", "agvSiteId": "CHARGE-01", "x": 981.86, "y": -432.93, "type": "ChargingPoint", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": False, "resourceIds": ["CHARGE-01"]},
        {"id": "CHARGE-02", "agvSiteId": "CHARGE-02", "x": 983.50, "y": -432.96, "type": "ChargingPoint", "enabled": True, "allowTrafficStop": True, "allowTransitThrough": False, "resourceIds": ["CHARGE-02"]},
        # Legacy WAIT area
        {"id": "CAD2-J0663", "agvSiteId": "CAD2-J0663", "x": 984.75, "y": -429.20, "type": "Waypoint", "enabled": True, "allowTrafficStop": False, "allowTransitThrough": True, "resourceIds": ["X-CAD2-J0663"]},
        {"id": "WAIT-01", "agvSiteId": "WAIT-01", "x": 984.75, "y": -428.20, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowChargingWaiting": True, "allowTransitThrough": False, "resourceIds": ["WAIT-01"]},
        {"id": "WAIT-02", "agvSiteId": "WAIT-02", "x": 986.12, "y": -428.21, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowChargingWaiting": True, "allowTransitThrough": False, "resourceIds": ["WAIT-02"]},
        {"id": "WAIT-03", "agvSiteId": "WAIT-03", "x": 987.48, "y": -430.18, "type": "WaitingPoint", "enabled": True, "allowTrafficStop": True, "allowChargingWaiting": True, "allowTransitThrough": False, "resourceIds": ["WAIT-03"]},
    ]
    edges = [
        # Eastbound lane (currently bidirectional, will become one-way)
        {"id": "E-EB-1", "from": "CAD2-J0001", "to": "SIM-SAFE-CAD2-E00018", "distance": 5.0, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-2", "from": "SIM-SAFE-CAD2-E00018", "to": "CAD2-J0477", "distance": 8.55, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-3", "from": "CAD2-J0477", "to": "SIM-SAFE-CAD2-E00030", "distance": 4.45, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-4", "from": "SIM-SAFE-CAD2-E00030", "to": "CAD2-J0553", "distance": 4.87, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-5", "from": "CAD2-J0553", "to": "CAD2-J0609", "distance": 6.23, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-6", "from": "CAD2-J0609", "to": "CAD2-J0641", "distance": 3.11, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        {"id": "E-EB-7", "from": "CAD2-J0641", "to": "CAD2-J0675", "distance": 3.09, "bidirectional": True, "enabled": True, "laneRole": "eastbound", "resourceIds": []},
        # Westbound lane (currently bidirectional, will become one-way)
        {"id": "E-WB-1", "from": "CAD2-J0674", "to": "CAD2-J0640", "distance": 3.09, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-2", "from": "CAD2-J0640", "to": "CAD2-J0633", "distance": 0.35, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-3", "from": "CAD2-J0633", "to": "CAD2-J0608", "distance": 2.76, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-4", "from": "CAD2-J0608", "to": "CAD2-J0552", "distance": 6.23, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-5", "from": "CAD2-J0552", "to": "CAD2-J0476", "distance": 9.32, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-6", "from": "CAD2-J0476", "to": "SIM-SAFE-CAD2-E00763", "distance": 8.55, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        {"id": "E-WB-7", "from": "SIM-SAFE-CAD2-E00763", "to": "CAD2-J0002", "distance": 5.0, "bidirectional": True, "enabled": True, "laneRole": "westbound", "resourceIds": []},
        # Crossovers
        {"id": "E-X-0", "from": "CAD2-J0001", "to": "CAD2-J0002", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        {"id": "E-X-1", "from": "CAD2-J0477", "to": "CAD2-J0476", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        {"id": "E-X-2", "from": "CAD2-J0553", "to": "CAD2-J0552", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        {"id": "E-X-3", "from": "CAD2-J0609", "to": "CAD2-J0608", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        {"id": "E-X-4", "from": "CAD2-J0641", "to": "CAD2-J0640", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        {"id": "E-X-5", "from": "CAD2-J0675", "to": "CAD2-J0674", "distance": 1.07, "bidirectional": True, "enabled": True, "laneRole": "crossover", "resourceIds": []},
        # CNC access
        {"id": "E-CNC-IN", "from": "CAD2-J0477", "to": "BUS-CNC-001", "distance": 1.88, "bidirectional": False, "enabled": True, "laneRole": "cnc-access", "resourceIds": ["CNC-001"]},
        {"id": "E-CNC-OUT", "from": "BUS-CNC-001", "to": "CAD2-J0477", "distance": 1.88, "bidirectional": False, "enabled": True, "laneRole": "cnc-access", "resourceIds": ["CNC-001"]},
        # External bays + 1 superfluous layby
        {"id": "H-476-IN", "from": "CAD2-J0476", "to": "SIM-ROAD-HOLD-CAD2-J0476", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0476"]},
        {"id": "H-476-OUT", "from": "SIM-ROAD-HOLD-CAD2-J0476", "to": "CAD2-J0476", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0476"]},
        {"id": "H-552-IN", "from": "CAD2-J0552", "to": "SIM-ROAD-HOLD-CAD2-J0552", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0552"]},
        {"id": "H-552-OUT", "from": "SIM-ROAD-HOLD-CAD2-J0552", "to": "CAD2-J0552", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0552"]},
        {"id": "H-608-IN", "from": "CAD2-J0608", "to": "SIM-ROAD-HOLD-CAD2-J0608", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0608"]},
        {"id": "H-608-OUT", "from": "SIM-ROAD-HOLD-CAD2-J0608", "to": "CAD2-J0608", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0608"]},
        {"id": "H-012-IN", "from": "CAD2-J0002", "to": "SIM-ROAD-HOLD-CAD2-J0012", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0012"]},
        {"id": "H-012-OUT", "from": "SIM-ROAD-HOLD-CAD2-J0012", "to": "CAD2-J0002", "distance": 1.8, "bidirectional": False, "enabled": True, "laneRole": "traffic-holding", "resourceIds": ["SIM-STOP-SIM-ROAD-HOLD-CAD2-J0012"]},
        # Terminal interior
        {"id": "CAD2-E01832-S1", "from": "CAD2-J0633", "to": "SIM-SAFE-CAD2-E01832", "distance": 1.9, "bidirectional": False, "enabled": True, "laneRole": "terminal-in", "resourceIds": ["X-CAD2-J0633"]},
        {"id": "CAD2-E01832-S2", "from": "SIM-SAFE-CAD2-E01832", "to": "CAD2-J0632", "distance": 1.85, "bidirectional": False, "enabled": True, "laneRole": "terminal-in", "resourceIds": ["X-CAD2-J0632"]},
        {"id": "CAD2-E01833", "from": "CAD2-J0632", "to": "CAD2-J0631", "distance": 2.13, "bidirectional": True, "enabled": True, "laneRole": "terminal-in", "resourceIds": ["X-CAD2-J0631", "X-CAD2-J0632"]},
        {"id": "CAD2-E01834", "from": "CAD2-J0651", "to": "CAD2-J0652", "distance": 2.13, "bidirectional": True, "enabled": True, "laneRole": "terminal-out", "resourceIds": ["X-CAD2-J0651", "X-CAD2-J0652", "DUMPER-001"]},
        {"id": "CAD2-E01835", "from": "CAD2-J0652", "to": "CAD2-J0653", "distance": 2.85, "bidirectional": False, "enabled": True, "laneRole": "terminal-out", "resourceIds": ["X-CAD2-J0652"]},
        {"id": "CAD2-E01836", "from": "CAD2-J0653", "to": "CAD2-J0673", "distance": 1.80, "bidirectional": False, "enabled": True, "laneRole": "terminal-out", "resourceIds": []},
        {"id": "CAD2-E01837", "from": "CAD2-J0673", "to": "CAD2-J0674", "distance": 0.90, "bidirectional": False, "enabled": True, "laneRole": "terminal-out", "resourceIds": ["X-CAD2-J0674"]},
        {"id": "CAD2-E01839", "from": "CAD2-J0632", "to": "CAD2-J0652", "distance": 1.64, "bidirectional": False, "enabled": True, "laneRole": "waiting-collector", "resourceIds": ["SEG-0523", "X-CAD2-J0632", "X-CAD2-J0652"]},
        {"id": "CAD2-E01840", "from": "CAD2-J0652", "to": "CAD2-J0632", "distance": 1.64, "bidirectional": False, "enabled": True, "laneRole": "waiting-collector", "resourceIds": ["SEG-0523", "X-CAD2-J0632", "X-CAD2-J0652"]},
        {"id": "CAD2-E01857", "from": "CAD2-J0631", "to": "CHARGE-01", "distance": 1.60, "bidirectional": False, "enabled": True, "laneRole": "charging-access", "resourceIds": ["CHARGE-01", "X-CAD2-J0631"]},
        {"id": "CAD2-E01858", "from": "CHARGE-01", "to": "CAD2-J0631", "distance": 1.60, "bidirectional": False, "enabled": True, "laneRole": "charging-access", "resourceIds": ["CHARGE-01", "X-CAD2-J0631"]},
        {"id": "SIM-C02-EXIT", "from": "CHARGE-02", "to": "CAD2-J0631", "distance": 2.31, "bidirectional": True, "enabled": True, "laneRole": "charging-access", "resourceIds": ["CHARGE-02", "X-CAD2-J0631", "DUMPER-001"]},
        {"id": "CAD2-E01861", "from": "CAD2-J0651", "to": "DUMPER-001", "distance": 0.90, "bidirectional": False, "enabled": True, "laneRole": "dumper-access", "resourceIds": ["DUMPER-001", "X-CAD2-J0651"]},
        {"id": "CAD2-E01862", "from": "DUMPER-001", "to": "CAD2-J0651", "distance": 0.90, "bidirectional": False, "enabled": True, "laneRole": "dumper-access", "resourceIds": ["DUMPER-001", "X-CAD2-J0651"]},
        # Legacy WAIT edges
        {"id": "CAD2-E01841", "from": "CAD2-J0652", "to": "CAD2-J0663", "distance": 1.25, "bidirectional": False, "enabled": True, "laneRole": "waiting-collector", "resourceIds": ["SEG-0524"]},
        {"id": "CAD2-E01847", "from": "WAIT-01", "to": "CAD2-J0663", "distance": 1.0, "bidirectional": False, "enabled": True, "laneRole": "waiting-bay", "resourceIds": ["WAIT-01"]},
    ]
    res_ids = {builder.DUAL_LANE_MARKER, "SEG-0523", "SEG-0524"}
    for n in nodes:
        res_ids.update(n.get("resourceIds") or ())
    for e in edges:
        res_ids.update(e.get("resourceIds") or ())
    resources = [{"id": rid, "type": "Station" if rid.startswith(("SIM-STOP", "WAIT", "CHARGE", "DUMPER", "CNC")) else "Intersection", "capacity": 1, "layerId": "navigation"} for rid in sorted(res_ids)]
    for r in resources:
        if r["id"].startswith("CHARGE-"):
            r["type"] = "ChargingBay"
        if r["id"] == "DUMPER-001":
            r["boundary"] = [
                {"x": 983.8, "y": -431.9},
                {"x": 985.0, "y": -431.9},
                {"x": 985.0, "y": -430.7},
                {"x": 983.8, "y": -430.7},
            ]
    plc_csv = (CAD_MAP_DIR.parent.parent / "AgvDispatch.Service" / "config" / "plc-signals.csv").read_text(encoding="utf-8-sig")
    return {
        "id": "synthetic-base",
        "name": "Synthetic Base",
        "configuration": {
            "name": "Synthetic Base",
            "mapDefinition": {
                "name": "Synthetic Base Map",
                "unit": "m",
                "nodes": nodes,
                "edges": edges,
                "resources": resources,
                "areaAnnotations": [{"id": "SIM-AREA-WAIT", "text": "五车等待区", "boundary": []}],
            },
            "stations": [{"stationId": "CNC-001", "pickupSite": "BUS-CNC-001", "offset": 0, "signalSource": "isolated-synthetic", "priority": 0}],
            "vehicles": [
                {"id": "AGV-01", "initialSite": "WAIT-01", "radiusMeters": 0.49, "lengthMeters": 0.8, "widthMeters": 0.52, "initialLoaded": False, "batteryPercent": 30.0, "speedScale": 1.0},
                {"id": "AGV-02", "initialSite": "WAIT-02", "radiusMeters": 0.49, "lengthMeters": 0.8, "widthMeters": 0.52, "initialLoaded": False, "batteryPercent": 18.0, "speedScale": 1.0},
                {"id": "AGV-03", "initialSite": "WAIT-03", "radiusMeters": 0.49, "lengthMeters": 0.8, "widthMeters": 0.52, "initialLoaded": False, "batteryPercent": 22.0, "speedScale": 1.0},
                {"id": "AGV-04", "initialSite": "SIM-SAFE-CAD2-E00018", "radiusMeters": 0.49, "lengthMeters": 0.8, "widthMeters": 0.52, "initialLoaded": False, "batteryPercent": 86.0, "speedScale": 1.0},
                {"id": "AGV-05", "initialSite": "SIM-SAFE-CAD2-E00030", "radiusMeters": 0.49, "lengthMeters": 0.8, "widthMeters": 0.52, "initialLoaded": False, "batteryPercent": 86.0, "speedScale": 1.0},
            ],
            "dumper": {"dumpingSite": "DUMPER-001", "waitingSite": "WAIT-01", "waitingSites": ["WAIT-01", "WAIT-02", "WAIT-03"], "resourceId": "DUMPER-001"},
            "inspectionSite": "SIM-SAFE-CAD2-E00763",
            "plcSignalTable": {"fileName": "plc-signals.csv", "csvText": plc_csv},
            "downstreamAdmissionCapacity": 0,
            "chargingPriorityTest": {
                "enabled": True,
                "startBatteryPercent": 25,
                "criticalBatteryPercent": 15,
                "targetBatteryPercent": 65,
                "returnToStandbyAfterCharging": False,
                "defaultStandbySiteId": "",
                "minimumAvailableVehicles": 3,
                "maximumVehiclesOutOfService": 2,
                "preemptionReleaseBatteryPercent": 60,
                "sites": [
                    {"id": "BAY-01", "chargingSiteId": "CHARGE-01", "exitSiteId": "WAIT-01", "resourceId": "CHARGE-01", "allowedVehicleIds": ["AGV-01", "AGV-02", "AGV-04", "AGV-05"]},
                    {"id": "BAY-02", "chargingSiteId": "CHARGE-02", "exitSiteId": "WAIT-02", "resourceId": "CHARGE-02", "allowedVehicleIds": ["AGV-01", "AGV-03", "AGV-04", "AGV-05"]},
                ],
                "waitingSiteIds": ["WAIT-01", "WAIT-02"],
            },
        },
    }


class OnewayLoopBuilderTests(unittest.TestCase):
    def test_synthetic_oneway_loop_invariants_and_controller_validation(self):
        base = _synthetic_b07_scheme()
        scheme, meta, map_audit, window_audit = builder.build_oneway_loop_scheme(base)
        cfg = scheme["configuration"]
        m = cfg["mapDefinition"]
        nodes = {n["id"]: n for n in m["nodes"]}
        edges = {e["id"]: e for e in m["edges"]}

        self.assertTrue(map_audit["passed"], map_audit)
        self.assertTrue(window_audit["passed"], window_audit)
        # Legacy WAIT and extra SIM-ROAD-HOLD pruned
        self.assertFalse(any(nid.startswith("WAIT-") for nid in nodes))
        self.assertNotIn("SIM-ROAD-HOLD-CAD2-J0012", nodes)
        self.assertFalse(any(a.get("id") == "SIM-AREA-WAIT" for a in m["areaAnnotations"]))
        # Main lanes one-way with explicit LANE-* resources
        for eid, edge in edges.items():
            if edge.get("laneRole") in builder.MAIN_LANE_ROLES:
                self.assertFalse(edge["bidirectional"], eid)
                self.assertIn(f"LANE-{eid}", edge["resourceIds"])
                lane_resource = next(
                    item for item in m["resources"] if item["id"] == f"LANE-{eid}"
                )
                self.assertEqual(lane_resource["capacity"], 2, eid)
        # All three devices share the same capacity-one bidirectional entry.
        for eid in builder.TERMINAL_WEST_STEM_EDGES:
            self.assertTrue(edges[eid]["bidirectional"], eid)
            self.assertIn(builder.TERMINAL_RESOURCE, edges[eid]["resourceIds"])
        self.assertTrue(builder.REMOVED_TERMINAL_EDGES.isdisjoint(edges))
        common_branch = edges["CAD2-E01839"]
        self.assertTrue(common_branch["bidirectional"])
        self.assertIn("SEG-0523", common_branch["resourceIds"])
        self.assertTrue(map_audit["singleTerminalAccess"])
        self.assertFalse(nodes["SIM-SAFE-CAD2-E01832"]["allowTrafficStop"])
        # Mouth clearance: CAD2-J0640 is 0.35m from CAD2-J0633 so must NOT become a stop point
        self.assertEqual(nodes["CAD2-J0640"]["type"], "Waypoint")
        self.assertFalse(nodes["CAD2-J0640"]["allowTrafficStop"])
        # External safety bays are shared and distinct
        self.assertEqual(cfg["dumper"]["waitingSites"], list(builder.EXTERNAL_SAFETY_BAYS))
        self.assertEqual(cfg["chargingPriorityTest"]["waitingSiteIds"], list(builder.EXTERNAL_SAFETY_BAYS))
        self.assertEqual(cfg["rollingWindow"]["maximumEdges"], 3)
        self.assertTrue(cfg["rollingWindow"]["appendWhileMoving"])
        self.assertEqual(cfg["downstreamAdmissionCapacity"], 5)

        # Controller must accept the generated scheme without errors
        runtime = Runtime.__new__(Runtime)
        validated = runtime._validate_configuration(cfg)
        self.assertEqual(validated["rollingWindow"]["maximumEdges"], 3)
        self.assertEqual(validated["dumper"]["waitingSites"], list(builder.EXTERNAL_SAFETY_BAYS))

    def test_pdf_aligned_overrides_speed_voltage_handover_and_dual_chargers(self):
        base = _synthetic_b07_scheme()
        rolling = {
            "minimumEdges": 2,
            "maximumEdges": 6,
            "boundary": "FarthestWithinMaximum",
            "mergeMaximumEdges": 12,
            "appendWhileMoving": True,
        }
        scheme, map_meta, map_audit, window_audit = builder.build_oneway_loop_scheme(
            base,
            rolling_window=rolling,
            main_lane_speed_limit=1.0,
            operation_seconds=56.0,
            travel_cost_percent_per_meter=0.018,
            voltage_curve=[dict(p) for p in builder.PDF_DC48V_CURVE],
            allow_all_vehicles_both_chargers=True,
            initial_batteries={"AGV-01": 68.0, "AGV-02": 85.0, "AGV-03": 23.0, "AGV-04": 24.0, "AGV-05": 32.0},
        )
        self.assertTrue(map_audit["passed"], map_audit)
        self.assertTrue(window_audit["passed"], window_audit)
        self.assertGreater(map_meta["upgradedSpeedEdgeCount"], 0)
        cfg = scheme["configuration"]
        main_edges = [e for e in cfg["mapDefinition"]["edges"] if e.get("laneRole") in builder.MAIN_SPEED_ROLES]
        self.assertTrue(all(e["speedLimit"] == 1.0 for e in main_edges))
        self.assertEqual(cfg["rollingWindow"]["maximumEdges"], 6)
        self.assertEqual(cfg["rollingWindow"]["mergeMaximumEdges"], 12)
        by_id = {v["id"]: v for v in cfg["vehicles"]}
        self.assertEqual(by_id["AGV-03"]["batteryPercent"], 23.0)
        self.assertEqual(by_id["AGV-04"]["batteryPercent"], 24.0)
        for vehicle in cfg["vehicles"]:
            self.assertEqual(vehicle["operationSeconds"], 56.0)
            self.assertEqual(vehicle["travelCostPercentPerMeter"], 0.018)
            self.assertEqual(vehicle["voltageCurve"][-1]["voltage"], 54.0)
        for site in cfg["chargingPriorityTest"]["sites"]:
            self.assertEqual(set(site["allowedVehicleIds"]), {v["id"] for v in cfg["vehicles"]})
        runtime = Runtime.__new__(Runtime)
        validated = runtime._validate_configuration(cfg)
        self.assertEqual(validated["rollingWindow"]["mergeMaximumEdges"], 12)
        baseline_scheme, *_ = builder.build_oneway_loop_scheme(base)
        self.assertNotEqual(scheme["id"], baseline_scheme["id"])
        self.assertLess(scheme["updatedAt"], 10_000_000_000)
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            store_file = Path(tmp) / "schemes-pdf.json"
            store_file.write_text(
                json.dumps(
                    {
                        "version": 1,
                        "selectedRoot": None,
                        "selectedSchemeId": None,
                        "recentInstances": [],
                        "schemes": [scheme],
                        "deletedSchemeIds": [],
                    },
                    ensure_ascii=False,
                ),
                encoding="utf-8",
            )
            loaded = SchemeStore._read_state(store_file)
            self.assertEqual(loaded["schemes"][0]["id"], scheme["id"])

    def test_real_b07_scheme_if_present(self):
        schemes_path = Path(r"F:\ChaoChao\上位机软件开发项目\AGV\DispatchingSystem\artifacts\simulation-center\schemes-current.json")
        if not schemes_path.exists():
            self.skipTest("Local B07 schemes-current.json not present")
        data = json.loads(schemes_path.read_text(encoding="utf-8-sig"))
        schemes = data if isinstance(data, list) else data.get("schemes", [])
        base = next((s for s in schemes if s.get("id") == "d18b6a3cc47545b7973eb47d4283df96"), None)
        if base is None:
            self.skipTest("Baseline B07 scheme ID not present")
        scheme, _, map_audit, window_audit = builder.build_oneway_loop_scheme(base)
        self.assertTrue(map_audit["passed"], map_audit)
        self.assertEqual(map_audit["stationCount"], 305)
        self.assertEqual(map_audit["unreachableForwardCount"], 0)
        self.assertEqual(map_audit["unreachableReverseCount"], 0)
        self.assertTrue(window_audit["passed"], window_audit)
        self.assertLessEqual(window_audit["maxWindow"]["edges"], 12)
        self.assertGreaterEqual(window_audit["withinTargetPercent"], 92.0)
        runtime = Runtime.__new__(Runtime)
        validated = runtime._validate_configuration(scheme["configuration"])
        self.assertEqual(validated["rollingWindow"]["maximumEdges"], 3)


if __name__ == "__main__":
    unittest.main()
