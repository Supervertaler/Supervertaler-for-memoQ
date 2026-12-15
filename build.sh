#!/usr/bin/env bash
#
# Build, smoke-test and deploy Supervertaler for memoQ.
#
#   bash build.sh            build + smoke test + deploy
#   bash build.sh --no-deploy build + smoke test only
#
# Deployment differs from the Trados plugin in one way that matters: memoQ probes
# for add-ins in its own install directory (memoQ.exe.config declares
# privatePath="DocConverters;Addins;CefSharp;x64"), which lives under Program
# Files. There is no per-user add-in folder. So this script needs an elevated
# shell to copy, and the path is version-stamped — a memoQ 13 upgrade means a new
# directory and a fresh deploy.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SOLUTION="$ROOT/Supervertaler.MemoQ.sln"
CONFIG="Release"
DEPLOY=1

for arg in "$@"; do
    case "$arg" in
        --no-deploy) DEPLOY=0 ;;
        --debug)     CONFIG="Debug" ;;
        *) echo "Unknown option: $arg" >&2; exit 2 ;;
    esac
done

# --- locate memoQ -----------------------------------------------------------
# Highest version number wins, so a machine with memoQ-12 and memoQ-13 side by
# side builds against the newer one.
MEMOQ_ROOT="/c/Program Files/memoQ"
MEMOQ_DIR="$(ls -d "$MEMOQ_ROOT"/memoQ-* 2>/dev/null | sort -V | tail -1 || true)"

if [[ -z "$MEMOQ_DIR" ]]; then
    echo "ERROR: no memoQ installation found under $MEMOQ_ROOT" >&2
    exit 1
fi

MEMOQ_WIN="$(cygpath -w "$MEMOQ_DIR")"
echo "memoQ:  $MEMOQ_WIN"

# --- the shared submodule is on a branch ------------------------------------
# core/ is one repository, Supervertaler-Plugin-Core, that this repo and
# Supervertaler-for-Trados both contain. Each pins a commit of it.
#
# "git submodule update" checks out that commit as a DETACHED HEAD, which is
# the default and is fine until someone commits there. Then the commit belongs
# to no branch, no push can find it, and the next submodule update discards it
# without a word. That is not hypothetical: two real fixes sat stranded that
# way for a day before anyone looked.
#
# Checked here rather than left to discipline, because the failure is silent
# and the build is the one thing that always runs.
if [[ -d "$ROOT/core/.git" || -f "$ROOT/core/.git" ]]; then
    if ! git -C "$ROOT/core" symbolic-ref -q HEAD >/dev/null; then
        echo "ERROR: core/ is on a detached HEAD." >&2
        echo "  Commits made there belong to no branch and will be lost by a" >&2
        echo "  submodule update. Nothing here can push them." >&2
        echo >&2
        echo "  Fix:  git -C core checkout main" >&2
        exit 1
    fi

    CORE_BRANCH="$(git -C "$ROOT/core" rev-parse --abbrev-ref HEAD)"
    CORE_AHEAD="$(git -C "$ROOT/core" rev-list --count "@{upstream}..HEAD" 2>/dev/null || echo 0)"
    CORE_BEHIND="$(git -C "$ROOT/core" rev-list --count "HEAD..@{upstream}" 2>/dev/null || echo 0)"

    CORE_NOTE="core:   $CORE_BRANCH"
    [[ "$CORE_AHEAD" != "0" ]] && CORE_NOTE="$CORE_NOTE, $CORE_AHEAD unpushed commit(s)"
    [[ "$CORE_BEHIND" != "0" ]] && CORE_NOTE="$CORE_NOTE, $CORE_BEHIND behind origin"
    echo "$CORE_NOTE"

    # A warning, not a failure: building on unpushed work is normal while it is
    # being written. Losing track of it is what is not.
    if [[ "$CORE_AHEAD" != "0" ]]; then
        echo "        Shared with Supervertaler-for-Trados - push when it settles." >&2
    fi
fi

# --- memoQ must be closed ---------------------------------------------------
# A loaded add-in DLL is locked by memoQ.exe; copying over it fails with a
# confusing sharing violation rather than anything that names the cause.
if tasklist.exe //FI "IMAGENAME eq memoQ.exe" 2>/dev/null | grep -qi "memoQ.exe"; then
    echo "ERROR: memoQ is running. Close it before building — it locks the add-in DLL." >&2
    exit 1
fi

