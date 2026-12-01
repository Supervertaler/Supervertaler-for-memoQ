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
# Another build of the editor, for when bin\Release is in use (someone is trying it out).
if ($env:SV_CHAT_TEST_EXE) { $EditorExe = $env:SV_CHAT_TEST_EXE }

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# The assembly resolver is C#, not a PowerShell script block: PdfPig is loaded on
# the thread that reads attached files, and a script block run on any thread but
# this one ends the process with a StackOverflowException.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
public static class TestResolver
{
    private static string[] _dirs;
    private static readonly Dictionary<string, Assembly> _found = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public static void Install(string[] dirs)
    {
        _dirs = dirs;
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var name = new AssemblyName(e.Name).Name;
            lock (_found)
            {
                Assembly a;
                if (_found.TryGetValue(name, out a)) return a;
                if (!_busy.Add(name)) return null;
                try
                {
                    foreach (var d in _dirs)
                    {
                        var c = Path.Combine(d, name + ".dll");
                        if (File.Exists(c)) { try { a = Assembly.LoadFrom(c); } catch { a = null; } break; }
                    }
                }
                finally { _busy.Remove(name); }
                _found[name] = a;
                return a;
            }
        };
    }
}
'@
# An error in the window is recorded here, never shown: WinForms' own error box
# would pop up on the user's screen and wait for a click (it did, 27 Nov).
Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
public static class WindowErrors
{
    public static readonly List<string> Seen = new List<string>();
    public static void Install()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => { lock (Seen) Seen.Add(e.Exception.ToString()); };
    }
}
'@
[WindowErrors]::Install()
[TestResolver]::Install([string[]]@((Split-Path $EditorExe), $MemoQPath, "$MemoQPath\Addins", (Join-Path (Split-Path $EditorExe) 'Supervertaler-PdfPig')))

$fails = 0

# The test's windows are off-screen, but showing a window takes the keyboard
# focus: keys typed meanwhile in the user's own window would land here (an Esc
# stopped a reply in one run). Each Show gives the focus straight back.
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class Fg { [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); }'
$script:userWindow = [Fg]::GetForegroundWindow()
function GiveFocusBack { if ($script:userWindow -ne [IntPtr]::Zero) { [void][Fg]::SetForegroundWindow($script:userWindow) } }

# The picture tests use the clipboard; the user's text on it is put back at the end.
$clipboardText = $null
try { if ([Windows.Forms.Clipboard]::ContainsText()) { $clipboardText = [Windows.Forms.Clipboard]::GetText() } } catch { }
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
GiveFocusBack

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
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class GuiCount { [DllImport("user32.dll")] public static extern int GetGuiResources(IntPtr h, int flags); }'
function Handles($label) {
    $h = [Diagnostics.Process]::GetCurrentProcess().Handle
    Write-Host ("      [handles] {0}: USER {1}, GDI {2}" -f $label, [GuiCount]::GetGuiResources($h, 1), [GuiCount]::GetGuiResources($h, 0))
}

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

Handles '# 2. A follow-up'
# 2. A follow-up goes with the earlier question and answer.
Ask 'And moer?'
$req2 = Get-Content -Raw "$work\requests\req2.json" | ConvertFrom-Json
$roles = ($req2.messages | ForEach-Object { $_.role }) -join ','
Check ($roles -eq 'system,user,assistant,user') "follow-up sent with the conversation ($roles)"
Check ((Lines $dir).Count -eq 4) "four lines saved"

Handles '# 3. Stop.'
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

Handles '# 6. A new chat'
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

Handles '# 8. A 10,000-message'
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

Handles '# 9. Pictures:'
# 9. Pictures: paste, files, the limits, sending, sending again from disk, a lost file.
function PendingDocs { $pt.GetField('_pendingDocs', $Inst).GetValue($chatPanel) }
function AddFiles([string[]]$files) {
    $task = $pt.GetMethod('AddFilesAsync', $Inst).Invoke($chatPanel, [object[]]@(,$files))
    Pump { $task.IsCompleted } 30
    if ($task.IsFaulted) { Write-Host "      AddFilesAsync failed: $($task.Exception.InnerException)" }
}
function ClearPending {
    $pt.GetField('_pendingDocs', $Inst).GetValue($chatPanel).Clear()
    $pt.GetField('_pending', $Inst).GetValue($chatPanel).Clear()
    $pt.GetField('_pdf', $Inst).GetValue($chatPanel).Clear()
    $pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null
}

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
$pasted = $pt.GetMethod('PasteAttachments', $Inst).Invoke($chatPanel, @())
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
AddFiles @($png, $txt, $webp)
Check ((Pending).Count -eq 2) "a dropped or chosen picture file is added ($((Pending).Count) waiting)"
Check ((Status) -match 'WEBP' -and (PendingDocs).Count -eq 1) "WebP is explained, and the text file becomes a document: $(Status)"

# Picture files copied in Explorer, then pasted.
$list = New-Object Collections.Specialized.StringCollection
[void]$list.Add($png)
[Windows.Forms.Clipboard]::SetFileDropList($list)
$pasted = $pt.GetMethod('PasteAttachments', $Inst).Invoke($chatPanel, @())
Pump { (Pending).Count -ge 3 } 10   # files are read off the window's thread
Check ($pasted -and (Pending).Count -eq 3) "Ctrl+V of a picture file copied in Explorer adds it ($((Pending).Count))"
[Windows.Forms.Clipboard]::SetText('plain text')
$pasted = $pt.GetMethod('PasteAttachments', $Inst).Invoke($chatPanel, @())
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
$pt.GetMethod('PasteAttachments', $Inst).Invoke($chatPanel, @()) | Out-Null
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
AddFiles $many
Check ((Pending).Count -eq 10 -and (Status) -match 'At most 10') "at most 10 pictures per message ($((Pending).Count)): $(Status)"
# (Through reflection directly: a PowerShell function would hand back the items, not the list.)
$pt.GetField('_pending', $Inst).GetValue($chatPanel).Clear(); $pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null

Handles '# Scale: a chat of 200'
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

