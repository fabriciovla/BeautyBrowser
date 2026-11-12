# Writes the people who contributed to this release to src\BeautyKit\Assets\StartPage\contributors.json. The new tab
# page shows them under "Contributors" and publish-release.ps1 lists them in the release notes.
#
#   powershell -ExecutionPolicy Bypass -File tools\update-contributors.ps1
#
# Run it in the release PR, after raising <Version> in version.props, and commit the file. It reads the commits since
# the previous release tag up to origin/develop from GitHub: commit authors and their Co-authored-by people. Bots and AI
# assistants are left out, since the list is for the people who took part. Avatars are embedded so the page never
# needs the network.
param([string]$Since, [string]$Until = "develop")

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $root

$version = ([xml](Get-Content (Join-Path $root "version.props"))).Project.PropertyGroup.Version
$repo = gh repo view --json nameWithOwner -q .nameWithOwner
if ($LASTEXITCODE -ne 0) { throw "GitHub CLI is not signed in: run 'gh auth login'." }
git fetch origin --tags --quiet
if (-not $Since) {
    $Since = git tag --list "v*" --sort=-v:refname | Where-Object { $_ -ne "v$version" } | Select-Object -First 1
    if (-not $Since) { throw "No earlier release tag: pass -Since." }
}

# Bots and AI assistants (Claude, Copilot, ChatGPT, Gemini, Cursor, Devin, Codex) are not listed.
$notPeople = '(\[bot\]$|^bot$|claude|anthropic|copilot|openai|chatgpt|gemini|cursor|devin|codex|dependabot|github-actions)'
function Test-Person([string]$text) { -not ($text -match $notPeople) }

$people = [ordered]@{}   # key: login, or the name when there is no GitHub account
function Add-Person([string]$login, [string]$name) {
    $key = if ($login) { $login } else { $name }
    if (-not $key -or -not (Test-Person "$login $name")) { return }
    if (-not $people.Contains($key)) { $people[$key] = [pscustomobject]@{ login = $login; name = $name; commits = 0 } }
    $people[$key].commits++
}

$compare = gh api "repos/$repo/compare/$Since...$Until" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Could not compare $Since...$Until on GitHub." }
foreach ($c in $compare.commits) {
    if ($c.author -and $c.author.type -eq "User") { Add-Person $c.author.login $c.commit.author.name }
    elseif (-not $c.author) { Add-Person "" $c.commit.author.name }
    $authorLogin = if ($c.author) { $c.author.login } else { "" }
    foreach ($m in [regex]::Matches($c.commit.message, '(?im)^co-authored-by:\s*(.+?)\s*<([^>]+)>')) {
        $name, $email = $m.Groups[1].Value, $m.Groups[2].Value
        if (-not (Test-Person "$name $email")) { continue }
        $login = [regex]::Match($email, '^(?:\d+\+)?([^@]+)@users\.noreply\.github\.com$').Groups[1].Value
        if ($login -and $login -eq $authorLogin) { continue } # the author signing their own squash
        Add-Person $login $name
    }
}

$list = @(foreach ($p in $people.Values | Sort-Object commits -Descending) {
    $avatar = ""
    if ($p.login) {
        $user = gh api "users/$($p.login)" | ConvertFrom-Json
        $p.name = if ($user.name) { $user.name } else { $p.login } # like GitHub: the profile name, or the login
        $response = Invoke-WebRequest "$($user.avatar_url)&s=96" -UseBasicParsing
        $type = ($response.Headers["Content-Type"] | Select-Object -First 1) -replace ';.*', ''
        $avatar = "data:$type;base64," + [Convert]::ToBase64String($response.RawContentStream.ToArray())
    }
    [ordered]@{ login = $p.login; name = $p.name; avatar = $avatar }
})

$file = Join-Path $root "src\BeautyKit\Assets\StartPage\contributors.json"
[ordered]@{ version = $version; since = $Since; contributors = @($list) } |
    ConvertTo-Json -Depth 4 | Set-Content -Path $file -Encoding utf8
Write-Host "$($list.Count) contributors to $version since $Since -> $file" -ForegroundColor Green
$list | ForEach-Object { Write-Host "  $($_.name) ($($_.login))" }
