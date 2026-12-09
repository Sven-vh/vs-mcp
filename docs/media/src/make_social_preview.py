"""Social preview card (1280x640) for the vs-mcp repository (GitHub: Settings > Social preview).

    ffmpeg -ss 17.5 -i docs/media/demo.mp4 -frames:v 1 docs/media/src/frame.png
    python docs/media/src/make_social_preview.py        # -> docs/media/social-preview.png
"""
import os
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "social-preview.png")
W, H = 1280, 640
FONTS = r"C:\Windows\Fonts"


def font(name, size):
    for n in name.split("|"):
        p = os.path.join(FONTS, n)
        if os.path.exists(p):
            return ImageFont.truetype(p, size)
    raise FileNotFoundError(name)


BOLD = "segoeuib.ttf"
SEMI = "seguisb.ttf"
REG = "segoeui.ttf"
MONO = "CascadiaMono.ttf|CascadiaCode.ttf|consola.ttf"

BG_TOP = (24, 22, 32)
BG_BOTTOM = (14, 14, 18)
PURPLE = (150, 110, 230)
ORANGE = (217, 119, 87)
TEXT = (236, 236, 240)
MUTED = (160, 160, 172)

# ---------------------------------------------------------------- background
img = Image.new("RGB", (W, H), BG_BOTTOM)
grad = Image.new("RGB", (1, H))
for y in range(H):
    t = y / (H - 1)
    grad.putpixel((0, y), tuple(int(BG_TOP[i] * (1 - t) + BG_BOTTOM[i] * t) for i in range(3)))
img.paste(grad.resize((W, H)))

# soft purple glow behind the screenshot
glow = Image.new("L", (W, H), 0)
ImageDraw.Draw(glow).ellipse((620, 40, 1320, 620), fill=90)
glow = glow.filter(ImageFilter.GaussianBlur(120))
img.paste(Image.new("RGB", (W, H), (92, 45, 145)), (0, 0), glow)

draw = ImageDraw.Draw(img)

# ---------------------------------------------------------------- left column
x0 = 64
draw.text((x0, 70), "VISUAL STUDIO EXTENSION  ·  MCP SERVER", font=font(SEMI, 18), fill=PURPLE)
draw.text((x0 - 3, 100), "MCP Debugger", font=font(BOLD, 74), fill=TEXT)
draw.text((x0, 188), "for Visual Studio", font=font(SEMI, 44), fill=TEXT)

tag = font(REG, 27)
draw.text((x0, 268), "Your AI agent drives the real", font=tag, fill=MUTED)
draw.text((x0, 304), "Visual Studio debugger.", font=tag, fill=MUTED)

# feature chips
chip_font = font(SEMI, 19)
chips = [["Breakpoints", "Data breakpoints"], ["Step & inspect", "Threads", "Memory"]]
cy = 372
for row in chips:
    cx = x0
    for label in row:
        w = draw.textlength(label, font=chip_font)
        draw.rounded_rectangle((cx, cy, cx + w + 32, cy + 40), radius=20, fill=(44, 40, 58), outline=(78, 70, 104), width=1)
        draw.text((cx + 16, cy + 8), label, font=chip_font, fill=TEXT)
        cx += w + 32 + 12
    cy += 52

# works with
draw.text((x0, 500), "Works with", font=font(REG, 20), fill=MUTED)
wx = x0 + draw.textlength("Works with ", font=font(REG, 20)) + 4
draw.text((wx, 500), "Claude Code", font=font(SEMI, 20), fill=ORANGE)
wx += draw.textlength("Claude Code", font=font(SEMI, 20))
draw.text((wx, 500), "  ·  any MCP client  ·  VS 2022 / 2026", font=font(REG, 20), fill=MUTED)

draw.text((x0, 548), "github.com/Sven-vh/vs-mcp", font=font(SEMI, 22), fill=(200, 200, 210))

# ---------------------------------------------------------------- screenshot card
frame = Image.open(os.path.join(HERE, "frame.png")).convert("RGB")
# Editor area around the data breakpoint hit: lines ~8-31 with the popup and the yellow arrow.
fw, fh = frame.size
shot = frame.crop((0, int(fh * 0.25), int(fw * 0.414), int(fh * 0.833)))
card_w = 560
shot = shot.resize((card_w, int(shot.height * card_w / shot.width)), Image.LANCZOS)
card_x, card_y = 660, 96
radius = 18

shadow = Image.new("L", (W, H), 0)
ImageDraw.Draw(shadow).rounded_rectangle((card_x + 6, card_y + 14, card_x + card_w + 6, card_y + shot.height + 14), radius=radius, fill=170)
shadow = shadow.filter(ImageFilter.GaussianBlur(18))
img.paste(Image.new("RGB", (W, H), (0, 0, 0)), (0, 0), shadow)

mask = Image.new("L", shot.size, 0)
ImageDraw.Draw(mask).rounded_rectangle((0, 0, shot.width - 1, shot.height - 1), radius=radius, fill=255)
img.paste(shot, (card_x, card_y), mask)
draw = ImageDraw.Draw(img)
draw.rounded_rectangle((card_x, card_y, card_x + card_w - 1, card_y + shot.height - 1), radius=radius, outline=(70, 66, 86), width=2)

# ---------------------------------------------------------------- prompt bubble (Claude Code)
mono = font(MONO, 19)
lines = ["> Something is overwriting health.", "  Find out what with the debugger."]
bw = int(max(draw.textlength(l, font=mono) for l in lines)) + 40
bh = 30 * len(lines) + 28
bx, by = card_x - 12, card_y + shot.height - 44
bubble_shadow = Image.new("L", (W, H), 0)
ImageDraw.Draw(bubble_shadow).rounded_rectangle((bx + 4, by + 10, bx + bw + 4, by + bh + 10), radius=14, fill=180)
bubble_shadow = bubble_shadow.filter(ImageFilter.GaussianBlur(12))
img.paste(Image.new("RGB", (W, H), (0, 0, 0)), (0, 0), bubble_shadow)
draw = ImageDraw.Draw(img)
draw.rounded_rectangle((bx, by, bx + bw, by + bh), radius=14, fill=(20, 20, 24), outline=ORANGE, width=2)
for i, l in enumerate(lines):
    draw.text((bx + 20, by + 14 + i * 30), l, font=mono, fill=TEXT if i else (250, 250, 250))
draw.text((bx + 20, by + 14), ">", font=mono, fill=ORANGE)

out = os.path.normpath(OUT)
img.save(out, optimize=True)
print(out, img.size, os.path.getsize(out) // 1024, "KB")
