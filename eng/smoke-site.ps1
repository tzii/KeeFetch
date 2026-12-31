param(
    [string]$OutputDir = (Join-Path ([IO.Path]::GetTempPath()) ('keefetch-site-smoke-' + [guid]::NewGuid().ToString('N'))),
    [Alias('EdgePath')]
    [string]$BrowserPath,
    [int]$Port = 18123,
    [int[]]$Widths = @(375,768,1440),
    [ValidateSet('default','forced-colors','reduced-motion','text-200','no-site-scripts')]
    [string]$AccessibilityMode = 'default',
    [ValidateRange(1, 8)]
    [int]$MaxParallel = 4
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (!$Widths.Count -or @($Widths | Select-Object -Unique).Count -ne $Widths.Count -or @($Widths | Where-Object { $_ -notin @(375,768,1440) }).Count) { throw 'Widths must select unique values from 375, 768 and 1440.' }
if (!$BrowserPath) {
    $BrowserPath = @('C:\Program Files\Google\Chrome\Application\chrome.exe', 'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe', 'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', 'C:\Program Files\Microsoft\Edge\Application\msedge.exe') |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (!$BrowserPath -or !(Test-Path -LiteralPath $BrowserPath)) { throw 'Installed Chrome or Microsoft Edge is required.' }
if (Test-Path -LiteralPath $OutputDir) { throw 'Use a new smoke output directory to avoid stale evidence.' }
$out = [IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Path $out | Out-Null
$version = (Get-Item -LiteralPath $BrowserPath).VersionInfo
[pscustomobject]@{path=$BrowserPath;product=$version.ProductName;version=$version.ProductVersion;mode=$AccessibilityMode} | ConvertTo-Json | Set-Content (Join-Path $out 'browser.json')
Write-Output "Site smoke evidence: $out"
$copy = Join-Path $out 'site'
Copy-Item -LiteralPath (Join-Path $repoRoot 'site') -Destination $copy -Recurse
$sourceHashes = @{}
Get-ChildItem -LiteralPath $copy -File -Recurse | Where-Object { $_.FullName -notlike "$copy\dist\*" -and $_.FullName -notlike "$copy\.git\*" } | ForEach-Object {
    $relative = $_.FullName.Substring($copy.Length + 1).Replace('\','/')
    $sourceHashes[$relative] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$sourceHashes | ConvertTo-Json -Depth 3 | Set-Content (Join-Path $out 'source-sha256.json')

# Only the temporary site receives these assertions. No production behavior changes.
$smokeJs = @'
function checkSmoke() {
  const errors = [];
  const expectedWidth = Number(new URL(location.href).searchParams.get('smoke-width'));
  const expectedHeight = Number(new URL(location.href).searchParams.get('smoke-height'));
  document.documentElement.setAttribute('data-smoke-viewport', `${innerWidth}x${innerHeight}@${devicePixelRatio}`);
  if (innerWidth !== expectedWidth) errors.push('viewport-width-mismatch');
  if (innerHeight !== expectedHeight) errors.push('viewport-height-mismatch');
  const mode = document.querySelector('meta[name="keefetch-smoke-mode"]').content;
  if (mode === 'forced-colors' && !matchMedia('(forced-colors: active)').matches) errors.push('forced-colors-not-active');
  if (mode === 'reduced-motion' && (!matchMedia('(prefers-reduced-motion: reduce)').matches || document.documentElement.dataset.motion !== 'off')) errors.push('reduced-motion-not-active');
  if (mode === 'text-200' && parseFloat(getComputedStyle(document.documentElement).fontSize) < 32) errors.push('text-size-not-active');
  if (mode === 'no-site-scripts') {
    if (document.documentElement.dataset.enhanced || document.documentElement.dataset.motion) errors.push('site-script-executed');
    if (!document.getElementById('primary-nav').getClientRects().length) errors.push('no-script-navigation-hidden');
  }
  if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) {
    errors.push('document-overflow');
    const overflow = [...document.querySelectorAll('body *')].filter(node => {
      if (node.closest('.table-wrap,.sr-only')) return false;
      if (node.closest('.vault-window') && !node.classList.contains('vault-window')) return false;
      const r = node.getBoundingClientRect();
      return r.width > 0 && (r.left < -1 || r.right > innerWidth + 1);
    }).slice(0,30).map(node => ({tag:node.tagName,id:node.id,class:node.className,right:node.getBoundingClientRect().right,text:node.textContent.trim().slice(0,60)}));
    document.documentElement.setAttribute('data-smoke-overflow', JSON.stringify(overflow));
  }
  if (document.querySelectorAll('h1').length !== 1) errors.push('h1');
  if (!document.querySelector('main#main')) errors.push('main');
  for (const image of document.images) if (!image.complete || !image.naturalWidth) errors.push('image-load');
  for (const node of document.querySelectorAll('a,button')) {
    if (!node.getClientRects().length) continue;
    const r = node.getBoundingClientRect();
    if (!node.closest('.table-wrap') && (r.left < -1 || r.right > innerWidth + 1)) errors.push('control-overflow');
  }
  document.documentElement.setAttribute('data-smoke-status', errors.length ? errors.join(',') : 'pass');
}
addEventListener('load', () => { checkSmoke(); document.fonts.ready.then(checkSmoke); });
// Fullscreen sizing can settle after load; measure the final resize too.
addEventListener('resize', () => { if (document.readyState === 'complete') checkSmoke(); });
// Profile cards load asynchronously from local JSON after the page load event.
new MutationObserver(() => { if (document.readyState === 'complete') checkSmoke(); }).observe(document.body, {childList:true,subtree:true});
'@
[IO.File]::WriteAllText((Join-Path $copy 'smoke.js'), $smokeJs)
$runMarker = '<meta name="keefetch-smoke-run" content="' + [guid]::NewGuid().ToString('N') + '">'
$pages = @('index.html','getting-started.html','profiles.html','privacy.html','troubleshooting.html','benchmarks.html','contributing.html')
foreach ($page in $pages) {
    $path = Join-Path $copy $page
    $head = $runMarker + '<meta name="keefetch-smoke-mode" content="'+$AccessibilityMode+'">'
    if ($AccessibilityMode -eq 'no-site-scripts') {
        # Block production scripts while allowing only the measurement script.
        $head += '<meta http-equiv="Content-Security-Policy" content="script-src ''nonce-keefetch-smoke''">'
    }
    $tail = '<script src="smoke.js" nonce="keefetch-smoke" defer></script>'
    if ($AccessibilityMode -eq 'text-200') { $tail += '<style>html { font-size: 200% !important; }</style>' }
    $html = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8).Replace('<head>', '<head>'+$head).Replace('</head>', $tail+'</head>')
    [IO.File]::WriteAllText($path, $html)
}

function Complete-SmokeAttempt($job, [switch]$TimedOut, [switch]$Interrupted) {
    $item = $job.Item
    $process = $job.Process
    $record = [ordered]@{
        page = $item.Page; attempt = $item.Attempt; mode = $AccessibilityMode
        targetWidth = $item.TargetWidth; targetHeight = $item.TargetHeight
        windowWidth = $item.WindowWidth; windowHeight = $item.WindowHeight
        measuredViewport = $null; domStatus = $null; screenshotBytes = 0; runMatched = $false
        elapsedMs = $job.Stopwatch.ElapsedMilliseconds; timedOut = [bool]$TimedOut
        pid = $process.Id; exitedBeforeCleanup = $process.HasExited
        exited = $false; exitCode = $null; streamsComplete = $false
        outcome = 'failed'; failure = $null
    }
    try {
        try {
            if (!$record.exitedBeforeCleanup) {
                # Only terminate this attempt's isolated browser. On PowerShell 7
                # include its children so inherited pipe handles close too.
                try {
                    if ($PSVersionTable.PSVersion.Major -ge 7) { $process.Kill($true) }
                    else { $process.Kill() }
                } catch {
                    if (!$process.HasExited) { Write-Warning "Could not stop $($job.Name): $_" }
                }
                [void]$process.WaitForExit(2000)
            }
            $record.exited = $process.HasExited
            if ($record.exited) { $record.exitCode = $process.ExitCode }
            # A descendant can outlive the browser and hold a pipe open. Bound
            # cleanup and retain even partial DOM and stderr in that case.
            $record.streamsComplete = [Threading.Tasks.Task]::WaitAll(
                [Threading.Tasks.Task[]]@($job.Stdout, $job.Stderr), 2000)
        } finally {
            $job.DomStream.Dispose()
            $job.ErrorStream.Dispose()
            $process.Dispose()
        }

        if (Test-Path -LiteralPath $job.Png) { $record.screenshotBytes = (Get-Item -LiteralPath $job.Png).Length }
        $rendered = [IO.File]::ReadAllText($job.Dom, [Text.Encoding]::UTF8)
        $record.runMatched = $rendered.Contains($runMarker)
        if ($rendered -match 'data-smoke-status="([^"]*)"') { $record.domStatus = $Matches[1] }
        if ($rendered -match 'data-smoke-viewport="([^"]*)"') { $record.measuredViewport = $Matches[1] }
        if ($Interrupted) { $record.outcome = 'interrupted'; return }
        if ($TimedOut) { throw "Browser timed out: $($job.Name)" }
        if ($record.exitCode -ne 0 -or $record.screenshotBytes -lt 1000) {
            throw "Render failed: $($job.Name) (exit $($record.exitCode))"
        }
        if ($record.measuredViewport -notmatch '^(\d+)x(\d+)@1\z') {
            throw "Missing measured viewport: $($job.Name)"
        }
        $width = [int]$Matches[1]
        $height = [int]$Matches[2]
        if (!$record.runMatched) { throw "Rendered page belongs to a different smoke run: $($job.Name)" }
        if ($width -ne $item.TargetWidth -or $height -ne $item.TargetHeight) {
            if ($item.Attempt -ge 3) {
                throw "Could not establish exact viewport: $($job.Name) ($width x $height)"
            }
            $record.outcome = 'recalibrate'
        } elseif ($record.domStatus -ne 'pass') {
            throw "DOM smoke failed: $($job.Name); inspect $($job.Dom)"
        } else {
            $record.outcome = 'pass'
        }
        return [pscustomobject]@{ Width=$width; Height=$height }
    } catch {
        $record.failure = $_.Exception.Message
        throw
    } finally {
        $record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out ($job.Name + '.json')) -Encoding utf8
    }
}

function Assert-SmokeServerRunning {
    if ($server.HasExited) { throw "Local smoke server exited on port $Port (exit $($server.ExitCode)). See $out\server.err" }
}

$python = (Get-Command python -ErrorAction Stop).Source
$serverScriptPath = Join-Path $out 'smoke-server.py'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'smoke_server.py') -Destination $serverScriptPath
$server = Start-Process -FilePath $python -ArgumentList @('-X','utf8',('"'+$serverScriptPath+'"'),"$Port",('"'+$copy+'"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $out 'server.log') -RedirectStandardError (Join-Path $out 'server.err')
try {
    $ready = $false
    for ($attempt=0; $attempt -lt 30; $attempt++) {
        Assert-SmokeServerRunning
        try { $index = Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:$Port/index.html" -TimeoutSec 2 -MaximumRedirection 0 }
        catch { Start-Sleep -Milliseconds 100; continue }
        Assert-SmokeServerRunning
        if (!$index.Content.Contains($runMarker)) { throw "Another server answered on smoke port $Port." }
        $ready = $true
        break
    }
    if (!$ready) { throw 'Local smoke server did not start.' }
    $heights = @{375=812;768=1024;1440=1000}
    $queue = New-Object System.Collections.Queue
    $itemIndex = 0
    foreach ($width in $Widths) {
        $targetHeight = $heights[$width]
        foreach ($page in $pages) {
            $queue.Enqueue([pscustomobject]@{
                Index        = $itemIndex
                Page         = $page
                TargetWidth  = $width
                TargetHeight = $targetHeight
                WindowWidth  = $width
                WindowHeight = $targetHeight
                Attempt      = 1
            })
            $itemIndex++
        }
    }

    $orderedResults = New-Object object[] $itemIndex
    $active = New-Object System.Collections.Generic.List[object]

    try {
        while ($queue.Count -gt 0 -or $active.Count -gt 0) {
            Assert-SmokeServerRunning
            while ($queue.Count -gt 0 -and $active.Count -lt $MaxParallel) {
                $item = $queue.Dequeue()
                $name = [IO.Path]::GetFileNameWithoutExtension($item.Page) + '-' + $item.TargetWidth + '-attempt-' + $item.Attempt
                $png = Join-Path $out ($name + '.png')
                $dom = Join-Path $out ($name + '.html')
                $profile = Join-Path $out ($name + '-browser-profile')
                $arguments = @('--headless=new','--disable-gpu','--force-device-scale-factor=1','--no-first-run','--no-default-browser-check','--disable-background-networking',('--user-data-dir="'+$profile+'"'),('--window-size='+$item.WindowWidth+','+$item.WindowHeight),'--hide-scrollbars','--virtual-time-budget=3000','--dump-dom',('--screenshot="'+$png+'"'),("http://127.0.0.1:$Port/$($item.Page)?smoke-width=$($item.TargetWidth)&smoke-height=$($item.TargetHeight)"))
                # A virtual screen plus fullscreen avoids desktop window chrome and
                # minimum-window-width clipping in Chromium's unified headless mode.
                $arguments = @('--start-fullscreen',('--screen-info={'+$item.WindowWidth+'x'+$item.WindowHeight+'}')) + $arguments
                if ($AccessibilityMode -eq 'forced-colors') { $arguments = @('--force-high-contrast') + $arguments }
                if ($AccessibilityMode -eq 'reduced-motion') { $arguments = @('--force-prefers-reduced-motion') + $arguments }
                # Own the process handle and drain both pipes. Refreshing the wrapper
                # returned by Start-Process can lose a fast-exiting browser's exit code.
                $start = New-Object System.Diagnostics.ProcessStartInfo
                $start.FileName = $BrowserPath
                $start.Arguments = $arguments -join ' '
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardOutput = $true
                $start.RedirectStandardError = $true
                $process = New-Object System.Diagnostics.Process
                $process.StartInfo = $start
                $domStream = $null
                $errorStream = $null
                try {
                    $domStream = [IO.File]::Create($dom)
                    $errorStream = [IO.File]::Create((Join-Path $out ($name + '.err')))
                    if (!$process.Start()) { throw "Browser could not start: $name" }
                } catch {
                    if ($domStream) { $domStream.Dispose() }
                    if ($errorStream) { $errorStream.Dispose() }
                    $process.Dispose()
                    throw
                }
                $active.Add([pscustomobject]@{
                    Item        = $item
                    Name        = $name
                    Png         = $png
                    Dom         = $dom
                    Process     = $process
                    Stopwatch   = [Diagnostics.Stopwatch]::StartNew()
                    DomStream   = $domStream
                    ErrorStream = $errorStream
                    Stdout      = $process.StandardOutput.BaseStream.CopyToAsync($domStream)
                    Stderr      = $process.StandardError.BaseStream.CopyToAsync($errorStream)
                })
            }

            $progressed = $false
            for ($i = $active.Count - 1; $i -ge 0; $i--) {
                $job = $active[$i]
                $finished = $job.Process.HasExited -and $job.Stdout.IsCompleted -and $job.Stderr.IsCompleted
                if (!$finished -and $job.Stopwatch.ElapsedMilliseconds -le 45000) { continue }

                $progressed = $true
                $active.RemoveAt($i)
                $measured = Complete-SmokeAttempt $job -TimedOut:(!$finished)
                $actualWidth = $measured.Width
                $actualHeight = $measured.Height
                $item = $job.Item
                if ($actualWidth -ne $item.TargetWidth -or $actualHeight -ne $item.TargetHeight) {
                    # Account for platform-specific desktop frame insets. Preserve
                    # every attempted DOM/screenshot and remeasure a fresh process.
                    $queue.Enqueue([pscustomobject]@{
                        Index        = $item.Index
                        Page         = $item.Page
                        TargetWidth  = $item.TargetWidth
                        TargetHeight = $item.TargetHeight
                        WindowWidth  = $item.WindowWidth + ($item.TargetWidth - $actualWidth)
                        WindowHeight = $item.WindowHeight + ($item.TargetHeight - $actualHeight)
                        Attempt      = $item.Attempt + 1
                    })
                    continue
                }
                $orderedResults[$item.Index] = [pscustomobject]@{
                    page       = $item.Page
                    width      = $actualWidth
                    height     = $actualHeight
                    mode       = $AccessibilityMode
                    status     = 'pass'
                    attempts   = $item.Attempt
                    screenshot = $job.Png
                }
            }

            if (!$progressed -and $active.Count -gt 0) {
                Start-Sleep -Milliseconds 25
            }
        }
    } finally {
        foreach ($job in $active) {
            try { Complete-SmokeAttempt $job -Interrupted }
            catch { Write-Warning "Interrupted attempt $($job.Name): $_" }
        }
    }

    Assert-SmokeServerRunning
    $results = @($orderedResults)
    $results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $out 'results.json')
    Write-Output "Site smoke passed: $($results.Count) page/viewports. Evidence: $out"
} finally {
    if (!$server.HasExited) { Stop-Process -Id $server.Id -ErrorAction SilentlyContinue }
}
