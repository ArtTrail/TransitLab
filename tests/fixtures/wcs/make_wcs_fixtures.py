"""Regenerate the SIP / WCS test fixtures (issue #101).

For each case, <name>.hdr holds the WCS header cards (one 80-character card per line) and
<name>.csv holds astropy's answers on a grid of pixels covering the whole frame, corners
included: x, y (FITS 1-based), ra, dec. TransitLab must reproduce pixel -> sky and
sky -> pixel (astropy's world_to_pixel, i.e. all_world2pix) to within 0.01 px.

Run with an environment that has astropy and numpy:  python make_wcs_fixtures.py
"""
import os
import numpy as np
from astropy.wcs import WCS
from astropy.wcs.utils import fit_wcs_from_points
from astropy.coordinates import SkyCoord
import astropy.units as u

HERE = os.path.dirname(os.path.abspath(__file__))
W = H = 4096


def linear(crval=(348.495, 8.761), scale_deg=0.258 / 3600, rot_deg=-66.66):
    w = WCS(naxis=2)
    w.wcs.ctype = ["RA---TAN", "DEC--TAN"]
    w.wcs.crpix = [W / 2 + 0.5, H / 2 + 0.5]
    w.wcs.crval = list(crval)
    t = np.radians(rot_deg)
    w.wcs.cd = scale_deg * np.array([[-np.cos(t), np.sin(t)], [np.sin(t), np.cos(t)]])
    return w


def save(name, header_cards, w):
    with open(os.path.join(HERE, name + ".hdr"), "w", newline="\n") as f:
        for card in header_cards:
            f.write(str(card).ljust(80)[:80] + "\n")
    xs = np.linspace(1, W, 9)
    ys = np.linspace(1, H, 9)
    gx, gy = np.meshgrid(xs, ys)
    gx, gy = gx.ravel(), gy.ravel()
    sky = w.pixel_to_world(gx - 1, gy - 1)          # astropy pixels are 0-based
    with open(os.path.join(HERE, name + ".csv"), "w", newline="\n") as f:
        f.write("x,y,ra,dec\n")
        for x, y, r, d in zip(gx, gy, sky.ra.deg, sky.dec.deg):
            f.write(f"{x:.6f},{y:.6f},{r:.12f},{d:.12f}\n")
    back = np.array(w.world_to_pixel(sky)) + 1
    err = np.hypot(back[0] - gx, back[1] - gy).max()
    print(f"{name:20s} sip={w.sip is not None}  astropy round-trip max {err:.2e} px")


# 1. Order-3 SIP with inverse (AP/BP): fit to a field with real-looking lens distortion.
truth = linear()
rng = np.random.default_rng(101)
px = rng.uniform(1, W, 400)
py = rng.uniform(1, H, 400)
u0, v0 = px - truth.wcs.crpix[0], py - truth.wcs.crpix[1]
r2 = (u0 ** 2 + v0 ** 2) / (W / 2) ** 2
k = 4e-4                                            # ~1.6 px of barrel distortion at the corners
pu, pv = px + k * u0 * r2, py + k * v0 * r2
stars = truth.pixel_to_world(pu - 1, pv - 1)
fit = fit_wcs_from_points((px - 1, py - 1), stars, projection="TAN", sip_degree=3)
save("sip3_inverse", fit.to_header(relax=True).cards, fit)

# 2. Same solution without AP/BP: TransitLab must invert A/B itself.
hdr = fit.to_header(relax=True)
for key in [k for k in hdr.keys() if k.startswith(("AP_", "BP_"))]:
    del hdr[key]
noinv = WCS(hdr)
save("sip3_forward_only", hdr.cards, noinv)

# 3. FluxLab's order-2 test header (forward terms only).
from astropy.io import fits
h2 = fits.Header()
for kw, v in [("CTYPE1", "RA---TAN-SIP"), ("CTYPE2", "DEC--TAN-SIP"),
              ("CRPIX1", 3148.663120401), ("CRPIX2", 2065.7928245536),
              ("CRVAL1", 316.08138811164), ("CRVAL2", 24.65593995443),
              ("CD1_1", 7.43759851165e-05), ("CD1_2", -3.36524496e-07),
              ("CD2_1", 3.575960438375e-07), ("CD2_2", 7.42497706955e-05),
              ("A_ORDER", 2), ("A_0_2", 1.405328e-07), ("A_1_1", 1.488988e-07), ("A_2_0", 6.735904e-08),
              ("B_ORDER", 2), ("B_0_2", -2.911881e-07), ("B_1_1", 9.889792e-08), ("B_2_0", -1.077822e-07)]:
    h2[kw] = v
save("sip2_fluxlab", h2.cards, WCS(h2))

# 4. No SIP, PC+CDELT and CD both present and slightly different: WCSLIB uses PC+CDELT.
h4 = fits.Header()
for kw, v in [("CTYPE1", "RA---TAN"), ("CTYPE2", "DEC--TAN"),
              ("CRPIX1", 2048.5), ("CRPIX2", 2048.5), ("CRVAL1", 61.33), ("CRVAL2", 20.16),
              ("CDELT1", -7.16e-05), ("CDELT2", 7.16e-05),
              ("PC1_1", 0.396), ("PC1_2", 0.918), ("PC2_1", -0.918), ("PC2_2", 0.396),
              ("CD1_1", -2.8360e-05), ("CD1_2", -6.5790e-05), ("CD2_1", -6.5720e-05), ("CD2_2", 2.8310e-05)]:
    h4[kw] = v
import warnings
with warnings.catch_warnings():
    warnings.simplefilter("ignore")
    save("linear_pc_and_cd", h4.cards, WCS(h4))