Handles '# 10. Documents:'
# 10. Documents: PDFs kept as files, others read as text, limits, the size warning.
Call 'NewChat'
$pdfText = "%PDF-1.4`n1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj`n2 0 obj << /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >> endobj`n3 0 obj << /Type /Page >> endobj`n4 0 obj << /Type /Page >> endobj`n%%EOF"
$pdf = Join-Path $work 'style guide.pdf'; [IO.File]::WriteAllText($pdf, $pdfText, [Text.Encoding]::ASCII)
$fakePdf = Join-Path $work 'broken.pdf'; [IO.File]::WriteAllText($fakePdf, 'not really a pdf')

Add-Type -AssemblyName System.IO.Compression
$docx = Join-Path $work 'terms.docx'
$zs = [IO.File]::Create($docx); $zip = New-Object IO.Compression.ZipArchive($zs, [IO.Compression.ZipArchiveMode]::Create)
$e = $zip.CreateEntry('word/document.xml'); $w = New-Object IO.StreamWriter($e.Open())
$w.Write('<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Schroefdraad means screw thread.</w:t></w:r></w:p></w:body></w:document>')
$w.Dispose(); $zip.Dispose(); $zs.Dispose()
$tmx = Join-Path $work 'memory.tmx'
Set-Content -LiteralPath $tmx -Encoding UTF8 -Value '<?xml version="1.0"?><tmx version="1.4"><header srclang="nl"/><body><tu><tuv xml:lang="nl"><seg>moer</seg></tuv><tuv xml:lang="en"><seg>nut</seg></tuv></tu></body></tmx>'
$mq = Join-Path $work 'job.mqxliff'
Set-Content -LiteralPath $mq -Encoding UTF8 -Value '<?xml version="1.0"?><xliff version="1.2" xmlns="urn:oasis:names:tc:xliff:document:1.2"><file source-language="nl" target-language="en"><body><trans-unit id="1"><source>De bout met schroefdraad</source><target>The threaded bolt</target></trans-unit></body></file></xliff>'
$exe = Join-Path $work 'setup.exe'; [IO.File]::WriteAllBytes($exe, [byte[]](1..10))

AddFiles @($pdf, $fakePdf, $docx, $tmx, $mq, $exe)
$docs = @(PendingDocs)
Check ($docs.Count -eq 4) "PDF, Word, TMX and memoQ XLIFF added ($($docs.Count))"
$p = $docs | Where-Object { $_.FileName -eq 'style guide.pdf' }
Check ($p.Data -ne $null -and $p.MimeType -eq 'application/pdf' -and $p.Pages -eq 2 -and $p.ExtractedText -eq $null) "the PDF is kept as the file itself (2 pages), not as text"
$d = $docs | Where-Object { $_.FileName -eq 'terms.docx' }
Check ($d.ExtractedText -match 'Schroefdraad means screw thread') "the Word file is read as text"
Check (($docs | Where-Object { $_.FileName -eq 'memory.tmx' }).ExtractedText -match 'moer' -and ($docs | Where-Object { $_.FileName -eq 'job.mqxliff' }).ExtractedText -match 'threaded bolt') "TMX and memoQ XLIFF are read as text"
Check ((Status) -match 'broken.pdf' -and (Status) -match 'cannot be attached') "a fake PDF and an .exe are explained: $(Status)"
Check ((Status) -match 'cannot read PDFs') "and it warns that this model cannot read PDFs"
$chips = @((F '_attachStrip').Controls)
Check ($chips.Count -eq 4 -and (($chips | ForEach-Object { ($_.Controls | ForEach-Object Text) -join ' ' }) -join '|') -match '2 pages') "four chips under the box, the PDF's says 2 pages"

# This model (an OpenAI-compatible server) cannot read PDFs: refused before sending.
$before = $fake.Count
(F '_input').Text = 'What does the guide say?'
Call 'SendTyped'
Pump { $false } 0.5
Check ($fake.Count -eq $before -and (Status) -match 'cannot read PDFs' -and (PendingDocs).Count -eq 4) "a PDF is not sent to a model that cannot read it; nothing is lost"

# Without the PDF: the documents' text goes ahead of the question.
$pdfDoc = @(PendingDocs) | Where-Object { $_.Data -ne $null }
[void]$pt.GetField('_pendingDocs', $Inst).GetValue($chatPanel).Remove($pdfDoc)
$pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null
SendText 'Check my terms against these.'
$req = LastRequest | ConvertFrom-Json
$user = $req.messages[-1].content
Check ($user -match '--- Attached document: terms.docx ---' -and $user -match 'Schroefdraad means screw thread' -and $user -match 'Check my terms against these.$') "the documents' text is sent ahead of the question"
$cdir = F '_currentDir'
$saved = (Lines $cdir)[0] | ConvertFrom-Json
Check ($saved.content -eq 'Check my terms against these.' -and $saved.documents.Count -eq 3) "saved: your question as typed, with its three documents"
$qBlock = (Blocks 'MessageBlock')[0]
$docLabels = @($qBlock.Controls | Where-Object { $_ -is [Windows.Forms.FlowLayoutPanel] } | ForEach-Object { $_.Controls } | ForEach-Object Text)
Check (($docLabels -join '|') -match 'terms.docx' -and ($docLabels -join '|') -match 'words') "your message lists its documents: $($docLabels -join ' | ')"
SendText 'And the TMX?'
Check ((LastRequest) -match 'Attached document: memory.tmx') "a follow-up still carries the documents"

