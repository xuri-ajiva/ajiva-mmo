"""Makes props.obj, props.mtl and palette.png: `python make_props.py` in this folder.

All meshes share one material. Each face takes its colour from a swatch of the palette, so a mesh has many colours in one
draw. Metres, y up; the bow of a boat points along +x. y = 0 is where players are, and the water is at y = -0.3."""
import math
import struct
import zlib

COLOURS = {
    "hull_red": "b5432f", "hull_white": "e9ecec", "hull_navy": "21385e", "deck": "c9b083", "wood": "7a5636", "dark": "2a2d31",
    "steel": "8d979e", "glass": "3f6f86", "skin": "d9a27c", "shirt": "e0762f", "trousers": "34465c", "hat": "e8d79a",
    "leaf": "3f7a35", "leaf_light": "5e9a3e", "wall": "e6dcc6", "roof": "a8452f", "door": "3c5f73", "yellow": "e8b52b",
    "rock": "6d6a63", "coral": "c9605f", "rust": "8a4a2b", "sail": "f3f0e4", "flag": "d33a3a", "sand": "d8c493",
}
SWATCH, COLUMNS = 16, 8
SIDE = SWATCH * COLUMNS
NAMES = list(COLOURS)


def uv(colour):
    index = NAMES.index(colour)
    return ((index % COLUMNS + 0.5) / COLUMNS, 1 - (index // COLUMNS + 0.5) / COLUMNS)


def cross(a, b): return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])
def sub(a, b): return tuple(x - y for x, y in zip(a, b))
def dot(a, b): return sum(x * y for x, y in zip(a, b))


class Mesh:
    def __init__(self, name):
        self.name, self.faces = name, []

    def face(self, points, colour, inside=None):
        """Counter-clockwise seen from outside; given a point inside, it is turned round if it has to be."""
        normal = cross(sub(points[1], points[0]), sub(points[2], points[0]))
        if inside is not None and dot(normal, sub(points[0], inside)) < 0:
            points, normal = points[::-1], tuple(-x for x in normal)
        length = math.sqrt(dot(normal, normal))
        if length < 1e-9: return self
        self.faces.append((points, tuple(x / length for x in normal), colour))
        return self

    def hull(self, bottom, top, colour, top_colour=None, bottom_colour=None):
        """Between two outlines of as many points."""
        count = len(bottom)
        inside = tuple(sum(p[i] for p in bottom + top) / (2 * count) for i in range(3))
        for i in range(count):
            j = (i + 1) % count
            quad = [bottom[i], bottom[j], top[j], top[i]]
            quad = [p for k, p in enumerate(quad) if p != quad[k - 1]]
            if len(quad) >= 3: self.face(quad, colour, inside)
        self.face(top, top_colour or colour, inside)
        self.face(bottom, bottom_colour or colour, inside)
        return self

    def box(self, middle, size, colour, top=None):
        (x, y, z), (a, b, c) = middle, (s / 2 for s in size)
        ring = lambda h: [(x - a, h, z - c), (x + a, h, z - c), (x + a, h, z + c), (x - a, h, z + c)]
        return self.hull(ring(y - b), ring(y + b), colour, top)

    def tube(self, foot, head, radius, colour, sides=8, head_radius=None):
        """Upright, or leaning by the difference of its ends."""
        ring = lambda p, r: [(p[0] + r * math.cos(math.tau * i / sides), p[1], p[2] + r * math.sin(math.tau * i / sides)) for i in range(sides)]
        return self.hull(ring(foot, radius), ring(head, radius if head_radius is None else head_radius), colour)

    def person(self, at, sits=False):
        x, y, z = at
        if not sits:
            for side in (-0.11, 0.11): self.box((x, y + 0.4, z + side), (0.18, 0.8, 0.17), "trousers")
            y += 0.8
        self.box((x, y + 0.3, z), (0.26, 0.6, 0.44), "shirt")
        for side in (-0.28, 0.28): self.box((x + 0.12, y + 0.36, z + side), (0.42, 0.13, 0.12), "skin")
        self.box((x, y + 0.74, z), (0.24, 0.26, 0.22), "skin")
        self.tube((x, y + 0.86, z), (x, y + 0.9, z), 0.26, "hat", 10)
        self.tube((x, y + 0.9, z), (x, y + 1.03, z), 0.15, "hat", 10, 0.12)
        return self

    def rod(self, at, length):
        x, y, z = at
        slope = (length * 0.75, length * 0.65)
        for i in range(4):
            a, b = i / 4, (i + 1) / 4
            self.hull([(x + slope[0] * a, y + slope[1] * a, z + s * 0.02) for s in (-1, 1)] + [(x + slope[0] * a, y + slope[1] * a + 0.04, z)],
                      [(x + slope[0] * b, y + slope[1] * b, z + s * 0.015) for s in (-1, 1)] + [(x + slope[0] * b, y + slope[1] * b + 0.03, z)], "dark")
        return self

    def boat(self, length, width, height, hull, deck, keel="dark"):
        """An outline with a pointed bow, wider at the top."""
        def outline(scale, y, bow):
            a, b = length / 2, width / 2 * scale
            half = [(-a, b), (a * 0.25, b), (a * 0.65, b * 0.72), (a * 0.9 + bow, b * 0.2)]
            return [(px, y, pz) for px, pz in half] + [(px, y, -pz) for px, pz in half[::-1]]
        water = -0.3
        self.hull(outline(0.62, water - 0.35, -0.3), outline(0.85, water + 0.02, -0.1), keel)
        self.hull(outline(0.85, water + 0.02, -0.1), outline(1, water + height, length * 0.05), hull, deck)
        rim = outline(1, water + height, length * 0.05)
        for i in range(len(rim)):
            p, q = rim[i], rim[(i + 1) % len(rim)]
            inner = lambda v: (v[0] * 0.93, v[1], v[2] * 0.86)
            up = lambda v: (v[0], v[1] + 0.16, v[2])
            self.hull([p, q, inner(q), inner(p)], [up(p), up(q), up(inner(q)), up(inner(p))], hull)
        return self


