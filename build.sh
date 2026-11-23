#!/usr/bin/env bash
# Usage:
#   ./build.sh          Build SpeedLimitLanding.dll and install it to <KSPDir>/GameData/SpeedLimitLanding/Plugins/.
#                       Also removes the test harness if an earlier test run left it behind.
#   ./build.sh check    The gate that needs no game: the unit tests (guidance, simulator, planner) and a clean build of
#                       every project. Installs nothing.
#   ./build.sh test     Build, install, then the in-game test: install the dev-only test harness, launch KSP with
#                       -speedlimitlanding-test on the mod's own test save, wait for the harness to finish, remove it.
#                       Writes the screenshots, the harness log and the saves check to docs/test-evidence/.
#                       SPEEDLIMITLANDING_PROOFS picks proofs (refuse, land, electric; default refuse,land), to rerun just one part.
#   ./build.sh restore  Put back the settings an interrupted test run backed up (MechJeb's, BetterTimeWarp's, KSP's
#                       settings.cfg), check them, and delete the backup once every check passes. KSP must be closed.
#                       A test run refuses to start while such a backup exists.
#   ./build.sh release  Build and write release/SpeedLimitLanding-<version>.zip with exactly what goes in GameData.
#
# KSPDir comes from local.props (copy local.props.example to start).
set -euo pipefail

cd "$(dirname "$0")"
repo="$(pwd)"
mode="${1:-install}"
config=Release

plugin_project="src/SpeedLimitLanding/SpeedLimitLanding.csproj"
harness_project="src/SpeedLimitLanding.TestHarness/SpeedLimitLanding.TestHarness.csproj"
tests_project="tests/SpeedLimitLanding.Core.Tests"

if [[ ! -f local.props ]]; then
    echo "local.props is missing. Copy local.props.example to local.props and set KSPDir." >&2
    exit 1
fi

ksp_dir="$(dotnet msbuild "$plugin_project" -nologo -getProperty:KSPDir)"
plugin_dest="$ksp_dir/GameData/SpeedLimitLanding/Plugins"
harness_dir="$ksp_dir/GameData/SpeedLimitLandingTestHarness"

remove_harness() {
    if [[ -e "$harness_dir" ]]; then
        rm -rf "${harness_dir:?}"
        echo "Removed test harness from $harness_dir"
    fi
}

install_plugin() {
    dotnet build "$plugin_project" -c "$config" -nologo
    mkdir -p "$plugin_dest"
    cp "src/SpeedLimitLanding/bin/$config/SpeedLimitLanding.dll" "src/SpeedLimitLanding/bin/$config/SpeedLimitLanding.Core.dll" "$plugin_dest/"
    echo "Installed SpeedLimitLanding.dll and SpeedLimitLanding.Core.dll -> $plugin_dest/"
}

# KSP running (the Linux build, or the Windows one under Proton), or another session's Flip and Burn test in flight:
# either way the game isn't ours to start.
ksp_running() { pgrep -x KSP.x86_64 >/dev/null || pgrep -f 'KSP_x64\.exe' >/dev/null; }
fab_backup="${XDG_STATE_HOME:-$HOME/.local/state}/flip-and-burn/test-backup"
game_busy() {
    if ksp_running; then echo "KSP is running (Kris playing, or another test). Close it first."; return 0; fi
    if [[ -e "$fab_backup" ]]; then echo "A Flip and Burn test run is in progress or wasn't restored ($fab_backup exists)."; return 0; fi
    local pid
    for pid in $(pgrep -f 'build\.sh' || true); do
        if [[ "$(readlink "/proc/$pid/cwd" 2>/dev/null)" == *flip-and-burn* ]]; then echo "Flip and Burn's build.sh is running."; return 0; fi
    done
    return 1
}

