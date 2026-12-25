[CmdletBinding()]
param([string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $RepositoryRoot).Path
[xml]$solution=Get-Content -LiteralPath (Join-Path $root 'PizzaERP.slnx') -Raw
$projects=@($solution.SelectNodes('//Project') | ForEach-Object { Join-Path $root $_.GetAttribute('Path') })
Push-Location -LiteralPath $root
try {
 if (-not (Test-Path -LiteralPath 'PizzaERP.sln')) {
  dotnet new sln --name PizzaERP --format sln
  if ($LASTEXITCODE -ne 0) { throw 'Cannot create SDK-8 compatible solution.' }
 }
 dotnet sln PizzaERP.sln add $projects
 if ($LASTEXITCODE -ne 0) { throw 'Cannot sync projects.' }
} finally { Pop-Location }
