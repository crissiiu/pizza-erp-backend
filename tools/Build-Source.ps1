[CmdletBinding()]
param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $root
try {
    [xml]$solution = Get-Content -LiteralPath 'PizzaERP.slnx' -Raw
    $projects = @($solution.SelectNodes('//Project'))
    if ($projects.Count -eq 0) { throw 'Source solution is empty.' }
    foreach ($project in $projects) {
        $path = $project.Path.Replace('\', '/')
        if ($path -match '(^|/)(tests|docs|\.local)(/|$)') { throw "Private path in source solution: $path" }
        if (-not (Test-Path -LiteralPath $path)) { throw "Missing source project: $path" }
        if (-not (Test-Path -LiteralPath (Join-Path (Split-Path $path -Parent) 'packages.lock.json'))) {
            throw "Missing dependency lock: $path"
        }
    }
    & dotnet restore PizzaERP.slnx --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'Locked restore failed.' }
    & dotnet build PizzaERP.slnx --configuration $Configuration --no-restore -m:2 -nr:false
    if ($LASTEXITCODE -ne 0) { throw 'Source build failed.' }
    & "$PSScriptRoot/Test-PizzaArchitecture.ps1" -RepositoryRoot $root
    Write-Output "Source-only build passed ($($projects.Count) projects); private test/release qualification is separate."
}
finally { Pop-Location }
