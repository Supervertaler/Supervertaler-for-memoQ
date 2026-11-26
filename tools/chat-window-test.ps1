# Supervertaler Chat (the chat panel in the editor window): drives the real panel, off-screen,
# against a fake AI server on this computer, so no API key is used and nothing
# is spent. Run it only through run-harness.ps1:
#
#   powershell -NoProfile -File tools\run-harness.ps1 -Harness tools\chat-window-test.ps1
#
# Its own data folder (SupervertalerPaths.Set) and its own settings folder
# (SharedSettings.DirectoryOverride); checks at the end that the real chats
# folder was not touched.
#
# Covers: send and reply; the conversation saved and listed; the next question
# sent with the earlier ones; Stop; Retry; a server error; reopening a saved
# chat; the model choice saved with the chat; and a 10,000-message chat
# (only the newest 50 drawn).
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot)
)
$ErrorActionPreference = 'Stop'
$MemoQPath = 'C:\Program Files\memoQ\memoQ-12'
$EditorExe = Join-Path $Root 'src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$script:probed = @{}
[AppDomain]::CurrentDomain.add_AssemblyResolve([System.ResolveEventHandler] {
    param($s, $e)
    $name = ($e.Name -split ',')[0]
    if ($script:probed.ContainsKey($name)) { return $null }
    $script:probed[$name] = $true
    foreach ($dir in @((Split-Path $EditorExe), $MemoQPath, "$MemoQPath\Addins")) {
        $c = Join-Path $dir "$name.dll"
        if (Test-Path $c) { try { return [Reflection.Assembly]::LoadFrom($c) } catch { return $null } }
    }
    return $null
})

$fails = 0
function Check($ok, $label) {
    if (-not $ok) { $script:fails++ }
    Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) $label"
}

$editor = [Reflection.Assembly]::LoadFrom($EditorExe)
$Static = [Reflection.BindingFlags]'Public,NonPublic,Static'
$Inst = [Reflection.BindingFlags]'Public,NonPublic,Instance'

$realChats = 'D:\Supervertaler\memoq\chats'
$realChatsBefore = Test-Path $realChats

# ---- own data folder and own settings ---------------------------------------
$work = Join-Path ([IO.Path]::GetTempPath()) ("sv-chat-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$work\data", "$work\settings", "$work\requests" | Out-Null

$paths = $editor.GetType('Supervertaler.Core.SupervertalerPaths')
$paths.GetMethod('Set', $Static).Invoke($null, @("$work\data"))
$shared = $editor.GetType('Supervertaler.MemoQ.Core.SharedSettings')
$shared.GetProperty('DirectoryOverride', $Static).SetValue($null, "$work\settings")
$write = $shared.GetMethod('Write', $Static)

$port = Get-Random -Minimum 51000 -Maximum 59000
$write.Invoke($null, @('provider', 'OpenAI-compatible'))
$write.Invoke($null, @('model', 'fake-model'))
$write.Invoke($null, @('endpoint', "http://localhost:$port/v1"))

# ---- the fake AI server (OpenAI chat completions) ----------------------------
# C#, on a thread of its own: a PowerShell script block run on another thread
# (and the assembly-resolve handler above) crashes the process. One request at a
# time. A question containing PLEASE_WAIT is answered after 8 s the first time
# (for Stop); PLEASE_FAIL gets HTTP 400.
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
public sealed class FakeAi
{
    private readonly HttpListener _l = new HttpListener();
    private readonly string _dir;
    private int _count;
    public int Count { get { return Volatile.Read(ref _count); } }
    private bool _waited;
    public FakeAi(string prefix, string dir)
    {
        _dir = dir;
        _l.Prefixes.Add(prefix);
        _l.Start();
        new Thread(Run) { IsBackground = true }.Start();
    }
    public void Stop() { try { _l.Stop(); } catch { } }
    private void Run()
    {
        while (_l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = _l.GetContext(); } catch { return; }
            int n = Interlocked.Increment(ref _count);
            string body;
            using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = r.ReadToEnd();
            File.WriteAllText(Path.Combine(_dir, "req" + n + ".json"), body);
            try
            {
                if (body.Contains("PLEASE_WAIT") && !_waited) { _waited = true; Thread.Sleep(8000); }
                byte[] output;
                if (body.Contains("PLEASE_FAIL"))
                {
                    ctx.Response.StatusCode = 400; // not retried, like a wrong model name
                    output = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"fake server error\"}}");
                }
                else
                {
                    var content = "Reply " + n + ": **schroefdraad** is a *screw thread*.\n\n| Dutch | English |\n|---|---|\n| moer | nut |";
                    output = Encoding.UTF8.GetBytes("{\"id\":\"x" + n + "\",\"object\":\"chat.completion\",\"model\":\"fake-model\"," +
                        "\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"" + content + "\"}}]," +
                        "\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":20,\"total_tokens\":120}}");
                }
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(output, 0, output.Length);
                ctx.Response.Close();
            }
            catch { } // the client gave up (Stop)
        }
    }
}
'@
$fake = New-Object FakeAi("http://localhost:$port/", "$work\requests")
Check $true "fake AI server listening on port $port"

