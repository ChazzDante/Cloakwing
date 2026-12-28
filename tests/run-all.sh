#!/usr/bin/env bash
# Build everything and run every automated check. Exit code 0 = all passed.
# usage: bash tests/run-all.sh
cd "$(dirname "$0")/.." || exit 2
fail=0
step() { echo; echo "=== $1"; }

step "build"
dotnet build Cloakwing.slnx -c Release -v q -nologo 2>&1 | grep -E " error |rror\(s\)|arning\(s\)" | sort -u
[ -f src/Sa.Cli/bin/Release/net11.0/cloakwing-cli.exe ] || { echo "build failed"; exit 1; }
SA=src/Sa.Cli/bin/Release/net11.0/cloakwing-cli.exe

step "rule packs match their locks"
"$SA" policy show rules || fail=1

step "self-test"
dotnet run --project tests/Sa.SelfTest -c Release --no-build 2>&1 | grep -E "FAIL|RESULT" ; [ "${PIPESTATUS[0]}" = 0 ] || fail=1

step "core conformance: same result on .NET Framework 4.8 and the host runtime (rules only)"
for t in net48 net11.0; do
  tests/Sa.Conformance/bin/Release/$t/Sa.Conformance.exe shared/corpus/conformance shared/corpus/golden/rules-only.txt || fail=1
done

step "accuracy on the INBA109203 files (xlsx, docx, pasted csv)"
bash tests/accuracy/run.sh 2>&1 | grep -E "^==|LEAK|OVER|xception" ; [ "${PIPESTATUS[0]}" = 0 ] || fail=1

step "hold-out leak tests"
bash tests/accuracy/run-stress.sh 2>&1 | grep -E "^==|LEAK|OVER|SHAPE" ; [ "${PIPESTATUS[0]}" = 0 ] || fail=1

step "app: Word/Excel bar and File Explorer entries, in a scratch registry key"
tests/Sa.App.IntegrationTest/bin/Release/net11.0-windows/Sa.App.IntegrationTest.exe src/Sa.App/bin/Release/net11.0-windows | grep -E "FAIL|INTEGRATION" ; [ "${PIPESTATUS[0]}" = 0 ] || fail=1

step "Office sidebar fallback (rules only, loaded the way Office loads it), 64-bit and 32-bit"
ADDIN=src/Sa.App/bin/Release/net11.0-windows/Addin/Cloakwing.OfficeAddIn.dll
C=shared/corpus/inba109203
for b in x64 x86; do
  T=tests/Sa.Addin.FallbackTest
  rm -rf $T/obj
  [ $b = x86 ] && X="-p:PlatformTarget=x86 -p:Prefer32Bit=true" || X=""
  dotnet build $T -c Release -v q -nologo $X -o $T/out/$b > /dev/null 2>&1
  SA_DATA_DIR="$(pwd -W 2>/dev/null || pwd)/tests/accuracy/out/data-fallback-$b" $T/out/$b/Sa.Addin.FallbackTest.exe $ADDIN tests/accuracy/out/fallback-$b $C/[!~]*.docx $C/[!~]*.xlsx 2>&1 | grep -E "process|FALLBACK|ERROR|xception" ; [ "${PIPESTATUS[0]}" = 0 ] || fail=1
done
python tests/accuracy/evaluate.py xlsx $C/[!~]*.xlsx tests/accuracy/out/fallback-x86/fallback.xlsx 5 || fail=1

step "host over the named pipe (the calls the app makes, then the spec methods), throw-away data folder"
export SA_DATA_DIR="$(pwd -W 2>/dev/null || pwd)/tests/accuracy/out/data"
export SA_INSTANCE=test          # own pipe and lock: the installed host (if any) is not used or stopped
rm -rf tests/accuracy/out/data
src/Sa.Host/bin/Release/net11.0-windows/Sa.Host.exe > tests/accuracy/out/host.log 2>&1 &
HOSTPID=$!
# Loading the name model can take a while on a busy machine: wait for the ready line.
for i in $(seq 1 60); do grep -q "ready on pipe" tests/accuracy/out/host.log && break; sleep 1; done
C=shared/corpus/inba109203
python tests/accuracy/pipe_test.py tests/accuracy/out/pipe $C/[!~]*.csv $C/[!~]*.docx $C/[!~]*.xlsx || fail=1
kill $HOSTPID > /dev/null 2>&1
unset SA_INSTANCE
"$SA" audit verify tests/accuracy/out/data/audit.jsonl || fail=1

echo
[ $fail = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
exit $fail
