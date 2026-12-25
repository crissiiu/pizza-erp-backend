[CmdletBinding()]
param([string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
$root=(Resolve-Path -LiteralPath $RepositoryRoot).Path
$servicesRoot=Join-Path $root 'src/Services'
$errors=@()
if (Test-Path -LiteralPath $servicesRoot) {
 foreach ($project in Get-ChildItem -LiteralPath $servicesRoot -Recurse -Filter '*.csproj') {
  [xml]$xml=Get-Content -LiteralPath $project.FullName -Raw
  if ($xml.Project.PropertyGroup.TargetFramework -ne 'net8.0') { $errors += "Expected net8.0: $($project.FullName)" }
  $relative=$project.FullName.Substring($servicesRoot.Length+1)
  $service=$relative.Split([IO.Path]::DirectorySeparatorChar)[0]
  $ownerPath=[IO.Path]::GetFullPath((Join-Path $servicesRoot $service)) + [IO.Path]::DirectorySeparatorChar
  foreach($reference in $xml.SelectNodes('//ProjectReference')) {
   $target=[IO.Path]::GetFullPath((Join-Path $project.DirectoryName $reference.Include))
   $sharedPath=[IO.Path]::GetFullPath((Join-Path $root 'src/BuildingBlocks')) + [IO.Path]::DirectorySeparatorChar
   if (-not $target.StartsWith($ownerPath,[StringComparison]::OrdinalIgnoreCase) -and -not $target.StartsWith($sharedPath,[StringComparison]::OrdinalIgnoreCase)) { $errors += "Cross-service implementation reference: $($project.Name) -> $($reference.Include)" }
   if ($project.BaseName.EndsWith('.Domain') -and -not $target.StartsWith($ownerPath,[StringComparison]::OrdinalIgnoreCase)) { $errors += "Domain must not reference shared infrastructure: $($project.Name)" }
   if ($project.BaseName.EndsWith('.Domain') -and -not $target.EndsWith('.Domain.csproj')) { $errors += "Domain depends on an outer layer: $($project.Name)" }
   if ($project.BaseName.EndsWith('.Application') -and -not $target.EndsWith('.Domain.csproj')) { $errors += "Application depends on an outer layer: $($project.Name)" }
  }
  if ($project.BaseName.EndsWith('.Domain') -and $xml.SelectNodes('//PackageReference|//FrameworkReference').Count -gt 0) { $errors += "Domain must remain framework-free: $($project.Name)" }
 }
}
if($errors.Count) { throw ($errors -join [Environment]::NewLine) }
Write-Output 'Architecture check passed for new services (legacy modules excluded).'
