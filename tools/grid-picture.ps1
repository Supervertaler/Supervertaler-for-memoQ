# Pictures of the review grid (build plan step 4), for Michael to look at before
# the full build: in the middle column of the Supervertaler for memoQ window,
# popped out, and with the live link lost, at 100%, 125% and 250% scaling.
#
# Nothing is shown on screen: handles are made without making a window visible
# (the internal CreateControl(ignoreVisible), as settings-dpi-test does) and each
# window is drawn into a bitmap. Scales other than this screen's are simulated by
# giving Dpi and the fonts that scale before the windows are built.
#
# The rows are invented sentences about a bicycle, never client text.
# Run through tools\run-harness.ps1. ASCII only.
param([string]$Pictures = "$PSScriptRoot\..\dist\grid-pictures")
$ErrorActionPreference = 'Stop'
if (-not $env:SUPERVERTALER_HARNESS) { Write-Host 'Run this through tools\run-harness.ps1, never directly.'; exit 2 }

Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class GridPicNative { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }
'@
[void][GridPicNative]::SetProcessDPIAware()
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$editor = [Reflection.Assembly]::LoadFrom("$PSScriptRoot\..\src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe")
$Inst = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$Stat = [Reflection.BindingFlags]'Public,NonPublic,Static'
New-Item -ItemType Directory -Force $Pictures | Out-Null
$Pictures = (Resolve-Path $Pictures).Path

# The window's size and dividers are the user's (window.txt): kept as they were.
$geometry = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Supervertaler.PromptEditor\window.txt'
$geometryBefore = if (Test-Path $geometry) { [IO.File]::ReadAllBytes($geometry) } else { $null }

$dpiType = $editor.GetType('Supervertaler.MemoQ.Core.Dpi')
$real = [int]$dpiType.GetProperty('System', $Stat).GetValue($null)
Write-Host "This screen: $real dpi"
[void][Windows.Forms.Control]::DefaultFont
$defaultFontField = [Windows.Forms.Control].GetField('defaultFont', $Stat)
$uiFontField = $editor.GetType('Supervertaler.PromptEditor.Ui').GetField('<Default>k__BackingField', $Stat)
$fonts = @{ $defaultFontField = $defaultFontField.GetValue($null); $uiFontField = $uiFontField.GetValue($null) }
function Set-Dpi([int]$dpi) {
    $dpiType.GetField('_system', $Stat).SetValue($null, $dpi)
    foreach ($field in @($defaultFontField, $uiFontField)) {
        $f = $fonts[$field]
        $field.SetValue($null, (New-Object Drawing.Font($f.FontFamily, [float]($f.SizeInPoints * $dpi / $real), $f.Style, [Drawing.GraphicsUnit]::Point)))
    }
    [Windows.Forms.Control].GetField('defaultFontHandleWrapper', $Stat).SetValue($null, $null)
}

