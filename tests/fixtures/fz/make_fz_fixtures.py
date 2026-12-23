"""Regenerate the tile-compressed FITS (.fz) test fixtures (issue #97).

Each <name>.fits.fz is a small image compressed by astropy (CFITSIO underneath); <name>.f32 is
astropy's own decode of it, little-endian float32, row-major — what TransitLab must reproduce.
The unsupported types (HCOMPRESS_1, PLIO_1) have no .f32: TransitLab must refuse them.

Run with an environment that has astropy and numpy:  python make_fz_fixtures.py
"""
import os
import numpy as np
from astropy.io import fits

HERE = os.path.dirname(os.path.abspath(__file__))
W, H = 64, 40
rng = np.random.default_rng(97)


def sky(dtype=np.float32):
    img = 1000.0 + rng.normal(0.0, 12.0, (H, W))
    yy, xx = np.mgrid[0:H, 0:W]
    img += 30000.0 * np.exp(-((xx - 20) ** 2 + (yy - 15) ** 2) / (2 * 1.8 ** 2))
    return img.astype(dtype)


def write(name, data, **comp):
    path = os.path.join(HERE, name + ".fits.fz")
    hdu = fits.CompImageHDU(data=data, **comp)
    hdu.header["OBJECT"] = "fixture"
    fits.HDUList([fits.PrimaryHDU(), hdu]).writeto(path, overwrite=True)
    with fits.open(path) as h:
        cmp = h[1]._header["ZCMPTYPE"]
        out = np.asarray(h[1].data, dtype=np.float64).astype("<f4")
    if cmp in ("RICE_1", "GZIP_1", "GZIP_2"):
        out.tofile(os.path.join(HERE, name + ".f32"))
    print(f"{name:28s} {cmp:12s} {h[1].header.get('BITPIX')}")
    return path


u16 = np.clip(sky(np.float64), 0, 65535).astype(np.uint16)
u16[3, 5] = 65535
u16[4, 5] = 0

write("u16_rice", u16, compression_type="RICE_1")
write("u16_gzip1", u16, compression_type="GZIP_1")
write("u16_gzip2", u16, compression_type="GZIP_2")
write("i32_rice", (sky(np.float64) * 10 - 5000).astype(np.int32), compression_type="RICE_1")
write("u8_gzip1", (np.arange(W * H) % 256).astype(np.uint8).reshape(H, W), compression_type="GZIP_1")

f = sky()
write("f32_rice_dither1", f, compression_type="RICE_1", quantize_level=16, quantize_method=1)
fz = f.copy(); fz[0, :8] = 0.0
write("f32_rice_dither2", fz, compression_type="RICE_1", quantize_level=16, quantize_method=2)
write("f32_gzip2_dither2", fz, compression_type="GZIP_2", quantize_level=16, quantize_method=2)
write("f32_gzip1_nodither", f, compression_type="GZIP_1", quantize_level=16, quantize_method=-1)
write("f32_rice_nodither", f, compression_type="RICE_1", quantize_level=16, quantize_method=-1)
fn = f.copy(); fn[10, 10:14] = np.nan
write("f32_rice_nan", fn, compression_type="RICE_1", quantize_level=16, quantize_method=1)
write("f32_gzip2_lossless", f, compression_type="GZIP_2", quantize_level=0.0)
write("f64_rice_dither1", sky(np.float64), compression_type="RICE_1", quantize_level=16, quantize_method=1)

# A tile that cannot be quantized (constant row) is stored in GZIP_COMPRESSED_DATA as raw floats.
fc = f.copy(); fc[7, :] = 1234.5
write("f32_rice_fallback", fc, compression_type="RICE_1", quantize_level=16, quantize_method=1)

write("u16_hcompress", u16, compression_type="HCOMPRESS_1")
write("u16_plio", (u16 // 64).astype(np.int16), compression_type="PLIO_1")
