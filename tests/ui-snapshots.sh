#!/usr/bin/env bash
# Render the app window to PNG files so a change can be checked by eye without clicking through it.
# Runs in a sandbox: scratch registry key, throw-away data folder, Word and Excel "installed".
# usage: bash tests/ui-snapshots.sh      -> tests/accuracy/out/ui/*.png
cd "$(dirname "$0")/.." || exit 2
export SA_DATA_DIR="$(pwd -W)/tests/accuracy/out/data-ui"
export SA_REGISTRY_SANDBOX='Software\Cloakwing\TestHive\snap'
export SA_FAKE_OFFICE="Word,Excel"
export SA_INSTANCE=snap          # own host, pipe and lock
rm -rf tests/accuracy/out/data-ui; mkdir -p tests/accuracy/out/ui
APP=src/Sa.App/bin/Release/net11.0-windows/Cloakwing.exe
O="$(pwd -W)/tests/accuracy/out/ui"
"$APP" --snapshot "$O/1-first-run.png" > /dev/null 2>&1
"$APP" --snapshot "$O/2-policy.png" --tab policy > /dev/null 2>&1
"$APP" review "$(pwd -W)/$(ls shared/corpus/inba109203/[!~]*.csv | head -1)" --snapshot "$O/3-csv.png" > /dev/null 2>&1
# stop only the host this script started (the one running from the build folder)
powershell -NoProfile -Command "Get-Process Sa.Host -ErrorAction SilentlyContinue | Where-Object { \$_.Path -like '*\\src\\Sa.App\\bin\\*' } | Stop-Process -Force" > /dev/null 2>&1
reg delete 'HKCU\Software\Cloakwing\TestHive' //f > /dev/null 2>&1
ls -la tests/accuracy/out/ui