$rowT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridRow')
$stateT = $editor.GetType('Supervertaler.PromptEditor.Grid.RowState')
$linkT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridView+Link')
$break = [string]$editor.GetType('Supervertaler.PromptEditor.Grid.GridText').GetField('BreakMarker', $Stat).GetValue($null)
function Row($key, $source, $inMemoQ, $staged, $state, $note = $null, [switch]$Active, [switch]$Joined) {
    $r = [Activator]::CreateInstance($rowT)
    $rowT.GetField('Key').SetValue($r, $key); $rowT.GetField('Source').SetValue($r, $source)
    $rowT.GetField('InMemoQ').SetValue($r, $inMemoQ); $rowT.GetField('Staged').SetValue($r, $staged)
    $rowT.GetField('State').SetValue($r, [Enum]::Parse($stateT, $state)); $rowT.GetField('StateNote').SetValue($r, $note)
    $rowT.GetField('Active').SetValue($r, [bool]$Active); $rowT.GetField('Joined').SetValue($r, [bool]$Joined)
    return $r
}
function Rows {
    $list = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType($rowT))
    $b = $break
    @(
        (Row 'p-1' 'Assembly instructions for the city bicycle' 'Montagehandleiding voor de stadsfiets' 'Montagehandleiding voor de stadsfiets' 'Landed'),
        (Row 'p-2' 'Unpack all parts and check them against the list below.' 'Pak alle onderdelen uit.' 'Pak alle onderdelen uit en controleer ze aan de hand van de onderstaande lijst.' 'Waiting'),
        (Row 'p-3' "The steering${b}arrangement turns the front wheel." '' 'Het stuur draait het voorwiel.' 'Waiting' -Joined),
        (Row 'p-5' 'Tighten the <inline_tag id="0">M6</inline_tag> bolts to <inline_tag id="1"/>8 Nm.' 'Draai de <inline_tag id="0">M6</inline_tag>-bouten vast tot <inline_tag id="1"/>8 Nm.' 'Draai de <inline_tag id="0">M6</inline_tag>-bouten vast tot <inline_tag id="1"/>8 Nm.' 'Landed' -Active),
        (Row 'p-6' 'Do not ride the bicycle before the brakes have been adjusted.' '' $null 'NothingStaged'),
        (Row 'p-7' 'The front light is switched on by pressing the button on the handlebar once; pressing it again for two seconds switches it to the flashing mode, which is not permitted in traffic in every country, so check the rules where you ride before using it.' 'Het voorlicht gaat aan door eenmaal op de knop op het stuur te drukken; houdt u de knop daarna twee seconden ingedrukt, dan knippert het licht, wat niet in elk land in het verkeer is toegestaan, dus controleer de regels waar u fietst.' 'Het voorlicht gaat aan door eenmaal op de knop op het stuur te drukken; houdt u de knop daarna twee seconden ingedrukt, dan knippert het licht, wat niet in elk land in het verkeer is toegestaan.' 'ChangedInMemoQ'),
        (Row 'p-8' 'Insert the <b>seat post</b> at least to the marking.' '' 'Steek de zadelpen ten minste tot de markering in.' 'TagsNotPlaced' 'The staged text has no tags; the row has 2.'),
        (Row 'p-9' 'Keep the chain clean and lightly oiled.' '' 'Houd de ketting schoon en licht geolied.' 'NotDelivered' 'memoQ did not ask for this row during the last send. It may be locked.'),
        (Row 'p-10' 'Check the tyre pressure' '' $null 'NothingStaged'),
        (Row 'p-11' 'every week.' '' $null 'NothingStaged'),
        (Row 'p-12' 'Store the bicycle in a dry place.' 'Bewaar de fiets op een droge plaats.' 'Bewaar de fiets op een droge plaats.' 'Landed'),
        (Row 'p-13' 'The warranty does not cover damage caused by a fall.' '' 'De garantie dekt geen schade door een val.' 'Waiting')
    ) | ForEach-Object { $list.Add($_) }
    if (-not $script:paragraphs) {
        $status = 'Confirmed', 'Edited', 'Not started', 'Pre-translated 101%', 'Not started', 'Edited', 'Machine-translated', 'Not started', 'Not started', 'Rejected', 'Reviewer 1 confirmed', 'Not started'
        for ($i = 0; $i -lt $list.Count; $i++) {
            $rowT.GetField('Number').SetValue($list[$i], 823 + $i); $rowT.GetField('Status').SetValue($list[$i], $status[$i])
            $rowT.GetField('Locked').SetValue($list[$i], [bool](@(0, 7) -contains $i)); $rowT.GetField('Joined').SetValue($list[$i], $false)
        }
    }
    return ,$list
}
$document = 'City bicycle manual.docx'

