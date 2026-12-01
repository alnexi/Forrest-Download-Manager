import argparse
import glob
import io
import os
import struct
from PIL import Image, ImageChops, ImageDraw, ImageEnhance, ImageFilter


def find_source_icon(assets_dir: str) -> str:
    for ext in ("jpg", "jpeg", "png", "bmp", "webp"):
        matches = glob.glob(os.path.join(assets_dir, f"ForrestIconSource.{ext}"))
        if matches:
            return matches[0]
    raise FileNotFoundError(f"Could not find ForrestIconSource.* in {assets_dir}")


def build_centered_master(source_path: str, canvas_size: int = 1024) -> Image.Image:
    im = Image.open(source_path).convert("L")

    # Clamp near-black JPEG compression artifacts to pure black (#000000) and boost white stroke clarity
    lut = [0 if v < 24 else min(255, int((v - 24) * 255 / 220)) for v in range(256)]
    cleaned_gray = im.point(lut)

    bbox = cleaned_gray.getbbox()
    if bbox:
        cropped = cleaned_gray.crop(bbox)
    else:
        cropped = cleaned_gray

    # Fit artwork cleanly with ~11% margin on a square canvas
    target_inner = int(canvas_size * 0.78)
    cw, ch = cropped.size
    scale = min(target_inner / cw, target_inner / ch)
    nw = max(1, int(round(cw * scale)))
    nh = max(1, int(round(ch * scale)))
    resized = cropped.resize((nw, nh), Image.Resampling.LANCZOS)

    canvas_gray = Image.new("L", (canvas_size, canvas_size), 0)
    ox = (canvas_size - nw) // 2
    oy = (canvas_size - nh) // 2
    canvas_gray.paste(resized, (ox, oy))

    # Convert back to pure #000000 background + crisp #FFFFFF foreground RGB/RGBA
    rgba = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 255))
    white_layer = Image.new("RGBA", (canvas_size, canvas_size), (255, 255, 255, 255))
    rgba = Image.composite(white_layer, rgba, canvas_gray)
    return rgba


def render_ico_frame(master: Image.Image, size: int) -> Image.Image:
    if size <= 48:
        # Slight dilation + contrast boost before downsampling preserves thin white line-art at 16/24/32/48px
        pre = master.filter(ImageFilter.MaxFilter(3 if size <= 24 else 3))
        frame = pre.resize((size, size), Image.Resampling.LANCZOS)
        frame = ImageEnhance.Contrast(frame).enhance(1.15)
        return frame

    frame = master.resize((size, size), Image.Resampling.LANCZOS)
    return frame


def encode_bmp_ico_entry(img: Image.Image) -> bytes:
    """Encodes a 32-bit BGRA DIB (BITMAPINFOHEADER + bottom-up pixels + AND mask) for Windows .ico."""
    w, h = img.size
    rgba = img.convert("RGBA")
    pixels = rgba.tobytes("raw", "BGRA")

    # Flip vertically for bottom-up DIB
    stride = w * 4
    flipped = bytearray()
    for y in range(h - 1, -1, -1):
        flipped.extend(pixels[y * stride : (y + 1) * stride])

    # 1-bit AND mask (all 0s since alpha channel handles transparency/opaque) padded to 4 bytes per row
    and_row_bytes = ((w + 31) // 32) * 4
    and_mask = bytes(and_row_bytes * h)

    header = struct.pack(
        "<IiiHHIIiiII",
        40,          # biSize
        w,           # biWidth
        h * 2,       # biHeight (XOR + AND)
        1,           # biPlanes
        32,          # biBitCount
        0,           # biCompression (BI_RGB)
        len(flipped) + len(and_mask),
        0, 0, 0, 0
    )
    return header + bytes(flipped) + and_mask


def save_multi_res_ico(master: Image.Image, out_ico_path: str) -> None:
    sizes = [16, 24, 32, 48, 64, 128, 256]
    entries: list[tuple[int, bytes]] = []

    for sz in sizes:
        frame = render_ico_frame(master, sz)
        if sz == 256:
            buf = io.BytesIO()
            frame.save(buf, format="PNG")
            data = buf.getvalue()
        else:
            data = encode_bmp_ico_entry(frame)
        entries.append((sz, data))

    header = struct.pack("<HHH", 0, 1, len(entries))
    offset = 6 + 16 * len(entries)
    dir_bytes = bytearray()
    blob_bytes = bytearray()

    for sz, data in entries:
        dim = 0 if sz >= 256 else sz
        dir_bytes.extend(struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset))
        blob_bytes.extend(data)
        offset += len(data)

    with open(out_ico_path, "wb") as f:
        f.write(header)
        f.write(dir_bytes)
        f.write(blob_bytes)


