"""Generates the OrientOne brand artwork (vector) from one geometry definition.

The OF mark: a red wire-frame globe (the "O") and a red italic F whose stem curves around the globe.
The same globe maths is used by the app's animated logo (src/Orient.Mobile/Controls/BrandLogoDrawable.cs),
so the static icons and the spinning logo match.

Run:  python tools/generate_brand.py
Outputs (overwritten):
  src/Orient.Mobile/Resources/Images/orientone_logo.svg   full mark, transparent background
  src/Orient.Mobile/Resources/AppIcon/appicon.svg         adaptive-icon background (white)
  src/Orient.Mobile/Resources/AppIcon/appiconfg.svg       adaptive-icon foreground (mark in the safe zone)
  src/Orient.Mobile/Resources/Splash/splash.svg           Android launch splash (mark, sized for the round mask)
  src/Orient.Admin/wwwroot/img/orientone-logo.svg         portal logo
  src/Orient.Admin/wwwroot/img/favicon.svg                portal favicon (globe only)
"""
import math, os

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# --- Geometry in the 640 x 442 design frame (traced from the supplied logo) ------------------------
GLOBE_CX, GLOBE_CY, GLOBE_R = 232.0, 246.0, 166.0
TILT_DEG = 24.0     # north pole tipped towards the viewer
ROLL_DEG = 26.0     # axis leaning to the right
STEP_DEG = 15.0     # lattice spacing (meridians and parallels)
SAMPLES = 64        # points per curve
# F outline (clockwise). Last segment is the cubic curve of the stem that hugs the globe.
F_POINTS = [(392, 84), (626, 84), (612, 148), (462, 148), (452, 210), (576, 210), (564, 272), (442, 272), (420, 398), (338, 398)]
F_CURVE = ((416, 335), (436, 175), (392, 84))
VIEWBOX = (56, 70, 580, 352)   # tight box around globe + F

RED_FRONT, RED_FRONT_EDGE, RED_BACK = '#E8372E', '#7E0E0E', '#8A1A16'


def project(lat, lon, phase):
    """Unit-sphere point (lat, lon in degrees) after spin (phase), tilt and roll -> (x, y, z), y up, z to viewer."""
    la, lo = math.radians(lat), math.radians(lon + phase)
    x, y, z = math.cos(la) * math.sin(lo), math.sin(la), math.cos(la) * math.cos(lo)
    t = math.radians(TILT_DEG)
    y, z = y * math.cos(t) - z * math.sin(t), y * math.sin(t) + z * math.cos(t)
    r = math.radians(ROLL_DEG)
    x, y = x * math.cos(r) + y * math.sin(r), -x * math.sin(r) + y * math.cos(r)
    return x, y, z


def curves(phase):
    """Yields lists of (x, y, z) for every meridian and parallel."""
    n = int(360 / STEP_DEG)
    for i in range(n):
        lon = i * STEP_DEG
        yield [project(-90 + 180 * k / SAMPLES, lon, phase) for k in range(SAMPLES + 1)]
    lat = -90 + STEP_DEG
    while lat < 90 - 1e-6:
        yield [project(lat, 360 * k / SAMPLES, phase) for k in range(SAMPLES + 1)]
        lat += STEP_DEG


def runs(phase, front):
    """Polylines (screen coords) of the visible (front=True) or hidden lattice parts."""
    out = []
    for pts in curves(phase):
        cur = []
        for (x, y, z) in pts:
            if (z > 0) == front:
                cur.append((GLOBE_CX + GLOBE_R * x, GLOBE_CY - GLOBE_R * y))
            elif cur:
                if len(cur) > 1: out.append(cur)
                cur = []
        if len(cur) > 1: out.append(cur)
    return out


def d(poly):
    return 'M' + ' L'.join(f'{x:.1f},{y:.1f}' for x, y in poly)


def defs():
    return f'''<defs>
  <radialGradient id="sphere" cx="0.38" cy="0.34" r="0.75">
    <stop offset="0" stop-color="#5C1010"/><stop offset="0.55" stop-color="#260505"/><stop offset="1" stop-color="#080101"/>
  </radialGradient>
  <radialGradient id="shine" cx="0.32" cy="0.26" r="0.42">
    <stop offset="0" stop-color="#FFFFFF" stop-opacity="0.30"/><stop offset="1" stop-color="#FFFFFF" stop-opacity="0"/>
  </radialGradient>
  <clipPath id="gclip"><circle cx="{GLOBE_CX}" cy="{GLOBE_CY}" r="{GLOBE_R}"/></clipPath>
  <linearGradient id="fgrad" x1="0" y1="0" x2="0.35" y2="1">
    <stop offset="0" stop-color="#F25A4C"/><stop offset="0.45" stop-color="#D9271F"/><stop offset="1" stop-color="#A3121A"/>
  </linearGradient>
</defs>'''