# A PDF in the conversation, then a model that cannot read PDFs: left out, and the AI is told.
$withPdf = [Activator]::CreateInstance($cm); $withPdf.Role = [Enum]::Parse($roleT, 'User'); $withPdf.Content = 'Read this'
$docT = $editor.GetType('Supervertaler.Core.Models.DocumentAttachment')
$da = [Activator]::CreateInstance($docT); $da.FileName = 'guide.pdf'; $da.Data = [IO.File]::ReadAllBytes($pdf); $da.MimeType = 'application/pdf'; $da.Pages = 2
$dl = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($docT)); $dl.Add($da); $withPdf.Documents = $dl
$store.GetMethod('Append').Invoke($null, [object[]]@($cdir, $withPdf))
Check ($da.StoredFile -like '*.pdf' -and (Test-Path (Join-Path $cdir "files\$($da.StoredFile)"))) "a PDF is saved once as a file beside the chat ($($da.StoredFile))"
$one = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($cm))
$loadArgs = [object[]]@($cdir, 0)
$loaded = $store.GetMethod('Load').Invoke($null, $loadArgs)
$one.Add($loaded[$loaded.Count - 1])
$sendable = $pt.GetMethod('WithAttachmentData', $Static).Invoke($null, [object[]]@($one, $cdir, $true))
Check ($sendable[0].Documents[0].Data.Length -eq (Get-Item $pdf).Length) "for a model that reads PDFs the file is read back from disk"
$sendable = $pt.GetMethod('WithAttachmentData', $Static).Invoke($null, [object[]]@($one, $cdir, $false))
Check ($sendable[0].Documents -eq $null -and $sendable[0].Content -match 'left out: this model cannot read PDFs') "for one that cannot, it is left out and the AI is told"

# Limits: 5 documents per message.
$six = @(); for ($i = 0; $i -lt 6; $i++) { $f = Join-Path $work "note$i.txt"; Set-Content -LiteralPath $f -Value "note $i"; $six += $f }
AddFiles $six
Check ((PendingDocs).Count -eq 5 -and (Status) -match 'At most 5 documents') "at most 5 documents per message ($((PendingDocs).Count))"
ClearPending

# The size warning: big documents are sent again with every question.
$bigText = 'woord ' * 30000   # 180,000 characters each
$bigs = @(); for ($i = 0; $i -lt 3; $i++) { $f = Join-Path $work "big$i.txt"; [IO.File]::WriteAllText($f, $bigText); $bigs += $f }
AddFiles $bigs
$before = $fake.Count
(F '_input').Text = 'Summarise these'
Call 'SendTyped'
Pump { $false } 0.3
Check ($fake.Count -eq $before -and (Status) -match 'Click Send again') "big documents: a warning first, nothing sent: $(Status)"
Call 'SendTyped'
Pump { -not (Busy) } 30
Check ($fake.Count -eq $before + 1) "the second click sends"

Handles '# 10b. PDF: as PDF or as text'
# 10b. PDF: "Send as PDF" or "Send as text only" (PdfPig), a scanned PDF, the
#      cost estimate, a model that cannot read PDFs, documents leaving a long chat.

# A real PDF: one page per string, an empty string is a page with no text (a scan).
function MakePdf([string]$path, [string[]]$pages) {
    $objs = New-Object 'System.Collections.Generic.List[string]'
    $objs.Add('<< /Type /Catalog /Pages 2 0 R >>')
    $kids = (0..($pages.Count - 1) | ForEach-Object { "$(4 + 2 * $_) 0 R" }) -join ' '
    $objs.Add("<< /Type /Pages /Kids [$kids] /Count $($pages.Count) >>")
    $objs.Add('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>')
    for ($i = 0; $i -lt $pages.Count; $i++) {
        $objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents $(5 + 2 * $i) 0 R >>")
        $stream = if ($pages[$i]) { "BT /F1 12 Tf 72 720 Td ($($pages[$i])) Tj ET" } else { '0 0 m 300 300 l S' }
        $objs.Add("<< /Length $($stream.Length) >>`nstream`n$stream`nendstream")
    }
    $sb = New-Object Text.StringBuilder
    [void]$sb.Append("%PDF-1.4`n")
    $offsets = @()
    for ($i = 0; $i -lt $objs.Count; $i++) {
        $offsets += $sb.Length
        [void]$sb.Append("$($i + 1) 0 obj`n$($objs[$i])`nendobj`n")
    }
    $xref = $sb.Length
    [void]$sb.Append("xref`n0 $($objs.Count + 1)`n0000000000 65535 f `n")
    foreach ($o in $offsets) { [void]$sb.Append(('{0:D10} 00000 n ' -f $o) + "`n") }
    [void]$sb.Append("trailer`n<< /Size $($objs.Count + 1) /Root 1 0 R >>`nstartxref`n$xref`n%%EOF")
    [IO.File]::WriteAllText($path, $sb.ToString(), [Text.Encoding]::ASCII)
}
function PdfChoices { $pt.GetField('_pdf', $Inst).GetValue($chatPanel) }
function ChoiceFor($name) { $d = @(PendingDocs) | Where-Object { $_.FileName -eq $name }; (PdfChoices)[$d] }
function ChipText($name) {
    $chip = @((F '_attachStrip').Controls) | Where-Object { ($_.Controls | ForEach-Object Text) -join ' ' -match [regex]::Escape($name) }
    (@($chip.Controls) | Where-Object { $_.Name -eq 'pdfMode' }).Text
}
function SetMode($choice, $asText) { $pt.GetMethod('SetPdfMode', $Inst).Invoke($chatPanel, [object[]]@($choice.psobject.BaseObject, $asText)) | Out-Null }
function UseModel($provider, $model) {
    $pt.GetMethod('SelectModel', $Inst).Invoke($chatPanel, [object[]]@($provider, $model)) | Out-Null
    $pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null
}

Call 'NewChat'
ClearPending
$textPdf = Join-Path $work 'report.pdf'
MakePdf $textPdf @('Page one says the bolt is M8.', 'Page two says the nut is hexagonal.', 'Page three lists torque values.')
$scanPdf = Join-Path $work 'scan.pdf'
MakePdf $scanPdf @('', '')
$halfPdf = Join-Path $work 'half.pdf'
MakePdf $halfPdf @('Only this page has words on it.', '')

# PdfPig is found in the editor's own subfolder, never beside the exe.
$exeDir = Split-Path $EditorExe
Check (@(Get-ChildItem -LiteralPath $exeDir -Filter '*.dll').Count -eq 0 -and (Test-Path (Join-Path $exeDir 'Supervertaler-PdfPig\UglyToad.PdfPig.dll'))) "no DLL beside the editor (memoQ would load it); PdfPig is in Supervertaler-PdfPig"
$pick = $editor.GetType('Supervertaler.PromptEditor.MemoQAssemblies').GetMethod('Pick', $Static)
Check ($pick.Invoke($null, @('UglyToad.PdfPig')) -like '*\Supervertaler-PdfPig\UglyToad.PdfPig.dll') "the editor's resolver finds PdfPig in its subfolder"

