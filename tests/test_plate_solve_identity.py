"""Exercise the actual embedded Python helper without starting the desktop UI."""
import io
from pathlib import Path
import re
import sys
from types import ModuleType

import pytest


def run_helper(monkeypatch, save_dir, solver, module):
    """Run the helper with module in place of EXOTIC's plate_solution, and return what it prints."""
    source = (Path(__file__).resolve().parents[1] / "Services" / "PlateSolveService.cs").read_text(encoding="utf-8-sig")
    script = re.search(r'private const string PythonScript = """\r?\n(.*?)\r?\n""";', source, re.DOTALL).group(1)
    api = ModuleType("exotic.api")
    api.plate_solution = module
    package = ModuleType("exotic")
    package.api = api
    for name, value in (("exotic", package), ("exotic.api", api), ("exotic.api.plate_solution", module)):
        monkeypatch.setitem(sys.modules, name, value)
    monkeypatch.setattr(sys, "argv", ["helper.py", solver, "image.fits", str(save_dir), "123.4", "-25.6", "1.25", "9.8.7"])
    stdout = io.StringIO()
    monkeypatch.setattr(sys, "stdout", stdout)
    monkeypatch.setattr(sys, "stderr", io.StringIO())
    try:
        exec(compile(script, "TransitLab online plate-solve helper", "exec"), {})
    except SystemExit:
        pass    # after a FAILED line
    return stdout.getvalue().strip()


@pytest.mark.parametrize("solver", ["nextastro", "astrometrynet"])
def test_online_solver_helper_preserves_hints_and_identifies_transitlab(tmp_path, monkeypatch, solver):
    calls = []
    result = tmp_path / "solved.wcs.fits"
    result.write_bytes(b"test-result")

    class Solver:
        def __init__(self, **kwargs):
            calls.append(kwargs)

        def plate_solution(self):
            return result

    module = ModuleType("exotic.api.plate_solution")
    module.NextAstroPlateSolution = Solver
    module.PlateSolution = Solver

    assert run_helper(monkeypatch, tmp_path, solver, module) == str(result)
    assert calls[0]["file"] == "image.fits"
    if solver == "nextastro":
        assert calls[0]["client_name"] == "transitlab"
        assert calls[0]["client_api_key"] == "nextastro-transitlab-astrometry-v1"
        assert calls[0]["software_name"] == "TransitLab/9.8.7"
        assert calls[0]["origin"] == "transitlab"
        assert calls[0]["ra"] == 123.4
        assert calls[0]["dec"] == -25.6
        assert calls[0]["pixel_scale"] == 1.25
    else:
        assert calls[0] == {"file": "image.fits", "directory": str(tmp_path)}


NO_FILE = "FAILED: plate solver returned no file"
NO_STARS = "FAILED: no stars were found in this frame. If it is overexposed or empty, exclude it in Image Analysis and solve again"


@pytest.mark.parametrize("solver, step, expected", [
    ("nextastro", "Source extraction for NextAstro astrometry server", NO_STARS),
    ("nextastro", "NextAstro solve status", NO_FILE + " (NextAstro solve status)"),
    ("nextastro", "NextAstro service request: no\nconnection", NO_FILE + " (NextAstro service request: no connection)"),
    ("nextastro", "", NO_FILE),
    ("nextastro", None, NO_FILE),
    ("astrometrynet", "Login", NO_FILE + " (Login)"),
    ("astrometrynet", "4.3.1", NO_FILE),                        # EXOTIC 4.3.1 keeps no reason
])
def test_a_failed_solve_says_why_when_exotic_knows(tmp_path, monkeypatch, solver, step, expected):
    class Solver:
        def __init__(self, **kwargs):
            if step != "4.3.1":
                self.last_error_type = step

        def plate_solution(self):
            return False

    module = ModuleType("exotic.api.plate_solution")
    module.NextAstroPlateSolution = Solver
    module.PlateSolution = Solver

    assert run_helper(monkeypatch, tmp_path, solver, module) == expected


# A reply of the service for a MicroObservatory frame, December 2026, in its order; the cards after CD2_2 are left out.
REPLY = {"WCSAXES": 2, "NAXIS1": 650, "NAXIS2": 500, "CTYPE1": "RA---TAN-SIP", "CTYPE2": "DEC--TAN-SIP", "CUNIT1": "deg", "CUNIT2": "deg",
         "RADESYS": "ICRS", "CRVAL1": 31.28596788584897, "CRVAL2": 46.83269077948873, "CRPIX1": 325.5, "CRPIX2": 250.5,
         "CD1_1": -0.0014322640297306083, "CD1_2": 7.625326832706861e-06, "CD2_1": -7.41163654128658e-06, "CD2_2": -0.0014321035660053991}


def solve_with_reply(monkeypatch, save_dir, reply):
    """Let EXOTIC's stand-in save the reply as EXOTIC 4.3.2 does: the header as it came, with the frame's pixels."""
    fits = pytest.importorskip("astropy.io.fits")
    np = pytest.importorskip("numpy")
    module = ModuleType("exotic.api.plate_solution")
    module.Header = fits.Header

    class Solver:
        def __init__(self, **kwargs):
            self.directory = Path(kwargs["directory"])

        def plate_solution(self):
            wcs_file = self.directory / "working_artifacts" / "wcs.fits"
            fits.PrimaryHDU(data=np.zeros((500, 650), dtype=">i2"), header=module.Header(reply)).writeto(wcs_file, overwrite=True)
            return wcs_file

    module.NextAstroPlateSolution = Solver
    return run_helper(monkeypatch, save_dir, "nextastro", module)


@pytest.mark.parametrize("folder", ["plots", "Дмитрий 観測"])
def test_nextastro_solution_is_saved_when_the_reply_lists_the_image_size_after_wcsaxes(tmp_path, monkeypatch, folder):
    fits = pytest.importorskip("astropy.io.fits")
    save_dir = tmp_path / folder
    result = save_dir / "working_artifacts" / "wcs.fits"

    assert solve_with_reply(monkeypatch, save_dir, REPLY) == str(result)
    header = fits.getheader(result)
    assert (header["NAXIS"], header["NAXIS1"], header["NAXIS2"]) == (2, 650, 500)
    assert {key: header[key] for key in REPLY} == pytest.approx(REPLY)    # a card has room for 20 characters


@pytest.mark.parametrize("reply, saved", [
    ({key: value for key, value in REPLY.items() if not key.startswith("NAXIS")}, True),
    ({**REPLY, "NAXIS1": -1, "NAXIS2": "wide"}, True),
    ({}, True),
    ({**REPLY, "CRVAL1": float("nan")}, False),
    ({**REPLY, "CRVAL1": [1]}, False),
])
def test_a_reply_with_other_or_damaged_values_ends_in_an_answer(tmp_path, monkeypatch, reply, saved):
    printed = solve_with_reply(monkeypatch, tmp_path, reply)
    assert printed == str(tmp_path / "working_artifacts" / "wcs.fits") if saved else printed.startswith("FAILED: ")
