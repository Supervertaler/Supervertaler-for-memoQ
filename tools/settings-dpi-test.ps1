# Do the two settings dialogues lay out at 100%, 125% and 250%?
#
# memoQ's own MT settings > Supervertaler dialogue (Settings\OptionsForm) and the
# Supervertaler for memoQ window's Translation settings (PromptEditor\SettingsForm)
# were placed in pixels and broke at 250% (2026-12-19): captions over the row
# below, tick boxes on top of each other, buttons cut in half. Both are now laid
# out from the font (Settings\DialogLayout.cs). This checks that, at each scale:
#   - no two controls overlap,
#   - no control is cut: each is at least its preferred size (a wrapping note at
#     least as tall as its text at its width; a one-line note one line high),
#   - every control is inside its parent and the dialogue's client area (or the
#     content scrolls), and every button is wholly visible,
#   - the dialogue fits the screen's working area.
# and saves a picture of each dialogue at each scale.
#
# The process declares itself DPI-aware, as memoQ does (SetProcessDPIAware) and
# as the Supervertaler for memoQ window does (its manifest). The real scale is
# this screen's; the others are simulated by giving both the font and the
# plugin's Dpi helper the other scale, which is everything the layout is built
# from. Nothing is shown: each form gets a handle and its OnLoad runs, so no
# window appears and none takes the focus.
#
# Run through tools\run-harness.ps1 -Harness tools\settings-dpi-test.ps1
param([string]$Pictures = "$PSScriptRoot\..\dist\dialog-dpi")
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class DpiTestNative {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
}
'@
[void][DpiTestNative]::SetProcessDPIAware()
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$memoq = $env:SV_MEMOQ_PATH
$inFlight = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
[AppDomain]::CurrentDomain.add_AssemblyResolve({
    param($sender, $eventArgs)
    $name = ([Reflection.AssemblyName]::new($eventArgs.Name)).Name
    if (-not $inFlight.Add($name)) { return $null }
    try {
        $c = Join-Path $memoq "$name.dll"
        if (Test-Path -LiteralPath $c) { return [Reflection.Assembly]::LoadFrom($c) }
        return $null
    } finally { [void]$inFlight.Remove($name) }
})

$plugin = [Reflection.Assembly]::LoadFrom("$PSScriptRoot\..\src\Supervertaler.MemoQ\bin\Release\Supervertaler.MemoQ.dll")
$editor = [Reflection.Assembly]::LoadFrom("$PSScriptRoot\..\src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe")
$Inst = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$Stat = [Reflection.BindingFlags]'Public,NonPublic,Static'

New-Item -ItemType Directory -Force $Pictures | Out-Null
$Pictures = (Resolve-Path $Pictures).Path

$fails = 0
function Check($ok, $label, $detail = '') {
    if (-not $ok) { $script:fails++ }
    Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) $label$(if (-not $ok -and $detail) { "`n       $detail" })"
}

# Each assembly compiles its own copy of Dpi.cs.
$dpiTypes = @($plugin.GetType('Supervertaler.MemoQ.Core.Dpi'), $editor.GetType('Supervertaler.MemoQ.Core.Dpi'))
$real = [int]$dpiTypes[0].GetProperty('System', $Stat).GetValue($null)
Write-Host "This screen: $real dpi ($([Math]::Round($real / 0.96))%)"
# The fonts the two dialogues are built in: WinForms' default (memoQ's dialogue)
# and the shell's dialog font (the window's). Given the simulated scale before a
# dialogue is built, as a real screen at that scale would give them.
[void][Windows.Forms.Control]::DefaultFont
$defaultFontField = [Windows.Forms.Control].GetField('defaultFont', $Stat)
$uiFontField = $editor.GetType('Supervertaler.PromptEditor.Ui').GetField('<Default>k__BackingField', $Stat)
$fonts = @{ $defaultFontField = $defaultFontField.GetValue($null); $uiFontField = $uiFontField.GetValue($null) }
function Set-Dpi([int]$dpi) {
    foreach ($t in $dpiTypes) { $t.GetField('_system', $Stat).SetValue($null, $dpi) }
    foreach ($field in @($defaultFontField, $uiFontField)) {
        $f = $fonts[$field]
        $size = if ($dpi -eq 0) { $f.SizeInPoints } else { $f.SizeInPoints * $dpi / $real }
        $field.SetValue($null, (New-Object Drawing.Font($f.FontFamily, [float]$size, $f.Style, [Drawing.GraphicsUnit]::Point)))
    }
    # WinForms keeps the default font's GDI handle apart; dropped, it is made anew from the font above.
    [Windows.Forms.Control].GetField('defaultFontHandleWrapper', $Stat).SetValue($null, $null)
}