AddFiles @($textPdf, $scanPdf, $halfPdf)
$c = ChoiceFor 'report.pdf'
# Every chip's remove link: a whole ✕, inside its chip, with a tooltip (211).
$tipsObj = F '_tips'
$badRemove = @(@((F '_attachStrip').Controls) | ForEach-Object { $chip = $_; @($chip.Controls) | Where-Object { $_ -is [Windows.Forms.LinkLabel] -and $_.Text -like '✕*' } | Where-Object { $_.Right -gt $chip.ClientSize.Width -or $_.Bottom -gt $chip.ClientSize.Height -or $_.Width -lt $_.PreferredSize.Width -or $tipsObj.GetToolTip($_) -notlike 'Remove this attachment*' } })
Check ($badRemove.Count -eq 0 -and @((F '_attachStrip').Controls).Count -eq 3) "each chip's ✕ is whole, inside its chip, and says 'Remove this attachment'"
Check ($c.HasText -and $c.Text -match '\[Page 1\]' -and $c.Text -match 'bolt is M8' -and $c.Text -match '\[Page 3\]' -and $c.Pages -eq 3) "PdfPig reads the text of a 3-page PDF, page by page"
Check ((@(PendingDocs) | Where-Object { $_.FileName -eq 'report.pdf' }).Pages -eq 3) "and its page count"
$s = ChoiceFor 'scan.pdf'
Check (-not $s.HasText -and $s.Remark -match 'scanned') "a PDF with no text is called a scan: $($s.Remark)"
$h = ChoiceFor 'half.pdf'
Check ($h.HasText -and $h.Remark -match '1 of 2 pages have no text') "a PDF with some pages scanned says how many: $($h.Remark)"

# A model that reads PDFs: "as PDF" by default, the choice on the chip, the estimate.
UseModel 'Anthropic' 'claude-sonnet-5-5'
Check ((ChipText 'report.pdf') -eq 'as PDF ▾' -and (ChipText 'scan.pdf') -eq 'as PDF (no text)') "Claude: PDFs go as PDF by default; the scan says it has no text ($(ChipText 'scan.pdf'))"
$reportDoc = (@(PendingDocs) | Where-Object { $_.FileName -eq 'report.pdf' }).psobject.BaseObject
$tip = $pt.GetMethod('PdfTip', $Inst).Invoke($chatPanel, [object[]]@($reportDoc, $c.psobject.BaseObject))
Check ($tip -match 'As PDF: about 6,750 tokens, roughly \$' -and $tip -match 'As text only: about \d+ tokens') "the chip says what each way costs: $($tip -replace "`r?`n", ' / ')"
SetMode $c $true
Check ((ChipText 'report.pdf') -eq 'as text only ▾') "Send as text only is chosen on the chip"
$prepared = $pt.GetMethod('PreparedDocuments', $Inst).Invoke($chatPanel, @())
$pr = $prepared | Where-Object { $_.FileName -eq 'report.pdf' }
Check ($pr.Data -eq $null -and $pr.ExtractedText -match 'bolt is M8' -and $pr.Pages -eq 3) "as text only, the PDF goes as its text, not the file"
Check ((@($prepared | Where-Object { $_.FileName -eq 'scan.pdf' })[0].Data) -ne $null) "the scan still goes as the file"
SetMode $c $false
Check ((ChipText 'report.pdf') -eq 'as PDF ▾') "and back to Send as PDF"

# A big PDF: the estimate first, nothing sent until the second click; as text it is small.
ClearPending
$bigPdf = Join-Path $work 'manual.pdf'
MakePdf $bigPdf (1..30 | ForEach-Object { "Manual page $_ about bolts and nuts." })
AddFiles @($bigPdf)
$warn = $pt.GetMethod('AttachmentSizeWarning', $Inst).Invoke($chatPanel, @())
Check ($warn -match 'about 67,500 tokens, roughly \$' -and $warn -match 'this question and the next 2') "30 pages as PDF for Claude: the cost is said first: $warn"
SetMode (ChoiceFor 'manual.pdf') $true
Check ($null -eq $pt.GetMethod('AttachmentSizeWarning', $Inst).Invoke($chatPanel, @())) "the same PDF as text only is small: no warning"
UseModel 'Google' 'gemini-3-pro'
SetMode (ChoiceFor 'manual.pdf') $false
Check ($null -eq $pt.GetMethod('AttachmentSizeWarning', $Inst).Invoke($chatPanel, @())) "for Gemini (258 tokens a page) 30 pages as PDF are no warning either"
ClearPending

# A model that cannot read PDFs (the test's own server): text goes as text, a scan cannot go.
UseModel 'OpenAI-compatible' 'fake-model'
AddFiles @($textPdf, $scanPdf)
Check ((ChipText 'report.pdf') -eq 'as text only ▾' -and (ChipText 'scan.pdf') -eq 'cannot be sent') "this model: the PDF goes as text only, the scan cannot be sent"
Check ((Status) -match 'scan.pdf cannot go to OpenAI-compatible' -and (Status) -match 'no text') "and says why: $(Status)"
$before = $fake.Count
(F '_input').Text = 'Is the bolt size right?'
Call 'SendTyped'
Pump { $false } 0.5
Check ($fake.Count -eq $before -and (@(PendingDocs)).Count -eq 2) "with the scan waiting nothing is sent, nothing is lost"
$scanDoc = @(PendingDocs) | Where-Object { $_.FileName -eq 'scan.pdf' }
$scanDoc = $scanDoc.psobject.BaseObject
[void]$pt.GetField('_pendingDocs', $Inst).GetValue($chatPanel).Remove($scanDoc); [void]$pt.GetField('_pdf', $Inst).GetValue($chatPanel).Remove($scanDoc)
$pt.GetMethod('RefreshStrip', $Inst).Invoke($chatPanel, @()) | Out-Null
SendText 'Is the bolt size right?'
$user = (LastRequest | ConvertFrom-Json).messages[-1].content
Check ($fake.Count -eq $before + 1 -and $user -match '--- Attached document: report.pdf ---' -and $user -match '\[Page 2\]' -and $user -match 'nut is hexagonal') "sent: the PDF's text, page by page, ahead of the question"
$cdir = F '_currentDir'
$saved = (Lines $cdir)[0] | ConvertFrom-Json
Check ($saved.documents[0].extractedText -match 'bolt is M8' -and -not $saved.documents[0].storedFile -and -not (Test-Path (Join-Path $cdir 'files'))) "saved as text, no PDF file kept"
# 211: the sent message says how the PDF went; a line above the box says it is still sent.
function DocLabels { @((Blocks 'MessageBlock') | ForEach-Object { $_.Controls } | Where-Object { $_ -is [Windows.Forms.FlowLayoutPanel] } | ForEach-Object { $_.Controls } | ForEach-Object Text) }
function StillLine { $l = F '_stillSent'; if ($l.Visible) { $l.Text } else { $null } }
Check (@(DocLabels | Where-Object { $_ -match 'report\.pdf .*, as text\)$' }).Count -eq 1) "the sent message says the PDF went as text: $((DocLabels) -join ' | ')"
Check ((StillLine) -eq 'Still sent with your next questions: report.pdf as text (2 more)') "above the box: $(StillLine)"