def make():
    meshes = [Mesh("Cube").box((0, 0, 0), (1, 1, 1), "steel")]
    meshes.append(Mesh("Walker").person((0, 0, 0)).rod((0.3, 1.1, 0.28), 2))
    meshes.append(Mesh("Skiff").boat(4.2, 1.6, 0.5, "hull_red", "deck").box((-0.7, 0.3, 0), (0.35, 0.12, 1.2), "wood")
                  .box((0.9, 0.3, 0), (0.35, 0.12, 1.1), "wood").box((-2.2, 0.25, 0), (0.35, 0.6, 0.35), "dark")
                  .person((-0.7, 0.36, 0), sits=True).rod((-0.4, 0.7, 0.28), 2.2))
    bay = Mesh("BayBoat").boat(7, 2.4, 0.8, "hull_white", "deck", "hull_navy")
    bay.box((-0.3, 1.0, 0), (0.8, 1.0, 0.9), "hull_white", "dark").box((0.05, 1.7, 0), (0.08, 0.5, 0.9), "glass")
    bay.box((-3.6, 0.6, 0), (0.6, 1.0, 0.5), "dark").box((-1.9, 0.75, 0), (0.6, 0.5, 1.2), "sail")
    bay.person((-1.0, 0.5, 0)).rod((-0.7, 1.6, 0.28), 2.4)
    meshes.append(bay)
    big = Mesh("OffshoreBoat").boat(13, 3.6, 1.5, "hull_navy", "deck", "hull_red")
    big.box((0.4, 2.0, 0), (2.6, 1.6, 2.0), "hull_white").box((1.0, 2.35, 0), (1.5, 0.6, 2.04), "glass")
    for x in (-0.8, 1.6):
        for z in (-0.95, 0.95): big.tube((x, 2.8, z), (x, 3.7, z), 0.05, "steel", 6)
    big.box((0.4, 3.75, 0), (3.2, 0.12, 2.3), "sail").tube((0.4, 3.8, 0), (0.4, 5.4, 0), 0.04, "steel", 6)
    for z in (-0.9, -0.3, 0.3, 0.9): big.box((-6.8, 1.2, z), (0.8, 1.3, 0.42), "dark")
    big.person((-2.4, 1.2, 0)).rod((-2.1, 2.3, 0.28), 2.6)
    meshes.append(big)

    house = Mesh("FishHouse").box((0, 0.15, 0), (11, 0.3, 9), "wood").box((0, 2.0, 0), (8, 3.6, 6), "wall")
    house.hull([(-4.6, 3.8, -3.8), (4.6, 3.8, -3.8), (4.6, 3.8, 3.8), (-4.6, 3.8, 3.8)],
               [(-4.6, 6.2, 0), (4.6, 6.2, 0), (4.6, 6.2, 0), (-4.6, 6.2, 0)], "roof")
    house.box((4.02, 1.4, 0), (0.1, 2.2, 1.4), "door").box((4.9, 3.0, 0), (1.8, 0.12, 5), "roof")
    for z in (-2.1, 2.1): house.box((4.02, 2.1, z), (0.1, 1.0, 1.2), "glass").tube((5.5, 0.3, z), (5.5, 3, z), 0.08, "wood", 6)
    house.box((4.1, 4.4, 0), (0.15, 0.9, 3.4), "hull_navy")
    for x, z in ((5, -3.6), (4.4, -3.9), (5, 3.7)): house.box((x, 0.65, z), (0.7, 0.7, 0.7), "deck")
    house.tube((-3.4, 3.8, 3.2), (-3.4, 9, 3.2), 0.06, "steel", 6).box((-2.7, 8.6, 3.2), (1.4, 0.8, 0.04), "flag")
    meshes.append(house)

    palm = Mesh("Palm")
    spine = [(0, 0, 0), (0.25, 2, 0), (0.7, 4, 0), (1.35, 5.8, 0)]
    for i in range(3): palm.tube(spine[i], spine[i + 1], 0.2 - i * 0.04, "wood", 7, 0.16 - i * 0.04)
    for i in range(8):
        angle = math.tau * i / 8 + 0.2
        out = (math.cos(angle), math.sin(angle))
        side = (-out[1], out[0])
        at = lambda r, y, w: (1.35 + out[0] * r + side[0] * w, 5.8 + y, out[1] * r + side[1] * w)
        colour = "leaf" if i % 2 else "leaf_light"
        for (r0, y0, w0), (r1, y1, w1) in (((0, 0, 0.12), (1.3, 0.35, 0.42)), ((1.3, 0.35, 0.42), (2.8, -0.7, 0.05))):
            palm.hull([at(r0, y0, -w0), at(r0, y0, w0), at(r1, y1, w1), at(r1, y1, -w1)],
                      [at(r0, y0 + 0.05, -w0), at(r0, y0 + 0.05, w0), at(r1, y1 + 0.05, w1), at(r1, y1 + 0.05, -w1)], colour)
    meshes.append(palm)

    bush = Mesh("Bush")
    for x, z, r, colour in ((0, 0, 0.8, "leaf"), (0.7, 0.3, 0.55, "leaf_light"), (-0.5, 0.5, 0.5, "leaf_light")):
        bush.tube((x, 0, z), (x, r * 0.7, z), r * 0.8, colour, 7, r).tube((x, r * 0.7, z), (x, r * 1.4, z), r, colour, 7, r * 0.35)
    meshes.append(bush)

    buoy = Mesh("Buoy").tube((0, -0.6, 0), (0, 0.2, 0), 0.7, "yellow", 12).tube((0, 0.2, 0), (0, 2, 0), 0.35, "yellow", 8, 0.1)
    meshes.append(buoy.box((0, 2.2, 0), (0.3, 0.3, 0.3), "flag"))

    reef = Mesh("Reef")
    for x, z, r, h in ((0, 0, 2.2, 0.5), (3.2, 1.4, 1.5, 0.2), (-2.6, 2.4, 1.7, 0.35), (1, -3.2, 1.4, 0.15), (-3, -2, 1, 0.1)):
        reef.tube((x, -1.5, z), (x + 0.2, -0.3 + h, z), r, "rock", 8, r * 0.55)
        reef.tube((x + r * 0.7, -1.2, z), (x + r * 0.8, -0.28 + h * 0.5, z), 0.5, "coral", 6, 0.25)
    meshes.append(reef)

    wreck = Mesh("Wreck").hull([(-5, -1.5, -1.2), (3, -1.5, -1.4), (6, -1.2, 0.2), (3, -1.5, 1.4), (-5, -1.5, 1.2)],
                               [(-5, 0.9, -1.6), (3, 0.1, -1.9), (7, 0.2, 0.2), (3, 0.1, 1.5), (-5, 0.9, 1.4)], "rust", "wood")
    wreck.box((-3, 1.5, 0), (2, 1.6, 1.8), "rust").tube((1, 0, 0), (2.4, 5, 0.6), 0.12, "wood", 6)
    meshes.append(wreck)

    rig = Mesh("Rig")
    for x in (-7, 7):
        for z in (-7, 7):
            rig.tube((x, -3, z), (x * 0.8, 9, z * 0.8), 0.6, "yellow", 8)
    rig.box((0, 9.4, 0), (15, 0.8, 15), "steel").box((-3.5, 11.6, 0), (6, 3.6, 10), "hull_white").box((3.5, 10.8, -4), (4, 2, 4), "rust")
    rig.hull([(1.5, 9.8, 1.5), (6, 9.8, 1.5), (6, 9.8, 6), (1.5, 9.8, 6)], [(3.4, 24, 3.4), (4.1, 24, 3.4), (4.1, 24, 4.1), (3.4, 24, 4.1)], "flag")
    meshes.append(rig)
    return meshes