function All($parent) { foreach ($c in $parent.Controls) { $c; All $c } }
function Abs($c, $form) { $p = $form.PointToClient($c.Parent.PointToScreen($c.Location)); New-Object Drawing.Rectangle($p, $c.Size) }
function Name($c) { "$($c.GetType().Name) '$(([string]$c.Text) -replace '\s+', ' ' | ForEach-Object { if ($_.Length -gt 30) { $_.Substring(0, 30) + '...' } else { $_ } })'" }

function Inspect($form, $what, $dpi) {
    $pct = [Math]::Round($dpi / 0.96)
    function Scaled($f) { New-Object Drawing.Font($f.FontFamily, [float]($f.SizeInPoints * $dpi / $real), $f.Style, [Drawing.GraphicsUnit]::Point) }
    # The dialogue's font was given this scale before it was built (Set-Dpi); a
    # control with a font of its own (the instructions box) is scaled here.
    $own = @(All $form | Where-Object { $_.GetType().GetMethod('ShouldSerializeFont', $Inst).Invoke($_, $null) })
    if ($dpi -ne $real) { foreach ($c in $own) { $c.Font = Scaled $c.Font } }
    $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
    $form.Location = New-Object Drawing.Point(-32000, -32000)
    $form.ShowInTaskbar = $false
    # Every handle, children included, without making anything visible: the
    # internal CreateControl(ignoreVisible). The picture needs the children's.
    [Windows.Forms.Control].GetMethod('CreateControl', $Inst, $null, [Type[]]@([bool]), $null).Invoke($form, @($true))
    $form.GetType().GetMethod('OnLoad', $Inst).Invoke($form, @([EventArgs]::Empty))
    $form.PerformLayout()

    $client = New-Object Drawing.Rectangle([Drawing.Point]::Empty, $form.ClientSize)
    $controls = @(All $form | Where-Object { $_.Width -gt 0 -and $_.Height -gt 0 })
    $scroller = @($controls | Where-Object { $_ -is [Windows.Forms.Panel] -and $_.AutoScroll })[0]
    $scrolls = $scroller -and $scroller.VerticalScroll.Visible

    # Cut: smaller than it needs to be for its text.
    $cut = @()
    foreach ($c in $controls) {
        if ($c -is [Windows.Forms.Label]) {
            $need = if ($c.AutoSize) { $c.GetPreferredSize((New-Object Drawing.Size($c.Width, 0))).Height } else { $c.Font.Height }
            if ($c.Height -lt $need) { $cut += "$(Name $c) is $($c.Height)px high, its text needs $need" }
            if ($c.AutoSize -and $c.MaximumSize.Width -eq 0 -and $c.Tag -eq 'wrap') { $cut += "$(Name $c) was never given a width to wrap at" }
        } elseif ($c -is [Windows.Forms.ButtonBase]) {
            $p = $c.GetPreferredSize([Drawing.Size]::Empty)
            if ($c.Width -lt $p.Width -or $c.Height -lt $p.Height) { $cut += "$(Name $c) is $($c.Size), its text needs $p" }
        } elseif ($c.Parent -is [Windows.Forms.UpDownBase]) {
            # The box inside a NumericUpDown, always a pixel shorter than a line by design.
        } elseif ($c -is [Windows.Forms.TextBoxBase] -or $c -is [Windows.Forms.ComboBox] -or $c -is [Windows.Forms.NumericUpDown]) {
            if ($c.Height -lt $c.Font.Height) { $cut += "$(Name $c) is $($c.Height)px high, a line is $($c.Font.Height)" }
        }
    }
    Check ($cut.Count -eq 0) "$what at ${pct}%: nothing is cut" ($cut -join "`n       ")

    # Overlaps between siblings, and children past their parent's edge.
    $over = @(); $outside = @()
    foreach ($parent in @($form) + $controls) {
        $kids = @($parent.Controls | Where-Object { $_.Width -gt 0 -and $_.Height -gt 0 })
        for ($i = 0; $i -lt $kids.Count; $i++) {
            for ($j = $i + 1; $j -lt $kids.Count; $j++) {
                if ($kids[$i].Bounds.IntersectsWith($kids[$j].Bounds)) { $over += "$(Name $kids[$i]) and $(Name $kids[$j])" }
            }
            # A scrolling panel's content may run past it; that is what scrolling is.
            if ($parent -is [Windows.Forms.ScrollableControl] -and $parent.AutoScroll) { continue }
            $room = New-Object Drawing.Rectangle([Drawing.Point]::Empty, $parent.ClientSize)
            if (-not $room.Contains($kids[$i].Bounds)) { $outside += "$(Name $kids[$i]) $($kids[$i].Bounds) in $(Name $parent) $($parent.ClientSize)" }
        }
    }
    Check ($over.Count -eq 0) "$what at ${pct}%: no two controls overlap" ($over -join "`n       ")
    Check ($outside.Count -eq 0) "$what at ${pct}%: every control is inside its parent" ($outside -join "`n       ")

    # Inside the dialogue, unless the content scrolls; every button wholly visible.
    $beyond = @($controls | Where-Object { -not $client.Contains((Abs $_ $form)) -and -not ($scroller -and $scroller.Contains($_)) } | ForEach-Object { "$(Name $_) $(Abs $_ $form)" })
    Check ($beyond.Count -eq 0) "$what at ${pct}%: every control is inside the dialogue ($($form.ClientSize))" ($beyond -join "`n       ")
    $content = @($controls | Where-Object { $scroller -and $scroller.Contains($_) -and -not (New-Object Drawing.Rectangle([Drawing.Point]::Empty, $scroller.ClientSize)).Contains((Abs $_ $scroller)) })
    Check ($content.Count -eq 0 -or $scrolls) "$what at ${pct}%: content past the visible part scrolls" "$($content.Count) control(s) out of view with no scroll bar"
    $buttons = @($controls | Where-Object { $_ -is [Windows.Forms.Button] -and -not ($scroller -and $scroller.Contains($_)) })
    $hidden = @($buttons | Where-Object { -not $client.Contains((Abs $_ $form)) } | ForEach-Object { Name $_ })
    Check ($buttons.Count -ge 2 -and $hidden.Count -eq 0) "$what at ${pct}%: its $($buttons.Count) bottom buttons are wholly visible" ($hidden -join ', ')

    # The screen this scale stands for: the real working area at this scale.
    $area = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $areaHere = New-Object Drawing.Size([int]($area.Width * $dpi / $real), [int]($area.Height * $dpi / $real))
    if ($dpi -eq $real) {
        Check ($form.Width -le $area.Width -and $form.Height -le $area.Height) "$what at ${pct}%: the dialogue ($($form.Size)) fits the working area ($($area.Size))"
    } else {
        Write-Host "     ($what at ${pct}%: dialogue $($form.Size); this screen's working area at that scale would be $areaHere)"
    }

    # A screen too short for it: the content scrolls and the buttons stay in view.
    if ($dpi -eq $real) {
        $keep = $form.ClientSize
        $form.ClientSize = New-Object Drawing.Size($keep.Width, [int]($keep.Height / 2))
        $form.PerformLayout()
        $client = New-Object Drawing.Rectangle([Drawing.Point]::Empty, $form.ClientSize)
        $lost = @($buttons | Where-Object { -not $client.Contains((Abs $_ $form)) } | ForEach-Object { Name $_ })
        Check ($scroller.VerticalScroll.Visible -and $lost.Count -eq 0) "$what at ${pct}%: on a screen half as tall the content scrolls and the buttons stay in view" ($lost -join ', ')
        $form.ClientSize = $keep
        $form.PerformLayout()
    }

    # Shown for the picture, far off-screen and without taking the focus
    # (SW_SHOWNOACTIVATE): text boxes and lists draw nothing while hidden.
    [void][DpiTestNative]::ShowWindow($form.Handle, 4)
    [Windows.Forms.Application]::DoEvents()
    $bmp = New-Object Drawing.Bitmap($form.Width, $form.Height)
    try {
        $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle(0, 0, $form.Width, $form.Height)))
        $file = Join-Path $Pictures ("{0}-{1}pct.png" -f $what.Replace(' ', '-'), $pct)
        $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png)
    } finally { $bmp.Dispose(); [void][DpiTestNative]::ShowWindow($form.Handle, 0) }
}

$optionsT = $plugin.GetType('Supervertaler.MemoQ.Settings.OptionsForm')
$settingsT = $editor.GetType('Supervertaler.PromptEditor.SettingsForm')
foreach ($dpi in @(96, 120, 240)) {
    Set-Dpi $dpi
    $f = [Activator]::CreateInstance($optionsT, $Inst, $null, [object[]]@($null), $null)
    try { Inspect $f 'memoQ options' $dpi } finally { $f.Dispose() }
    $f = [Activator]::CreateInstance($settingsT, $true)
    try { Inspect $f 'translation settings' $dpi } finally { $f.Dispose() }
}
Set-Dpi 0
Write-Host ''
Write-Host "Pictures: $Pictures"
Write-Host "SETTINGS DPI TEST COMPLETE - $fails failure(s)"
if ($fails) { exit 1 }
