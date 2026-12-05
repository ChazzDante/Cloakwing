#!/usr/bin/env bash
# Mask the synthetic corpus through the same path as the app and score the result.
# usage: tests/accuracy/run.sh [extra sa flags, e.g. --no-ml]
cd "$(dirname "$0")/../.." || exit 2
SA=$(ls src/Sa.Cli/bin/Release/*/cloakwing-cli.exe | head -1)
C=shared/corpus/inba109203; O=tests/accuracy/out; mkdir -p "$O"; rc=0
X=$(ls $C/[!~]*.xlsx); D=$(ls $C/[!~]*.docx); V=$(ls $C/[!~]*.csv)   # [!~]: skip Office lock files
"$SA" mask "$X" -o "$O/masked.xlsx" "$@" || rc=1
"$SA" mask "$D" -o "$O/masked.docx" "$@" || rc=1
"$SA" mask "$V" --paste -o "$O/masked.csv.txt" "$@" || rc=1
python tests/accuracy/evaluate.py xlsx "$X" "$O/masked.xlsx" ${N:-12} || rc=1
python tests/accuracy/evaluate.py docx "$D" "$O/masked.docx" ${N:-12} || rc=1
python tests/accuracy/evaluate.py csv  "$V" "$O/masked.csv.txt" ${N:-12} || rc=1
exit $rc
