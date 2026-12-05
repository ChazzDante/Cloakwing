#!/usr/bin/env bash
# Hold-out leak tests (see stress.py).
cd "$(dirname "$0")/../.." || exit 2
SA=$(ls src/Sa.Cli/bin/Release/*/cloakwing-cli.exe | head -1); S=tests/accuracy/out/stress
python tests/accuracy/stress.py make $S || exit 2
"$SA" mask $S/stress.docx -o $S/masked.docx "$@" 2>/dev/null
"$SA" mask $S/stress.xlsx -o $S/masked.xlsx "$@" 2>/dev/null
"$SA" mask $S/stress.tsv.txt --paste -o $S/masked.tsv.txt "$@" 2>/dev/null
"$SA" mask $S/stress.prose.txt --paste -o $S/masked.prose.txt "$@" 2>/dev/null
python tests/accuracy/stress.py check $S
