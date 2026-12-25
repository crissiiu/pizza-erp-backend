[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$fixture=Join-Path $root ('.local/scaffold-check-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
try {
 [IO.File]::WriteAllText((Join-Path $fixture 'PizzaERP.slnx'), '<Solution />')
 $before=Get-Content (Join-Path $fixture 'PizzaERP.slnx') -Raw
 & (Join-Path $PSScriptRoot 'New-PizzaService.ps1') -Name Ordering -RepositoryRoot $fixture -DryRun | Out-Null
 if(Test-Path (Join-Path $fixture 'src')) {throw 'DryRun mutated the fixture.'}
 & (Join-Path $PSScriptRoot 'New-PizzaService.ps1') -Name Ordering -RepositoryRoot $fixture -WhatIf
 if(Test-Path (Join-Path $fixture 'src')) {throw 'WhatIf mutated the fixture.'}
 & (Join-Path $PSScriptRoot 'New-PizzaService.ps1') -Name Ordering -RepositoryRoot $fixture
 $solutionPath=Join-Path $fixture 'src/Services/Ordering/PizzaERP.Ordering.slnx'
 & dotnet build $solutionPath -v minimal
 if($LASTEXITCODE -ne 0) {throw 'Generated service build failed.'}
 & (Join-Path $PSScriptRoot 'Test-PizzaArchitecture.ps1') -RepositoryRoot $fixture
 $saved=Get-Content (Join-Path $fixture 'PizzaERP.slnx') -Raw
 $rejected=$false
 try { & (Join-Path $PSScriptRoot 'New-PizzaService.ps1') -Name Ordering -RepositoryRoot $fixture } catch { $rejected=$_.Exception.Message -like '*Refusing to overwrite*' }
 if(-not $rejected) {throw 'Duplicate scaffold was not rejected.'}
 if($saved -ne (Get-Content (Join-Path $fixture 'PizzaERP.slnx') -Raw)) {throw 'Duplicate invocation changed solution.'}
 & (Join-Path $PSScriptRoot 'Sync-PizzaSolution.ps1') -RepositoryRoot $fixture
 $synced=Get-Content (Join-Path $fixture 'PizzaERP.slnx') -Raw
 & (Join-Path $PSScriptRoot 'Sync-PizzaSolution.ps1') -RepositoryRoot $fixture
 if($synced -ne (Get-Content (Join-Path $fixture 'PizzaERP.slnx') -Raw)) {throw 'Solution sync is not idempotent.'}
 # Introduce a forbidden dependency to ensure the validator actually rejects it.
 $domain=Join-Path $fixture 'src/Services/Ordering/PizzaERP.Ordering.Domain/PizzaERP.Ordering.Domain.csproj'
 [xml]$xml=Get-Content $domain -Raw
 $group=$xml.CreateElement('ItemGroup'); $reference=$xml.CreateElement('ProjectReference'); $reference.SetAttribute('Include','../../../Payment/PizzaERP.Payment.Domain/PizzaERP.Payment.Domain.csproj'); [void]$group.AppendChild($reference); [void]$xml.DocumentElement.AppendChild($group); $xml.Save($domain)
 $rejected=$false
 try { & (Join-Path $PSScriptRoot 'Test-PizzaArchitecture.ps1') -RepositoryRoot $fixture } catch { $rejected=$_.Exception.Message -like '*Cross-service*' }
 if(-not $rejected) {throw 'Architecture check accepted a cross-service reference.'}
 Write-Output 'Scaffolding verification passed: dry-run, WhatIf, build, duplicate guard, sync, architecture rejection.'
}
finally {
 $resolved=[IO.Path]::GetFullPath($fixture)
 $allowed=[IO.Path]::GetFullPath((Join-Path $root '.local')) + [IO.Path]::DirectorySeparatorChar
 if(-not $resolved.StartsWith($allowed,[StringComparison]::OrdinalIgnoreCase)) {throw 'Unsafe fixture cleanup path.'}
 Remove-Item -LiteralPath $resolved -Recurse -Force
}
