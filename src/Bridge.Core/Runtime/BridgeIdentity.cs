namespace Bridge.Core.Runtime;

/// <summary>
/// The product's visible name, written once.
///
/// The owner has not chosen a new name yet, and when he does the rename has to be one edit rather than thirty.
/// What this covers is the name as it appears in text the product writes: the window title, the agent prompt, the
/// generated SKILL.md, the install document, the OAuth consent page, the browser host's description, the router's
/// mapping label and the launcher's sentences.
///
/// What it deliberately does not cover:
/// <list type="bullet">
/// <item>The installer's own strings (<c>installer/InstinctDirectBridgeX.nsi</c>): the Start-menu entry, the
/// uninstall entry and the shortcut names are what an existing install upgrades over, and they move in one
/// deliberate pass with the installer, not with a constant.</item>
/// <item>The install directory, the registry keys and the executable names. Those are paths. Renaming a path
/// orphans the data directory, the paired devices and the token of every install already out there.</item>
/// </list>
/// </summary>
public static class BridgeIdentity
{
    /// <summary>The name people see.</summary>
    public const string DisplayName = "Instinct Direct Bridge X";
}
