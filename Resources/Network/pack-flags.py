# Makes Resources/Icons/flags.png, the small flags beside countries and websites, from flag-icons
# (MIT, https://github.com/lipis/flag-icons): its flags/4x3 folder, with a browser to draw them
# and Pillow to put them together.
#
#     python pack-flags.py <folder of US.svg ...> <path to chrome.exe> <folder for the browser's files>
#
# One picture, 32 x 24 for each flag: the row is the code's first letter and the column its
# second, so nothing has to say where a flag is. Every country in countries.bin must have one.
import pathlib, subprocess, sys

from PIL import Image

svgs, chrome, work = (pathlib.Path(a).resolve() for a in sys.argv[1:4])
here = pathlib.Path(__file__).resolve().parent
target = here.parent / "Icons" / "flags.png"
W, H = 32, 24

table = (here / "countries.bin").read_bytes()
count = int.from_bytes(table[16:20], "little")
codes = sorted({table[28 + 2 * i:30 + 2 * i].decode() for i in range(count)} - {"ZZ"})
missing = [c for c in codes if not (svgs / f"{c}.svg").exists()]
assert not missing, f"no flag for {missing}"

images = "".join(f'<img src="{(svgs / f"{c}.svg").as_uri()}" style="left:{(ord(c[1]) - 65) * W}px;top:{(ord(c[0]) - 65) * H}px">' for c in codes)
page = work / "flags.html"
page.write_text(f"<style>body{{margin:0}}img{{position:absolute;width:{W}px;height:{H}px}}</style>{images}", encoding="utf-8")
subprocess.run([str(chrome), "--headless=new", "--disable-gpu", "--hide-scrollbars", "--force-device-scale-factor=1", "--default-background-color=00000000",
                f"--user-data-dir={work / 'profile'}", f"--window-size={26 * W},{26 * H}", f"--screenshot={work / 'flags.png'}", page.as_uri()], check=True, capture_output=True)

sheet = Image.open(work / "flags.png").convert("RGBA")
assert sheet.size == (26 * W, 26 * H), sheet.size
for c in codes:
    x, y = (ord(c[1]) - 65) * W, (ord(c[0]) - 65) * H
    solid = sum(sheet.crop((x, y, x + W, y + H)).getchannel("A").histogram()[250:])
    assert solid > (W * H) // 5, f"{c} was not drawn"       # Nepal's is not a rectangle
sheet.quantize(256, method=Image.Quantize.FASTOCTREE).save(target, optimize=True)
print(f"{len(codes)} flags, {target.stat().st_size / 1024:.0f} KB")