def write(meshes):
    lines = ["# Generated by make_props.py.", "mtllib props.mtl"]
    corner, normal_count = 0, 0
    for mesh in meshes:
        lines += [f"o {mesh.name}", "usemtl Palette"]
        for points, normal, colour in mesh.faces:
            u, v = uv(colour)
            lines += [f"v {x:.4g} {y:.4g} {z:.4g}" for x, y, z in points]
            lines += [f"vt {u:.6g} {v:.6g}"] * len(points)
            lines.append("vn " + " ".join(f"{n + 0:.4g}" for n in normal))
            normal_count += 1
            lines.append("f " + " ".join(f"{corner + i + 1}/{corner + i + 1}/{normal_count}" for i in range(len(points))))
            corner += len(points)
    with open("props.obj", "w", newline="\n") as file: file.write("\n".join(lines) + "\n")
    with open("props.mtl", "w", newline="\n") as file: file.write("newmtl Palette\nKd 1 1 1\nNs 24\nd 1\nmap_Kd palette.png\n")

    rows = []
    for y in range(SIDE):
        row = b"\0"
        for x in range(SIDE):
            index = y // SWATCH * COLUMNS + x // SWATCH
            row += bytes.fromhex(COLOURS[NAMES[index]] if index < len(NAMES) else "808080")
        rows.append(row)
    chunk = lambda kind, data: struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    with open("palette.png", "wb") as file:
        file.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", SIDE, SIDE, 8, 2, 0, 0, 0)) +
                   chunk(b"IDAT", zlib.compress(b"".join(rows), 9)) + chunk(b"IEND", b""))


if __name__ == "__main__":
    write(make())
