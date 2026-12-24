using System.Linq;

namespace TransitLab.Services;

/// <summary>
/// The first-launch "What's New" popup's short list for a version: the headline features first
/// (shown emphasized), then a few other one-liners. Kept deliberately brief — the Revision History
/// (RevisionHistoryData) has the details. A version with no entry here falls back to its Rev History
/// bullets, so a missing entry never hides the popup.
/// </summary>
public sealed record WhatsNewEntry(string Version, string[] Highlights, string[] Other);

public static class WhatsNewData
{
    public static readonly WhatsNewEntry[] All =
    [
        new("3.0.0",
        [
            "Field Scan tab: finds other transit-like dips in the field",
            "New look: a more compact, cleaner layout",
            "Fits a 1366×768 screen",
            "Reads compressed .fz frames",
            "StarFix: faster, more accurate positions (requires StarFix 2.0.0)",
            "Help → Support: email and the Exoplanet Watch Slack",
            "Fallback plate solver: if one solver fails, the other tries",
            "Automatic update check for the EXOTIC 4.3.2 pre-release (dev)",
            "Archive tab: zip a target's frames, verify, then tidy up",
        ],
        [
            "AAVSO login now uses your email address",
            "Clearer reasons when an AAVSO login or upload fails",
            "Colour-camera Bayer pattern checked against the pixels",
            "Saturated comp stars rejected on floating-point frames",
            "Table headers no longer cut off",
        ]),
    ];

    public static WhatsNewEntry? For(string version) =>
        All.FirstOrDefault(e => e.Version == version);
}
