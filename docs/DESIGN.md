# The design system

Two surfaces draw this product: the Windows window and the page a phone opens. They are built with different
technologies and they are read in different light, and they answer to one set of decisions. This is where those
decisions live.

## The rule

**A view asks; it does not write.** No colour, no font size, no corner radius and no padding is typed into a view.
Each one is a token, defined once, and a test fails the build when a literal appears.

That is not tidiness. A literal in a view is a value the design cannot reach: the day the palette or the scale
moves, half the surface follows and half stays where it was, and nothing says so until somebody looks at a
screenshot. Both surfaces had exactly that failure before the tokens - a dark window with a white text box, a phone
page whose main screen had a palette and whose error screen did not.

## The dashboard

Three dictionaries, in `src/Bridge.Dashboard/Theme/`:

| File | Holds | Swapped by the theme? |
| --- | --- | --- |
| `Dark.xaml` | the dark palette: 21 brushes, the shadow tint, the focus ring | yes |
| `Light.xaml` | the same 21 keys, chosen for a bright room | yes |
| `Scale.xaml` | spacing, type, radii, the paddings the window uses, one elevation shadow | no |

`App.xaml` merges the palette first and the scale second, and every style above them asks for keys. The theme switch
replaces the dictionary at index 0 and nothing else, which is why the scale is a separate file.

**Palette keys are `DynamicResource`, never `StaticResource`.** A static resource is resolved once, when the view is
parsed; replacing the dictionary afterwards repaints nothing that already exists. The first version of the theme
switch used static resources and its only visible effect was on the button's own label: the window said "Dark" over
a dark page.

**The scale** is 4-based: `Space1` 4, `Space2` 8, `Space3` 12, `Space4` 16, `Space5` 24, `Space6` 32. Type is
`FontSizeMicro` 11 through `FontSizeDisplay` 26, in `FontUi` (Segoe UI) or `FontMono` (Consolas) - the monospace
family is for anything the machine reads out: paths, fingerprints, keys, logs. Radii are `RadiusSmall` 4,
`RadiusMedium` 6, `RadiusLarge` 10, `RadiusPill` 999.

**States** are part of the palette, not an afterthought: hover, pressed, disabled and selected brushes for the
controls, and one `FocusRing` per theme, drawn by the Button and TabItem templates as a collapsed overlay border
that appears on `IsKeyboardFocused`.

Not through WPF's `FocusVisualStyle`. That mechanism was the first attempt: it built, it passed every test on a
Linux box, and it threw at run time the moment a control took keyboard focus - a dialog per press, and the only
thing that saw it was the CI probe clicking buttons on Windows. The test now asserts the property (a ring in both
templates, in both palettes) rather than the mechanism.

## The phone page

`MobilePage.Tokens` is the whole of it: one `:root` block of 40 variables - the palette, the translucent colours
that used to be raw `rgba`, and the radii. Every page splices that block into its own style and asks `var(--x)`:
the shell, the pairing page, the spent-link page, the error panel the script draws, the log box, the input field,
the skeleton loader.

Two things cannot use a variable and keep a literal: the manifest's `background_color` and `theme_color`, and the
`theme-color` meta tags, which a browser reads before it parses a stylesheet. A test reads them out of the file and
holds them to `--bg`, so a phone's splash cannot drift from the page it opens.

The page has no light theme. It is read on a phone, often at night, and a second palette there is a decision for
the owner rather than something to infer.

## What the tests hold

- No colour literal in the window or its code-behind; the two palettes define the same keys; both tint the shadow.
- No measurement literal in `App.xaml` or `MainWindow.xaml`; every measurement the window asks for is defined.
- Every interactive style carries the focus ring, and the ring is in both palettes.
- Text box, password box and checkbox have styles, and those styles ask the palette.
- No colour literal in the phone page outside the token block, no `rgba` either; every `var(--x)` is defined
  (`--header-h` excepted - the page's script measures that); the manifest and meta colours equal `--bg`.

## Adding something

1. If it is a colour, add the key to **both** palettes in the same commit - a key in one and not the other is a
   window that half-changes.
2. If it is a distance, size or radius, add it to `Scale.xaml` as a step on the existing scale, not a new number.
3. Ask for it with `DynamicResource`.
4. Run the tests; if one fails, the view wrote a value it should have asked for.