def save_rounded_logo_png(master: Image.Image, out_png_path: str, size: int = 512) -> None:
    # 4x supersampled rounded square mask for silky edges
    ss = size * 4
    resized = master.resize((ss, ss), Image.Resampling.LANCZOS)
    mask = Image.new("L", (ss, ss), 0)
    draw = ImageDraw.Draw(mask)
    radius = int(ss * 0.21)
    draw.rounded_rectangle((0, 0, ss - 1, ss - 1), radius=radius, fill=255)

    out = Image.new("RGBA", (ss, ss), (0, 0, 0, 0))
    out.paste(resized, (0, 0), mask)
    final = out.resize((size, size), Image.Resampling.LANCZOS)
    final.save(out_png_path, format="PNG")


def save_extension_icons(logo_path: str, ext_icons_dir: str) -> None:
    os.makedirs(ext_icons_dir, exist_ok=True)
    logo = Image.open(logo_path).convert("RGBA")

    # Separate crisp pine stroke mask over opaque rounded tile so 16px/32px toolbar icons stay sharp
    for size in (16, 32, 48, 128):
        if size <= 32:
            # Slightly reinforce thin white line-art before downsampling to 16/32px
            r, g, b, a = logo.split()
            luma = logo.convert("L").filter(ImageFilter.MaxFilter(3))
            boosted = Image.merge("RGBA", (luma, luma, luma, a))
            resized = boosted.resize((size, size), Image.Resampling.LANCZOS)
            resized = ImageEnhance.Contrast(resized).enhance(1.12)
        else:
            resized = logo.resize((size, size), Image.Resampling.LANCZOS)

        out_path = os.path.join(ext_icons_dir, f"icon{size}.png")
        resized.save(out_path, format="PNG")
        print(f"Generated Extension Icon: {out_path} ({os.path.getsize(out_path)} bytes)")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate Forrest desktop and extension icons.")
    parser.add_argument(
        "--extension-only",
        action="store_true",
        help="Only generate src/Forrest.Extension/icons PNGs from existing ForrestLogo.png."
    )
    args = parser.parse_args()

    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    assets_dir = os.path.join(repo_root, "src", "Forrest.App", "Assets")
    ext_icons_dir = os.path.join(repo_root, "src", "Forrest.Extension", "icons")
    png_path = os.path.join(assets_dir, "ForrestLogo.png")

    if args.extension_only:
        if not os.path.exists(png_path):
            raise FileNotFoundError(f"Missing {png_path}")
        save_extension_icons(png_path, ext_icons_dir)
        return

    source_path = find_source_icon(assets_dir)
    master = build_centered_master(source_path, 1024)

    ico_path = os.path.join(assets_dir, "Forrest.ico")

    save_multi_res_ico(master, ico_path)
    save_rounded_logo_png(master, png_path, 512)
    save_extension_icons(png_path, ext_icons_dir)

    print(f"Source: {source_path}")
    print(f"Generated ICO: {ico_path} ({os.path.getsize(ico_path)} bytes)")
    print(f"Generated PNG: {png_path} ({os.path.getsize(png_path)} bytes)")


if __name__ == "__main__":
    main()
