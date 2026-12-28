TransitLab  v3.0.0
==================
© Art Trail 2026
Powered by EXOTIC (Zellem, Pearson, Blaser et al. 2020, PASP 132)


WHAT IS TRANSITLAB?
-------------------
TransitLab is a desktop launcher and workflow assistant for the EXOTIC
exoplanet transit reduction pipeline.  It guides you through every step
of a reduction run — loading raw FITS frames, performing image analysis
and dark subtraction, entering target and equipment parameters, running
EXOTIC, and reviewing the light curve results — all from a single
tabbed interface.

Additional features include:
  • Plate solving with StarFix, ASTAP, NextAstro or astrometry.net,
    with an optional fallback solver for frames the first one can't solve
  • Reads compressed FITS frames (.fz: RICE, GZIP1, GZIP2)
  • Automatic NEA target-parameter lookup via the NASA Exoplanet Archive
  • Automatic comparison-star selection (AAVSO VSP, VSP + Stone, or Stone method with PSF validation)
  • Field Scan: searches every Gaia star to G 15 in the night's frames
    for other transit-like dips, with automatic vetting
  • Archive tab: zips a target's frames, keeps its results beside the
    zip, checks the zip, then offers to delete the originals
  • Transit geometry visualizer (real-time animated transit preview)
  • Editable submission history table (export CSV/XLSX, import FinalParams JSON)
  • Python & EXOTIC setup wizard (install, upgrade, uninstall)
  • Automation mode for hands-off, time-triggered reduction runs
  • Automatic update checker. Update Now installs a new version and
    reopens TransitLab, on Windows, macOS and Linux (each download is
    checked against its signature first). Also a notice when the EXOTIC
    4.3.2 pre-release you have installed is out of date
  • In-app feedback submission (Help → Submit Feedback) and
    Help → Support (email and the Exoplanet Watch Slack)


SYSTEM REQUIREMENTS
-------------------
Windows  : Windows 10 (64-bit) or later; Windows 11 fully supported
macOS    : macOS 11 (Big Sur) or later; Apple Silicon or Intel
Linux    : Ubuntu 20.04 or later (x64). A minimal install (e.g. a bare
           Debian) also needs libicu and libssl, or TransitLab stops
           at launch:
             sudo apt-get install libicu-dev libssl-dev

.NET runtime : None required — TransitLab is self-contained and
               includes the .NET 8 runtime in this folder

Disk space   : ~150 MB for TransitLab itself
               ~500 MB additional for Python + EXOTIC

Internet     : Required for NEA queries, AAVSO comp-star lookups,
               and astrometry.net or NextAstro plate solving
               (StarFix and ASTAP plate solving work offline)


WINDOWS SECURITY WARNING
------------------------
TransitLab is not code-signed (that requires a paid certificate plus a
hardware security key, not currently justified for a free, open-source
project), so Windows may flag it as an unrecognized publisher.  This is
expected.

Most users see this -- "Windows protected your PC" (SmartScreen):
  Click "More info", then "Run anyway".

Less common -- the app opens briefly then silently closes, no error:
  This is Smart App Control, a stricter Windows 11 feature enabled by
  default on some newer installs.  To fix:
    1. Settings -> Privacy & security -> Windows Security ->
       App & browser control -> Smart App Control -> turn it Off.
    2. Restart your PC -- the change needs a reboot to take effect.
    3. Delete your existing TransitLab folder and re-download and
       re-extract a fresh copy (a blocked file may already have been
       partially removed).
    4. Right-click TransitLab.exe -> Properties -> check "Unblock" at
       the bottom -> Apply, then launch again.

If you still have trouble, use Help -> Submit Feedback from a working
install, or open a GitHub issue.


PYTHON REQUIREMENT
------------------
Python is NOT included in this package.  TransitLab keeps two separate
EXOTIC environments, each with its own Python:
  • Stable (EXOTIC 4.3.1): Python 3.10.11
  • Pre-release / Development Build (EXOTIC 4.3.2): Python 3.12.10

Windows / macOS:
  Open Tools → Python & EXOTIC Setup and click the "Download & Install
  Python" button on the Stable (or Pre-release) card.  TransitLab
  downloads and installs that Python automatically.

Linux:
  Install Python manually before using the Setup wizard, e.g.:
    sudo apt-get install python3.10 python3.10-venv python3-pip


EXOTIC REQUIREMENT
------------------
EXOTIC (EXOplanet Transit Interpretation Code) is the reduction engine
that TransitLab drives.  It is a Python package and is NOT included in
this package.

To install EXOTIC, open Tools → Python & EXOTIC Setup and click
"Install Environment" on the Stable card (or on the Pre-release card
for the EXOTIC 4.3.2 development build).  TransitLab creates the
environment and installs EXOTIC and its prerequisites into it.

EXOTIC project:  https://github.com/rzellem/EXOTIC
Reference:       Zellem, Pearson, Blaser et al. 2020, PASP 132, 1017


GETTING STARTED
---------------
1. Launch TransitLab
2. Open Tools → Python & EXOTIC Setup
3. Click "Check System" — if Python or EXOTIC are missing, install them
4. Load your FITS frames in the Data tab
5. Work through the tabs left to right (Data → Image Analysis →
   Parameters → Results)
6. Click "Save & Run EXOTIC" in the top bar when ready
7. Review results in the Results and Visualizer tabs
8. Optionally, search the field for other dips in the Field Scan tab


SUPPORT
-------
Help → Support          — support email and the Exoplanet Watch Slack
Help → Submit Feedback  — submit a bug report or feature request
Tools → Diagnostics     — view and save the session log for troubleshooting
For issues with EXOTIC itself, visit https://github.com/rzellem/EXOTIC
