#requires -Version 7.3
# Only -Step9, -Step12 and -Step16 use writable fixtures. All other pilots are GET-only.
param([switch]$Step7, [switch]$Step9, [switch]$Step12, [switch]$Step13, [switch]$Step14, [switch]$Step15, [switch]$Step16)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
if (@($Step7, $Step9, $Step12, $Step13, $Step14, $Step15, $Step16 | Where-Object { $_.IsPresent }).Count -gt 1) { throw "Select only one pilot." }
$mode = if ($Step16) { 'STEP16' } elseif ($Step15) { 'STEP15' } elseif ($Step14) { 'STEP14' } elseif ($Step13) { 'STEP13' } elseif ($Step12) { 'STEP12' } elseif ($Step9) { 'STEP9' } elseif ($Step7) { 'STEP7' } else { 'STEP6' }
$stages = @(if ($Step16) { 'portfolio' } elseif ($Step15) { 'ranking' } elseif ($Step14) { 'risk' } elseif ($Step13) { 'calibrate' } elseif ($Step12) { 'wbs' } elseif ($Step9) { 'write' } elseif ($Step7) { 'compete','rush' } else { 'before','interim','final' })
$credentials = if ($Step16) { '/tmp/pilot-portfolio.json' } elseif ($Step12) { '/tmp/pilot-wbs.json' } elseif ($Step9) { '/tmp/pilot-write.json' } else { '/tmp/pilot-reader.json' }
$expected = if ($Step14 -or $Step15) { 48 } elseif ($Step13) { 24 } elseif ($Step7) { 25 } else { 33 }
$name = "replan-" + $mode.ToLowerInvariant() + "-" + [guid]::NewGuid().ToString("N")
$job = $null
$container = $null
Push-Location (Join-Path $PSScriptRoot "../..")
try {
    $out = "artifacts/pilot-$mode-" + (Get-Date -Format "yyyyMMdd-HHmmss-fff")
    $runner = "tests/Redmine.Pilot/bin/Release/net10.0-windows/Redmine.Pilot.dll"
    dotnet build tests/Redmine.Pilot/Redmine.Pilot.csproj -c Release -warnaserror
    if ($LASTEXITCODE) { throw "Pilot build failed" }
    New-Item -ItemType Directory -Path $out | Out-Null
    # Keep the WSL client attached until the pilot ends. The container has no mounts,
    # no connection to a production database and no persistent credentials.
    $job = Start-Job -ArgumentList $name,$mode -ScriptBlock {
        param($pilotName,$pilotMode)
        wsl.exe -d Ubuntu -u root --exec docker run --rm --pull=never --name $pilotName --label "replan.pilot=$pilotMode" `
            --publish 127.0.0.1::3000 --env TZ=Asia/Tokyo --env "REPLAN_PILOT=$pilotMode" --env RAILS_MAX_THREADS=3 `
            redmine:6.1.1-bookworm bundle exec ruby -e 'puts "PILOT_READY"; STDOUT.flush; sleep 3600' 2>&1 | Out-Null
        if ($LASTEXITCODE) { throw "Check local redmine:6.1.1-bookworm and WSL Docker." }
    }
    $timeout = (Get-Date).AddMinutes(7)
    do {
        if ($job.State -in 'Failed','Completed','Stopped') { throw "Pilot exited before initialization. Check WSL and the local image." }
        if ((Get-Date) -gt $timeout) { throw "Redmine startup timed out." }
        Start-Sleep -Seconds 3
        if (!$container) {
            $container = wsl.exe -d Ubuntu -u root --exec docker ps -q --no-trunc --filter "name=^/$name$" --filter "label=replan.pilot=$mode"
            if ($container -notmatch '^[a-f0-9]{64}$') { $container = $null; continue }
        }
        $boot = wsl.exe -d Ubuntu -u root --exec docker logs --tail 4 $container 2>&1
    } until ($boot -match "PILOT_READY")
    $binding = wsl.exe -d Ubuntu -u root --exec docker port $container 3000/tcp
    if ($binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw "Expected a single loopback listener" }
    $port = $Matches[1]
    wsl.exe -d Ubuntu -u root --exec docker cp tests/Redmine.Pilot/scenario.rb "${container}:/tmp/scenario.rb"
    if ($LASTEXITCODE) { throw "Cannot copy scenario" }
    foreach ($stage in $stages) {
        $action = if ($stage -eq 'before') { 'seed' } else { $stage }
        $result = wsl.exe -d Ubuntu -u root --exec docker exec --user redmine $container bundle exec rails runner /tmp/scenario.rb $action 2>&1
        if ($LASTEXITCODE) {
            if (!$Step9 -and !$Step12 -and !$Step16) { $result | Select-String -Pattern 'scenario.rb:|Error\)|Invalid\)|Unexpected pilot' | Select-Object -First 5 }
            throw "Fixture failed at $action."
        }
        $result | Select-String -Pattern '^Redmine [0-9]' | ForEach-Object { $_.Line } | Tee-Object -FilePath "$out/server.txt" -Append
        if ($stage -eq $stages[0]) {
            wsl.exe -d Ubuntu -u root --exec docker exec -d --user redmine $container sh -c 'exec bundle exec rails server -b 0.0.0.0 -p 3000 >/tmp/replan-server.log 2>&1'
            if ($LASTEXITCODE) { throw "Server launch failed" }
            $timeout = (Get-Date).AddMinutes(3)
            do {
                if ((Get-Date) -gt $timeout) { throw "WSL loopback not available" }
                Start-Sleep -Seconds 2
                $code = curl.exe --noproxy '*' --connect-timeout 2 --max-time 12 -s -o NUL -w '%{http_code}' "http://127.0.0.1:$port/login"
            } until ($code -eq "200")
        }
        # Writable fixtures receive separate temporary keys. Never echo the configuration.
        wsl.exe -d Ubuntu -u root --exec docker exec --user redmine $container cat $credentials |
            dotnet $runner $stage $port $out
        if ($LASTEXITCODE) { throw "Replan pilot failed at $stage." }
    }
    # Retain only the HTTP method and path (no request headers, arguments or host data).
    $calls = @(wsl.exe -d Ubuntu -u root --exec docker exec $container grep -h 'Started ' /tmp/replan-server.log log/production.log 2>$null |
        ForEach-Object { if ($_ -match 'Started ([A-Z]+) "([^"? ]+)' -and $Matches[2] -ne '/login') { "$($Matches[1]) $($Matches[2])" } })
    if ($Step16) {
        # Exactly one new private subproject, one WBS parent, two phases, one edge and a standalone urgent issue.
        $allowed = '^(GET /(projects(/(\d+|pilot-new-[0-9a-f]{16}))?|issue_statuses|time_entries|issues(/\d+(/relations)?)?)|POST /(projects|issues(/\d+/relations)?))\.json$'
        if (($calls -notmatch $allowed) -or @($calls -eq 'POST /projects.json').Count -ne 1 -or
            @($calls -eq 'POST /issues.json').Count -ne 4 -or @($calls -match '^POST /issues/\d+/relations\.json$').Count -ne 1 -or
            !($calls -like 'GET *')) { throw "Unexpected STEP16 request count or endpoint." }
    } elseif ($Step12) {
        # One parent, five children and four precedence relations. Retrying must send no more POSTs.
        $allowed = '^(GET /(projects|issue_statuses|time_entries|issues(/\d+(/relations)?)?)|POST /issues(/\d+/relations)?)\.json$'
        if (($calls -notmatch $allowed) -or @($calls -eq 'POST /issues.json').Count -ne 6 -or
            @($calls -match '^POST /issues/\d+/relations\.json$').Count -ne 4 -or !($calls -like 'GET *')) {
            throw "Unexpected STEP12 request count or endpoint."
        }
    } elseif ($Step9) {
        # Eight successful changes (including restoration and simulated interference) and one denied PUT.
        $allowed = '^(GET /(projects|issue_statuses|time_entries|issues(/\d+(/relations)?)?)|PUT /issues/\d+)\.json$'
        if (($calls -notmatch $allowed) -or @($calls -like 'PUT *').Count -ne 9 -or !($calls -like 'GET *')) {
            throw "Unexpected STEP9 request count or endpoint."
        }
    } elseif ($calls.Count -ne $expected -or ($calls -notmatch '^GET ')) {
        throw "Expected $expected GET requests"
    }
    $calls | Set-Content -Encoding utf8 "$out/requests.txt"
    if ($Step7) { & "$PSScriptRoot/Report.ps1" -Directory $out }
    Write-Host "$mode passed. Results in $out"
}
finally {
    if ($container -match '^[a-f0-9]{64}$') {
        wsl.exe -d Ubuntu -u root --exec docker stop --timeout 3 $container | Out-Null
        if ($LASTEXITCODE) { Write-Warning "Check the temporary container $name." }
    }
    if ($job) {
        Wait-Job $job -Timeout 10 | Out-Null
        Remove-Job -Job $job -Force
    }
    Pop-Location
}
