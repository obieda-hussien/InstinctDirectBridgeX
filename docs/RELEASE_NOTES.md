# Release notes - v1.19.0

Published 2026-12-31 as tag `v1.19.0`, cut from `main`.

## What this one is for

One product to look at, and a conversation worth having.

- **A design system.** Every colour, font size, corner radius and padding in the window is a token now: two palettes
  (dark and light, switched from the header and remembered), one measurement scale, one elevation shadow tinted by the
  palette. Nothing in a view writes a value of its own, and tests fail the build when one tries. The light theme
  actually swaps - the first version moved the switch's own label and left the window dark, because a static resource
  is resolved once.
- **States.** Hover, pressed, disabled and selected already existed; the keyboard did not. Buttons and tabs draw a
  focus ring in the accent, from their own templates, so the approve and deny buttons say where Return will land.
- **The inputs stop drawing themselves.** Text boxes, the password box and every checkbox were stock Windows chrome:
  a white composer on a dark window, white squares beside each permission. They are palette-driven now.
- **The phone page on one palette.** One `:root` block of 40 variables, and every page asks it - the shell, the pairing
  page, the spent-link page, the error panel, the log box, the input, the skeleton. The manifest and the theme-color
  meta tags are the only literals left, held to the background by a test.
- **Chat, properly.** Threads: the rooms are on the left and picking one changes what a post is addressed to. Message
  states: what you typed is on screen, in "sending", before the first byte goes out, and a message that fails stays
  there with its reason and a Retry. Attachments: files stored content-addressed in the bridge's data directory, the
  same file twice is one file, and the shapes that turn "a file arrived" into "something ran" are refused before
  anything is copied. Unread: kept in the bridge, not the window, so a message that arrives while the dashboard is
  closed is still counted when you open it - the tab reads "Chat (3)" and the title bar carries the count.

## What the tests proved

- 751 unit tests. The design system's rules are tests: no colour literal outside the palettes, no measurement literal
  in a view, both palettes define the same keys, every interactive control draws a focus ring, the phone page writes no
  colour outside its token block, and the manifest's colour equals the page's background.
- Chat: threads are addresses (the route test posts into two rooms and reads one back), a failed send keeps its text
  and retries the same text, an attachment is found from its message and comes back as bytes, a program is refused,
  and unread survives the window being closed and reopened.
- The Windows probe photographs the window in both themes and drives the real confirmation flow, including the
  keyboard focus ring. It is what caught the focus-ring regression: `FocusVisualStyle` built, passed every test on
  Linux, and threw the moment a control took keyboard focus on Windows.

## What this one does not do

- The public address is still off by default, the OpenAI door is still closed on the tunnel origin, and the phone
  cannot change the confirmation gate. Those are the owner's decisions and they are waiting for him.
- The name and the icon are still his pick; nothing was renamed.