# A long chat: the document goes with its question and the next two, then a note.
SendText 'Second question'
Check ((StillLine) -eq 'Still sent with your next questions: report.pdf as text (1 more)') "it counts down: $(StillLine)"
SendText 'Third question'
Check ($null -eq (StillLine)) "after the third question it goes"
Check ((LastRequest) -match 'nut is hexagonal') "the third question still carries the PDF's text"
SendText 'Fourth question'
$req = LastRequest
Check ($req -notmatch 'nut is hexagonal' -and $req -match 'the user attached report.pdf \(3 pages\)' -and $req -match 'no longer sent') "the fourth goes without it, with a note in its place"
Check ((Lines $cdir)[0] -match 'nut is hexagonal') "the saved chat still has it"

# 10c. 211: the same file attached twice goes once; a failed send loses neither copy;
#      New chat clears the line; a long chat with many documents.
Call 'NewChat'
ClearPending
AddFiles @($textPdf)
SendText 'First look at this'
AddFiles @($textPdf)
SendText 'And again'
$req = LastRequest
Check ((Count $req '--- Attached document: report.pdf ---') -eq 1 -and $req -match 'here too; a newer copy') "attached twice: sent once, the older copy gets a note"
Check ((StillLine) -eq 'Still sent with your next questions: report.pdf as text (2 more)') "and listed once, with the newest copy's count: $(StillLine)"
AddFiles @($textPdf)
(F '_input').Text = 'PLEASE_FAIL with a third copy'
Call 'SendTyped'
Pump { -not (Busy) } 150
# Its own variable: section 11 reopens $cdir, and this chat's PLEASE_FAIL would fail every later request in it.
$dupDir = F '_currentDir'
Check (@(Lines $dupDir | Where-Object { $_ -match 'report.pdf' }).Count -eq 3) "the send failed: all three copies are still in the saved chat"
SendText 'After the failure'
$req = LastRequest
Check ((Count $req '--- Attached document: report.pdf ---') -eq 1 -and $req -match 'nut is hexagonal') "the next question sends the newest copy, once"
Call 'NewChat'
Check ($null -eq (StillLine)) "New chat clears the line"
# 10,000 messages with five documents on every question: the line reads only the end.
$dm = $editor.GetType('Supervertaler.Core.Models.DocumentAttachment')
$big = [Activator]::CreateInstance(([Collections.Generic.List`1]).MakeGenericType($cm))
for ($n = 0; $n -lt 5000; $n++) {
    $q = [Activator]::CreateInstance($cm); $q.Role = 'User'; $q.Content = "q$n"
    $docs = [Activator]::CreateInstance(([Collections.Generic.List`1]).MakeGenericType($dm))
    for ($k = 0; $k -lt 5; $k++) { $d = [Activator]::CreateInstance($dm); $d.FileName = "f$n-$k.docx"; $d.ExtractedText = 'x'; $d.FileSize = $k; $docs.Add($d) }
    $q.Documents = $docs; $big.Add($q)
    $a = [Activator]::CreateInstance($cm); $a.Role = 'Assistant'; $a.Content = "a$n"; $big.Add($a)
}
$pt.GetField('_messages', $Inst).SetValue($chatPanel, $big)
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($n = 0; $n -lt 500; $n++) { Call 'ShowStillSent' }
$sw.Stop()
Check ((StillLine) -match 'f4999-4.docx \(2 more\)' -and (StillLine) -match 'f4998-0.docx \(1 more\)' -and $sw.ElapsedMilliseconds -lt 3000) "10,000 messages, 25,000 documents: 500 updates of the line took $($sw.ElapsedMilliseconds) ms"
Call 'NewChat'
UseModel 'OpenAI-compatible' 'fake-model'

# 11. Text size: A-/A+, Ctrl+plus/minus/0, limits, remembered, messages grow to fit.
function TextSize { $pt.GetProperty('TextSize', $Inst).GetValue($chatPanel) }
function SetSize($p) { $pt.GetMethod('SetTextSize', $Inst).Invoke($chatPanel, [object[]]@([int]$p)) | Out-Null; Pump { $false } 0.4 }
function Key($keys) {
    $msg = New-Object Windows.Forms.Message
    $pt.GetMethod('ProcessCmdKey', $Inst).Invoke($chatPanel, [object[]]@($msg, [Windows.Forms.Keys]$keys)) | Out-Null
    Pump { $false } 0.3
}
function TextHeights { ((Blocks 'MessageBlock') | ForEach-Object { @($_.Controls | Where-Object { $_ -is [Windows.Forms.RichTextBox] })[0].Height } | Measure-Object -Sum).Sum }

