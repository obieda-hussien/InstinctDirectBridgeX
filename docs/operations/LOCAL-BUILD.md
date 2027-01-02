# Building and testing without CI

CI is the compiler for this repo, but it is not the only way to catch a mistake. Everything below runs
on a plain Linux box with no Windows runner and no repository secrets. It takes about four minutes the
first time, most of it the SDK download.

What it proves: the solution compiles, the unit tests pass, the version gate passes, and the installer
script still builds. What it does not prove: anything that needs Windows - the job objects, the
registry, the shortcuts, the certificate, the actual install/uninstall/upgrade flows. Those are what
`windows-e2e.yml` is for, and a green run here is not a substitute for it.

## 1. The .NET SDK

```bash
curl -sSL -o /tmp/dotnet-install.sh https://dot.net/v1/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
/tmp/dotnet-install.sh --channel 10.0 --install-dir /workspace/dotnet --no-path
export DOTNET_ROOT=/workspace/dotnet PATH=/workspace/dotnet:$PATH
dotnet --version   # 10.0.4xx
```

Install into `/workspace` rather than a home directory: it survives an environment rebuild, and the SDK
is about 800 MB.

## 2. Build and test

```bash
cd /workspace/bridge
dotnet build InstinctDirectBridgeX.slnx -c Release --nologo
dotnet test tests/Bridge.Tests/Bridge.Tests.csproj -c Release --nologo
python3 scripts/check_version.py
python3 -m unittest discover -s tests -p "test_*.py"
```

The Windows projects (`Bridge.Dashboard`, `Bridge.Desktop`, `Bridge.Elevated`, `Bridge.Server`) set
`EnableWindowsTargeting`, which is why the whole solution builds on Linux - the same thing the ubuntu
job in `ci.yml` relies on. Expect 257 unit tests and a dozen warnings; the warnings are old and none of
them fail the build.

## 3. The installer, on Linux

`makensis` is not installed in the sandbox and `apt` has no package lists, but NSIS runs on Linux once
its binaries and its data package are unpacked somewhere writable:

```bash
mkdir -p /tmp/mk && cd /tmp/mk
curl -O http://ftp.debian.org/debian/pool/main/n/nsis/nsis_3.06.1-1_amd64.deb
curl -O http://ftp.debian.org/debian/pool/main/n/nsis/nsis-common_3.06.1-1_all.deb
dpkg-deb -x nsis_3.06.1-1_amd64.deb ./root
dpkg-deb -x nsis-common_3.06.1-1_all.deb ./root
export NSISDIR=/tmp/mk/root/usr/share/nsis
```

The script needs a file for every `File` instruction, so stub the published binaries and the OmniLink
payload - the build is checking the script, not the artifact:

```bash
mkdir -p /tmp/pub /tmp/omni/omni-runtime/bin
for f in InstinctBridgeX.exe InstinctBridgeXDashboard.exe Bridge.Elevated.exe; do printf dummy > /tmp/pub/$f; done
head -c 5000 /dev/urandom > /tmp/omni/omni-sidecar.jar
head -c 300 /dev/urandom > /tmp/omni/omni-runtime/bin/java.exe

cd /workspace/bridge
/tmp/mk/root/usr/bin/makensis -NOCD \
  -DSERVER_EXE=/tmp/pub/InstinctBridgeX.exe \
  -DDASHBOARD_EXE=/tmp/pub/InstinctBridgeXDashboard.exe \
  -DELEVATED_EXE=/tmp/pub/Bridge.Elevated.exe \
  -DVERSION=0.7.2-pre -DASSEMBLYVERSION=0.7.2 \
  -DINSTALL_MD="$PWD/docs/INSTALL.md" -DOMNI_DIR=/tmp/omni \
  installer/InstinctDirectBridgeX.nsi
rm -f InstinctDirectBridgeX-0.7.2-pre-setup.exe
```

A successful run prints "Install: 4 pages ... Uninstall: 2 pages ..." and writes the setup `.exe` into
the current directory; delete it, it is a stub. `SetCompressor` and `${GetTime}` do not mix: a `${GetTime}`
call anywhere in the script fails the compile with "can't change compressor after data already got
compressed", which is why the OmniLink checks read file versions instead of timestamps.

## 4. What is still only CI

`windows-e2e.yml` owns the gates that need a real Windows machine: install, upgrade over the previous
release, uninstall leaving nothing behind, the dashboard pixels, and the confirmation gate end to end.
When Actions minutes are unavailable, those gates are unproven - say so rather than calling them green.
