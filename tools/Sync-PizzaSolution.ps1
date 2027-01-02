[CmdletBinding(SupportsShouldProcess)]
param([string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$solutionPath = Join-Path $root 'PizzaERP.slnx'
if (-not (Test-Path -LiteralPath $solutionPath)) { throw 'PizzaERP.slnx was not found.' }
[xml]$solution = Get-Content -LiteralPath $solutionPath -Raw
foreach ($project in @($solution.SelectNodes('//Project'))) {
    $relative = $project.GetAttribute('Path').Replace('\', '/')
    $absolute = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $absolute.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw "Project escapes repository: $relative" }
    # Private suites are preserved on the local tests branch and run by its own manifest.
    # A public source checkout must not depend on their presence.
    if ($relative.Split('/') -contains 'tests') { [void]$project.ParentNode.RemoveChild($project); continue }
    if (-not (Test-Path -LiteralPath $absolute)) { throw "Missing project: $relative" }
    $directory = $relative.Substring(0, $relative.LastIndexOf('/'))
    $group = '/' + $directory.Substring(0, $directory.LastIndexOf('/')) + '/'
    $folder = @($solution.Solution.Folder) | Where-Object { $_.GetAttribute('Name') -eq $group } | Select-Object -First 1
    if (-not $folder) {
        $folder = $solution.CreateElement('Folder'); $folder.SetAttribute('Name', $group)
        [void]$solution.DocumentElement.AppendChild($folder)
    }
    [void]$project.ParentNode.RemoveChild($project)
    [void]$folder.AppendChild($project)
}
foreach ($name in @('/src/Presentation/', '/src/deploy/')) {
    foreach ($item in @($solution.Solution.Folder) | Where-Object { $_.GetAttribute('Name') -eq $name }) {
        if (-not $item.HasChildNodes -and -not (Test-Path -LiteralPath (Join-Path $root $name.Trim('/')))) { [void]$solution.DocumentElement.RemoveChild($item) }
    }
}
foreach ($folder in @($solution.Solution.Folder)) {
    if ($folder.GetAttribute('Name').Trim('/').Split('/') -contains 'tests' -and -not $folder.HasChildNodes) { [void]$solution.DocumentElement.RemoveChild($folder) }
}
if ($PSCmdlet.ShouldProcess($solutionPath, 'Align project groups with physical directories')) { $solution.Save($solutionPath) }