$pt.GetMethod('OpenConversation', $Inst).Invoke($chatPanel, [object[]]@([string]$cdir))
Pump { $false } 0.5
Check ((TextSize) -eq 100) "text size starts at 100%"
$h100 = TextHeights
(F '_bigger').PerformClick(); Pump { $false } 0.3
Check ((TextSize) -eq 110 -and (F '_sizeLabel').Text -eq '110%') "A+ makes it 110%"
(F '_smaller').PerformClick(); Pump { $false } 0.3
Check ((TextSize) -eq 100) "A- brings it back to 100%"
Key 'Control, Oemplus'; Key 'Control, Add'
Check ((TextSize) -eq 120) "Ctrl+plus (both plus keys) makes it larger ($(TextSize)%)"
Key 'Control, OemMinus'
Check ((TextSize) -eq 110) "Ctrl+minus makes it smaller ($(TextSize)%)"
Key 'Control, D0'
Check ((TextSize) -eq 100) "Ctrl+0 is normal size again"

SetSize 200
$h200 = TextHeights
Check ($h200 -gt $h100 * 1.5) "at 200% the messages grow to fit their text ($h100 -> $h200 px)"
Check ([Math]::Abs((F '_input').Font.Size - [Windows.Forms.Control]::DefaultFont.Size) -gt 0 -and (F '_input').Font.Size -gt 15) "the box you type in is larger too ($((F '_input').Font.Size) pt)"
$saved = $shared.GetProperty('ChatTextSize', $Static).GetValue($null)
Check ($saved -eq 200) "the size is remembered (shared settings: $saved)"
# 27 Nov: a reply arriving at any size but 100% crashed the window (its layout ran
# before the message was built). A question and its reply at 200%:
$before = (Blocks 'MessageBlock').Count
SendText 'Asked at 200%'
$last = (Blocks 'MessageBlock')[-1]
$linkTexts = @($last.Controls | ForEach-Object { $_; $_.Controls } | ForEach-Object Text) -join ' '
Check ((Blocks 'MessageBlock').Count -eq $before + 2 -and -not (Busy) -and $last.Height -gt 0 -and $linkTexts -match 'Copy as plain text' -and [WindowErrors]::Seen.Count -eq 0) "a question and its reply at 200% are shown, the reply with its links, no error ($([WindowErrors]::Seen.Count) errors)"
$again = [Activator]::CreateInstance($pt, $true)
Check ($pt.GetProperty('TextSize', $Inst).GetValue($again) -eq 200) "a new chat panel opens at the remembered size"
$again.Dispose()

SetSize 900
Check ((TextSize) -eq 250 -and -not (F '_bigger').Enabled) "at most 250%, then A+ is greyed out"
$top = (F '_bigger').Parent
Check ((F '_bigger').Right -le $top.ClientSize.Width -and (F '_send').Visible) "at 250% the buttons still fit (they wrap) and Send is there"
SetSize 10
Check ((TextSize) -eq 70 -and -not (F '_smaller').Enabled) "at least 70%, then A- is greyed out"

# A plain wheel over a message scrolls the conversation and leaves the size alone.
SetSize 150
$flow = F '_flow'
$flow.AutoScrollPosition = New-Object Drawing.Point(0, 0); Pump { $false } 0.2
$rtb = @(((Blocks 'MessageBlock')[0]).Controls | Where-Object { $_ -is [Windows.Forms.RichTextBox] })[0]
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class Wheel { [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l); }'
$down = [IntPtr](-120 * 65536)   # one notch down, no keys held (wParam high word)
[void][Wheel]::SendMessage($rtb.Handle, 0x020A, $down, [IntPtr]::Zero)
Pump { $false } 0.3
Check ($flow.VerticalScroll.Value -gt 0 -and (TextSize) -eq 150) "a plain mouse wheel over a message scrolls the chat (to $($flow.VerticalScroll.Value)) and leaves the size at 150%"
SetSize 100

# 12. memoQ context, from a fake memoQ bridge: segment, nearby rows, terms,
#     SuperMemory, the whole document, the "asked while" tag, and when memoQ
#     cannot be read (no preview tool, memoQ closed, memoQ too slow, Stop).
Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Text;
using System.Threading;
public sealed class FakeBridge
{
    private readonly HttpListener _l = new HttpListener();
    public volatile int Active = 3;
    public volatile int Rows = 10;
    public volatile bool NoPreviewTool;
    public volatile int DelayMs;
    private int _unauthorised;
    public int Unauthorised { get { return Volatile.Read(ref _unauthorised); } }
    public FakeBridge(string prefix) { _l.Prefixes.Add(prefix); _l.Start(); new Thread(Run) { IsBackground = true }.Start(); }
    public void Stop() { try { _l.Stop(); } catch { } }
    private static string J(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\""); }
    private void Run()
    {
        while (_l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = _l.GetContext(); } catch { return; }
            ThreadPool.QueueUserWorkItem(_ => Answer(ctx));
        }
    }
    private void Answer(HttpListenerContext ctx)
    {
        try
        {
            if (DelayMs > 0) Thread.Sleep(DelayMs);
            if (ctx.Request.Headers["Authorization"] != "Bearer test-token") { Interlocked.Increment(ref _unauthorised); Write(ctx, 401, "{\"error\":\"unauthorised\"}"); return; }
            var path = ctx.Request.Url.AbsolutePath;
            var q = ctx.Request.QueryString;
            if (path == "/v1/active")
            {
                if (NoPreviewTool) { Write(ctx, 409, "{\"error\":\"The Supervertaler preview tool is not connected, so the active segment is unknown.\"}"); return; }
                Write(ctx, 200, "{\"index\":" + Active + ",\"part\":{\"documentGuid\":\"g1\",\"documentName\":\"report.docx\",\"sourceLangCode\":\"nl\",\"targetLangCode\":\"en\",\"source\":\"Zin " + Active + " met schroefdraad en bout.\",\"target\":\"\"}}");
                return;
            }
            if (path == "/v1/segments")
            {
                int offset = int.Parse(q["offset"] ?? "0"), limit = int.Parse(q["limit"] ?? "200");
                var sb = new StringBuilder("{\"total\":" + Rows + ",\"segments\":[");
                for (int i = offset; i < Math.Min(Rows, offset + limit); i++)
                {
                    if (i > offset) sb.Append(',');
                    sb.Append("{\"index\":" + (i + 1) + ",\"source\":\"Zin " + (i + 1) + "\"" + (i < 2 ? ",\"target\":\"Sentence " + (i + 1) + "\"" : "") + "}");
                }
                Write(ctx, 200, sb.Append("]}").ToString());
                return;
            }
            if (path == "/v1/terms") { Write(ctx, 200, "{\"terms\":[{\"source\":\"schroefdraad\",\"target\":\"screw thread\",\"forbidden\":false},{\"source\":\"bout\",\"target\":\"bolt\",\"forbidden\":false},{\"source\":\"moer\",\"target\":\"mother\",\"forbidden\":true}]}"); return; }
            if (path == "/v1/supermemory-context") { Write(ctx, 200, "{\"available\":true,\"bank\":\"Engineering\",\"context\":\"Use UK spelling. Translate schroefdraad as screw thread.\"}"); return; }
            Write(ctx, 404, "{\"error\":\"unknown\"}");
        }
        catch { }
    }
    private static void Write(HttpListenerContext ctx, int status, string body)
    {
        var b = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.OutputStream.Write(b, 0, b.Length);
        ctx.Response.Close();
    }
}
'@
$bport = Get-Random -Minimum 41000 -Maximum 49000
$bridge = New-Object FakeBridge("http://127.0.0.1:$bport/")
$handshake = Join-Path $work 'data\memoq\runtime\bridge.json'
New-Item -ItemType Directory -Force -Path (Split-Path $handshake) | Out-Null
Set-Content -LiteralPath $handshake -Encoding UTF8 -Value ("{""port"":$bport,""token"":""test-token"",""pid"":$PID,""processName"":""powershell""}")
function SystemPrompt { (LastRequest | ConvertFrom-Json).messages[0].content }
function ContextLine { (F '_contextLine').Text }
function Tick($name, $on) { (F $name).Checked = $on; Pump { $false } 0.1 }

