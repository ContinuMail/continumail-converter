#!/bin/bash
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
# Runs on your own computer, in Git Bash. It sends the source of one commit, never the working folder.
#   deploy.sh SSH-CONFIG HOST [COMMIT]     build and prove a commit there, and make it the current one
#   deploy.sh SSH-CONFIG HOST --status     the summary
#   deploy.sh SSH-CONFIG HOST --fetch DIR  copy the findings to DIR
#   deploy.sh SSH-CONFIG HOST --stop       no more batches. A new deployment starts them again.
#   deploy.sh SSH-CONFIG HOST --log        follow, or read again, the last deployment
# A deployment goes on there when the connection is lost. Then use --log.
set -euo pipefail
config=$1 host=$2 what=${3:-HEAD}
unit=continumail-harness-deploy log=/var/log/continumail-harness-deploy.log
go() { ssh -F "$config" -o BatchMode=yes -o ConnectTimeout=20 -o ServerAliveInterval=15 -o ServerAliveCountMax=3 "$host" "$@"; }

follow() { # The last line of the log says how it ended.
    local last misses=0
    while true; do
        if last=$(go "sudo tail -n 1 $log"); then
            misses=0
            if [[ $last == "ended with "* ]]; then go "sudo tail -n 25 $log"; return "${last##* }"; fi
        elif (( ++misses >= 5 )); then
            echo "No connection. The work goes on there. Use --log later." >&2
            return 4
        fi
        sleep 10
    done
}

case "$what" in
--status) go 'systemctl list-timers continumail-harness.timer --no-pager; systemctl status continumail-harness.service --no-pager -n 5; sudo cat /var/lib/continumail-harness/state/{,templates/}summary.md' ;;
--fetch) mkdir -p "$4" && go 'sudo tar -C /var/lib/continumail-harness/state -cz findings state.json summary.md templates/findings templates/summary.md' | tar -xz -C "$4" ;;
--stop) go 'sudo systemctl disable --now continumail-harness.timer; sudo systemctl stop continumail-harness.service' ;;
--log) follow ;;
*)
    cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
    commit=$(git rev-parse --verify "$what^{commit}")
    revision=${commit:0:12}
    go "! systemctl is-active --quiet $unit" || { echo "Another deployment is still running there, or there is no connection. Use --log." >&2; exit 3; }
    echo "Sending $revision."
    folder=$(go 'echo ~')/harness-$revision
    git archive --format=tar.gz "$commit" | go "rm -rf $folder && mkdir $folder && tar -xzm -C $folder"
    go "echo started | sudo tee $log > /dev/null
        sudo systemd-run --quiet --collect --unit=$unit bash -c 'bash $folder/tools/Mail2Pst.Fuzz/server/install.sh $revision >> $log 2>&1; echo \"ended with \$?\" >> $log; rm -rf $folder'"
    follow
    ;;
esac
