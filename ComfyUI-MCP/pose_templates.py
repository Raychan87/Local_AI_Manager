"""Selbst gezeichnete OpenPose-Skelette (COCO-18, Farben wie controlnet_aux) fuer enge Szenen zu zweit, ohne
Pose-Erkennung. Die Punkte sind Anteile eines 16:9-Bildes; andere Formate bekommen dieselbe Gruppe gleichmaessig
skaliert, mittig und unten buendig."""
import math

from PIL import Image, ImageDraw

LIMBS = [(2, 3), (2, 6), (3, 4), (4, 5), (6, 7), (7, 8), (2, 9), (9, 10), (10, 11), (2, 12), (12, 13), (13, 14),
         (2, 1), (1, 15), (15, 17), (1, 16), (16, 18), (3, 17), (6, 18)]
COLORS = [(255, 0, 0), (255, 85, 0), (255, 170, 0), (255, 255, 0), (170, 255, 0), (85, 255, 0), (0, 255, 0),
          (0, 255, 85), (0, 255, 170), (0, 255, 255), (0, 170, 255), (0, 85, 255), (0, 0, 255), (85, 0, 255),
          (170, 0, 255), (255, 0, 255), (255, 0, 170), (255, 0, 85)]
BASE_WIDTH, BASE_HEIGHT = 1344, 768
GROUP_WIDTH = 700   # so breit (in 16:9-Pixeln) muss das Bild mindestens sein, damit beide Personen hineinpassen


def _person(head, neck, shoulder_width, arms, face_turn=0.0, scale=1.5):
    """18 Punkte eines Oberkoerpers: head = Nase, neck = Hals, arms = re/rw/le/lw (Ellbogen, Handgelenke)."""
    hx, hy = head
    nx, ny = neck
    half = shoulder_width / 2
    e = 0.012 * scale
    points = [None] * 18
    points[0], points[1] = head, neck
    points[2], points[5] = (nx - half, ny + 0.02), (nx + half, ny + 0.02)
    points[3], points[4], points[6], points[7] = arms["re"], arms["rw"], arms["le"], arms["lw"]
    points[14], points[15] = (hx - e + face_turn, hy - 0.025 * scale), (hx + e + face_turn, hy - 0.025 * scale)
    points[16] = (hx - 3.2 * e + face_turn * 0.5, hy - 0.012 * scale)
    points[17] = (hx + 3.2 * e + face_turn * 0.5, hy - 0.012 * scale)
    return points


def _kiss():
    """Wangenkuss: links neigt den Kopf, rechts kuesst und streicht die Haare weg."""
    return [_person((0.440, 0.330), (0.415, 0.520), 0.17, face_turn=0.01,
                    arms={"re": (0.30, 0.70), "rw": (0.34, 0.88), "le": (0.50, 0.70), "lw": (0.47, 0.88)}),
            _person((0.535, 0.345), (0.585, 0.530), 0.17, face_turn=-0.01,
                    arms={"re": (0.70, 0.70), "rw": (0.73, 0.88), "le": (0.64, 0.52), "lw": (0.485, 0.41)})]


def _cuddle():
    """Umarmen/Kuscheln."""
    return [_person((0.455, 0.330), (0.430, 0.510), 0.19,
                    arms={"re": (0.58, 0.60), "rw": (0.64, 0.75), "le": (0.55, 0.62), "lw": (0.60, 0.80)}),
            _person((0.540, 0.380), (0.565, 0.560), 0.19, face_turn=-0.01,
                    arms={"re": (0.42, 0.70), "rw": (0.45, 0.82), "le": (0.70, 0.66), "lw": (0.60, 0.84)})]


POSES = {"kiss": _kiss, "cuddle": _cuddle}


def draw_pose(name, width, height):
    """Skelettbild der Vorlage in der Groesse width x height (schwarzer Hintergrund)."""
    img = Image.new("RGB", (BASE_WIDTH, BASE_HEIGHT), (0, 0, 0))
    d = ImageDraw.Draw(img)
    r = 4 * BASE_WIDTH / 512.0
    for person in POSES[name]():
        for i, (a, b) in enumerate(LIMBS):
            if person[a - 1] is None or person[b - 1] is None:   # Beine fehlen im Oberkoerper
                continue
            xa, ya = person[a - 1][0] * BASE_WIDTH, person[a - 1][1] * BASE_HEIGHT
            xb, yb = person[b - 1][0] * BASE_WIDTH, person[b - 1][1] * BASE_HEIGHT
            color = tuple(int(c * 0.6) for c in COLORS[i % 18])
            angle = math.atan2(yb - ya, xb - xa)
            nx, ny = -math.sin(angle) * r, math.cos(angle) * r
            d.polygon([(xa + nx, ya + ny), (xb + nx, yb + ny), (xb - nx, yb - ny), (xa - nx, ya - ny)], fill=color)
            d.ellipse([xa - r, ya - r, xa + r, ya + r], fill=color)
            d.ellipse([xb - r, yb - r, xb + r, yb + r], fill=color)
        for i, point in enumerate(person):
            if point is None:
                continue
            x, y = point[0] * BASE_WIDTH, point[1] * BASE_HEIGHT
            d.ellipse([x - r, y - r, x + r, y + r], fill=COLORS[i % 18])
    scale = min(height / BASE_HEIGHT, width / GROUP_WIDTH)
    w, h = round(BASE_WIDTH * scale), round(BASE_HEIGHT * scale)
    canvas = Image.new("RGB", (width, height), (0, 0, 0))
    canvas.paste(img if (w, h) == img.size else img.resize((w, h)), ((width - w) // 2, height - h))
    return canvas