# The prompt editor locks its own exe the same way. It was left out of this
# check for a long time, and the cost was not a failed build: the DLLs deployed,
# the editor did not, and the run still said OK - so an evening's UI work was
# reviewed against the previous binary.
if tasklist.exe //FI "IMAGENAME eq Supervertaler.PromptEditor.exe" 2>/dev/null | grep -qi "Supervertaler.PromptEdi"; then
    echo "ERROR: the prompt editor is running. Close it before building - it locks its own exe." >&2
    exit 1
fi

# --- core on its own --------------------------------------------------------
# core/ is compiled into both plugins rather than referenced, so a core file
# that omits a using compiles in whichever host happens to supply the name and
# fails in the other. That is not hypothetical: the Trados plugin declares
# `global using Supervertaler.Core.Models;` for its own assembly, which silently
# covers core's sources too, and GlossaryRepair.cs reached this repo on
# 2026-09-16 unable to compile at all.
#
# This project compiles the shared sources alone, with no host's global usings
# in scope, which is the only place that class of break is visible. Under three
# seconds, and it fails where the fault is instead of a hundred lines into a
# plugin build.
# --- core must be the commit this repo pins ---------------------------------
# core/ is a submodule, but this checkout sits on a branch rather than detached,
# and the build compiles the files that are CHECKED OUT rather than the commit
# that is PINNED. So a pull inside core/, or any tool running "submodule update
# --remote", silently moves the shared sources under this build while the
# recorded pointer stays where it was.
#
# That matters most in the other direction: the Trados side ships to an App
# Store, and the agreement that lets shared work continue during their release
# freeze is that a commit to core reaches nobody until they bump. That agreement
# rests entirely on a checkout not drifting from its pin - which, until this
# check existed, rested on somebody remembering. The Trados side added the same
# guard after finding its own checkout was on a branch too.
PINNED_CORE="$(git ls-tree HEAD core 2>/dev/null | awk '{print $3}')"
ACTUAL_CORE="$(git -C core rev-parse HEAD 2>/dev/null)"

if [[ -n "$PINNED_CORE" && -n "$ACTUAL_CORE" && "$PINNED_CORE" != "$ACTUAL_CORE" ]]; then
    echo "ERROR: core/ is not the commit this repository pins." >&2
    echo "       pinned:       $PINNED_CORE" >&2
    echo "       checked out:  $ACTUAL_CORE" >&2
    echo >&2
    echo "       The build compiles what is checked out, so this would ship a core" >&2
    echo "       nobody recorded. Two ways out, and they are different decisions:" >&2
    echo >&2
    echo "         go back to the pin:   git -C core checkout $PINNED_CORE" >&2
    echo "         take the new core:    git add core && git commit -m 'core: bump'" >&2
    exit 1
fi

echo
echo "core (on its own):"
if ! dotnet build "$(cygpath -w "$ROOT/core/build/Supervertaler.Core.Build.csproj")" \
        -v quiet --nologo >/dev/null 2>&1; then
    echo "ERROR: core does not compile on its own. Full output:" >&2
    dotnet build "$(cygpath -w "$ROOT/core/build/Supervertaler.Core.Build.csproj")" -v quiet --nologo >&2
    echo >&2
    echo "A core file probably relies on a using the Trados plugin declares globally." >&2
    exit 1
fi
echo "  OK"

# --- build ------------------------------------------------------------------
echo
# Two Git Bash quirks in one line:
#   -p: not /p:   — a leading slash is rewritten into a Windows path, so
#                   /p:MemoQPath=... arrives as a second "project" argument.
#   MSYS2_ARG_CONV_EXCL — stops the property VALUE being mangled, but it also
#                   stops $PROJECT being converted, so pass that as Windows.
MSYS2_ARG_CONV_EXCL="-p:" dotnet build "$(cygpath -w "$SOLUTION")"     -c "$CONFIG" -v minimal "-p:MemoQPath=$MEMOQ_WIN"

# Two assemblies, because memoQ loads one module per DLL: the MT engine and the
# terminology provider cannot share one.
OUTPUT="$ROOT/src/Supervertaler.MemoQ/bin/$CONFIG/Supervertaler.MemoQ.dll"
OUTPUT_TB="$ROOT/src/Supervertaler.MemoQ.Terms/bin/$CONFIG/Supervertaler.MemoQ.Terms.dll"

# The prompt editor. Not an add-in — memoQ never loads it — but it ships beside
# them because the options dialog launches it by looking next to its own
# assembly, and that is the only UI surface a memoQ add-in has to offer it from.
OUTPUT_ED="$ROOT/src/Supervertaler.PromptEditor/bin/$CONFIG/Supervertaler.PromptEditor.exe"