Call 'NewChat'
SendText 'Is screw thread right here?'
$sys = SystemPrompt
Check ($sys -match 'Document: report.docx' -and $sys -match 'Languages: nl') "the project is sent (document, languages)"
Check ($sys -match '# ACTIVE SEGMENT' -and $sys -match 'Segment 3 of 10' -and $sys -match 'Source: Zin 3 met schroefdraad') "the active segment is sent"
Check ($sys -match '2\. Zin 2 → Sentence 2' -and $sys -match '8\. Zin 8 → \(empty\)' -and $sys -notmatch '9\. Zin 9') "with five rows each side ($([regex]::Matches($sys, '\n\d+\. Zin').Count) nearby)"
Check ($sys -match 'schroefdraad → screw thread' -and $sys -match 'moer → mother  \(FORBIDDEN') "terms found in the segment are sent, forbidden ones marked"
Check ($sys -match 'SUPERMEMORY \(memory bank "Engineering"\)' -and $sys -match 'Use UK spelling') "the SuperMemory notes are sent"
Check ((ContextLine) -match 'Segment 3 of 10 in report.docx' -and (ContextLine) -match '3 terms' -and (ContextLine) -match 'SuperMemory \(Engineering\)') "the line under the chat says what was sent: $(ContextLine)"
Check ($bridge.Unauthorised -eq 0) "every request to memoQ carried the bridge's token"
$cdir = F '_currentDir'
$q1 = (Lines $cdir)[0] | ConvertFrom-Json
Check ($q1.askedWhile -eq 'segment 3 of 10' -and $q1.content -eq 'Is screw thread right here?') "the question is saved as typed, tagged with its segment"
$userMsg = (LastRequest | ConvertFrom-Json).messages[-1].content
Check ($userMsg -match '^\[Asked while segment 3 of 10 was active\]') "and sent with the tag: $($userMsg.Substring(0, 45))"

# Another segment: only the part after ACTIVE SEGMENT changes (prompt caching keeps the rest).
$stable1 = $sys.Substring(0, $sys.IndexOf('# ACTIVE SEGMENT'))
$bridge.Active = 7
SendText 'And this one?'
$sys2 = SystemPrompt
Check ($sys2.Substring(0, $sys2.IndexOf('# ACTIVE SEGMENT')) -eq $stable1 -and $sys2 -match 'Segment 7 of 10') "moving to segment 7 changes only the active part (the rest stays cacheable)"
$req = LastRequest | ConvertFrom-Json
Check ($req.messages[1].content -match '^\[Asked while segment 3' -and $req.messages[3].content -match '^\[Asked while segment 7') "each question keeps the segment it was asked on"

# Untick: terms and SuperMemory go; the choice is remembered.
Tick '_ctxTerms' $false; Tick '_ctxSuperMemory' $false
SendText 'Without terms'
$sys = SystemPrompt
Check ($sys -notmatch 'TERMS FOUND' -and $sys -notmatch 'SUPERMEMORY' -and $sys -match 'Segment 7 of 10') "unticked: no terms, no SuperMemory, still the segment"
Check ($shared.GetProperty('ChatContext', $Static).GetValue($null) -eq 'segment') "the choice is remembered ($($shared.GetProperty('ChatContext', $Static).GetValue($null)))"

# The whole document; a long one is cut to its first 400 and last 100 rows.
Tick '_ctxDocument' $true
SendText 'Whole document please'
Check ((SystemPrompt) -match '# DOCUMENT' -and (SystemPrompt) -match '\n10\. Zin 10\n') "the whole document is sent when ticked"
$bridge.Rows = 1200
SendText 'A long one'
$sys = SystemPrompt
$docRows = [regex]::Matches($sys.Substring($sys.IndexOf('# DOCUMENT'), $sys.IndexOf('# WHICH SEGMENT') - $sys.IndexOf('# DOCUMENT')), '\n\d+\. ').Count
Check ($docRows -eq 500 -and $sys -match '500 of 1200 rows, the middle left out' -and $sys -match '\n1200\. Zin 1200\n' -and $sys -notmatch '\n600\. Zin 600\n') "a 1,200-row document: 500 rows sent, beginning and end ($docRows)"
$bridge.Rows = 10
Tick '_ctxDocument' $false; Tick '_ctxTerms' $true; Tick '_ctxSuperMemory' $true

# The preview tool not connected: no segment, the rest still works.
$bridge.NoPreviewTool = $true
SendText 'No preview tool'
Check ((ContextLine) -match 'preview tool is not connected' -and (SystemPrompt) -match 'Not known' -and (SystemPrompt) -match 'SUPERMEMORY') "no preview tool: said so, no segment, SuperMemory still sent: $(ContextLine)"
$bridge.NoPreviewTool = $false