# ---- the chat panel, in a plain window of its own ------------------------------
$pt = $editor.GetType('Supervertaler.PromptEditor.ChatPanel')
$t = $pt
$chatPanel = [Activator]::CreateInstance($pt, $true)
$chatPanel.Dock = 'Fill'
$form = New-Object Windows.Forms.Form
$form.StartPosition = 'Manual'
$form.Location = New-Object Drawing.Point(-32000, -32000)
$form.Size = New-Object Drawing.Size(700, 800)
$form.Opacity = 0
$form.ShowInTaskbar = $false
$form.Controls.Add($chatPanel)
$form.Show()

function F2($obj, $name) { $pt.GetField($name, $Inst).GetValue($obj) }
function F($name) { F2 $chatPanel $name }
function Call($name) { $pt.GetMethod($name, $Inst).Invoke($chatPanel, @()) | Out-Null }
function Busy { $pt.GetProperty('Busy', $Inst).GetValue($chatPanel) }
function Pump($cond, $seconds) {
    $w = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $cond) -and $w.Elapsed.TotalSeconds -lt $seconds) {
        [Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 20
    }
    [Windows.Forms.Application]::DoEvents()
}
function Ask($text) {
    (F '_input').Text = $text
    Call 'SendTyped'
    Pump { -not (Busy) } 30
}
function Blocks($kind) { @((F '_flow').Controls | Where-Object { $_.GetType().Name -eq $kind }) }
function Lines($dir) { @(Get-Content -LiteralPath (Join-Path $dir 'messages.jsonl') -Encoding UTF8 | Where-Object { $_ -ne '' }) }
function Status { (F '_status').Text }

$chats = Join-Path $work 'data\memoq\chats'

# 1. A first question.
Ask 'What is schroefdraad in English?'
$dirs = @(Get-ChildItem -LiteralPath $chats -Directory)
Check ($dirs.Count -eq 1) "a conversation folder is made on the first question ($($dirs.Count))"
$dir = $dirs[0].FullName
Check ((Lines $dir).Count -eq 2) "question and reply saved ($((Lines $dir).Count) lines)"
Check ((Blocks 'MessageBlock').Count -eq 2) "two messages shown"
Check ((F '_list').Items.Count -eq 1 -and (F '_list').Items[0].ToString() -eq 'What is schroefdraad in English?') "listed under its first question: $((F '_list').Items[0])"
Check ((Status) -match 'This reply|cost') "cost line shown: $(Status)"
$req1 = Get-Content -Raw "$work\requests\req1.json" | ConvertFrom-Json
Check ($req1.messages[0].role -eq 'system' -and $req1.messages[0].content -match 'memoQ') "system prompt sent"
Check ($req1.messages[-1].content -match 'schroefdraad') "the question sent"
$reply = (Blocks 'MessageBlock')[1]
$rtb = @($reply.Controls | Where-Object { $_ -is [Windows.Forms.RichTextBox] })[0]
Check ($rtb.Text -match 'schroefdraad is a screw thread' -and $rtb.Text -notmatch '\*\*') "reply drawn from Markdown (no ** left): $($rtb.Text.Substring(0, [Math]::Min(45, $rtb.Text.Length)))"
$info = Get-Content -Raw (Join-Path $dir 'chat.json') | ConvertFrom-Json
Check ($info.provider -eq 'OpenAI-compatible' -and $info.model -eq 'fake-model') "model saved with the chat ($($info.provider) / $($info.model))"