def globe(phase=8.0):
    w = GLOBE_R * 0.030
    back = ''.join(f'<path d="{d(p)}"/>' for p in runs(phase, False))
    front = ''.join(f'<path d="{d(p)}"/>' for p in runs(phase, True))
    return (f'<circle cx="{GLOBE_CX}" cy="{GLOBE_CY}" r="{GLOBE_R}" fill="url(#sphere)"/>'
            f'<g clip-path="url(#gclip)">'
            f'<g fill="none" stroke="{RED_BACK}" stroke-opacity="0.30" stroke-width="{w*0.6:.2f}" stroke-linecap="round" stroke-linejoin="round">{back}</g>'
            f'<g fill="none" stroke="{RED_FRONT_EDGE}" stroke-width="{w*1.6:.2f}" stroke-linecap="round" stroke-linejoin="round">{front}</g>'
            f'<g fill="none" stroke="{RED_FRONT}" stroke-width="{w:.2f}" stroke-linecap="round" stroke-linejoin="round">{front}</g></g>'
            f'<circle cx="{GLOBE_CX}" cy="{GLOBE_CY}" r="{GLOBE_R - w*0.4:.1f}" fill="none" stroke="{RED_FRONT}" stroke-width="{w*0.9:.2f}"/>'
            f'<circle cx="{GLOBE_CX}" cy="{GLOBE_CY}" r="{GLOBE_R}" fill="url(#shine)"/>')


def letter_f():
    p = 'M' + ' L'.join(f'{x},{y}' for x, y in F_POINTS)
    (c1, c2, e) = F_CURVE
    p += f' C{c1[0]},{c1[1]} {c2[0]},{c2[1]} {e[0]},{e[1]} Z'
    return f'<path d="{p}" fill="url(#fgrad)" stroke="#8C1015" stroke-width="2.5" stroke-linejoin="round"/>'


def mark(transform=''):
    g = f'<g transform="{transform}">' if transform else '<g>'
    return g + globe() + letter_f() + '</g>'


def svg(w, h, body, viewbox=None):
    vb = viewbox or f'0 0 {w} {h}'
    return f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="{vb}">{defs()}{body}</svg>\n'


def fit(box_w, box_h, scale_of_box):
    """Transform placing the VIEWBOX content centred in a box at the given fraction of its size."""
    vx, vy, vw, vh = VIEWBOX
    s = min(box_w * scale_of_box / vw, box_h * scale_of_box / vh)
    tx = (box_w - vw * s) / 2 - vx * s
    ty = (box_h - vh * s) / 2 - vy * s
    return f'translate({tx:.2f} {ty:.2f}) scale({s:.4f})'


def write(rel, text):
    path = os.path.join(ROOT, rel)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        f.write(text)
    print('wrote', rel)


if __name__ == '__main__':
    vx, vy, vw, vh = VIEWBOX
    full = svg(vw, vh, mark(), f'{vx} {vy} {vw} {vh}')
    write('src/Orient.Mobile/Resources/Images/orientone_logo.svg', full)
    write('src/Orient.Admin/wwwroot/img/orientone-logo.svg', full)
    write('src/Orient.Mobile/Resources/AppIcon/appicon.svg',
          '<svg xmlns="http://www.w3.org/2000/svg" width="456" height="456" viewBox="0 0 456 456"><rect width="456" height="456" fill="#FFFFFF"/></svg>\n')
    # Adaptive icons are masked to roughly the central 61 %: keep the mark inside 58 %.
    write('src/Orient.Mobile/Resources/AppIcon/appiconfg.svg', svg(456, 456, mark(fit(456, 456, 0.58))))
    # Android 12+ shows the splash icon inside a circle (inner ~2/3 visible).
    write('src/Orient.Mobile/Resources/Splash/splash.svg', svg(256, 256, mark(fit(256, 256, 0.62))))
    fav_r = GLOBE_R + 4
    write('src/Orient.Admin/wwwroot/img/favicon.svg',
          svg(64, 64, '<g>' + globe() + '</g>', f'{GLOBE_CX - fav_r} {GLOBE_CY - fav_r} {2 * fav_r} {2 * fav_r}'))
