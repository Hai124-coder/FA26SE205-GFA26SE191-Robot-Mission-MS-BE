#!/usr/bin/env python3
"""
build_world.py  –  Convert RMMS map JSON → Webots .wbt

Coordinate mapping (matches ReferenceCatalog.cs):
  map X (metres)  →  Webots X   (no change)
  map Y (metres)  →  Webots Z   (no change, already flipped by BE: Y = (440-PxY)/10)
  Webots Y        =  height above floor

All map coordinates are shifted by (-cx, -cz) so the origin lands in the
centre of the floor tile (Webots default for Plane/RectangleArena).

Room geometry from BE (LocationSpec):
  RectX = RoomPxX / 10          ← left edge in map metres
  RectY = (440 - RoomPxY - 160) / 10   ← bottom edge in map metres  (160px = 16 m room height)
  RectW = 14 m,  RectH = 16 m
So the room occupies map-X ∈ [RectX, RectX+14],  map-Y ∈ [RectY, RectY+16].

Corridor is a horizontal band at map-Y = corridorY = 22 m (±2 m wide in the
world so the robot can move freely).

Node positions lie just inside the room, at the edge nearest the corridor,
so edges from room nodes to their junction points are short vertical segments.
"""

import json
import sys
import argparse
import math
from pathlib import Path


def load_json(path):
    with open(path, encoding='utf-8') as f:
        return json.load(f)


ROOM_COLORS = {
    'PHARM':  '0.42 0.68 0.95',
    'WARD':   '0.52 0.82 0.60',
    'PEDS':   '0.95 0.76 0.44',
    'ICU':    '0.95 0.44 0.44',
    'CARD':   '0.86 0.40 0.66',
    'STORE':  '0.76 0.76 0.34',
    'BLOOD':  '0.90 0.34 0.34',
    'LAB':    '0.44 0.70 0.95',
    'SURG':   '0.65 0.54 0.86',
    'RESP':   '0.44 0.90 0.70',
    'WASTE':  '0.52 0.52 0.52',
    'OR':     '0.90 0.60 0.34',
    'RECOV':  '0.80 0.65 0.54',
    'ENDO':   '0.60 0.65 0.90',
    'XRAY':   '0.42 0.42 0.52',
    'OBS':    '0.95 0.64 0.80',
    'ENT':    '0.70 0.82 0.60',
    'ORTHO':  '0.60 0.75 0.78',
    'CLEAN':  '0.80 0.88 0.95',
}

ROBOTS = {
    'F2': [
        ('MED-01',   'med_01', 'F2-CS-PH'),
        ('MED-02',   'med_01', 'F2-CS-PH'),
        ('SUP-01',   'med_01', 'F2-CS-ST'),
        ('WASTE-01', 'med_01', 'F2-CS-WS'),
        ('CLEAN-01', 'med_01', 'F2-CLEAN'),
    ],
    'F3': [
        ('MED-03',   'med_01', 'F3-CS-PH'),
        ('SUP-02',   'med_01', 'F3-CS-ST'),
        ('WASTE-02', 'med_01', 'F3-CS-WS'),
        ('CLEAN-02', 'med_01', 'F3-CLEAN'),
    ],
}


def solid_box(name, tx, ty, tz, sx, sy, sz, color, bounding=True):
    bo = f'\n  boundingObject Box {{ size {sx} {sy} {sz} }}' if bounding else ''
    return f'''Solid {{
  translation {tx:.4f} {ty:.4f} {tz:.4f}
  children [
    Shape {{
      appearance PBRAppearance {{
        baseColor {color}
        roughness 0.6
        metalness 0
      }}
      geometry Box {{ size {sx:.4f} {sy:.4f} {sz:.4f} }}
    }}
  ]
  name "{name}"{bo}
}}'''


def solid_cylinder(name, tx, ty, tz, h, r, color, bounding=True):
    bo = f'\n  boundingObject Cylinder {{ height {h} radius {r} }}' if bounding else ''
    return f'''Solid {{
  translation {tx:.4f} {ty:.4f} {tz:.4f}
  children [
    Shape {{
      appearance PBRAppearance {{
        baseColor {color}
        roughness 0.9
        metalness 0
      }}
      geometry Cylinder {{ height {h} radius {r} }}
    }}
  ]
  name "{name}"{bo}
}}'''


