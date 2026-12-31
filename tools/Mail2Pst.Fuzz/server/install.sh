#!/bin/bash
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
# Runs on the server, as root, from the source of the build. deploy.sh calls it.
#   install.sh REVISION   build and prove a build, then make it the current one and start the timer
# Needs from Ubuntu: dotnet-sdk-10.0 (any .NET 10 SDK) python3 clang libclang-rt-18-dev curl cargo
set -euo pipefail
for rust in $(ls -d /usr/lib/rust-*/bin 2> /dev/null | sort -V); do PATH=$rust:$PATH; done
root=/opt/continumail-harness state=/var/lib/continumail-harness user=continumail-harness

# The driver between libFuzzer and .NET has no release for ARM64, so it is compiled from one known commit.
driver=https://raw.githubusercontent.com/Metalnem/libfuzzer-dotnet/bd39d4e88d715ab460a929943645be2a186cde52/libfuzzer-dotnet.cc
driver_sum=90f019e2e9ad3a0b93c7ecc2c5afb2fbfc8b5aab6aac51c7e0d349ec79354f36
tool=https://api.nuget.org/v3-flatcontainer/sharpfuzz.commandline/2.3.0/sharpfuzz.commandline.2.3.0.nupkg
tool_sum=ffb1892f3787ff186364f4039965c9adeaca42a0dd994511295bf4ba8c5f5b03

revision=${1:-}
[[ $revision =~ ^[0-9a-f]{12}$ ]] || { echo "Not a revision: $revision" >&2; exit 2; }
here=$(cd "$(dirname "$0")/../../.." && pwd)
(( $(df --output=avail -k / | tail -1) > 8 * 1024 * 1024 )) || { echo "Less than 8 GB is free." >&2; exit 2; }
for needed in dotnet python3 clang++ curl cargo; do command -v "$needed" > /dev/null || { echo "$needed is missing." >&2; exit 2; }; done
id "$user" &> /dev/null || useradd --system --home-dir "$state" --shell /usr/sbin/nologin "$user"
install -d -o "$user" -g "$user" -m 750 "$state" "$state/state" "$state/build"
install -d -m 755 "$root" "$root/builds"

# The code of packages runs during a build, so the build is not done as root.
work=$state/build/$revision
rm -rf "$state"/build/????????????                 # also what a deployment that failed has left
cp -r "$here" "$work" && mkdir "$work/tmp" "$work/out" && chown -R "$user:$user" "$work"
as() { runuser -u "$user" -- env HOME="$state/build" TMPDIR="$work/tmp" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 nice -n 15 "$@"; }
get() { # address, checksum, file
    as curl -fsSL --proto =https -o "$3" "$1"
    echo "$2  $3" | sha256sum -c --quiet - || { echo "$3 is not the known file." >&2; exit 2; }
}
# A warning stops nothing here, so any .NET 10 SDK will do. global.json would refuse the one of Ubuntu.
rm -f "$work/global.json"
cd "$work"
get "$driver" "$driver_sum" "$work/tmp/libfuzzer-dotnet.cc"
as mkdir "$work/tmp/packages"
get "$tool" "$tool_sum" "$work/tmp/packages/sharpfuzz.commandline.2.3.0.nupkg"
# The driver ends with a trap when there is a finding. On ARM64 that is SIGTRAP, which libFuzzer does not catch, and the input
# would be lost without a word. It does catch the signal of abort().
as clang++ -O2 -fsanitize=fuzzer '-D__builtin_trap()=abort()' "$work/tmp/libfuzzer-dotnet.cc" -o "$work/out/libfuzzer-dotnet"
as dotnet tool install SharpFuzz.CommandLine --version 2.3.0 --tool-path "$work/tmp/tools" --source "$work/tmp/packages"
as dotnet publish tools/Mail2Pst.Fuzz -c Release --self-contained false -o "$work/out/plain" -m:2
as cp -r "$work/out/plain" "$work/out/instrumented"
as "$work/tmp/tools/sharpfuzz" "$work/out/instrumented/Mail2Pst.Core.dll"
cp tools/Mail2Pst.Fuzz/server/{runner.py,batch.sh} tools/Mail2Pst.Fuzz/README.md "$work/out/" && cp -r tools/Mail2Pst.Fuzz/dict "$work/out/dict"
echo "$revision" > "$work/out/revision"
# The way from libFuzzer to the counters in our code must work, or a quiet run says nothing.
as python3 "$work/out/runner.py" prove --build "$work/out" --state "$work/tmp/prove"

# The second half of a batch: whole profiles through the converter, with the templates of tools/fuzz/more.py.
as dotnet publish src/Mail2Pst.Cli -c Release --self-contained false -o "$work/out/cli" -m:2
as cargo build --release --locked --manifest-path tools/pst-validate/Cargo.toml --target-dir "$work/tmp/rust"
cp "$work/tmp/rust/release/pst-validate" "$work/out/"
for part in tools/fuzz tools/fidelity vendor/PSTFileFormat/NodeDatabse/PSTEncryptionUtils.cs; do
    mkdir -p "$work/out/source/$(dirname $part)" && cp -r "$part" "$work/out/source/$part"
done
as python3 tools/fuzz/more.py selftest --cli "$work/out/cli/Mail2Pst.Cli" --validator "$work/out/pst-validate" --work "$work/tmp/selftest"

new=$root/builds/$revision
systemctl stop continumail-harness.service 2> /dev/null || true        # what it found is kept
rm -rf "$new" && cp -r "$work/out" "$new" && chown -R root:root "$new" && chmod -R go-w,a+rX "$new"
ln -sfn "$new" "$root/current.new" && mv -T "$root/current.new" "$root/current"
install -m 644 "$here"/tools/Mail2Pst.Fuzz/server/continumail-harness.{service,timer} /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now continumail-harness.timer
rm -rf "$work"
for build in "$root"/builds/*; do [[ $build == "$new" ]] || rm -rf "$build"; done
echo "Now at $revision."
