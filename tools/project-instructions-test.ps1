# Project instructions and the bank's project notes in memoQ (Dec 2026).
#
# Core holds both (ProjectInstructions, MemoryBanks.ProjectsFolder, BankFileStore);
# this checks memoQ's wiring of them, without memoQ:
#
#   1. where the instructions file is looked for: the memoQ project folder memoQ's
#      own project list names for the request's ProjectGuid (MemoQProjects.FolderOf),
#      else the folder the document was found in;
#   2. what a translation request carries (EngineContext.KbContextBlock): the
#      instructions inside the SUPERMEMORY block, after the client section and
#      before the project notes; alone when the bank is off or none is chosen;
#      language files by target; an untouched skeleton not at all; an edit
#      reaching the next request; the bank's part unchanged between requests;
#   3. AutoPrompt (KbContextForAutoPrompt) gets them too;
#   4. get_supermemory_context (SuperMemory.Context): the instructions and the
#      project's notes, and the instructions alone with no bank;
#   5. the editor's files (ProjectFiles): listed, created from the skeleton, never
#      overwritten, saved with a version check; the project notes of an approved
#      bank can be created, while the bank's own files cannot be written.
#
# Everything is made in the harness's temporary data folder, with a project
# registry of its own: no real memoQ project is read.
#
#   powershell -NoProfile -File tools\run-harness.ps1 -Harness tools\project-instructions-test.ps1
param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent),
    [string]$MemoQPath = $env:SV_MEMOQ_PATH
)
$ErrorActionPreference = 'Stop'
if (-not $env:SUPERVERTALER_HARNESS) { throw 'Run this through tools\run-harness.ps1: it builds an engine, which would otherwise seed the real shared settings.' }
$PluginDll = "$Root\src\Supervertaler.MemoQ\bin\Release\Supervertaler.MemoQ.dll"

$script:probed = @{}
[AppDomain]::CurrentDomain.add_AssemblyResolve([System.ResolveEventHandler] {
    param($s, $e)
    $name = ($e.Name -split ',')[0]
    if ($script:probed.ContainsKey($name)) { return $null }
    $script:probed[$name] = $true
    foreach ($dir in @($MemoQPath, "$MemoQPath\Addins")) {
        $c = Join-Path $dir "$name.dll"
        if (Test-Path $c) { try { return [Reflection.Assembly]::LoadFrom($c) } catch { return $null } }
    }
    return $null
})

$plugin = [Reflection.Assembly]::LoadFrom($PluginDll)
$mt     = [Reflection.Assembly]::LoadFrom("$MemoQPath\MemoQ.MTInterfaces.dll")
$Static   = [Reflection.BindingFlags]'Public,NonPublic,Static'
$Instance = [Reflection.BindingFlags]'Public,NonPublic,Instance'

$fails = 0
function Check($ok, $label) {
    if (-not $ok) { $script:fails++ }
    Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) $label"
}
function U($o) { if ($null -ne $o -and $o -is [PSObject]) { $o.PSObject.BaseObject } else { $o } }
function F($o, $name) { $o.GetType().GetField($name, $Instance).GetValue($o) }
function P($o, $name) { $o.GetType().GetProperty($name, $Instance).GetValue($o) }
function SetStatic($type, $name, $value) {
    $f = $type.GetField($name, $Static)
    if ($f) { $f.SetValue($null, $value) } else { $type.GetProperty($name, $Static).SetValue($null, $value) }
}
function Utf8($path, $text) { [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding $false)) }

$shared    = $plugin.GetType('Supervertaler.MemoQ.Core.SharedSettings')
$projects  = $plugin.GetType('Supervertaler.MemoQ.Core.MemoQProjects')
$names     = $plugin.GetType('Supervertaler.MemoQ.Core.DocumentNames')
$choice    = $plugin.GetType('Supervertaler.MemoQ.Core.MemoryBankChoice')
$superMem  = $plugin.GetType('Supervertaler.MemoQ.Core.SuperMemory')
$files     = $plugin.GetType('Supervertaler.MemoQ.Core.ProjectFiles')
$instrT    = $plugin.GetType('Supervertaler.Core.ProjectInstructions')
$banksT    = $plugin.GetType('Supervertaler.Core.MemoryBanks')
$storeT    = $plugin.GetType('Supervertaler.Core.BankFileStore')
$engineT   = $plugin.GetType('Supervertaler.MemoQ.Core.EngineContext')
$generalT  = $plugin.GetType('Supervertaler.MemoQ.Settings.SupervertalerGeneralSettings')
$secureT   = $plugin.GetType('Supervertaler.MemoQ.Settings.SupervertalerSecureSettings')
$settingsT = $plugin.GetType('Supervertaler.MemoQ.Settings.SupervertalerSettings')
$metaT     = $mt.GetType('MemoQ.MTInterfaces.MTRequestMetadata')

