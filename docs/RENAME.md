# Renaming the product

The name is the owner's decision. Until he makes it, nothing here happens: the installer, the window title, the
executables and the Start-menu entry all still read Instinct Direct Bridge X, and no icon is set.

This is the list of what a rename touches, so it is one deliberate pass instead of a slow drift.

## What follows the name

`Bridge.Core/Runtime/BridgeIdentity.cs` holds `DisplayName`, and these read it:

| Where the name shows | File |
| --- | --- |
| the window title | `src/Bridge.Dashboard/MainWindow.xaml.cs` |
| the dashboard's error box | `src/Bridge.Dashboard/App.xaml.cs` |
| the agent prompt the dashboard copies | `src/Bridge.Core/AgentPrompt.cs` |
| the generated SKILL.md | `src/Bridge.Mcp/Runtime/SkillText.cs` |
| the install document at `/install.md` | `src/Bridge.Mcp/Public/InstallDocument.cs` |
| the OAuth consent page | `src/Bridge.Mcp/Security/OAuthEndpoints.cs` |
| the browser host's manifest description | `src/Bridge.Mcp/Browser/BrowserHostRegistration.cs` |
| the router's mapping label | `src/Bridge.Mcp/Tools/NetworkTools.cs` |
| the launcher's sentences | `src/Bridge.Core/Runtime/BridgeLauncher.cs` |
| the certificate's subject on a new install | `src/Bridge.Core/Security/CertificateStore.cs` |

A test fails if the literal appears anywhere else under `src/`, and another fails if one of these stops asking for
the constant.

## What deliberately does not follow it

- **The installer's strings** (`installer/InstinctDirectBridgeX.nsi`, 14 of them): the Start-menu entry, the
  uninstall entry, the shortcut names and the app name in Apps and Features. These are what an existing install
  upgrades over. Renaming them in the same release as everything else means one deliberate installer change, tested
  by the upgrade job, not a constant that quietly renames half a product.
- **The install directory, the registry keys and the executable names.** Those are paths. Renaming a path orphans
  the data directory, the paired devices and the admin token of every install already out there. A rename changes
  what people read, not where the product lives.
- **The repository name and the release asset names.** They are the download URL of every past release.

## The order for the pass

1. `BridgeIdentity.DisplayName` and the installer's 14 strings, in one commit.
2. The window icon, the installer icon and the phone page's icons, from the same mark.
3. `README.md`, `SECURITY.md` and the release notes for the version that carries the rename.
4. A release, cut from green, with the upgrade job proving an install of the old name upgrades to the new one and
   keeps its journal, its token and its paired devices.

## What is already done

The shortlist is in a File the owner can open: meanings, how each reads in English and Arabic, what already uses
the name, the domain state, and each name set as a mark at real size. Nothing is renamed until he picks one.
