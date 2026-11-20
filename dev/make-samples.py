# Synthetic sample photos for development (python dev/make-samples.py [count]) → dev/photos (git-ignored).
# Landscapes drawn from random hills, sun and sky; real EXIF (capture time, camera, lens, exposure,
# orientation) so the library has something to sort and show. Some come in bursts (a second apart, the
# same scene shifted a little, now and then one blurred by "camera shake") for culling, a few overexposed; a few are portrait via the EXIF orientation tag, a few TIFFs.
import os
import random
import sys
from datetime import datetime, timedelta
from PIL import Image, ImageDraw, ImageFilter
from PIL.TiffImagePlugin import IFDRational

root = os.path.join(os.path.dirname(__file__), 'photos')
count = int(sys.argv[1]) if len(sys.argv) > 1 else 240
random.seed(7)

CAMERAS = [('FUJIFILM', 'X-T5', 'XF16-55mmF2.8 R LM WR'), ('Canon', 'Canon EOS R6', 'RF24-105mm F4 L IS USM'),
           ('SONY', 'ILCE-7M4', 'FE 35mm F1.8')]
W, H = 3000, 2000


def scene(seed, shift=0, size=(W, H)):
    W, H = size
    rnd = random.Random(seed)
    img = Image.new('RGB', (W, H))
    d = ImageDraw.Draw(img)
    top = [rnd.randint(30, 120), rnd.randint(60, 160), rnd.randint(140, 255)]
    bottom = [min(255, c + rnd.randint(60, 120)) for c in top]
    if rnd.random() < 0.3:  # sunset sky
        top, bottom = [rnd.randint(60, 120), rnd.randint(30, 70), rnd.randint(90, 140)], [255, rnd.randint(140, 190), rnd.randint(60, 110)]
    for y in range(H):
        t = y / H
        d.line([(0, y), (W, y)], fill=tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3)))
    sx, sy, sr = rnd.randint(300, W - 300) + shift * 8, rnd.randint(200, 800), rnd.randint(80, 220)
    d.ellipse([sx - sr, sy - sr, sx + sr, sy + sr], fill=(255, rnd.randint(220, 250), rnd.randint(160, 220)))
    for layer in range(rnd.randint(2, 4)):
        base = H * (0.55 + layer * 0.12)
        shade = [rnd.randint(20, 90) - layer * 10 for _ in range(3)]
        pts = [(0, H)]
        x = -shift * (layer + 1) * 6
        while x < W + 200:
            pts.append((x, base - rnd.randint(0, 420)))
            x += rnd.randint(150, 450)
        pts.append((W, H))
        d.polygon(pts, fill=tuple(max(0, c) for c in shade))
    return img.filter(ImageFilter.GaussianBlur(1.2))


def exif_for(when, cam, orientation):
    make, model, lens = cam
    exif = Image.Exif()
    exif[0x010F] = make
    exif[0x0110] = model
    exif[0x0112] = orientation
    ifd = exif.get_ifd(0x8769)
    ifd[0x9003] = when.strftime('%Y:%m:%d %H:%M:%S')       # DateTimeOriginal
    ifd[0xA434] = lens                                      # LensModel
    ifd[0x8827] = random.choice([100, 200, 400, 800, 1600])  # ISO
    ifd[0x829A] = IFDRational(1, random.choice([60, 125, 250, 500, 1000, 2000]))  # ExposureTime
    ifd[0x829D] = IFDRational(random.choice([28, 40, 56, 80, 110]), 10)            # FNumber
    ifd[0x920A] = IFDRational(random.choice([16, 23, 35, 55, 85]), 1)              # FocalLength
    return exif


folders = ['2026-08 Iceland/day1', '2026-08 Iceland/day2', '2026-08 Iceland/day3', '2026-10 Tatras']
start = datetime(2026, 8, 14, 9, 0, 0)
made = 0
n = 0
while made < count:
    folder = folders[min(len(folders) - 1, made * len(folders) // count)]
    os.makedirs(os.path.join(root, folder), exist_ok=True)
    cam = CAMERAS[made % len(CAMERAS)]
    burst = random.choice([1, 1, 1, 3, 5])
    seed = random.randint(0, 10**9)
    when = start + timedelta(minutes=made * 7)
    portrait = random.random() < 0.12
    for b in range(burst):
        if made >= count:
            break
        n += 1
        orientation = 1
        if portrait:
            # What a camera held upright does: stores the frame sideways (landscape) and tags it
            # "rotate 90° clockwise to view" (EXIF orientation 6).
            img = scene(seed, shift=b, size=(H, W)).rotate(90, expand=True)
            orientation = 6
        else:
            img = scene(seed, shift=b)
        # Culling material: in bursts, a frame with camera shake now and then, and the odd overexposed shot.
        if burst > 1 and b > 0 and random.random() < 0.35:
            img = img.filter(ImageFilter.GaussianBlur(6))
        if random.random() < 0.05:
            img = img.point(lambda v: min(255, int(v * 1.9 + 40)))
        name = f'DSCF{1000 + n:04d}'
        exif = exif_for(when + timedelta(seconds=b), cam, orientation)
        if made % 40 == 39:
            img.save(os.path.join(root, folder, name + '.tif'), compression='tiff_lzw', exif=exif)
        else:
            img.save(os.path.join(root, folder, name + '.jpg'), quality=88, exif=exif)
        made += 1
print(f'{made} photos in {root}')
