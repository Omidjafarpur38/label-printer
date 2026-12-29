from PIL import Image, ImageDraw
import pathlib

root = pathlib.Path(__file__).resolve().parents[2]
brand = root / "assets" / "brand"
dark = Image.open(brand / "logo-dark.png").convert("RGBA")
light = Image.open(brand / "logo-light.png").convert("RGBA")
# Cream square, matching the desktop title bar and the tray icon.
size = 1024
big = Image.new("RGBA", (size, size))
draw = ImageDraw.Draw(big)
for y in range(size):
    t = y / (size - 1)
    draw.line((0, y, size, y), fill=(round(255-6*t), round(253-16*t), round(246-33*t)))
mask = Image.new("L", big.size)
ImageDraw.Draw(mask).rounded_rectangle((0, 0, size-1, size-1), radius=246, fill=255)
big.putalpha(mask)
big.alpha_composite(light.resize((840, 840), Image.LANCZOS), (92, 92))
sizes = [16, 24, 32, 48, 64, 128, 256]
big.save(root / "src" / "LabelPrinter.Agent" / "app.ico", sizes=[(n, n) for n in sizes])
ui = root / "src" / "LabelPrinter.Agent" / "Ui"
big.resize((192, 192), Image.LANCZOS).save(ui / "icon.png", optimize=True)
dark.resize((160, 160), Image.LANCZOS).save(ui / "logo-dark.png", optimize=True)
light.resize((160, 160), Image.LANCZOS).save(ui / "logo-light.png", optimize=True)

# Installer wizard small image (Inno scales it by DPI): logo on white.
w = Image.new("RGB", (110, 110), (255, 255, 255))
l = light.resize((110, 110), Image.LANCZOS)
w.paste(l, (0, 0), l)
w.save(root / "installer" / "wizard-small.bmp")
print("ok")
