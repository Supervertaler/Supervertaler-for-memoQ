# Supervertaler Chat (the --chat window): drives the real window, off-screen,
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

# ---- the window -------------------------------------------------------------
$t = $editor.GetType('Supervertaler.PromptEditor.ChatForm')
$form = [Activator]::CreateInstance($t, $true)
$form.StartPosition = 'Manual'
$form.Location = New-Object Drawing.Point(-32000, -32000)
$form.Opacity = 0
$form.ShowInTaskbar = $false
$form.Show()

function F($name) { $t.GetField($name, $Inst).GetValue($form) }
function Call($name) { $t.GetMethod($name, $Inst).Invoke($form, @()) | Out-Null }
function Busy { $t.GetProperty('Busy', $Inst).GetValue($form) }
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
$t.GetMethod('OpenConversation', $Inst).Invoke($form, [object[]]@($big))
[Windows.Forms.Application]::DoEvents()
$ms = $sw.ElapsedMilliseconds
Check ((Blocks 'MessageBlock').Count -eq 50) "10,000-message chat: 50 drawn ($((Blocks 'MessageBlock').Count))"
Check ($ms -lt 5000) "10,000-message chat opened in $ms ms"
Call 'ShowEarlier'
Check ((Blocks 'MessageBlock').Count -eq 100) "Show more adds 50 ($((Blocks 'MessageBlock').Count))"

# ---- tidy up ------------------------------------------------------------------
$form.Close()
$form.Dispose()
$fake.Stop()
Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
Check ((Test-Path $realChats) -eq $realChatsBefore) "the real chats folder ($realChats) was not touched"

Write-Host ""
if ($fails -eq 0) { Write-Host "ALL PASSED" } else { Write-Host "$fails FAILED" }
exit $fails