def generate(map_data, output_path):
    floor_id  = map_data['floor']
    W         = map_data['widthM']
    H         = map_data['heightM']
    cor_y     = map_data['corridorY']   # map metres, e.g. 22
    nodes     = map_data['nodes']
    edges     = map_data['edges']
    rooms     = map_data['rooms']

    # Centre offset: shift map coords so origin = centre of floor
    cx = W / 2   # 51 for 102 m map
    cz = H / 2   # 22 for 44 m map

    # Build node lookup: id → (world_x, world_z)
    nw = {}
    for n in nodes:
        nid = n.get('id', n.get('code'))
        nw[nid] = (n['x'] - cx, n['y'] - cz)

    out = []

    # --- Header ---
    out.append('#VRML_SIM R2025a utf8\n')
    out.append('EXTERNPROTO "https://raw.githubusercontent.com/cyberbotics/webots/R2025a/projects/objects/backgrounds/protos/TexturedBackground.proto"')
    out.append('EXTERNPROTO "https://raw.githubusercontent.com/cyberbotics/webots/R2025a/projects/objects/backgrounds/protos/TexturedBackgroundLight.proto"')
    out.append('EXTERNPROTO "https://raw.githubusercontent.com/cyberbotics/webots/R2025a/projects/robots/gctronic/e-puck/protos/E-puck.proto"')
    out.append('')
    out.append(f'''WorldInfo {{
  info [ "Hospital {floor_id} – RMMS" ]
  title "{floor_id} Hospital Floor"
  basicTimeStep 16
}}''')

    # straight top-down view, centered on map
    out.append(f'''Viewpoint {{
  orientation 1 0 0 -1.5708
  position 0 130 0
}}''')

    out.append('TexturedBackground { texture "empty_office" }')
    out.append('TexturedBackgroundLight { castShadows TRUE }')

    # --- Main floor ---
    out.append(solid_box('main_floor', 0, 0, 0, W, 0.01, H,
                         '0.86 0.86 0.86', bounding=True))

    # --- Corridor strip (slightly raised, lighter colour) ---
    cor_z_w = cor_y - cz   # world Z of corridor centre-line
    out.append(solid_box('corridor', 0, 0.011, cor_z_w,
                         W, 0.01, 4.0,
                         '0.78 0.82 0.86', bounding=False))

    # --- Rooms ---
    # Each room from BE:
    #   room['x'] = RectX = RoomPxX/10   (left edge in map metres)
    #   room['y'] = RectY = (440-RoomPxY-160)/10  (bottom edge in map metres)
    #   room['width']  = 14 m
    #   room['height'] = 16 m
    #
    # In Webots world coords:
    #   left edge:   room['x'] - cx
    #   bottom edge: room['y'] - cz
    #   centre X:    left + 14/2
    #   centre Z:    bottom + 16/2
    #
    # Walls: 4 thin boxes forming a U-shape open toward the corridor.
    # The open side (door gap) faces the corridor (Z = cor_z_w).

    WH  = 2.5    # wall height
    WT  = 0.15   # wall thickness
    DW  = 2.0    # door width
    FH  = 0.015  # room-floor raise

    for room in rooms:
        rid   = room['id']
        key   = rid.split('-')[-1]
        col   = ROOM_COLORS.get(key, '0.90 0.90 0.90')
        col_d = col  # door-side wall same colour

        # room bounds in world coords
        rl = room['x'] - cx           # left  X
        rb = room['y'] - cz           # bottom Z (south edge)
        rw = room['width']            # 14 m
        rh = room['height']           # 16 m
        rcx = rl + rw / 2
        rcz = rb + rh / 2

        # determine which Z-face opens toward corridor
        # top-row rooms: cor_z_w < rb  → door on south face (z = rb)
        # bottom-row rooms: cor_z_w > rb+rh → door on north face (z = rb+rh)
        top_row = (cor_z_w < rb)

        # slightly raised room floor
        out.append(solid_box(f'rf_{rid}', rcx, FH, rcz,
                             rw - WT, 0.01, rh - WT, '0.96 0.96 0.96', bounding=False))

        # left wall  (full height, full depth)
        out.append(solid_box(f'wL_{rid}', rl, WH/2, rcz,
                             WT, WH, rh, col))

        # right wall
        out.append(solid_box(f'wR_{rid}', rl + rw, WH/2, rcz,
                             WT, WH, rh, col))

        # back wall (closed, away from corridor)
        bw_z = rb if not top_row else rb + rh
        out.append(solid_box(f'wBack_{rid}', rcx, WH/2, bw_z,
                             rw, WH, WT, col))

        # front wall (toward corridor) = two segments with door gap
        fw_z = rb + rh if not top_row else rb
        seg  = (rw - DW) / 2
        out.append(solid_box(f'wFL_{rid}', rl + seg/2, WH/2, fw_z,
                             seg, WH, WT, col))
        out.append(solid_box(f'wFR_{rid}', rl + seg + DW + seg/2, WH/2, fw_z,
                             seg, WH, WT, col))

        # colour band above door as room label marker
        out.append(solid_box(f'sign_{rid}', rcx, WH + 0.08, fw_z,
                             DW, 0.16, WT + 0.02, col, bounding=False))

    # --- Navigation nodes ---
    for n in nodes:
        nid   = n.get('id', n.get('code'))
        wx, wz = nw[nid]
        ntype = n.get('type', 'stop').lower()

        if ntype == 'charger':
            col = '0.20 0.45 0.90'
            r   = 0.6
        elif ntype == 'waypoint':
            col = '0.55 0.55 0.60'
            r   = 0.3
        else:
            col = '0.88 0.28 0.28'
            r   = 0.45

        out.append(solid_cylinder(nid, wx, 0.06, wz, 0.10, r, col))

    # --- Navigation edges ---
    for e in edges:
        fc, tc = e['from'], e['to']
        if fc not in nw or tc not in nw:
            continue
        fx, fz = nw[fc]
        tx, tz = nw[tc]
        mx = (fx + tx) / 2
        mz = (fz + tz) / 2
        dx, dz   = tx - fx, tz - fz
        length   = max(math.hypot(dx, dz), 0.01)
        angle    = math.atan2(dx, dz)

        # loop edges (top room ↔ bottom room) = yellow; corridor/branch = dark gray
        f_room = not (fc.startswith('J:') or any(x in fc for x in ['COR','WP','CS','CLEAN']))
        t_room = not (tc.startswith('J:') or any(x in tc for x in ['COR','WP','CS','CLEAN']))
        edge_col = '0.95 0.80 0.10' if (f_room and t_room) else '0.35 0.35 0.42'

        out.append(f'''Solid {{
  translation {mx:.4f} 0.015 {mz:.4f}
  rotation 0 1 0 {angle:.5f}
  children [
    Shape {{
      appearance PBRAppearance {{
        baseColor {edge_col}
        roughness 0.9
        metalness 0
      }}
      geometry Box {{ size 0.2 0.015 {length:.4f} }}
    }}
  ]
  name "e_{fc}_{tc}"
}}''')

    # --- Robots (E-puck) placed at their home charger node ---
    for robot_name, ctrl, home in ROBOTS.get(floor_id, []):
        rx, rz = nw.get(home, (0, 0))
        out.append(f'''E-puck {{
  translation {rx:.4f} 0.0 {rz:.4f}
  rotation 0 1 0 0
  name "{robot_name}"
  controller "{ctrl}"
  customData "{{\\"command\\":\\"IDLE\\"}}"
  turretSlot [
    GPS {{ }}
    Compass {{ }}
  ]
}}''')

    with open(output_path, 'w', encoding='utf-8') as f:
        f.write('\n'.join(out) + '\n')

    return len(nodes), len(edges), len(rooms)


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--input',  required=True)
    p.add_argument('--output', required=True)
    args = p.parse_args()

    inp = Path(args.input)
    out = Path(args.output)
    if not inp.exists():
        print(f'Error: {inp} not found'); return 1

    out.parent.mkdir(parents=True, exist_ok=True)
    data = load_json(inp)
    n, e, r = generate(data, out)
    print(f'OK  {out}  –  {n} nodes  {e} edges  {r} rooms  ({data["widthM"]}m × {data["heightM"]}m)')
    return 0

if __name__ == '__main__':
    sys.exit(main())
