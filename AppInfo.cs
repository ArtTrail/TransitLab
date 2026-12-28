namespace TransitLab;

/// <summary>
/// Single source of truth for the app version — every displayed version string
/// (window title, footer, About, Bug Report, diagnostics log) reads from here.
/// Bump it per release together with <Version> in TransitLab.csproj, which TransitLab.dll carries as its
/// product version: Update Now on macOS/Linux checks the downloaded TransitLab.dll is the version on offer.
/// The regression tests fail when the two differ.
/// </summary>
public static class AppInfo
{
    public const string Version = "3.0.0";
}