# memoQ too slow: the question is still answered, a few seconds later.
$bridge.DelayMs = 8000
$sw = [Diagnostics.Stopwatch]::StartNew()
SendText 'Slow memoQ'
$slow = $sw.Elapsed.TotalSeconds
Check ((ContextLine) -match 'did not answer in time' -and (Lines $cdir)[-1] -match 'Reply') "a memoQ that does not answer: the question is still answered ($([int]$slow) s): $(ContextLine)"
Check ($slow -lt 20) "and the chat waited at most a few seconds per request"

# Stop while memoQ is being read: nothing is saved, the text stays in the box.
$before = (Lines $cdir).Count
(F '_input').Text = 'Stop me while reading memoQ'
Call 'SendTyped'
Pump { $false } 1
Call 'Stop'
Pump { -not (Busy) } 15
Check ((Lines $cdir).Count -eq $before -and (F '_input').Text -eq 'Stop me while reading memoQ' -and (Status) -match 'still in the box') "Stop while memoQ is read: nothing saved, your text kept: $(Status)"
(F '_input').Text = ''
$bridge.DelayMs = 0

# memoQ closed (the handshake names a process that is gone): not connected, still answered.
Set-Content -LiteralPath $handshake -Encoding UTF8 -Value ("{""port"":$bport,""token"":""test-token"",""pid"":999999,""processName"":""memoQ""}")
SendText 'memoQ closed'
Check ((ContextLine) -match '^Not connected to memoQ' -and (SystemPrompt) -match 'memoQ is not connected' -and (Lines $cdir)[-1] -match 'Reply') "memoQ closed: said so, and the question is still answered"
Remove-Item -LiteralPath $handshake
$bridge.Stop()
Tick '_ctxSegment' $true

Handles '# ---- the chat inside the edi'
# ---- the chat inside the editor window: wide, narrow, popped out --------------
# The real editor window, off-screen. Closing it writes the user's real
# window.txt (its size and dividers), so that file is put back afterwards.
# Found as the editor finds it: [Environment]::GetFolderPath ignores a redirected
# LOCALAPPDATA, so $env:LOCALAPPDATA could name another file and the user's real one
# was then written but never put back (27 Nov). The checks start without the user's
# file, so its own sizes and dragged divider do not decide them.
$geometry = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Supervertaler.PromptEditor\window.txt'
$geometryBefore = if (Test-Path $geometry) { [IO.File]::ReadAllBytes($geometry) } else { $null }
if ($null -ne $geometryBefore) { Remove-Item -LiteralPath $geometry -Force }
try {
    # The shipped prompts, as a real installation has them, in the test's own folder.
    [void][Activator]::CreateInstance($editor.GetType('Supervertaler.Core.PromptLibrary')).EnsureDefaultPrompts()
    $mt = $editor.GetType('Supervertaler.PromptEditor.MainForm')
    $main = [Activator]::CreateInstance($mt, [object[]]@($null))
    $main.StartPosition = 'Manual'
    $main.Location = New-Object Drawing.Point(-32000, -32000)
    $main.Opacity = 0
    $main.ShowInTaskbar = $false
    $main.Size = New-Object Drawing.Size(1900, 1000)
    $main.Show()
    GiveFocusBack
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
    Check ([Math]::Abs($chatLogical - 700) -le 6) "wide: prompt and chat share the space evenly until the divider is dragged ($chatLogical of 1400 px)"
    $sel = (M '_tree').SelectedNode
    Check ($sel -ne $null -and $sel.Tag -ne $null -and $sel.Tag.GetType().Name -eq 'PromptTemplate' -and $sel.Tag.Name -eq 'Default Translation Prompt') "the window opens on the Default Translation Prompt, not an empty pane ($(if ($sel) { $sel.Text }))"
    # A width the user dragged to is kept, and saved with a mark that says so.
    $mt.GetProperty('ChatWidthLogical', $Inst).SetValue($main, 520)
    $mt.GetProperty('ChatWidthChosen', $Inst).SetValue($main, $true)
    MCall 'ApplyChatLayout' @()
    $chatLogical = [int][Math]::Round($pc.Panel2.Width * 96.0 / [Math]::Max(96, $dpi))
    Check ([Math]::Abs($chatLogical - 520) -le 6) "a dragged width is kept ($chatLogical px)"
    MCall 'SaveWindowGeometry' @()
    Check ((Get-Content -Raw $geometry).Trim() -match ',520,1$') "and saved as chosen (window.txt ends $(((Get-Content -Raw $geometry).Trim() -split ',')[-2..-1] -join ','))"
    $mt.GetProperty('ChatWidthChosen', $Inst).SetValue($main, $false)
    MCall 'ApplyChatLayout' @()

    (F2 $panel '_input').Text = 'half-typed question'
    AreaTo 700
    Check (-not (Wide) -and $tabs.Visible) "narrow ($(AreaLogical) px): tabs shown"
    Check ($pc.Panel2Collapsed -and -not $pc.Panel1Collapsed) "narrow, a prompt open: the Prompt tab is showing"
    ($mt.GetField('_tabChat', $Inst).GetValue($main)).PerformClick()
    Pump { $false } 0.2
    Check ($pc.Panel1Collapsed -and -not $pc.Panel2Collapsed) "and the Chat tab shows the chat"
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
    GiveFocusBack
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
    GiveFocusBack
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
try { if ($clipboardText -ne $null) { [Windows.Forms.Clipboard]::SetText($clipboardText) } else { [Windows.Forms.Clipboard]::Clear() } } catch { }
$form.Close()
$form.Dispose()
$fake.Stop()
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
Check ((Test-Path $realChats) -eq $realChatsBefore) "the real chats folder ($realChats) was not touched"

Check ([WindowErrors]::Seen.Count -eq 0) "no error in the window during the whole test$(if ([WindowErrors]::Seen.Count) { ': ' + ([WindowErrors]::Seen[0] -split "`n")[0] })"
Write-Host ""
if ($fails -eq 0) { Write-Host "ALL PASSED" } else { Write-Host "$fails FAILED" }
exit $fails