case "$mode" in
    check)
        dotnet test "$tests_project" -nologo
        dotnet build "$plugin_project" -c "$config" -nologo
        dotnet build "$harness_project" -c "$config" -nologo
        echo "CHECK PASSED"
        exit 0
        ;;
    release)
        dotnet build "$plugin_project" -c "$config" -nologo
        version="$(dotnet msbuild "$plugin_project" -nologo -getProperty:Version)"
        stage="$(mktemp -d)"
        mod="$stage/GameData/SpeedLimitLanding"
        mkdir -p "$mod/Plugins" release
        cp "src/SpeedLimitLanding/bin/$config/SpeedLimitLanding.dll" "src/SpeedLimitLanding/bin/$config/SpeedLimitLanding.Core.dll" "$mod/Plugins/"
        cp LICENSE "$mod/LICENSE.txt"
        cat > "$mod/README.txt" <<TXT
Speed Limit Landing $version
Land at a target without ever going faster than a speed limit over the ground, as a MechJeb window.

Needs KSP 1.12.x and MechJeb2 2.15 or later.
Install: copy the SpeedLimitLanding folder into your KSP GameData folder.

Public domain (the Unlicense): use it for anything.
TXT
        zip="$repo/release/SpeedLimitLanding-$version.zip"
        rm -f "$zip"
        (cd "$stage" && zip -q -r -X "$zip" GameData)
        rm -rf "${stage:?}"
        echo "Wrote $zip:"
        unzip -l "$zip"
        exit 0
        ;;
    install)
        if ksp_running; then echo "KSP is running. Close it before installing." >&2; exit 1; fi
        install_plugin
        remove_harness
        exit 0
        ;;
    test|restore)
        ;;
    *)
        echo "Unknown mode '$mode'. Use: ./build.sh, ./build.sh check, ./build.sh test, ./build.sh restore or ./build.sh release" >&2
        exit 2
        ;;
esac

# ---------------------------------------------------------------- test run

ksp_bin="$ksp_dir/KSP.x86_64"
ksp_log="$ksp_dir/KSP.log"
test_save="$ksp_dir/saves/SpeedLimitLanding-Test"
source_save="$ksp_dir/saves/North Kerbia"     # read only: the test save starts as a copy of its quicksave
mj_settings="$ksp_dir/GameData/MechJeb2/Plugins/PluginData/MechJeb2"
btw_settings="$ksp_dir/GameData/BetterTimeWarp/PluginData/BetterTimeWarp.cfg"
shot_dir="$ksp_dir/SpeedLimitLandingTest"
evidence="$repo/docs/test-evidence"
proofs="${SPEEDLIMITLANDING_PROOFS:-}"
stall_seconds=180          # KSP.log silent this long counts as a stall
max_launches=3             # first launch plus up to 2 relaunches after a startup lock-up
overall_timeout=5400       # seconds
# Outside /tmp, so a crash or a restart can't lose Kris's settings; kept until the restore check passes.
backup_dir="${SPEEDLIMITLANDING_BACKUP_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/speed-limit-landing/test-backup}"

restore_backups() {
    local ok=1
    if [[ -d "$backup_dir/MechJeb2" ]]; then
        rm -rf "$mj_settings"
        cp -a "$backup_dir/MechJeb2" "$mj_settings"
        echo "Restored MechJeb settings in $mj_settings"
    fi
    if [[ -f "$backup_dir/BetterTimeWarp.cfg" ]]; then
        cp -p "$backup_dir/BetterTimeWarp.cfg" "$btw_settings"
        echo "Restored $btw_settings"
    fi
    if [[ -f "$backup_dir/settings.cfg" ]]; then
        cp -p "$backup_dir/settings.cfg" "$ksp_dir/settings.cfg"
        echo "Restored $ksp_dir/settings.cfg"
    fi
    if [[ -d "$backup_dir/MechJeb2" ]]; then
        if diff -rq "$backup_dir/MechJeb2" "$mj_settings" >/dev/null; then
            echo "Checked: MechJeb settings identical to before the run ($(find "$mj_settings" -type f | wc -l) files)"
        else
            echo "MechJeb settings DIFFER from before the run" >&2; ok=0
        fi
    fi
    local pair saved live
    for pair in "BetterTimeWarp.cfg:$btw_settings" "settings.cfg:$ksp_dir/settings.cfg"; do
        saved="$backup_dir/${pair%%:*}" live="${pair#*:}"
        [[ -f "$saved" ]] || continue
        if cmp -s "$saved" "$live"; then echo "Checked: $live identical to before the run"
        else echo "$live DIFFERS from before the run" >&2; ok=0; fi
    done
    if (( ok )); then
        rm -rf "${backup_dir:?}"
        echo "Every check passed; the backup is deleted."
        return 0
    fi
    echo "A check failed: the backup is kept in $backup_dir. Fix what differs, then run ./build.sh restore." >&2
    return 1
}