# ---- a memoQ of our own: one registered project, one bank --------------------
$work = Join-Path $env:SV_TEST_DATA 'project-instructions-test'
$projDir = Join-Path $work 'My memoQ Projects\PROJ-001 Acme'
$docId   = [Guid]'d0c00000-0000-4000-8000-0000000000d1'
$projId  = [Guid]'aaaaaaaa-1111-4000-8000-000000000001'
$otherId = [Guid]'bbbbbbbb-2222-4000-8000-000000000002'
New-Item -ItemType Directory -Force (Join-Path $projDir "Documents\$docId\ver1") | Out-Null
Utf8 (Join-Path $projDir 'project.mprx') "<Project><CoreInfo><ID>$projId</ID></CoreInfo></Project>"
$registry = Join-Path $work 'ProjectRegistry.dat'
Utf8 $registry @"
<ProjectRegistry>
<ProjectAdminInfoBlock><Name>PROJ-001 Acme</Name><ID>$projId</ID><ProjectFolderFullPath>$projDir</ProjectFolderFullPath></ProjectAdminInfoBlock>
<ProjectAdminInfoBlock><Name>Gone</Name><ID>$otherId</ID><ProjectFolderFullPath>$work\nowhere</ProjectFolderFullPath></ProjectAdminInfoBlock>
</ProjectRegistry>
"@
SetStatic $projects 'RegistryPathOverride' $registry
SetStatic $projects 'PreferencesPathOverride' (Join-Path $work 'Preferences.xml')
SetStatic $names 'RootsOverride' ([string[]]@())

$bankDir = [string]$banksT.GetProperty('Root', $Static).GetValue($null) + '\Acme'
New-Item -ItemType Directory -Force (Join-Path $bankDir 'projects') | Out-Null
Utf8 (Join-Path $bankDir 'brief.md') "# Acme`n`nCLIENT-BRIEF-MARKER: Acme makes widgets.`n"
Utf8 (Join-Path $bankDir 'projects\PROJ-001 Acme.md') "# Project: PROJ-001 Acme`n`nPROJECT-NOTES-MARKER: in this job, widget is ""wisselstuk"".`n"

[void]$choice.GetMethod('Remember', $Static).Invoke($null, @($projId, 'Acme'))
SetStatic $shared 'SendMemoryBank' $true

# ---- 1. the folder -------------------------------------------------------------
$folderOf = $projects.GetMethod('FolderOf', $Static)
Check ($folderOf.Invoke($null, @($projId)) -eq $projDir) 'a registered project: its folder, from memoQ''s project list'
Check ($null -eq $folderOf.Invoke($null, @($otherId))) 'a row whose folder is gone: no folder'
Check ($null -eq $folderOf.Invoke($null, @([Guid]::Empty))) 'no project: no folder'
$resolved = $names.GetMethod('Resolve', $Static, $null, [Type[]]@([Guid]), $null).Invoke($null, @($docId))
Check ((F $resolved 'Folder') -eq $projDir) 'a document: the folder it was found in'

# ---- 2. what a request carries ------------------------------------------------------
$general  = [Activator]::CreateInstance($generalT)
$settings = $settingsT.GetMethod('Create').Invoke($null, @($general, [Activator]::CreateInstance($secureT)))
function Engine([Guid]$project, [Guid]$document, [string]$target = 'dut') {
    $ctx = [Activator]::CreateInstance($engineT, $Instance, $null, @($settings, 'eng', $target), $null)
    $m = [Activator]::CreateInstance($metaT)
    $metaT.GetProperty('DocumentID').SetValue($m, $document)
    $metaT.GetProperty('ProjectGuid').SetValue($m, $project)
    [void]$engineT.GetMethod('NoteMetadata').Invoke($ctx, @((U $m)))
    return $ctx
}
$kb = $engineT.GetMethod('KbContextBlock')
function Block($ctx) { [string]$kb.Invoke((U $ctx), @()) }