for f in "$OUTPUT" "$OUTPUT_TB" "$OUTPUT_ED"; do
    [[ -f "$f" ]] || { echo "ERROR: build produced no output at $f" >&2; exit 1; }
done

# Assert the build actually rebuilt. MSBuild happily prints "Build succeeded"
# without producing anything when it thinks a project is up to date, or when the
# output landed somewhere else — which is exactly what happened when the solution
# started emitting to bin/x64/Release while this script read bin/Release. The
# result was over an hour of deploying a stale DLL and testing the wrong build.
# -print -quit rather than a pipeline: piping find into head closes the pipe
# early, and under `set -o pipefail` that SIGPIPE takes the whole script down
# silently — which it duly did the first time this guard was written.
# obj/ is excluded: MSBuild writes AssemblyAttributes.cs there during every
# build, so it is always newer than the output and would trip this on principle.
# The two standalone exes are pruned too: their sources never enter the DLL,
# so an edit to the preview tool must not read as "the plugin is stale".
# So is the terminology provider, which has its own DLL and is checked against
# its own folder below: a fix made only there leaves the MT plugin rightly
# untouched, and judging that DLL by it refused every such build.
STALE="$(find "$ROOT/src" \( -path '*/obj' -o -path '*/Supervertaler.PromptEditor' -o -path '*/Supervertaler.MemoQ.Preview' -o -path '*/Supervertaler.MemoQ.Terms' \) -prune -o     \( -name '*.cs' -o -name '*.csproj' \) -newer "$OUTPUT" -print -quit)"
STALE_TB="$(find "$ROOT/src/Supervertaler.MemoQ.Terms" -path '*/obj' -prune -o \( -name '*.cs' -o -name '*.csproj' \) -newer "$OUTPUT_TB" -print -quit)"
for pair in "$OUTPUT|$STALE" "$OUTPUT_TB|$STALE_TB"; do
    if [[ -n "${pair#*|}" ]]; then
        echo "ERROR: $(basename "${pair%%|*}") is older than ${pair#*|}" >&2
        echo "       The build produced no fresh output — refusing to deploy a stale DLL." >&2
        exit 1
    fi
done

# --- smoke test -------------------------------------------------------------
# The smoke test builds an engine, which seeds the shared settings file from the
# defaults object it was handed, and its Initialize starts the bridge, which
# writes memoq/runtime/bridge.json in the data folder. So it runs through
# run-harness.ps1 like every harness: a temporary data and settings folder,
# SUPERVERTALER_HARNESS set, and a check that the real data folder is
# unchanged afterwards (exit 99 if it is not). memoQ must be closed.
# Catches the silent failure mode: memoQ lists nothing and says nothing when a
# plugin type cannot be discovered or constructed.
echo
powershell.exe -NoProfile -ExecutionPolicy Bypass \
    -File "$(cygpath -w "$ROOT/tools/run-harness.ps1")" \
    -Harness "$(cygpath -w "$ROOT/tools/smoketest.ps1")" \
    -MemoQPath "$MEMOQ_WIN" \
    -PluginDll "$(cygpath -w "$OUTPUT")"

if [[ "$DEPLOY" -eq 0 ]]; then
    echo
    echo "Built (not deployed): $OUTPUT"
    exit 0
fi

ADDINS="$MEMOQ_DIR/Addins"

# --- deploy -----------------------------------------------------------------
# The Addins folder is under Program Files and has no per-user equivalent, so a
# plain copy fails unless this shell is already elevated. Rather than demand an
# elevated shell for every build, stage into a space-free path and re-launch
# tools/deploy.ps1 through UAC from there.
#
# The staging is not superstition: Start-Process -ArgumentList mangles a path
# containing spaces badly enough that the elevated process dies before it can
# report why (exit -196608, empty log). "D:\Google Drive\..." is such a path.

STAGE="/c/Temp/sv-deploy"

# Emptied first, not merely created. What is copied in is named file by file,
# but deploy.ps1 reads the folder with a WILDCARD - every Supervertaler.MemoQ*.dll
# it finds - so anything left behind by an older build would be deployed again
# for ever, silently, alongside the current one. A DLL that is no longer produced
# would go on being loaded by memoQ.
#
# The same shape as two other things found on 2026-09-19: an old deploy of the
# preview tool kept working and hid a broken resolver, and Google Drive's sync
# conflict copies accumulate in build output where a wildcard could pick them up.
# The stage lives under C:\Temp, which Drive does not sync, so conflict copies
# are not the risk here - staleness is.
rm -rf "$STAGE"
mkdir -p "$STAGE"

