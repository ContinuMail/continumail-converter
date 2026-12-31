#!/bin/bash
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
# Runs on the server, as root. deploy.sh starts it as a systemd unit of its own, so it goes on when the connection is lost.
# Every command can be run again after it was cut off.
#   install.sh build REVISION FOLDER   build and prove FOLDER/source, then make it the current one. FOLDER is deleted at the end
#   install.sh switch REVISION         make a build that is still here the current one
#   install.sh rollback                the build before the newest one. Doing it twice changes nothing more
#   install.sh suites                  run the .NET suites of the current build
set -euo pipefail
# Ubuntu keeps newer Rust versions here and does not put them in PATH.
for rust in $(ls -d /usr/lib/rust-*/bin 2> /dev/null | sort -V); do PATH=$rust:$PATH; done
root=/opt/continumail-fuzz state=/var/lib/continumail-fuzz user=continumail-fuzz

# The code of packages runs during a build, so nothing is built or tested as root.
as() { runuser -u "$user" -- env HOME="$state/build" TMPDIR="$state/work" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 CARGO_TARGET_DIR="$state/build/target" PATH="$PATH" "$@"; }

use() { # The link is replaced in one step. A batch that runs keeps the build that it started with.
    local build=$root/builds/$1
    [[ $1 =~ ^[0-9a-f]{12}$ && -f $build/revision ]] || { echo "There is no build $1." >&2; exit 2; }
    ln -sfn "$build" "$root/current.new"
    mv -T "$root/current.new" "$root/current"
    install -m 644 "$build"/source/tools/fuzz/server/continumail-fuzz.{service,timer} /etc/systemd/system/
    systemctl daemon-reload
    systemctl enable --now continumail-fuzz.timer
    echo "Now at $1."
}

build() {
    local revision=$1 source=$2/source new=$root/builds/$1 work=$state/build/$1 old
    [[ $revision =~ ^[0-9a-f]{12}$ ]] || { echo "Not a revision: $revision" >&2; exit 2; }
    [[ $2 == */continumail-upload.* ]] || { echo "Not an upload: $2" >&2; exit 2; }
    trap "rm -rf '$2'" EXIT
    old=$(basename "$(readlink -e "$root/current" || true)")
    if [[ ! -f $new/revision ]]; then           # A build gets its name only when it is complete and proven.
        (( $(df --output=avail -k / | tail -1) > 8 * 1024 * 1024 )) || { echo "Less than 8 GB is free." >&2; exit 2; }
        for tool in dotnet cargo python3; do command -v "$tool" > /dev/null || { echo "$tool is missing. See README.md." >&2; exit 2; }; done
        id "$user" &> /dev/null || useradd --system --home-dir "$state" --shell /usr/sbin/nologin "$user"
        install -d -o "$user" -g "$user" -m 750 "$state" "$state/state" "$state/tmp" "$state/work" "$state/build"
        install -d -m 755 "$root" "$root/builds"
        rm -rf "${work:?}" "${new:?}.new"
        cp -r "$source" "$work" && chown -R "$user:$user" "$work"
        # A warning stops nothing here, so any .NET 10 SDK will do. global.json would refuse the one of Ubuntu.
        rm -f "$work/global.json"
        cd "$work"
        as dotnet publish src/Mail2Pst.Cli -c Release --self-contained false -o "$work/out/cli" -m:2
        as cargo build --release --locked --manifest-path tools/pst-validate/Cargo.toml
        as python3 tools/fuzz/test_fuzz.py
        as python3 tools/fuzz/fuzz.py selftest --cli "$work/out/cli/Mail2Pst.Cli" --validator "$state/build/target/release/pst-validate" --work "$state/work/selftest"
        mkdir "$new.new"
        cp -r "$source" "$new.new/source"
        cp -r "$work/out/cli" "$new.new/cli"
        install -m 755 "$state/build/target/release/pst-validate" "$new.new/pst-validate"
        echo "$revision" > "$new.new/revision"
        chown -R root:root "$new.new" && chmod -R go-w,a+rX "$new.new"
        mv "$new.new" "$new"
        cd / && rm -rf "${work:?}" "$state/work/selftest"
    fi
    [[ -z $old || $old == "$revision" ]] || echo "$old" > "$root/previous"
    use "$revision"
    # This build and the one before stay, and one that a batch still uses.
    for build in "$root"/builds/*; do
        [[ $build == "$new" || ${build##*/} == "$(cat "$root/previous" 2> /dev/null)" ]] || pgrep -f "$build/" > /dev/null || rm -rf "$build"
    done
}

suites() {
    local here name out=$state/suites failed=0
    here=$(readlink -e "$root/current")
    rm -rf "$out" && install -d -o "$user" -g "$user" -m 750 "$out"
    cp -r "$here/source" "$out/source" && chown -R "$user:$user" "$out"
    rm -f "$out/source/global.json"        # as in build
    cd "$out/source"
    as dotnet build Mail2Pst.sln -c Release -m:2 > "$out/build.log" 2>&1
    for name in Core Integration Property; do
        as dotnet test "tests/Mail2Pst.$name.Tests" -c Release --no-build > "$out/$name.log" 2>&1 || failed=1
    done
    cat "$here/revision"
    grep -hE "^\s+Failed |^(Passed|Failed)!" "$out"/{Core,Integration,Property}.log
    cd / && rm -rf "$out/source"
    return $failed
}

case "${1:-}" in
build) build "$2" "$3" ;;
switch) use "$2" ;;
rollback) use "$(basename "$(cat "$root/previous")")" ;;
suites) suites ;;
*) echo "See the start of this file." >&2; exit 2 ;;
esac