$e = Engine $projId $docId
Check ($shared.GetProperty('MemoryBank', $Static).GetValue($null) -eq 'Acme') 'the project''s bank is active'
$before = Block $e
Check ($before.Contains('CLIENT-BRIEF-MARKER') -and $before.Contains('PROJECT-NOTES-MARKER')) 'no instructions file: the bank and its project notes, as before'
Check (-not $before.Contains('roject instructions')) 'and no instructions section'

$instr = Join-Path $projDir 'supervertaler-instructions.md'
$skeleton = [string]$instrT.GetMethod('Skeleton').Invoke($null, @('PROJ-001 Acme'))
Utf8 $instr $skeleton
Check (-not (Block $e).Contains('roject instructions')) 'an untouched skeleton is not sent'

Utf8 $instr "# Instructions`n`nINSTRUCTIONS-MARKER: the reader is a patent attorney.`n"
$with = Block $e
$iClient = $with.IndexOf('CLIENT-BRIEF-MARKER'); $iInstr = $with.IndexOf('INSTRUCTIONS-MARKER'); $iNotes = $with.IndexOf('PROJECT-NOTES-MARKER')
Check ($with.StartsWith('# SUPERMEMORY') -and $with.Contains('# Project instructions')) 'with a file: inside the SUPERMEMORY block'
Check ($iClient -ge 0 -and $iClient -lt $iInstr -and $iInstr -lt $iNotes) 'after the client section and before the project notes'
Check ((Block $e) -eq $with) 'the same bytes on the next request'

Utf8 $instr "# Instructions`n`nINSTRUCTIONS-MARKER-2: the reader is a judge.`n"
Check ((Block $e).Contains('INSTRUCTIONS-MARKER-2')) 'an edit reaches the next request'

Utf8 (Join-Path $projDir 'supervertaler-instructions.nl.md') "DUTCH-MARKER: u, not je.`n"
Utf8 (Join-Path $projDir 'supervertaler-instructions.de.md') "GERMAN-MARKER: Sie.`n"
$lang = Block $e
Check ($lang.Contains('DUTCH-MARKER') -and -not $lang.Contains('GERMAN-MARKER')) 'into Dutch: the Dutch file, not the German one'
Check ($lang.IndexOf('INSTRUCTIONS-MARKER-2') -lt $lang.IndexOf('DUTCH-MARKER')) 'the general file first, the language file after it'
$g = Engine $projId $docId 'ger'
Check ((Block $g).Contains('GERMAN-MARKER') -and -not (Block $g).Contains('DUTCH-MARKER')) 'into German: the German file'

SetStatic $shared 'SendMemoryBank' $false
$off = Block $e
Check ($off.StartsWith('# PROJECT INSTRUCTIONS') -and $off.Contains('INSTRUCTIONS-MARKER-2') -and -not $off.Contains('CLIENT-BRIEF-MARKER')) 'the bank switched off: the instructions alone'
SetStatic $shared 'SendMemoryBank' $true

# Another project, with no folder of its own: nothing of this one's instructions.
$x = Engine $otherId ([Guid]'d0c00000-0000-4000-8000-0000000000d2')
Check (-not ([string](Block $x)).Contains('INSTRUCTIONS-MARKER')) 'a project whose folder is gone: no instructions, and none of another project''s'

# The folder from the document, when memoQ's list does not name the project.
$unlisted = [Guid]'cccccccc-3333-4000-8000-000000000003'
$u = Engine $unlisted $docId
Check ([string]$engineT.GetMethod('ProjectFolderOrNull', $Instance).Invoke((U $u), @()) -eq $projDir) 'a project memoQ''s list does not name: the folder its document is in'

# ---- 3. AutoPrompt -------------------------------------------------------------------
[void]$choice.GetMethod('Remember', $Static).Invoke($null, @($projId, 'Acme'))
$e = Engine $projId $docId
$auto = [string]$engineT.GetMethod('KbContextForAutoPrompt').Invoke((U $e), @())
Check ($auto.Contains('INSTRUCTIONS-MARKER-2') -and $auto.Contains('CLIENT-BRIEF-MARKER')) 'AutoPrompt gets the instructions with the bank'

