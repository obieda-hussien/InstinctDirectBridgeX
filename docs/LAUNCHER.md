# The launcher

The dashboard is what a person opens when the bridge is not running: the Start-menu entry, the shortcut on the
desktop, the window Windows left open when it restarted. Until this change, the answer it gave in that state was
`Cannot reach the bridge admin API` and a Refresh button - a sentence about the problem and no way to act on it.
The person then goes looking for the other shortcut, which is the moment a product made of four executables feels
like four executables.

## What it does

When the last status call does not reach the bridge, the top of the **Status** tab shows one card:

- **THE BRIDGE IS NOT RUNNING**, and a sentence saying what the button will do.
- **Start the bridge** - starts the host that shipped beside the window, with the same data directory the window
  is already reading. Same database, same admin token, same paired devices, same journal.
- What happened, in the same place, after the press: started and reconnecting, refused by Windows, or no host
  beside this window.
- The path it looked in, so a missing host is a path and not a mystery.

Then it retries the admin API a dozen times over about eight seconds. A host that was just started needs a
moment; a window that said "still offline" about a bridge that was already up would be worse than no button.

The card disappears as soon as a status call succeeds, because its visibility is the offline state itself.

## What it does not do

- It does not open the tunnel. Internet access stays behind Connect on the Internet Access tab, where the banner
  and the auto-close live.
- It does not start a second host if one is already answering: the card is not there when the bridge is up.
- It does not change any setting, and it does not run elevated. A host that needs administrator rights asks for
  them the way it always did.

## Where the code is

- `src/Bridge.Core/Runtime/BridgeLauncher.cs` - resolving the host beside the window, starting it with the
  window's data directory, and the sentences for each outcome. In Core rather than in the WPF project so the
  logic is testable on a machine with no Windows.
- `src/Bridge.Dashboard/ViewModels/MainViewModel.cs` - `StartBridgeCommand`, `IsOffline`, `LauncherMessage`,
  `LauncherLooked`, `CanStartBridge`.
- `src/Bridge.Dashboard/MainWindow.xaml` - the card, first in the Status tab.
- `tests/Bridge.Tests/BridgeLauncherTests.cs` - where it looks, the data directory travelling with the start,
  and both failure paths.
- `tests/Bridge.Tests/DashboardBindingsTests.cs` - every `{Binding Name}` in the window has to name a public
  member. WPF resolves bindings at run time and says nothing when the name is wrong, so without this a card can
  ship with a property called `CanStartBridge` and a binding reading `CanStartBridgex` and still build green.

## What is not proven yet

No picture shows the card. The dashboard probe runs with the bridge up, which is exactly when the card is hidden,
so the evidence covers the window around it rather than the card itself. The card is proven to compile, to bind
(see the binding test), and to sit first in the Status tab ahead of the start-with-Windows switch. The next step
is an offline capture: start the dashboard with no host, photograph it, then start the host and carry on.