# 2. A follow-up goes with the earlier question and answer.
Ask 'And moer?'
$req2 = Get-Content -Raw "$work\requests\req2.json" | ConvertFrom-Json
$roles = ($req2.messages | ForEach-Object { $_.role }) -join ','
Check ($roles -eq 'system,user,assistant,user') "follow-up sent with the conversation ($roles)"
Check ((Lines $dir).Count -eq 4) "four lines saved"

# 3. Stop.
(F '_input').Text = 'PLEASE_WAIT slow question'
Call 'SendTyped'
Pump { $fake.Count -ge 3 } 10
Check (Busy) "busy while waiting"
Check ((F '_send').Text -eq 'Stop') "the Send button turns into Stop"
Check (-not (F '_list').Enabled) "the list is locked while a reply is on its way"
Call 'Stop'
Pump { -not (Busy) } 10
Check (-not (Busy)) "Stop ends the wait"
Check ((Lines $dir).Count -eq 5) "the stopped question stays saved, with no reply ($((Lines $dir).Count) lines)"
$notes = (Blocks 'NoteBlock') | ForEach-Object { ($_.Controls[0].Controls | ForEach-Object Text) -join ' ' }
Check (($notes -join '|') -match 'Stopped.*Retry') "a Stopped note with Retry: $($notes -join '|')"
Check ((F '_send').Text -eq 'Send' -and (F '_list').Enabled) "Send and the list are back"

# 4. Retry answers the saved question, without saving it twice.
Call 'Retry'
Pump { -not (Busy) } 30
$l = Lines $dir
Check ($l.Count -eq 6) "Retry adds only the reply ($($l.Count) lines)"
Check (@((Blocks 'NoteBlock')).Count -eq 0) "the Stopped note is gone"

# 5. A server error: the question is kept and can be retried.
$swFail = [Diagnostics.Stopwatch]::StartNew()
Ask 'PLEASE_FAIL this one'
Pump { -not (Busy) } 150
Write-Host "      (error answered after $([int]$swFail.Elapsed.TotalSeconds) s; server saw $($fake.Count) requests)"
Check ((Lines $dir).Count -eq 7) "question saved although the server failed"
$notes = (Blocks 'NoteBlock') | ForEach-Object { ($_.Controls[0].Controls | ForEach-Object Text) -join ' ' }
Check (($notes -join '|') -match 'Not answered.*Retry') "Not answered + Retry shown: $($notes -join '|')"
Check ((F '_status').ForeColor.ToArgb() -ne [Drawing.SystemColors]::GrayText.ToArgb()) "the error is shown as a problem: $(Status)"

# 6. A new chat, then the first one reopened from the list.
Call 'NewChat'
Check ((F '_currentDir') -eq $null -and (Blocks 'MessageBlock').Count -eq 0) "New chat starts empty"
(F '_list').SelectedIndex = 0
Pump { (F '_currentDir') -ne $null } 5
Check ((F '_messages').Count -eq 7) "reopened chat has its 7 messages"
$notes = (Blocks 'NoteBlock') | ForEach-Object { ($_.Controls[0].Controls | ForEach-Object Text) -join ' ' }
Check (($notes -join '|') -match 'Not answered') "an unanswered last question still offers Retry after reopening"

