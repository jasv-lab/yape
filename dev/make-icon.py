# The yape icon (python dev/make-icon.py src/Yape.Host/yape.ico, then copy it to web/public/favicon.ico);
# a 256 px yape.png beside it is the Linux icon (window, AppImage).
# A warm rounded square with a white sun over two mountains, drawn big and scaled down per size.
import sys
from PIL import Image, ImageDraw

def draw(n):
    S = 1024
    img = Image.new('RGBA', (S, S), (0, 0, 0, 0))
    grad = Image.new('RGBA', (S, S))
    gd = ImageDraw.Draw(grad)
    top, bot = (251, 146, 60), (219, 39, 119)  # orange → pink, so it never looks like yadbc's indigo
    for y in range(S):
        t = y / (S - 1)
        gd.line([(0, y), (S, y)], fill=tuple(int(top[i] + (bot[i] - top[i]) * t) for i in range(3)) + (255,))
    mask = Image.new('L', (S, S), 0)
    pad = 0 if n <= 32 else 40
    ImageDraw.Draw(mask).rounded_rectangle([pad, pad, S - 1 - pad, S - 1 - pad], radius=230 if n > 32 else 200, fill=255)
    img.paste(grad, (0, 0), mask)

    d = ImageDraw.Draw(img)
    white = (255, 255, 255, 255)
    soft = (255, 255, 255, 190)
    # sun, a bit bigger at small sizes so it survives the downscale
    r = 110 if n > 32 else 140
    cx, cy = 660, 330
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=white)
    # back mountain (translucent) and front mountain
    base = 800 if n > 32 else 840
    d.polygon([(420, base), (700, 470), (930 if n > 32 else 984, base)], fill=soft)
    d.polygon([(94 if n > 32 else 40, base), (400, 380), (720, base)], fill=white)
    # ground line under both
    d.rectangle([94 if n > 32 else 40, base, 930 if n > 32 else 984, base + (24 if n > 32 else 60)], fill=white)
    return img.resize((n, n), Image.LANCZOS)

sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
frames = [draw(n) for n in sizes]
frames[-1].save(sys.argv[1], format='ICO', sizes=[(n, n) for n in sizes], append_images=frames[:-1])
frames[-1].save(sys.argv[1].rsplit('.', 1)[0] + '.png')