function Display($view, $link, $doc, $rows, $last) {
    $a = [object[]]::new(7); $a[6] = $false; $a[0] = [Enum]::Parse($linkT, $link); $a[1] = $doc; $a[2] = $rows; $a[3] = $last
    $view.GetType().GetMethod('Display', $Inst).Invoke($view, $a) | Out-Null
}
function SelectRow($view, $key) {
    $grid = $view.GetType().GetField('Grid', $Inst).GetValue($view)
    $grid.GetType().GetMethod('SelectKey', $Inst).Invoke($grid, [object[]]@($key, $false)) | Out-Null
}
function Make($form) {
    $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
    $form.Location = New-Object Drawing.Point(-32000, -32000)
    $form.ShowInTaskbar = $false
    [Windows.Forms.Control].GetMethod('CreateControl', $Inst, $null, [Type[]]@([bool]), $null).Invoke($form, @($true))
}
function Picture($form, $file) {
    $form.PerformLayout()
    $bmp = New-Object Drawing.Bitmap($form.Width, $form.Height)
    $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle(0, 0, $form.Width, $form.Height)))
    $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "  $file"
}

try {
    [void][Activator]::CreateInstance($editor.GetType('Supervertaler.Core.PromptLibrary')).EnsureDefaultPrompts()
    $mt = $editor.GetType('Supervertaler.PromptEditor.MainForm')
    foreach ($pct in 100, 125, 250) {
        $dpi = [int][Math]::Round(96 * $pct / 100)
        Write-Host "--- $pct%"
        Set-Dpi $dpi
        $scale = { param($n) [int][Math]::Round($n * $dpi / 96.0) }

        # In the middle column of the main window.
        $main = [Activator]::CreateInstance($mt, [object[]]@($null))
        Make $main
        $main.ClientSize = New-Object Drawing.Size((& $scale 1680), (& $scale 860))
        $main.PerformLayout()
        $split = $mt.GetField('_split', $Inst).GetValue($main)
        $split.SplitterDistance = & $scale 260
        $mt.GetMethod('ApplyChatLayout', $Inst).Invoke($main, @()) | Out-Null
        $pc = $mt.GetField('_promptChat', $Inst).GetValue($main)
        if (-not $pc.Panel1Collapsed -and -not $pc.Panel2Collapsed) { $pc.SplitterDistance = [Math]::Max(1, $pc.Width - (& $scale 380)) }
        $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($true)) | Out-Null
        $view = $mt.GetProperty('GridViewForTests', $Inst).GetValue($main)
        Display $view 'Live' $document (Rows) $null
        SelectRow $view 'p-2'
        Picture $main (Join-Path $Pictures "grid-in-window-$pct.png")

        # Popped out, as its own window.
        $pop = [Activator]::CreateInstance($editor.GetType('Supervertaler.PromptEditor.Grid.GridPopout'), [object[]]@([Action]{ }))
        $popView = [Activator]::CreateInstance($editor.GetType('Supervertaler.PromptEditor.Grid.GridView'))
        $popView.GetType().GetProperty('Dock').SetValue($popView, [Windows.Forms.DockStyle]::Fill)
        $popView.GetType().GetProperty('PoppedOut', $Inst).SetValue($popView, $true)
        $pop.GetType().GetProperty('Controls').GetValue($pop).Add($popView)
        Make $pop
        Display $popView 'Live' $document (Rows) $null
        SelectRow $popView 'p-2'
        Picture $pop (Join-Path $Pictures "grid-popped-out-$pct.png")

        # The live link lost: the last rows, greyed, under a banner.
        Display $popView 'Disconnected' $document (Rows) ([Nullable[DateTime]][DateTime]::UtcNow.AddMinutes(-3))
        Picture $pop (Join-Path $Pictures "grid-disconnected-$pct.png")
        Display $popView 'MemoQClosed' $null $null $null
        Picture $pop (Join-Path $Pictures "grid-memoq-closed-$pct.png")

        $pop.GetType().GetProperty('Controls').GetValue($pop).Clear(); $pop.Dispose(); $popView.Dispose()
        $main.Dispose()
    }
    Set-Dpi $real
}
finally {
    if ($null -ne $geometryBefore) { [IO.File]::WriteAllBytes($geometry, $geometryBefore) }
    elseif (Test-Path $geometry) { Remove-Item -LiteralPath $geometry -Force }
}
Write-Host 'Done.'
exit 0
