from pathlib import Path
import math
import sys
from PIL import Image, ImageDraw

PALETTES = {
    "agree": ("#35b890", "#156e59", "#f0fff8", "#e7fbf4"),
    "laugh": ("#ffbe54", "#824f14", "#432d1d", "#fff4df"),
    "question": ("#8579ed", "#4b439d", "#fcfaff", "#f1eeff"),
}

def draw(alias, size, angle=None):
    fill, rim, ink, light = PALETTES[alias]
    sticker = angle is None
    bg = (0, 0, 0, 0) if sticker else light
    image = Image.new("RGBA", (1024, 1024), bg)
    d = ImageDraw.Draw(image)
    wave = 0 if sticker else int(math.sin(angle) * 28)
    stretch = 0 if sticker else int(math.sin(angle + 0.6) * 19)
    cx, cy = 512, 520 + wave
    q = 321 + stretch
    d.ellipse((cx-q+7, cy-q+26, cx+q+7, cy+q+26), fill=rim)
    d.ellipse((cx-q, cy-q, cx+q, cy+q), fill=fill, outline="#ffffff", width=19)
    d.arc((cx-q+36, cy-q+34, cx+q-38, cy+q-38), 202, 294, fill="#ffffff", width=14)

    def xy(x, y):
        return (cx + x, cy + y)

    def stroke(points, color, width=48):
        points = [xy(x, y) for x, y in points]
        d.line(points, fill=color, width=width, joint="curve")
        for x, y in points:
            r = width // 2
            d.ellipse((x-r, y-r, x+r, y+r), fill=color)

    if alias == "agree":
        stroke([(-157, 2), (-48, 113), (160, -103)], ink, 65)
    elif alias == "laugh":
        stroke([(-168,-58),(-120,-107),(-69,-56)], ink, 25)
        stroke([(68,-56),(120,-107),(168,-58)], ink, 25)
        d.rounded_rectangle((cx-126,cy+18,cx+126,cy+156), radius=62, fill=ink)
        d.pieslice((cx-90,cy+85,cx+90,cy+173), 193, 347, fill="#f57b74")
        for x in (-213, 213):
            dx, dy = xy(x, 6)
            d.ellipse((dx-27,dy-14,dx+27,dy+14), fill="#ff9271")
    else:
        d.arc((cx-106,cy-168,cx+104,cy+37), 175, 405, fill=ink, width=50)
        stroke([(73,-21),(35,15),(0,36),(0,72)], ink, 44)
        d.ellipse((cx-27,cy+122,cx+27,cy+176), fill=ink)

    for x, y, radius in [(-374,-209,22),(366,-192,25),(351,288,14)]:
        dx, dy = xy(x, y)
        if sticker or alias != "laugh":
            d.polygon([(dx-radius,dy),(dx,dy-radius),(dx+radius,dy),(dx,dy+radius)], fill=fill)
        else:
            d.ellipse((dx-radius,dy-radius,dx+radius,dy+radius),fill=fill)
    return image.resize((size, size), Image.Resampling.LANCZOS)

def main(path):
    out = Path(path)
    out.mkdir(parents=True, exist_ok=True)
    for alias in PALETTES:
        draw(alias,512).save(out/f"{alias}.webp", "WEBP", lossless=True, method=6)
        frames = [draw(alias,320,2*math.pi*i/14).convert("RGB") for i in range(14)]
        frames[0].save(out/f"{alias}.gif", save_all=True, append_images=frames[1:], duration=75, loop=0, optimize=True)
        for ext, size in [("webp",512),("gif",320)]:
            p = out/f"{alias}.{ext}"
            with Image.open(p) as im:
                assert im.size == (size,size)
                if ext == "gif": assert im.n_frames == 14
            print(f"{p.name}: {p.stat().st_size} bytes")

if __name__ == "__main__":
    main(sys.argv[1])