# 7. What is sent: at most 12, starting with a question, two questions in a row joined.
$cm = $editor.GetType('Supervertaler.Core.Models.ChatMessage')
$roleT = $editor.GetType('Supervertaler.Core.Models.ChatRole')
$list = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($cm))
for ($i = 0; $i -lt 29; $i++) {
    $m = [Activator]::CreateInstance($cm)
    $m.Role = [Enum]::Parse($roleT, $(if ($i % 2 -eq 0) { 'User' } else { 'Assistant' }))
    $m.Content = "m$i"
    $list.Add($m)
}
$extra = [Activator]::CreateInstance($cm); $extra.Role = [Enum]::Parse($roleT, 'User'); $extra.Content = 'm30'; $list.Add($extra)
$window = $t.GetMethod('Window', $Static).Invoke($null, [object[]]@(,$list))
Check ($window.Count -le 12 -and $window[0].Role.ToString() -eq 'User') "window: $($window.Count) messages, first is a question ($($window[0].Content))"
Check ($window[$window.Count - 1].Content -eq "m28`n`nm30") "two questions in a row joined: $($window[$window.Count - 1].Content -replace "`n", '\n')"

# 8. A 10,000-message chat opens quickly and draws only the newest 50.
$store = $editor.GetType('Supervertaler.Core.ChatStore')
$infoT = $editor.GetType('Supervertaler.Core.ChatInfo')
$big = [string]$store.GetMethod('Create').Invoke($null, [object[]]@([string]$chats, ([Activator]::CreateInstance($infoT)), [DateTime]::Now.AddDays(-1)))
$many = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($cm))
for ($i = 0; $i -lt 10000; $i++) {
    $m = [Activator]::CreateInstance($cm)
    $m.Role = [Enum]::Parse($roleT, $(if ($i % 2 -eq 0) { 'User' } else { 'Assistant' }))
    $m.Content = "Message $i with **some** Markdown and a list:`n- one`n- two"
    $many.Add($m)
}
$store.GetMethod('Rewrite').Invoke($null, [object[]]@($big, $many))
$sw = [Diagnostics.Stopwatch]::StartNew()
$pt.GetMethod('OpenConversation', $Inst).Invoke($chatPanel, [object[]]@($big))
[Windows.Forms.Application]::DoEvents()
$ms = $sw.ElapsedMilliseconds
Check ((Blocks 'MessageBlock').Count -eq 50) "10,000-message chat: 50 drawn ($((Blocks 'MessageBlock').Count))"
Check ($ms -lt 5000) "10,000-message chat opened in $ms ms"
Call 'ShowEarlier'
Check ((Blocks 'MessageBlock').Count -eq 100) "Show more adds 50 ($((Blocks 'MessageBlock').Count))"

# 9. Pictures: paste, files, the limits, sending, sending again from disk, a lost file.
Call 'NewChat'
function Pending { (F '_pending') }
function LastRequest { Get-Content -Raw -Encoding UTF8 "$work\requests\req$($fake.Count).json" }
function Count($text, $what) { ([regex]::Matches($text, [regex]::Escape($what))).Count }
function SendText($text) { (F '_input').Text = $text; Call 'SendTyped'; Pump { -not (Busy) } 30 }

# A big screenshot on the clipboard (4000 x 3000), pasted with Ctrl+V.
$big = New-Object Drawing.Bitmap(4000, 3000)
$g = [Drawing.Graphics]::FromImage($big)
$g.Clear([Drawing.Color]::White)
$g.FillRectangle([Drawing.Brushes]::SteelBlue, 200, 200, 1800, 1200)
$g.DrawString('schroefdraad', (New-Object Drawing.Font('Arial', 120)), [Drawing.Brushes]::Black, 300, 1700)
$g.Dispose()
[Windows.Forms.Clipboard]::SetImage($big)
$big.Dispose()
$pasted = $pt.GetMethod('PasteImages', $Inst).Invoke($chatPanel, @())
Check ($pasted -and (Pending).Count -eq 1) "Ctrl+V with a picture on the clipboard adds it ($((Pending).Count))"
$p0 = (Pending)[0]
Check ($p0.Width -eq 1600 -and $p0.Height -eq 1200) "a 4000 x 3000 screenshot is shrunk to $($p0.Width) x $($p0.Height)"
Check ($p0.Data.Length -lt 1500000) "and is $([int]($p0.Data.Length / 1024)) KB ($($p0.MimeType))"
Check ((F '_attachStrip').Visible -and (F '_attachStrip').Controls.Count -eq 1) "its thumbnail is shown under the box"

# Files: a picture, a text file, a WebP.
$png = Join-Path $work 'small.png'
$s = New-Object Drawing.Bitmap(300, 200); $gs = [Drawing.Graphics]::FromImage($s); $gs.Clear([Drawing.Color]::Orange); $gs.Dispose()
$s.Save($png, [Drawing.Imaging.ImageFormat]::Png); $s.Dispose()
$txt = Join-Path $work 'notes.txt'; Set-Content -LiteralPath $txt -Value 'hello'
$webp = Join-Path $work 'photo.webp'; [IO.File]::WriteAllBytes($webp, [byte[]](1..50))
$pt.GetMethod('AddImageFiles', $Inst).Invoke($chatPanel, [object[]]@(,[string[]]@($png, $txt, $webp))) | Out-Null
Check ((Pending).Count -eq 2) "a dropped or chosen picture file is added ($((Pending).Count) waiting)"
Check ((Status) -match 'WEBP' -and (Status) -match 'not a picture') "WebP and the text file are explained: $(Status)"

# Picture files copied in Explorer, then pasted.
$list = New-Object Collections.Specialized.StringCollection
[void]$list.Add($png)
[Windows.Forms.Clipboard]::SetFileDropList($list)
$pasted = $pt.GetMethod('PasteImages', $Inst).Invoke($chatPanel, @())
Check ($pasted -and (Pending).Count -eq 3) "Ctrl+V of a picture file copied in Explorer adds it ($((Pending).Count))"
[Windows.Forms.Clipboard]::SetText('plain text')
$pasted = $pt.GetMethod('PasteImages', $Inst).Invoke($chatPanel, @())
Check (-not $pasted) "Ctrl+V with text on the clipboard is left to paste the text"

# Send: the pictures go to the AI, and are saved as files, not inside the chat file.
SendText 'What do these show?'
$req = LastRequest
Check ((Count $req 'data:image/') -eq 3) "three pictures sent with the question ($((Count $req 'data:image/')))"
$cdir = F '_currentDir'
$lines = Lines $cdir
Check ($lines.Count -eq 2 -and $lines[0].Length -lt 3000 -and $lines[0] -match 'storedFile') "the saved question names its files and holds no picture data ($($lines[0].Length) chars)"
$files = @(Get-ChildItem -LiteralPath (Join-Path $cdir 'files') -File)
Check ($files.Count -eq 2) "the same picture twice is stored once ($($files.Count) files for 3 pictures)"
Check ((Pending).Count -eq 0 -and -not (F '_attachStrip').Visible) "the strip empties after sending"
$q = (F '_messages')[0]
Check (@($q.Images | Where-Object { $_.Data -ne $null }).Count -eq 0) "the sent pictures are not kept in memory (read from disk when needed)"
$qBlock = (Blocks 'MessageBlock')[0]
$pics = @($qBlock.Controls | Where-Object { $_ -is [Windows.Forms.FlowLayoutPanel] } | ForEach-Object { $_.Controls } | Where-Object { $_ -is [Windows.Forms.PictureBox] })
Check ($pics.Count -eq 3) "your message shows its three pictures ($($pics.Count))"
$thumb = $pics[0].Image

# A follow-up: the pictures are still in the conversation, read back from disk.
SendText 'And the colours?'
Check ((Count (LastRequest) 'data:image/') -eq 3) "a follow-up still carries the pictures, read from disk"

# A picture on its own.
[Windows.Forms.Clipboard]::SetImage((New-Object Drawing.Bitmap(50, 50)))
$pt.GetMethod('PasteImages', $Inst).Invoke($chatPanel, @()) | Out-Null
SendText ''
$req = LastRequest | ConvertFrom-Json
$lastUser = $req.messages[-1]
Check (($lastUser.content | Where-Object { $_.type -eq 'text' }).text -eq '[image]') "a picture sent with no text goes as [image]"

# A picture file that has gone missing.
Remove-Item -LiteralPath $files[0].FullName
SendText 'Still there?'
Check ((LastRequest) -match 'no longer available' -and -not (Busy)) "a picture whose file was deleted is left out, and the AI is told"

# Reopen: thumbnails come from disk; the old ones were released.
Call 'NewChat'
$released = $false
try { $null = $thumb.GetPixel(0, 0) } catch { $released = $true }
Check $released "thumbnails are released when the chat is closed (no memory leak)"
$pt.GetMethod('OpenConversation', $Inst).Invoke($chatPanel, [object[]]@($cdir))
$qBlock = (Blocks 'MessageBlock')[0]
$labels = @($qBlock.Controls | Where-Object { $_ -is [Windows.Forms.FlowLayoutPanel] } | ForEach-Object { $_.Controls })
Check (@($labels | Where-Object { $_ -is [Windows.Forms.PictureBox] }).Count -ge 1 -and @($labels | Where-Object { $_.Text -match 'no longer available' }).Count -ge 1) "reopened: pictures from disk, and the missing one says so"

# At most 10 per message.
$many = @(); for ($i = 0; $i -lt 12; $i++) { $f = Join-Path $work "pic$i.png"; Copy-Item $png $f; $many += $f }
$pt.GetMethod('AddImageFiles', $Inst).Invoke($chatPanel, [object[]]@(,[string[]]$many)) | Out-Null
Check ((Pending).Count -eq 10 -and (Status) -match 'At most 10') "at most 10 pictures per message ($((Pending).Count)): $(Status)"
# (Through reflection directly: a PowerShell function would hand back the items, not the list.)
$pt.GetField('_pending', $Inst).GetValue($chatPanel).Clear(); $pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null

# Scale: a chat of 200 messages, each with a 1600 x 1200 picture, opens drawing only 50.
$photo = New-Object Drawing.Bitmap(1600, 1200)
$gp = [Drawing.Graphics]::FromImage($photo); $gp.Clear([Drawing.Color]::Teal); $gp.Dispose()
$imgT = $editor.GetType('Supervertaler.Core.Models.ImageAttachment')
$ms = New-Object IO.MemoryStream; $photo.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $photo.Dispose()
$bytes = $ms.ToArray()
$picChat = [string]$store.GetMethod('Create').Invoke($null, [object[]]@([string]$chats, ([Activator]::CreateInstance($infoT)), [DateTime]::Now.AddDays(-2)))
$append = $store.GetMethod('Append')
for ($i = 0; $i -lt 200; $i++) {
    $m = [Activator]::CreateInstance($cm)
    $m.Role = [Enum]::Parse($roleT, $(if ($i % 2 -eq 0) { 'User' } else { 'Assistant' }))
    $m.Content = "Message $i"
    if ($i % 2 -eq 0) {
        $a = [Activator]::CreateInstance($imgT)
        $b2 = [byte[]]$bytes.Clone(); $b2[$b2.Length - 20] = [byte]($i % 250)   # each one different
        $a.Data = $b2; $a.MimeType = 'image/png'; $a.Width = 1600; $a.Height = 1200
        $lst = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($imgT)); $lst.Add($a)
        $m.Images = $lst
    }
    $append.Invoke($null, [object[]]@($picChat, $m))
}
$sw = [Diagnostics.Stopwatch]::StartNew()
$pt.GetMethod('OpenConversation', $Inst).Invoke($chatPanel, [object[]]@($picChat))
[Windows.Forms.Application]::DoEvents()
$openMs = $sw.ElapsedMilliseconds
Check ((Blocks 'MessageBlock').Count -eq 50 -and $openMs -lt 8000) "a chat with 100 pictures opens in $openMs ms, drawing 50 messages"
SendText 'Summarise'
$sumReq = LastRequest | ConvertFrom-Json
$shape = ($sumReq.messages | ForEach-Object { if ($_.content -is [string]) { $_.role[0] } else { "$($_.role[0])$(@($_.content | Where-Object { $_.type -eq 'image_url' }).Count)" } }) -join ' '
Check ((Count (LastRequest) 'data:image/') -le 6) "only the pictures in the last 12 messages are sent ($((Count (LastRequest) 'data:image/'))): $shape"

# ---- the chat inside the editor window: wide, narrow, popped out --------------
# The real editor window, off-screen. Closing it writes the user's real
# window.txt (its size and dividers), so that file is put back afterwards.
$geometry = Join-Path $env:LOCALAPPDATA 'Supervertaler.PromptEditor\window.txt'
$geometryBefore = if (Test-Path $geometry) { [IO.File]::ReadAllBytes($geometry) } else { $null }
try {
    $mt = $editor.GetType('Supervertaler.PromptEditor.MainForm')
    $main = [Activator]::CreateInstance($mt, [object[]]@($null))
    $main.StartPosition = 'Manual'
    $main.Location = New-Object Drawing.Point(-32000, -32000)
    $main.Opacity = 0
    $main.ShowInTaskbar = $false
    $main.Size = New-Object Drawing.Size(1900, 1000)
    $main.Show()
    Pump { $false } 1

    function M($name) { $mt.GetField($name, $Inst).GetValue($main) }
    function MCall($name, $argv) { $mt.GetMethod($name, $Inst).Invoke($main, [object[]]$argv) | Out-Null }
    $pc = M '_promptChat'
    $tabs = M '_viewTabs'
    $panel = M '_chat'
    $dpi = $main.DeviceDpi
    function AreaLogical { [int][Math]::Round($pc.Parent.ClientSize.Width * 96.0 / [Math]::Max(96, $dpi)) }
    function Wide { $mt.GetProperty('ChatIsWide', $Inst).GetValue($main) }
    # Makes the area right of the tree a given logical width, by resizing the window.
    function AreaTo($logical) {
        $extra = $main.Width - $pc.Parent.ClientSize.Width
        $main.Width = $extra + [int][Math]::Round($logical * [Math]::Max(96, $dpi) / 96.0)
        Pump { $false } 0.3
    }

    # Settle the starting size; the saved window.txt may have resized or maximised it.
    $main.WindowState = 'Normal'
    $main.Location = New-Object Drawing.Point(-32000, -32000)
    AreaTo 1400
    Check ((Wide) -and -not $pc.Panel1Collapsed -and -not $pc.Panel2Collapsed -and -not $tabs.Visible) "wide ($(AreaLogical) px): prompt and chat side by side, no tabs"
    $chatLogical = [int][Math]::Round($pc.Panel2.Width * 96.0 / [Math]::Max(96, $dpi))
    Check ($chatLogical -ge 420 -and $chatLogical -le 460) "wide: the chat column has its default width ($chatLogical px)"

    (F2 $panel '_input').Text = 'half-typed question'
    AreaTo 700
    Check (-not (Wide) -and $tabs.Visible) "narrow ($(AreaLogical) px): tabs shown"
    Check ($pc.Panel1Collapsed -and -not $pc.Panel2Collapsed) "narrow, no prompt open: the Chat tab is showing"
    Check ((F2 $panel '_input').Text -eq 'half-typed question') "what was being typed survives the switch"

    AreaTo 960
    Check (-not (Wide)) "960 px after narrow: stays narrow (no flicker on the boundary)"
    AreaTo 1050
    Check (Wide) "1,050 px: wide again"
    AreaTo 960
    Check (Wide) "960 px after wide: stays wide"

    AreaTo 700
    ($mt.GetField('_tabPrompt', $Inst).GetValue($main)).PerformClick()
    Pump { $false } 0.2
    Check ($pc.Panel2Collapsed -and -not $pc.Panel1Collapsed) "narrow: the Prompt tab shows the prompt"
    MCall 'ShowChat' @()
    Check ($pc.Panel1Collapsed -and -not $pc.Panel2Collapsed) "Show chat (menu, --chat) brings the Chat tab back"

    # Pop out, use it, put it back by closing the small window.
    MCall 'PopOutChat' @()
    Pump { $false } 0.3
    $pop = M '_popout'
    $pop.Opacity = 0
    Check ($pop -ne $null -and $panel.Parent -eq $pop) "Pop out: the same chat is in its own window"
    Check ($pc.Panel2Collapsed -and -not $tabs.Visible) "popped out: the editor shows the prompt, no tabs"
    Check ($pt.GetProperty('PoppedOut', $Inst).GetValue($panel)) "popped out: the button says Put back, Keep on top is offered"
    $before = @(Get-ChildItem -LiteralPath $chats -Directory).Count
    (F2 $panel '_input').Text = 'Asked in the popped-out window'
    $pt.GetMethod('SendTyped', $Inst).Invoke($panel, @()) | Out-Null
    Pump { -not $pt.GetProperty('Busy', $Inst).GetValue($panel) } 30
    $popBlocks = @((F2 $panel '_flow').Controls | Where-Object { $_.GetType().Name -eq 'MessageBlock' })
    Check ($popBlocks.Count -ge 2) "a question asked in the popped-out window is answered there ($($popBlocks.Count) messages)"
    $pop.Close()
    Pump { $false } 0.3
    Check ((M '_popout') -eq $null -and $panel.Parent -eq $pc.Panel2 -and -not $pt.GetProperty('PoppedOut', $Inst).GetValue($panel)) "closing the small window puts the chat back"
    AreaTo 1400
    Check ((Wide) -and -not $pc.Panel2Collapsed) "back in the wide layout beside the prompt"

    # The editor closing while the chat is popped out closes the small window too.
    MCall 'PopOutChat' @()
    Pump { $false } 0.3
    $pop = M '_popout'
    $pop.Opacity = 0
    $main.Close()
    Pump { $false } 0.3
    Check ($pop.IsDisposed -and $main.IsDisposed) "closing the editor closes the popped-out chat too"
}
finally {
    if ($null -ne $geometryBefore) { [IO.File]::WriteAllBytes($geometry, $geometryBefore) }
    elseif (Test-Path $geometry) { Remove-Item $geometry -Force }
}

# ---- tidy up ------------------------------------------------------------------
$form.Close()
$form.Dispose()
$fake.Stop()
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
Check ((Test-Path $realChats) -eq $realChatsBefore) "the real chats folder ($realChats) was not touched"

Write-Host ""
if ($fails -eq 0) { Write-Host "ALL PASSED" } else { Write-Host "$fails FAILED" }
exit $fails