if msg="$(game_busy)"; then echo "$msg Nothing was started." >&2; exit 1; fi

if [[ "$mode" == restore ]]; then
    if [[ ! -d "$backup_dir" ]]; then echo "No test-run backup to restore ($backup_dir doesn't exist): nothing to do."; exit 0; fi
    if [[ ! -f "$backup_dir/complete" ]]; then
        echo "That backup is incomplete (the run stopped while making it), so it isn't restored automatically: $backup_dir" >&2
        exit 1
    fi
    remove_harness
    restore_backups
    exit $?
fi

if [[ -e "$backup_dir" ]]; then
    echo "An earlier test run's backup of your settings was never restored: $backup_dir" >&2
    echo "Nothing was started. With KSP closed, run ./build.sh restore to put it back and check it." >&2
    exit 1
fi

# The mod's own test save: made once from North Kerbia's quicksave (that save is only read), never one of Kris's saves.
if [[ ! -f "$test_save/quicksave.sfs" ]]; then
    echo "Creating the test save $test_save from a copy of $source_save/quicksave.sfs"
    mkdir -p "$test_save/Ships/VAB" "$test_save/Ships/SPH" "$test_save/Subassemblies"
    cp -p "$source_save/quicksave.sfs" "$source_save/quicksave.loadmeta" "$test_save/"
    for f in WarpPlugin.cfg craft.tags; do [[ -f "$source_save/$f" ]] && cp -p "$source_save/$f" "$test_save/"; done
fi
cp "tests/craft/SLL Test Lander.craft" "tests/craft/SLL Electric Lander.craft" "$test_save/Ships/VAB/"
# Every run starts from the same game state.
cp -p "$test_save/quicksave.sfs" "$test_save/persistent.sfs"
cp -p "$test_save/quicksave.loadmeta" "$test_save/persistent.loadmeta"

install_plugin
dotnet build "$harness_project" -c "$config" -nologo

mkdir -p "$backup_dir"
echo "$(date '+%Y-%m-%d %H:%M:%S %z'), ./build.sh test at $(git rev-parse --short HEAD 2>/dev/null || echo '?'), proofs '${proofs:-all}'" > "$backup_dir/started"
cp -a "$mj_settings" "$backup_dir/MechJeb2"
cp -p "$ksp_dir/settings.cfg" "$backup_dir/settings.cfg"
[[ -f "$btw_settings" ]] && cp -p "$btw_settings" "$backup_dir/BetterTimeWarp.cfg"
touch "$backup_dir/complete"

# Kris's saves: fingerprinted now and after, to show the run left them alone (the two test saves aside).
fingerprint_saves() {
    (cd "$ksp_dir/saves" && find . \( -path ./SpeedLimitLanding-Test -o -path ./FlipAndBurn-Test \) -prune -o -type f -print0 | sort -z | xargs -0 sha256sum)
}
fingerprint_saves > "$backup_dir/saves-before.sha256"

