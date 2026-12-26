#!/bin/bash
# hooks.sh <pack folder> <game folder> <output folder>
# Attaches every hook of a built pack to the game's code, and moves items about with its pack code in a small world
# of the game and across to a second one, then the changes a battle is made of (shots, wounds, reloads, things used up,
# a soldier leaving), the world check's repairs, the guest's old copy while a download is cut off, the picture of an air battle, and the connection between two ends on this PC, all in the game's own runtime, without starting the game. Takes about 10 seconds.
G="$2"; M="$G/Xenonauts2_Data/Managed"; O="$3"; SRC="$(cd "$(dirname "$0")" && pwd -W 2>/dev/null || pwd)"; mkdir -p "$O"
CSC=$(ls -d "/c/Program Files"*/"Microsoft Visual Studio"/*/*/MSBuild/Current/Bin/Roslyn/csc.exe 2>/dev/null | head -1); export MSYS2_ARG_CONV_EXCL='*'
"$CSC" /nologo /platform:x64 /nostdlib+ /noconfig /r:"$M/mscorlib.dll" /r:"$M/System.dll" /r:"$M/System.Core.dll" /r:"$M/0Harmony.dll" /out:"$O/HookCheck.exe" "$SRC/HookCheck.cs" || exit 2
"$CSC" /nologo /platform:x64 /out:"$O/InGameRuntime.exe" "$SRC/InGameRuntime.cs" || exit 2
R=""; for f in "$M"/*.dll; do R="$R /r:$f"; done
"$CSC" /nologo /platform:x64 /nostdlib+ /noconfig /nowarn:1701,1702 $R /out:"$O/PackCheck.exe" "$SRC/PackCheck.cs" "$SRC/SyncCheck.cs" "$SRC/TimelineCheck.cs" "$SRC/BattleCheck.cs" "$SRC/ScreenCheck.cs" "$SRC/AircraftCheck.cs" "$SRC/AirCheck.cs" "$SRC/NetCheck.cs" "$SRC/ScenarioCheck.cs" "$SRC/GoalsCheck.cs" "$SRC/HandsCheck.cs" "$SRC/InputCheck.cs" "$SRC/CopyCheck.cs" || exit 2
D=$(find "$1" -name X2Coop.dll | head -1)
( timeout 100 "$O/InGameRuntime.exe" "$G" "$O/PackCheck.exe" "$D" "$M" > "$O/pack-$$.txt" 2>&1; echo $? > "$O/code-$$.txt" ) &
timeout 100 "$O/InGameRuntime.exe" "$G" "$O/HookCheck.exe" "$D" "$M" > "$O/out-$$.txt" 2>&1; C=$?; wait
P=$(cat "$O/code-$$.txt"); [ "$C" = 0 ] && C=$P
# Mono also prints a long notice for every engine function that exists only inside the game.
grep -E '^(classes with|PROBLEM|ONLY IN|REPLACED|Unhandled|the (game|program))' "$O/out-$$.txt"; awk '/^FAIL pack/{n=5} /^(FAIL pack|pack checks)/{print; next} n>0 && /^  at /{print; n--}' "$O/pack-$$.txt" | grep -a . || echo "PROBLEM the pack check did not finish"; rm -f "$O/out-$$.txt" "$O/pack-$$.txt" "$O/code-$$.txt"; echo "exit $C"; exit $C
