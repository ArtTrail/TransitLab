# TransitLab

**TransitLab** is a cross-platform desktop launcher and workflow assistant for the [EXOTIC](https://github.com/rzellem/EXOTIC) exoplanet transit reduction pipeline. It guides you through every step of a reduction run — from loading raw FITS frames to submitting results to AAVSO — all from a single tabbed interface. Runs on Windows, macOS (Apple Silicon), and Linux.

> Powered by EXOTIC (Zellem, Pearson, Blaser et al. 2020, PASP 132)

---

## Screenshots

![Visualizer](Assets/Screenshots/Visualizer.png)
*Transit geometry visualizer with real-time animated transit preview and light curve*

![Image Analysis](Assets/Screenshots/ImageAnalysis.png)
*Image Analysis tab — scan, flag, and exclude frames; pick target and comparison stars*

![Parameters](Assets/Screenshots/Parameters.png)
*Parameters tab — automatic target lookup from the NASA Exoplanet Archive*

![Results](Assets/Screenshots/Results.png)
*Results tab — EXOTIC output log and AAVSO submission*

![History](Assets/Screenshots/History.png)
*Session history browser with sortable observation records*

---

## Features

- **Guided workflow** — tabbed interface walks you through Data → Image Analysis → Parameters → Results
- **Automatic plate solving** — via astrometry.net (online) or ASTAP (local, offline)
- **NASA Exoplanet Archive integration** — target parameters fetched automatically by planet name
- **AAVSO comparison star selection** — comparison stars fetched and selected automatically
- **Field Scan** — after your target's light curve is done, searches every Gaia star to G 15 in the same night's frames for other transit-like dips, with automatic checks for cloud, setup changes, blends, known variables, known planets and TOIs
- **Transit geometry visualizer** — real-time animated transit preview with Mandel & Agol light curve physics
- **Session history** — browse, export, and import past reduction records
- **Automation mode** — unattended reduction; monitors a folder and runs the full pipeline automatically when frames stop arriving
- **Python & EXOTIC setup wizard** — install, upgrade, or uninstall EXOTIC without touching the command line
- **AAVSO submission** — log in and upload results to AAVSO Exoplanet Watch directly from the app
- **Submit Feedback** — send bug reports and feature requests directly from the app (Help → Submit Feedback)

---

## Requirements

| | |
|---|---|
| **Windows** | Windows 10 (64-bit) or later |
| **macOS** | macOS 11 Big Sur or later, Apple Silicon (ARM64) or Intel (x64) |
| **Linux** | Ubuntu 20.04 or later (x64); on a minimal install, also `libicu` and `libssl` (e.g. `sudo apt-get install libicu-dev libssl-dev`) |
| **Python** | 3.10–3.12 for stable EXOTIC (3.10.11 recommended); 3.12–3.14 for the EXOTIC pre-release |
| **EXOTIC** | Installed via the built-in setup wizard |
| **.NET** | Not required — runtime is bundled in the download |

---

## Installation

1. Download the latest release for your platform from **[Releases](https://github.com/ArtTrail/TransitLab/releases/latest)**
   - **Windows:** `TransitLab-v3.0.0-win-x64.zip` — extract and run `TransitLab.exe` (or use the Inno Setup installer, `TransitLab-Setup-v3.0.0.exe`)
   - **macOS (Apple Silicon):** `TransitLab-v3.0.0-osx-arm64.dmg` — drag to Applications, right-click → Open the first time
   - **macOS (Intel):** `TransitLab-v3.0.0-osx-x64.dmg` — drag to Applications, right-click → Open the first time
   - **Linux:** `TransitLab-v3.0.0-linux-x64.tar.gz` — unpack it into a folder of its own (`mkdir TransitLab && tar -xzf TransitLab-v3.0.0-linux-x64.tar.gz -C TransitLab`) and run `./TransitLab`
2. Open **Tools → Python & EXOTIC Setup** and click **Check System** to verify or install Python and EXOTIC

No installer required. No .NET installation required.

**Updates:** when a new version is out, a banner offers **Update Now**, which downloads it, checks it against its signature, installs it and reopens TransitLab — on Windows (installer copies), macOS and Linux. On macOS and Linux this starts with version 3.0.0, so moving to 3.0.0 itself is a manual install. On Linux, keep TransitLab in a folder of its own: Update Now won't replace a folder that holds other files.

---

## Getting Started

1. Load your calibrated FITS frames in the **Data** tab
2. Scan and review frames in the **Image Analysis** tab
3. Enter target and equipment details in the **Parameters** tab (or let TransitLab fetch them automatically)
4. Click **Save & Run EXOTIC** in the top bar
5. Review the light curve in the **Results** and **Visualizer** tabs
6. Submit to AAVSO directly from the Results tab
7. Optionally, search the rest of the field for other dips in the **Field Scan** tab

See the built-in User Guide (**Help → User Guide**) for full documentation.

---

## License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

---

## About

© Art Trail 2026  
Built on [EXOTIC](https://github.com/rzellem/EXOTIC) — Zellem, Pearson, Blaser et al. 2020, PASP 132, 1017  
Developed with [Avalonia UI](https://avaloniaui.net) and .NET 8
