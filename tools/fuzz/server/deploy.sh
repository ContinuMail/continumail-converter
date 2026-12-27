#!/bin/bash
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
# Runs on your own computer, in Git Bash. It sends the source of one commit, never the working folder.
#   deploy.sh SSH-CONFIG HOST [COMMIT]          build and prove a commit there, and make it the current one
#   deploy.sh SSH-CONFIG HOST --rollback        the build before the newest one
#   deploy.sh SSH-CONFIG HOST --switch REVISION
#   deploy.sh SSH-CONFIG HOST --suites          run the .NET suites there
#   deploy.sh SSH-CONFIG HOST --log             follow, or read again, the last of the commands above
#   deploy.sh SSH-CONFIG HOST --status          the summary of the fuzzer
#   deploy.sh SSH-CONFIG HOST --fetch DIR       copy the findings to DIR
# The work goes on there when the connection is lost. Then use --log, or run the same command again.
set -euo pipefail
config=$1 host=$2 what=${3:-HEAD}
unit=continumail-deploy log=/var/log/continumail-deploy.log
go() { ssh -F "$config" -o BatchMode=yes -o ConnectTimeout=20 -o ServerAliveInterval=15 -o ServerAliveCountMax=3 "$host" "$@"; }

idle() { go "! systemctl is-active --quiet $unit" || { echo "Another command is still running there, or there is no connection. Use --log." >&2; exit 3; }; }

start() { # COMMAND: runs it as a unit there. The last line of the log says how it ended.
    idle
    go "echo started | sudo tee $log > /dev/null
        sudo systemd-run --quiet --collect --unit=$unit bash -c '$1 >> $log 2>&1; echo \"ended with \$?\" >> $log'"
}

follow() {
    local last misses=0
    while true; do
        if last=$(go "sudo tail -n 1 $log"); then
            misses=0
            if [[ $last == "ended with "* ]]; then go "sudo grep -v '^ok \|Compiling\|warning' $log | tail -n 25"; return "${last##* }"; fi
        elif (( ++misses >= 5 )); then
            echo "No connection. The work goes on there. Use --log later." >&2
            return 4
        fi
        sleep 10
    done
}

current=/opt/continumail-fuzz/current/source/tools/fuzz/server/install.sh
case "$what" in
--rollback) start "bash $current rollback" && follow ;;
--switch) [[ $4 =~ ^[0-9a-f]{12}$ ]] && start "bash $current switch $4" && follow ;;
--suites) start "bash $current suites" && follow ;;
--log) follow ;;
--status) go 'systemctl list-timers continumail-fuzz.timer --no-pager; systemctl status continumail-fuzz.service --no-pager -n 5; sudo cat /var/lib/continumail-fuzz/state/summary.md' ;;
--fetch) mkdir -p "$4" && go 'sudo tar -C /var/lib/continumail-fuzz/state -cz findings summary.json summary.md' | tar -xz -C "$4" ;;
*)
    cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
    commit=$(git rev-parse --verify "$what^{commit}")
    revision=${commit:0:12}
    packed=$(mktemp)
    trap 'rm -f "$packed"' EXIT
    git archive --format=tar.gz -o "$packed.tar.gz" "$commit" && mv "$packed.tar.gz" "$packed"
    sum=$(sha256sum < "$packed" | cut -d' ' -f1)
    idle
    echo "Sending $revision."
    # Into a new folder, checked there. An upload that was cut off is never unpacked.
    go 'find ~ -maxdepth 1 -name "continumail-upload.*" -mmin +120 -exec rm -rf {} +'     # left by uploads that were cut off
    folder=$(go 'mktemp -d ~/continumail-upload.XXXXXX')
    go "cat > $folder/source.tar.gz" < "$packed"
    go "cd $folder && echo '$sum  source.tar.gz' | sha256sum --check --quiet && mkdir source && tar --warning=no-timestamp -xzf source.tar.gz -C source"
    start "bash $folder/source/tools/fuzz/server/install.sh build $revision $folder"
    follow
    ;;
esac