cp "$OUTPUT" "$OUTPUT_TB" "$OUTPUT_ED" "$STAGE/"
# The editor's PDF text reader, which goes into a subfolder of Addins (deploy.ps1).
PDFPIG_DIR="$(dirname "$OUTPUT_ED")/Supervertaler-PdfPig"
[[ -d "$PDFPIG_DIR" ]] && mkdir -p "$STAGE/Supervertaler-PdfPig" && cp "$PDFPIG_DIR"/*.dll "$STAGE/Supervertaler-PdfPig/"
cp "$ROOT/tools/deploy.ps1" "$STAGE/"

# The Claude Desktop extension, when it has been built. The installer ships it
# beside the editor and the editor's Connect AI assistant button looks for it
# there, so a developer deploy that leaves it out is a machine where that button
# reports the file missing - the one machine where it gets pressed most. Copied
# rather than built: building it publishes the server out of the Trados checkout
# and takes minutes.
BUNDLE="$ROOT/dist/Supervertaler-for-memoQ-MCP-Server.mcpb"
[[ -f "$BUNDLE" ]] && cp "$BUNDLE" "$STAGE/"

echo
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "
\$p = Start-Process powershell.exe -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File C:\Temp\sv-deploy\deploy.ps1 -PluginDll C:\Temp\sv-deploy\Supervertaler.MemoQ.dll -LogFile C:\Temp\sv-deploy\deploy.log' -Verb RunAs -Wait -PassThru -WindowStyle Hidden
exit \$p.ExitCode" >/dev/null 2>&1 || true

DEPLOY_LOG=""
[[ -f "$STAGE/deploy.log" ]] && DEPLOY_LOG="$(cat "$STAGE/deploy.log")"
[[ -n "$DEPLOY_LOG" ]] && echo "$DEPLOY_LOG"

# What actually landed, checked against what was staged - the log is a report,
# not evidence. The old test asked only whether the log contained "OK" anywhere,
# so a run that copied the two DLLs and then failed on a locked editor matched
# on the DLLs' own OK lines and declared success.
DEPLOY_OK=1
MISSING=""
PDFPIG_FILES=""
[[ -d "$STAGE/Supervertaler-PdfPig" ]] && PDFPIG_FILES="$(cd "$STAGE" && ls Supervertaler-PdfPig/*.dll)"
for f in Supervertaler.MemoQ.dll Supervertaler.MemoQ.Terms.dll Supervertaler.PromptEditor.exe          Supervertaler-for-memoQ-MCP-Server.mcpb $PDFPIG_FILES; do
    staged="$STAGE/$f"
    landed="$ADDINS/$f"
    [[ -f "$staged" ]] || continue
    if [[ ! -f "$landed" ]] || [[ "$(stat -c%s "$staged")" != "$(stat -c%s "$landed")" ]]; then
        DEPLOY_OK=0
        MISSING="$MISSING $f"
    fi
done

# A FAIL in the log is conclusive even when the sizes happen to agree - a copy
# that threw after writing a same-sized file is still a copy that threw.
[[ "$DEPLOY_LOG" == *"FAIL"* ]] && DEPLOY_OK=0

if [[ "$DEPLOY_OK" == "1" ]]; then
    # The preview tool. A separate process memoQ launches itself, so it does
    # NOT go into Addins: it carries its own Newtonsoft.Json and System.Web.Http,
    # and memoQ probes Addins for its own assemblies — a copy of either there
    # could shadow memoQ's. It lives under the user's profile instead, needs no
    # elevation, and memoQ finds it by the AutoStartupCommand it registered.
    PREVIEW_SRC="$ROOT/src/Supervertaler.MemoQ.Preview/bin/$CONFIG"

    # BUILD it, do not merely copy whatever is in bin. The preview tool is not
    # in the solution, so the build above never touches it: for five days this
    # script reported "OK …Preview.exe" while deploying a binary from 3
    # September, and the size check could not tell, because a stale file is a
    # perfectly consistent size. Found when an icon change did not reach the
    # tray. --no-incremental because a change to a RESOURCE (the .ico) does not
    # mark the assembly stale on its own.
    PREVIEW_PROJ="$ROOT/src/Supervertaler.MemoQ.Preview/Supervertaler.MemoQ.Preview.csproj"
    if ! MSYS2_ARG_CONV_EXCL="-p:" dotnet build "$(cygpath -w "$PREVIEW_PROJ")"             -c "$CONFIG" -v quiet --no-incremental "-p:MemoQPath=$MEMOQ_WIN" >/dev/null 2>&1; then
        echo "ERROR: the preview tool failed to build; not deploying it" >&2
        DEPLOY_OK=0
    fi
    # Into the shared Supervertaler data folder (D:\Supervertaler here), NOT
    # %LocalAppData%. Claude Code runs as a packaged (MSIX) app, and packaged
    # apps get file-system virtualisation: anything written under AppData from
    # this shell lands in AppData\Local\Packages\Claude_…\LocalCache instead,
    # visible to this shell and to nothing else. An hour was spent on a folder
    # that was "empty" in Explorer and full in bash. The data folder is on a
    # real path, and memoQ, the tool and the user all see the same files.
    #
    # Read with PowerShell, which every Windows has. It was `python`, and on a
    # computer whose only python is the Microsoft Store stub that failed, the
    # fallback below kicked in, and the tool went into the default folder while
    # the user's data folder was elsewhere (second laptop, 1 Dec 2026). So the
    # default is used only when there is no config.json at all; one that exists
    # but cannot be read stops the deploy instead of guessing.
    SV_CFG="$APPDATA/Supervertaler/config.json"
    SV_ROOT=""
    if [[ -f "$SV_CFG" ]]; then
        SV_ROOT="$(powershell.exe -NoProfile -Command \
            "(Get-Content -Raw '$(cygpath -w "$SV_CFG")' | ConvertFrom-Json).user_data_path" 2>/dev/null | tr -d '\r')"
        if [[ -z "$SV_ROOT" ]]; then
            echo "ERROR: could not read user_data_path from $(cygpath -w "$SV_CFG"); not deploying the preview tool" >&2
            DEPLOY_OK=0
        fi
    else
        SV_ROOT="$USERPROFILE/Supervertaler"
    fi
    if [[ -z "$SV_ROOT" ]]; then
        :   # reported above; the tool is left where it is
    elif [[ -f "$PREVIEW_SRC/Supervertaler.MemoQ.Preview.exe" ]]; then
        PREVIEW_DST="$(cygpath -u "$SV_ROOT")/memoq/preview"
        if tasklist.exe //FI "IMAGENAME eq Supervertaler.MemoQ.Preview.exe" 2>/dev/null | grep -qi "Supervertaler.MemoQ.Preview"; then
            echo "WARN  preview tool is running; not replaced (quit it from the tray and rerun)"
        else
            mkdir -p "$PREVIEW_DST"

            # The tool used to carry memoQ's Preview SDK and the four libraries
            # that come with it. It borrows them from memoQ's PDF Preview tool
            # now and ships none of them - but a copy left beside the exe is
            # found by the runtime first, so an old deploy would go on working
            # and hide the fact that the borrowing is broken. Named one by one:
            # this deletes from the user's data folder.
            for stale in MemoQ.PreviewInterfaces Newtonsoft.Json System.Web.Http                          System.Web.Http.SelfHost System.Net.Http.Formatting; do
                rm -f "$PREVIEW_DST/$stale.dll"
            done

            # Named rather than globbed. Google Drive leaves "Supervertaler (1)
            # .MemoQ.Preview.exe" in bin when it resolves a sync conflict, and a
            # glob deploys that too - which is how one came to be sitting in the
            # data folder looking current.
            cp "$PREVIEW_SRC/Supervertaler.MemoQ.Preview.exe"                "$PREVIEW_SRC/Supervertaler.MemoQ.Preview.exe.config" "$PREVIEW_DST/" 2>/dev/null || true
            echo "OK  $(cygpath -w "$PREVIEW_DST")\Supervertaler.MemoQ.Preview.exe"
        fi
    fi
    echo
    echo "Next: start memoQ, then Resources > Settings > MT > Supervertaler."
    echo "memoQ warns once that the plugin is unsigned — expected until it is signed"
    echo "(DLL + PublicKey.xml + .KGSIGN submitted to memoQ)."
    echo
    echo "Log: %LocalAppData%\Supervertaler.memoQ\plugin.log"
else
    echo >&2
    if [[ -n "$MISSING" ]]; then
        echo "ERROR: these did not reach $(cygpath -w "$ADDINS"):$MISSING" >&2
        echo "       The build is fine; what is deployed is the PREVIOUS one." >&2
    else
        echo "ERROR: deploy failed." >&2
    fi
    echo "Copy by hand from an elevated prompt:" >&2
    echo "  copy \"$(cygpath -w "$OUTPUT")\" \"$(cygpath -w "$ADDINS")\"" >&2
    exit 1
fi