# ---- 4. get_supermemory_context ------------------------------------------------------
$loaded = $instrT.GetMethod('Load').Invoke($null, @([string]$projDir, 'dut', 32000))
$context = $superMem.GetMethod('Context', $Static)
$r = $context.Invoke($null, @('Acme', $null, $null, 0, 'English', 'Dutch', 'PROJ-001 Acme', $loaded))
$text = [string](P $r 'Context')
Check ((P $r 'Available') -and $text.Contains('INSTRUCTIONS-MARKER-2') -and $text.Contains('PROJECT-NOTES-MARKER')) 'MCP: the bank, its project notes and the instructions'
Check (@(P $r 'Sources') -contains $instr) 'and names the instructions file among its sources'
$r = $context.Invoke($null, @('', $null, $null, 0, 'English', 'Dutch', 'PROJ-001 Acme', $loaded))
Check ((P $r 'Available') -and ([string](P $r 'Context')).StartsWith('# PROJECT INSTRUCTIONS')) 'MCP with no bank chosen: the instructions alone'
$r = $context.Invoke($null, @('Nonesuch', $null, $null, 0, 'English', 'Dutch', 'PROJ-001 Acme', $null))
Check (-not (P $r 'Available')) 'MCP naming a bank that does not exist: still refused'

# ---- 5. the editor's files ------------------------------------------------------------
Remove-Item (Join-Path $projDir 'supervertaler-instructions*.md')
Remove-Item (Join-Path $bankDir 'projects\PROJ-001 Acme.md')
$for = $files.GetMethod('For', $Static)
$argv = @($projId, 'PROJ-001 Acme', 'Acme', $null)
$entries = @($for.Invoke($null, $argv))
Check ($entries.Count -eq 2) "two files listed for the project: $($entries.Count)"
$ins = $entries[0]; $notes = $entries[1]
Check ((F $ins 'Path') -eq $instr -and -not (F $ins 'Exists')) 'the instructions file, in the project folder, not made yet'
Check ((F $notes 'Path') -eq (Join-Path $bankDir 'projects\PROJ-001 Acme.md') -and -not (F $notes 'Exists')) 'the project notes, in the bank''s projects folder'

$create = $files.GetMethod('Create', $Static); $load = $files.GetMethod('Load', $Static); $save = $files.GetMethod('Save', $Static)
$made = $create.Invoke($null, @((U $ins)))
Check ((P $made 'Ok') -and (Test-Path $instr)) 'Create makes the instructions file'
Check (-not ((Block $e).Contains('roject instructions'))) 'and, untouched, it sends nothing'
$again = $create.Invoke($null, @((U $ins)))
Check ((-not (P $again 'Ok')) -and (P $again 'Conflict')) 'Create never overwrites a file that is there'

$read = $load.Invoke($null, @((U $ins)))
$v1 = [string](P $read 'Version')
$saved = $save.Invoke($null, @((U $ins), "SAVED-MARKER: from the editor.`n", $v1))
Check ((P $saved 'Ok') -and (Get-Content $instr -Raw).Contains('SAVED-MARKER')) 'Save writes over the version that was read'
Check ((Block $e).Contains('SAVED-MARKER')) 'and the next request carries it'
$stale = $save.Invoke($null, @((U $ins), "LOST-MARKER`n", $v1))
Check ((-not (P $stale 'Ok')) -and (P $stale 'Conflict') -and -not (Get-Content $instr -Raw).Contains('LOST-MARKER')) 'Save over a version changed meanwhile: refused, nothing lost'

# An approved bank: its project notes can be made, its own files cannot be written.
Utf8 (Join-Path $bankDir 'brief.md') "---`napproved: true`n---`n# Acme`n`nCLIENT-BRIEF-MARKER`n"
$madeNotes = $create.Invoke($null, @((U $notes)))
Check ((P $madeNotes 'Ok') -and (Test-Path (F $notes 'Path'))) 'an approved bank: the project notes are made'
$store = $storeT.GetMethod('ForUser').Invoke($null, @())
$w = $storeT.GetMethod('Write').Invoke($store, @('Acme', 'terminology.md', "| a | b |`n", 'new', $false))
Check (-not (P $w 'Ok')) 'and its own files are not written'

$whyArgs = @([Guid]::Empty, '', 'Acme', $null)
$none = @($for.Invoke($null, $whyArgs))
Check ($none.Count -eq 0 -and $whyArgs[3]) 'no project known: nothing listed, and why'
$gone = @($for.Invoke($null, @($otherId, 'Gone', '', $null)))
Check ($gone.Count -eq 0) 'a project with no folder and no bank: nothing listed'

Write-Host ''
if ($fails -gt 0) { Write-Host "$fails check(s) FAILED"; exit 1 }
Write-Host 'All project-instructions checks passed.'
exit 0