cleanup() {
    if pgrep -x KSP.x86_64 >/dev/null && [[ -f "$backup_dir/launched" ]]; then
        pkill -x KSP.x86_64 2>/dev/null || true
        for _ in $(seq 1 15); do pgrep -x KSP.x86_64 >/dev/null || break; sleep 1; done
        pkill -9 -x KSP.x86_64 2>/dev/null || true
    fi
    remove_harness
    restore_backups || true
}
trap cleanup EXIT

mkdir -p "$shot_dir"
rm -f "${shot_dir:?}"/*.png

external_capture() {
    local shot="$1" win
    command -v ffmpeg >/dev/null && command -v xwininfo >/dev/null || { echo "External capture needs ffmpeg and xwininfo" >&2; return; }
    win="$(xwininfo -root -tree 2>/dev/null | grep '("KSP.x86_64"' | head -1 | awk '{print $1}')"
    [[ -n "$win" ]] || { echo "External capture: KSP window not found." >&2; return; }
    if ffmpeg -hide_banner -loglevel error -y -f x11grab -window_id "$win" -i "${DISPLAY:-:0}" -frames:v 1 "$shot.tmp.png"; then
        mv "$shot.tmp.png" "$shot"
        echo "$(date +%T) External capture saved to $shot"
    fi
}
declare -A external_done=()

mkdir -p "$harness_dir/Plugins"
cp "src/SpeedLimitLanding.TestHarness/bin/$config/SpeedLimitLanding.TestHarness.dll" "$harness_dir/Plugins/"
echo "Installed test harness -> $harness_dir/Plugins/"

launch() {
    # Checked once more right before the launch: Kris or the other session may have started KSP meanwhile.
    if msg="$(game_busy)"; then echo "$msg Not launching." >&2; return 1; fi
    : > "$ksp_log"
    touch "$backup_dir/launched"
    (cd "$ksp_dir" && SPEEDLIMITLANDING_PROOFS="$proofs" nohup "$ksp_bin" -speedlimitlanding-test >/dev/null 2>&1 &)
    echo "$(date +%T) Launched KSP with -speedlimitlanding-test (launch $1 of at most $max_launches)"
}

run_start=$(date +%s)
launches=1 last_size=-1 still=0 finished=0 last_report=$run_start
launch $launches || exit 1
sleep 5
while true; do
    now=$(date +%s)
    if (( now - run_start > overall_timeout )); then echo "Gave up after ${overall_timeout}s." >&2; break; fi
    if grep -a -q -E '\[SpeedLimitLanding.Test\] step [0-9]+: done' "$ksp_log" 2>/dev/null; then
        echo "$(date +%T) Harness finished; waiting for KSP to exit"
        for _ in $(seq 1 120); do pgrep -x KSP.x86_64 >/dev/null || break; sleep 1; done
        finished=1
        break
    fi
    while IFS= read -r request; do
        [[ -n "$request" && -z "${external_done[$request]:-}" ]] || continue
        external_capture "$request"
        external_done[$request]=1
    done < <(grep -a -o 'external capture requested: .*\.png' "$ksp_log" 2>/dev/null | sed 's/^external capture requested: //')
    if ! pgrep -x KSP.x86_64 >/dev/null; then echo "$(date +%T) KSP exited before the harness finished." >&2; break; fi
    size=$(stat -c %s "$ksp_log" 2>/dev/null || echo 0)
    if [[ "$size" == "$last_size" ]]; then still=$((still + 5)); else still=0; last_size=$size; fi
    # KSP buffers KSP.log, so once the harness runs (and has its own time limits) only a long silence counts as a hang.
    limit=$stall_seconds
    grep -a -q '\[SpeedLimitLanding.Test\] step 1' "$ksp_log" && limit=900
    if (( still >= limit )); then
        if grep -a -q '\[SpeedLimitLanding.Test\] step 1' "$ksp_log" || (( launches >= max_launches )); then
            echo "$(date +%T) KSP.log has not grown for ${limit}s. Stopping KSP." >&2
            break
        fi
        echo "$(date +%T) KSP.log silent for ${stall_seconds}s before the harness started (startup lock-up). Relaunching."
        pkill -x KSP.x86_64 || true
        for _ in $(seq 1 20); do pgrep -x KSP.x86_64 >/dev/null || break; sleep 1; done
        pkill -9 -x KSP.x86_64 2>/dev/null || true
        sleep 2
        launches=$((launches + 1))
        launch $launches || break
        sleep 5; still=0; last_size=-1
    fi
    if (( now - last_report >= 60 )); then
        echo "$(date +%T) still running: $(grep -a '\[SpeedLimitLanding.Test\]' "$ksp_log" | tail -1 | cut -c1-200)"
        last_report=$now
    fi
    sleep 5
done
if pgrep -x KSP.x86_64 >/dev/null; then
    pkill -x KSP.x86_64 || true
    for _ in $(seq 1 20); do pgrep -x KSP.x86_64 >/dev/null || break; sleep 1; done
    pkill -9 -x KSP.x86_64 2>/dev/null || true
fi
cp "$ksp_log" "$backup_dir/ksp.log" 2>/dev/null || true

# ---------------------------------------------------------------- results

mkdir -p "$evidence"
saves_log="$evidence/saves-check.log"
fingerprint_saves > "$backup_dir/saves-after.sha256"
saves_same=0
cmp -s "$backup_dir/saves-before.sha256" "$backup_dir/saves-after.sha256" && saves_same=1
{
    echo "# Kris's saves before and after the run $(date -u +%Y-%m-%dT%H:%M:%SZ) (every save except the two test saves)"
    echo "files fingerprinted: $(wc -l < "$backup_dir/saves-after.sha256")"
    diff "$backup_dir/saves-before.sha256" "$backup_dir/saves-after.sha256" && echo "(no changes)"
    echo "# settings.cfg lines KSP changed during the run (put back afterwards)"
    diff "$backup_dir/settings.cfg" "$ksp_dir/settings.cfg" && echo "(no changes)"
} > "$saves_log" 2>&1
cat "$saves_log"

summary="$evidence/test-run.log"
log="$backup_dir/ksp.log"
{
    echo "# Speed Limit Landing in-game test $(date -u +%Y-%m-%dT%H:%M:%SZ), proofs '${proofs:-all}'"
    grep -a -E "KSPAssembly '(SpeedLimitLanding|SpeedLimitLanding.TestHarness|MechJeb2)'|^MechJeb2 v|\[SpeedLimitLanding\]|\[SpeedLimitLanding.Test\]" "$log" || true
    echo "# Error or exception lines mentioning SpeedLimitLanding (the harness's own lines aside): $(grep -a -i -E 'exception|\[ERR' "$log" | grep -a -v '\[SpeedLimitLanding.Test\]' | grep -a -c -i 'speedlimitlanding' || true)"
    echo "# Stack frames in SpeedLimitLanding code: $(grep -a -c -E '(at |\()SpeedLimitLanding[.:]' "$log" || true)"
    echo "# Stack frames in MechJeb code: $(grep -a -c -E '(at |\()(MuMech|MechJebLib)[.:]' "$log" || true)"
} > "$summary"
grep -a -v -E 'flight phase=' "$summary" | tail -60

ok=$finished
grep -a -q '\[SpeedLimitLanding.Test\] FAILED' "$log" && ok=0
grep -q -E '^# (Error or exception lines|Stack frames in SpeedLimitLanding).*: [1-9]' "$summary" && ok=0
(( saves_same )) || { echo "Kris's saves changed during the run" >&2; ok=0; }

for src in "$shot_dir"/*.png; do
    [[ -f "$src" ]] || continue
    base="$(basename "$src" .png)"
    ffmpeg -hide_banner -loglevel error -y -i "$src" -q:v 2 "$evidence/$base.jpg" && echo "Screenshot saved to $evidence/$base.jpg"
done

if (( ok )); then echo "TEST PASSED"; else echo "TEST FAILED" >&2; exit 1; fi
