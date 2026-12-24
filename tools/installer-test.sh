#!/usr/bin/env bash
# Tests two things in installer/Supervertaler-for-memoQ.iss without installing
# anything or showing a window: which memoQ folders it finds, and whether the
# text of its last page fits. It compiles the installer's own FindAllMemoQ and
# labels into a throwaway setup that runs silently against made-up folders.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ISCC="/c/Users/$USERNAME/AppData/Local/Programs/Inno Setup 6/ISCC.exe"
[[ -x "$ISCC" ]] || ISCC="/c/Program Files (x86)/Inno Setup 6/ISCC.exe"
CSC="/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

fake() { # folder, version: a memoQ.exe that carries only a version number
    mkdir -p "$1"
    echo "[assembly: System.Reflection.AssemblyFileVersion(\"$2\")] class P { static void Main() {} }" > "$WORK/p.cs"
    MSYS2_ARG_CONV_EXCL='*' "$CSC" /nologo "/out:$(cygpath -w "$1")\\memoQ.exe" "$(cygpath -w "$WORK/p.cs")"
}
M="$WORK/pf/memoQ"
fake "$M/memoQ-12" 12.4.5
fake "$M/memoQ-12-7-22" 12.7.22
fake "$M/memoQ-11" 11.6.10
fake "$M/memoQ-10" 10.6.1
fake "$M/Renamed by hand" 12.10.1
mkdir -p "$M/memoQ PDF Preview" "$M/memoQ-9" "$WORK/empty" "$WORK/many"
fake "$WORK/alone/memoQ/memoQ-12-7-22" 12.7.22
fake "$WORK/numeric/memoQ/memoQ-12-7-22" 12.7.22
fake "$WORK/numeric/memoQ/memoQ-12-10-1" 12.10.1
fake "$WORK/old/memoQ/memoQ-10-6-1" 10.6.1
for n in 1 2 3 4 5 6 7 8; do fake "$WORK/many/memoQ/memoQ-12-$n" "12.$n.0"; done

python - "$(cygpath -w "$ROOT/installer/Supervertaler-for-memoQ.iss")" "$(cygpath -w "$WORK/t.iss")" <<'PY'
import re, sys
t = open(sys.argv[1], encoding='utf-8-sig').read()
def cut(a, b):
    i = t.index(a); return t[i:t.index(b, i)]
messages = '\n'.join(re.findall(r'^FinishedLabel=.*$', t, re.M))
consts = cut('const\n', 'procedure FindAllMemoQ')
finder = cut('procedure FindAllMemoQ', '{ The Ready page')
finder = finder.replace("ExpandConstant('{commonpf}')", "ExpandConstant('{param:root}')")
open(sys.argv[2], 'w', encoding='utf-8-sig').write(f'''[Setup]
AppName=Supervertaler for memoQ
AppVersion=0
CreateAppDir=no
Uninstallable=no
PrivilegesRequired=lowest
WizardStyle=modern
OutputDir=.
OutputBaseFilename=t
[Messages]
{messages}
[Code]
{consts}{finder}
procedure InitializeWizard();
var I: Integer; S: String;
begin
  FindAllMemoQ();
  S := 'first=' + ExtractFileName(MemoQDir) + #13#10;
  for I := 0 to GetArrayLength(MemoQDirs) - 1 do S := S + ExtractFileName(MemoQDirs[I]) + '|';
  WizardForm.FinishedLabel.Caption := SetupMessage(msgFinishedLabel) + #13#10#13#10 + SetupMessage(msgClickFinish);
  WizardForm.FinishedLabel.AdjustHeight;
  S := S + #13#10 + 'fit=' + IntToStr(WizardForm.FinishedLabel.Top + WizardForm.FinishedLabel.Height)
         + '/' + IntToStr(WizardForm.FinishedPage.ClientHeight);
  SaveStringToFile(ExpandConstant('{{param:out}}'), S, False);
end;
''')
PY
"$ISCC" "$(cygpath -w "$WORK/t.iss")" > "$WORK/iscc.log" || { cat "$WORK/iscc.log"; exit 1; }

FAILED=0
run() { # name, root, expected folders
    rm -f "$WORK/out.txt"
    MSYS2_ARG_CONV_EXCL='*' timeout 40 "$WORK/t.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART \
        "/root=$(cygpath -w "$2")" "/out=$(cygpath -w "$WORK/out.txt")" || true
    local got; got="$(tr -d '\r' < "$WORK/out.txt" | sed -n 2p)"
    if [[ "$got" == "$3" ]]; then echo "ok    $1: $got"; else echo "FAIL  $1: got '$got', expected '$3'"; FAILED=1; fi
}
run "mixed folder names, newest first" "$WORK/pf" "Renamed by hand|memoQ-12-7-22|memoQ-12|memoQ-11|"
run "a long name on its own" "$WORK/alone" "memoQ-12-7-22|"
run "12.10 is newer than 12.7" "$WORK/numeric" "memoQ-12-10-1|memoQ-12-7-22|"
run "memoQ 10 is left alone" "$WORK/old" ""
run "no memoQ at all" "$WORK/empty" ""
run "more than six: the newest six" "$WORK/many" "memoQ-12-8|memoQ-12-7|memoQ-12-6|memoQ-12-5|memoQ-12-4|memoQ-12-3|"
run "this computer's own memoQ" "/c/Program Files" "$(cd "/c/Program Files/memoQ" && ls -d memoQ-* | sort -rV | sed 's/$/|/' | tr -d '\n')"
# At this screen's scaling, and at 100% (Windows runs the setup DPI-unaware).
for scale in screen 100%; do
    [[ $scale == 100% ]] && export __COMPAT_LAYER=DPIUNAWARE
    run "last page, $scale" "$WORK/empty" ""
    FIT="$(tr -d '\r' < "$WORK/out.txt" | sed -n 's/^fit=//p')"
    if (( ${FIT%/*} <= ${FIT#*/} )); then echo "ok    last page fits, $scale: $FIT"; else echo "FAIL  last page is cut off, $scale: $FIT"; FAILED=1; fi
done
exit $FAILED
