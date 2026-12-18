"""Convert the farm lines of an earlier APAP route store into APAP NEXT personal routes.

Uses Python 3.10+ only. It reads the earlier patrol_routes.json, takes the lines marked for farming
and writes one APAP NEXT route file per line into the personal routes directory. Existing files
are never replaced unless --overwrite is given. Pass --verify to compare the expected files with
an earlier import.

Coordinates: the earlier store counts pixels of the 8192 x 8192 atlas from its centre, with y
pointing up (px = x + 4096, py = 4096 - y, as its map view applies when it draws a route). APAP
NEXT uses metres from the top left corner, with y pointing down: metres = pixel * metres per pixel.
"""

import argparse
import hashlib
import json
import math
import os
import sys
from pathlib import Path

ATLAS = 8192
MAPS = {"sprout_valley": ("sprout-valley", 2100 / ATLAS), "felis": ("felis", 2500 / ATLAS)}


def read(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def encode(route: dict) -> bytes:
    return json.dumps(route, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8")


def metres(value: float, scale: float, vertical: bool) -> float:
    """Centre-based atlas pixels to metres from the top left corner. y is flipped."""
    pixel = ATLAS / 2 - value if vertical else ATLAS / 2 + value
    return round(pixel * scale, 3)


def node_name(title: str) -> str:
    for prefix in ("TP · ", "Boss · "):
        if title.startswith(prefix):
            return title[len(prefix):].strip()
    return title.strip()


def is_farm_line(line: dict) -> bool:
    """A line that farms: marked for it, clearing at least one point, and starting from a teleport."""
    waypoints = line.get("waypoints") or []
    return ((line.get("farm_profile") or {}).get("purpose") == "shiny" and len(waypoints) >= 2
            and any(p.get("farm_seconds") for p in waypoints) and bool(waypoints[0].get("departure_ref")))


def convert_line(line: dict, map_id: str, scale: float, origin_radius: float) -> dict:
    points = []
    for index, waypoint in enumerate(line["waypoints"]):
        x, y = metres(waypoint["x"], scale, False), metres(waypoint["y"], scale, True)
        if not (0 <= x < ATLAS * scale and 0 <= y < ATLAS * scale):
            raise ValueError(f"{line['name']}: point {index} lies outside the atlas")
        point = {"x": x, "y": y}
        altitude = waypoint.get("farm_altitude_m")
        if altitude is not None:
            if isinstance(altitude, bool) or not math.isfinite(altitude):
                raise ValueError(f"{line['name']}: point {index} has an invalid height")
            point["altitude"] = round(float(altitude), 1)
        if index == 0:
            # The start is where the teleport lands. The entrance is the node itself.
            point.update(kind="takeoff", radius=origin_radius, layer=0, travel="ground",
                         teleport={"x": x, "y": y})
            if (waypoint.get("departure_ref") or {}).get("kind") == "boss":
                point.update(bossName=node_name(waypoint.get("name", "")), bossLocale="zh-CN")
        else:
            point.update(kind="stop" if waypoint.get("farm_seconds") else "pass", radius=3, layer=0, travel="air")
        points.append(point)
    return {"id": "", "name": line["name"], "mapId": map_id, "mapVersion": "1", "revision": 1, "loop": False,
            "flight": True, "purpose": "farm_shiny", "points": points, "fences": [], "roads": []}


def file_name(line: dict) -> str:
    """A stable name from the line's own identifier. Identifiers are not copied, names are not files."""
    return "farm-" + hashlib.sha256(line["id"].encode("utf-8")).hexdigest()[:10] + ".json"


def convert(store: dict, origin_radius: float, scales: dict[str, float]) -> dict[str, bytes]:
    files = {}
    for earlier_map, entry in store["maps"].items():
        if earlier_map not in MAPS:
            continue
        routes = entry["routes"]
        map_id, default_scale = MAPS[earlier_map]
        for line in (routes.values() if isinstance(routes, dict) else routes):
            if not is_farm_line(line):
                continue
            name = file_name(line)
            if name in files:
                raise ValueError(f"Line {line['id']} appears twice")
            files[name] = encode(convert_line(line, map_id, scales.get(earlier_map, default_scale), origin_radius))
    return files


def main() -> int:
    cli = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    cli.add_argument("--source", type=Path, required=True, help="The earlier patrol_routes.json")
    cli.add_argument("--target", type=Path,
                     default=Path(os.environ.get("LOCALAPPDATA", "")) / "APAP-NEXT" / "routes",
                     help="Destination routes directory (default: the APAP NEXT data directory)")
    cli.add_argument("--origin-radius", type=float, default=45.0,
                     help="How far from the teleport node the start may lie, in metres (default: 45)")
    cli.add_argument("--meters-per-pixel", type=float,
                     help="Atlas scale overriding the default of every map (the default of APAP NEXT is 0.256348)")
    cli.add_argument("--overwrite", action="store_true", help="Replace files of an earlier import")
    cli.add_argument("--verify", action="store_true", help="Read only. Compare expected file hashes.")
    cli.add_argument("--mark", action="store_true",
                    help="Only add the farm purpose to lines of an earlier import. Nothing else in them changes.")
    args = cli.parse_args()
    try:
        if not args.target:
            raise ValueError("--target is required when LOCALAPPDATA is not set")
        if not 0.5 <= args.origin_radius <= 60:
            raise ValueError("--origin-radius must be between 0.5 and 60 metres")
        scales = {name: args.meters_per_pixel for name in MAPS} if args.meters_per_pixel else {}
        files = convert(read(args.source), args.origin_radius, scales)
        if not files:
            raise ValueError("No farm line was found in the source")
        if not args.verify:
            args.target.mkdir(parents=True, exist_ok=True)
        for name, content in files.items():
            dest = args.target / name
            if args.mark:
                if not dest.exists():
                    print(f"Absent {name}")
                    continue
                stored = json.loads(dest.read_bytes())
                if stored.get("purpose") == "farm_shiny":
                    continue
                stored["purpose"] = "farm_shiny"
                dest.write_bytes(json.dumps(stored, ensure_ascii=False, indent=2, allow_nan=False).encode("utf-8"))
                print(f"Marked {name} as a farm line")
                continue
            if not args.verify:
                if dest.exists():
                    if not args.overwrite:
                        print(f"Kept existing {name} (use --overwrite to replace it)")
                        continue
                    dest.unlink()
                dest.write_bytes(content)
            if hashlib.sha256(dest.read_bytes()).digest() != hashlib.sha256(content).digest():
                raise ValueError(f"Verification failed for {name}")
            route = json.loads(content)
            start = route["points"][0]
            print(f"{name}: {route['name']} · {len(route['points']) - 1} points · "
                  f"{sum(p['kind'] == 'stop' for p in route['points'])} cleared · "
                  f"teleport {start.get('bossName') or 'node'}")
        print(f"Verified {len(files)} lines")
        return 0
    except (OSError, KeyError, IndexError, TypeError, ValueError) as exc:
        print(f"Import failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
