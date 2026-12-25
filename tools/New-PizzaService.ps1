[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Identity','Catalog','Ordering','Inventory','Payment','Kitchen','Customer','Promotion','Store','Notification','Reporting')]
    [string]$Name,
    [string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent),
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$solutionPath = Join-Path $root 'PizzaERP.slnx'
if (-not (Test-Path -LiteralPath $solutionPath)) { throw 'PizzaERP.slnx was not found.' }
[xml]$solution = Get-Content -LiteralPath $solutionPath -Raw
$servicePath = Join-Path $root "src/Services/$Name"
$testPath = Join-Path $root "tests/PizzaERP.$Name.UnitTests"
foreach ($path in @($servicePath, $testPath)) {
    if (Test-Path -LiteralPath $path) { throw "Refusing to overwrite existing path: $path" }
}
$prefix = "PizzaERP.$Name"
$files = [ordered]@{}
$header = '<PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>'
foreach ($layer in @('Domain','Application','Infrastructure','Api','Worker')) {
    $sdk = if ($layer -eq 'Api') { 'Microsoft.NET.Sdk.Web' } else { 'Microsoft.NET.Sdk' }
    $references = switch ($layer) {
        'Application' { "<ItemGroup><ProjectReference Include=`"../$prefix.Domain/$prefix.Domain.csproj`" /></ItemGroup>" }
        'Infrastructure' { "<ItemGroup><ProjectReference Include=`"../$prefix.Application/$prefix.Application.csproj`" /></ItemGroup>" }
        'Api' { "<ItemGroup><ProjectReference Include=`"../$prefix.Application/$prefix.Application.csproj`" /><ProjectReference Include=`"../$prefix.Infrastructure/$prefix.Infrastructure.csproj`" /></ItemGroup>" }
        'Worker' { "<PropertyGroup><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><FrameworkReference Include=`"Microsoft.AspNetCore.App`" /><ProjectReference Include=`"../$prefix.Infrastructure/$prefix.Infrastructure.csproj`" /></ItemGroup>" }
        default { '' }
    }
    $relative = "src/Services/$Name/$prefix.$layer/$prefix.$layer.csproj"
    $files[$relative] = "<Project Sdk=`"$sdk`">$header$references</Project>"
    if ($solution.SelectNodes('//Project') | Where-Object { $_.GetAttribute('Path') -eq $relative }) { throw "Project already in solution: $relative" }
}
$files["src/Services/$Name/$prefix.Api/Program.cs"] = @"
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
var app = builder.Build();
app.UseExceptionHandler();
app.MapGet("/health/live", () => Results.Ok(new { service = "$Name", status = "live" }));
// Not ready for business traffic until this bounded context is implemented.
app.MapGet("/health/ready", () => Results.StatusCode(503));
app.Run();
"@
$files["src/Services/$Name/$prefix.Worker/Program.cs"] = "using Microsoft.Extensions.Hosting;`n// Add durable handlers before enabling this worker.`nvar builder = Host.CreateApplicationBuilder(args);`nawait builder.Build().RunAsync();"
$files["tests/$prefix.UnitTests/$prefix.UnitTests.csproj"] = @"
<Project Sdk="Microsoft.NET.Sdk">
$header
<PropertyGroup><IsPackable>false</IsPackable><IsTestProject>true</IsTestProject></PropertyGroup>
<ItemGroup>
<PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.8.0" />
<PackageReference Include="xunit" Version="2.5.3" />
<PackageReference Include="xunit.runner.visualstudio" Version="2.5.3" />
<ProjectReference Include="../../src/Services/$Name/$prefix.Domain/$prefix.Domain.csproj" />
</ItemGroup>
</Project>
"@
$files["src/Services/$Name/$prefix.Api/Dockerfile"] = @"
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Services/$Name/ src/Services/$Name/
RUN dotnet publish src/Services/$Name/$prefix.Api/$prefix.Api.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER `$APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "$prefix.Api.dll"]
"@
$local = [xml]'<Solution />'
$folder = $solution.CreateElement('Folder'); $folder.SetAttribute('Name', "/src/Services/$Name/")
foreach ($layer in @('Domain','Application','Infrastructure','Api','Worker')) {
    $p = $solution.CreateElement('Project'); $p.SetAttribute('Path', "src/Services/$Name/$prefix.$layer/$prefix.$layer.csproj"); [void]$folder.AppendChild($p)
    $p = $local.CreateElement('Project'); $p.SetAttribute('Path', "$prefix.$layer/$prefix.$layer.csproj"); [void]$local.DocumentElement.AppendChild($p)
}
[void]$solution.DocumentElement.AppendChild($folder)
$testsFolder = @($solution.Solution.Folder) | Where-Object { $_.GetAttribute('Name') -eq '/tests/' } | Select-Object -First 1
if (-not $testsFolder) { $testsFolder=$solution.CreateElement('Folder'); $testsFolder.SetAttribute('Name','/tests/'); [void]$solution.DocumentElement.AppendChild($testsFolder) }
$p=$solution.CreateElement('Project'); $p.SetAttribute('Path',"tests/$prefix.UnitTests/$prefix.UnitTests.csproj"); [void]$testsFolder.AppendChild($p)
$p=$local.CreateElement('Project'); $p.SetAttribute('Path',"../../../tests/$prefix.UnitTests/$prefix.UnitTests.csproj"); [void]$local.DocumentElement.AppendChild($p)
$files["src/Services/$Name/$prefix.slnx"] = $local.OuterXml
$files["src/Services/$Name/README.md"] = "# $Name service scaffold`n`nTarget: net8.0. No business endpoints, database, authentication or Kafka consumer yet. Readiness returns 503. Do not route production traffic here. Add domain tests before enabling this service."
if ($DryRun) { $files.Keys; return }
if (-not $PSCmdlet.ShouldProcess($servicePath, 'Create net8.0 service and register physical paths in solutions')) { return }
foreach ($relative in $files.Keys) {
    $path=Join-Path $root $relative
    [void][IO.Directory]::CreateDirectory((Split-Path $path -Parent))
    [IO.File]::WriteAllText($path, $files[$relative], [Text.UTF8Encoding]::new($false))
}
$solution.Save($solutionPath)
Write-Output "Created $Name scaffold. Business readiness remains disabled until implemented."
