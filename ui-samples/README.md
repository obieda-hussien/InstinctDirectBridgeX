# Two samples of one screen

Phase 2 replaces the WPF dashboard with a Rust UI, and that needs a toolkit decision. A table of features does not
answer the question; two pictures of the same screen do. So this folder holds the same tab of the dashboard, drawn
twice - once in Slint, once in egui - from one file of data, with the dashboard's own window size (986x701) and the
colours from `src/Bridge.Dashboard/Theme/Dark.xaml`.

The screen is the **Connections** tab, because it is a real tab with real content and no state behind it: a heading, one
sentence, and a six-column table. The data in `data/connections.tsv` is what the dashboard drew in
`docs/dashboard/02-tab.png` (windows e2e run 53075458985), copied by hand - same rows, same times, same client name.

Nothing here is part of the product or the build. There is no reference from the solution, no test that runs them, and
nothing in the installer. They exist to answer one question and then be deleted.

## Build and capture

Both need a display, and neither needs a GPU:

```sh
export PKG_CONFIG_PATH=/path/to/fontconfig.pc   # see below
cd slint && cargo build --offline
cd ../egui && cargo build --offline

Xvfb :99 -screen 0 1100x800x24 &
DISPLAY=:99 LIBGL_ALWAYS_SOFTWARE=1 ./target/debug/connections-egui ../data/connections.tsv &
sleep 4
DISPLAY=:99 scrot -o /tmp/egui.png
magick /tmp/egui.png -crop 986x701+0+0 +repage egui.png
```

`LIBGL_ALWAYS_SOFTWARE=1` is for egui: it renders through OpenGL, and the software driver means a machine with no GPU
still draws it. Slint is built with `renderer-software`, so it needs nothing.

Each sample closes itself after six seconds: a capture script should not have to kill a window.

## The fontconfig file

Slint's text stack links fontconfig through `yeslogic-fontconfig-sys`, which asks `pkg-config` for it. An image with the
fontconfig runtime library but not its `.pc` file needs one:

```
prefix=/tmp/pkgs
Name: fontconfig
Description: Font configuration (runtime library)
Version: 2.12.0
Libs: -L${prefix} -lfontconfig
Cflags:
```

with a `libfontconfig.so` symlink to `libfontconfig.so.1` beside it. That is a property of a bare image, not of Slint.
