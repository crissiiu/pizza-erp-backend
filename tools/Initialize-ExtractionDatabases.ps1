[CmdletBinding()]
param(
 [string]$Server='localhost',
 [ValidatePattern('^PizzaERP_[A-Za-z0-9_]{1,45}$')][string]$Prefix='PizzaERP_MicroDev',
 [Parameter(Mandatory)][Guid]$BootstrapTenant,
 [string]$RepositoryRoot=(Split-Path $PSScriptRoot -Parent)
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $RepositoryRoot).Path
if($BootstrapTenant -eq [Guid]::Empty){throw 'Supply an explicit bootstrap tenant.'}
$admin=if($env:EXTRACTION_ADMIN_CONNECTION){$env:EXTRACTION_ADMIN_CONNECTION -replace '(?i)Trust Server Certificate','TrustServerCertificate'}else{"Server=$Server;Database=master;Integrated Security=true;TrustServerCertificate=true"}
$connection=New-Object System.Data.SqlClient.SqlConnection($admin)
$connection.Open()
$credentials=@{}
try {
 $mode=$connection.CreateCommand();$mode.CommandText="SELECT CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly'))"
 if($mode.ExecuteScalar() -eq 1){throw 'This instance accepts Windows authentication only. Use the isolated Compose SQL instance or an existing mixed-mode dev instance; this tool never changes server authentication.'}
 foreach($service in @('Identity','Catalog')) {
  $database=$Prefix+'_'+$service;$login=$Prefix+'_'+$service+'_app';$check=$connection.CreateCommand()
  $check.CommandText="IF DB_ID(N'$database') IS NOT NULL OR EXISTS(SELECT 1 FROM sys.server_principals WHERE name=N'$login') THROW 51000,'Refusing to overwrite existing database/login.',1;"
  [void]$check.ExecuteNonQuery()
 }
 foreach($service in @('Identity','Catalog')) {
  $database=$Prefix+'_'+$service
  $login=$Prefix+'_'+$service+'_app'
  $password=[Guid]::NewGuid().ToString('N')+[Guid]::NewGuid().ToString('N')+'aA1!'
  $command=$connection.CreateCommand()
  $command.CommandText="IF DB_ID(N'$database') IS NOT NULL OR EXISTS(SELECT 1 FROM sys.server_principals WHERE name=N'$login') THROW 51000,'Refusing to overwrite existing database/login.',1; CREATE DATABASE [$database]; CREATE LOGIN [$login] WITH PASSWORD='$password',CHECK_POLICY=ON;"
  [void]$command.ExecuteNonQuery()
  $databaseAdmin=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($admin);$databaseAdmin['Initial Catalog']=$database
  $credentials[$service]=@{Database=$database;Login=$login;Admin=$databaseAdmin.ConnectionString;App="Server=$Server;Database=$database;User ID=$login;Password=$password;TrustServerCertificate=true"}
 }
} finally {$connection.Dispose()}
$saved=@{}
foreach($key in @('ASPNETCORE_ENVIRONMENT','ConnectionStrings__SaasControl','ConnectionStrings__Catalog','Oidc__BffSecret','Oidc__BffRedirectUris__0','Identity__ExpectedDatabase','Catalog__ExpectedDatabase','Catalog__BootstrapTenant')) { $saved[$key]=[Environment]::GetEnvironmentVariable($key,'Process') }
try {
 $env:ASPNETCORE_ENVIRONMENT='Development'
 $env:ConnectionStrings__SaasControl=$credentials.Identity.Admin
 $env:ConnectionStrings__Catalog=$credentials.Catalog.Admin
 $env:Identity__ExpectedDatabase=$credentials.Identity.Database
 $env:Oidc__BffSecret=[Guid]::NewGuid().ToString('N')+[Guid]::NewGuid().ToString('N')
 $env:Oidc__BffRedirectUris__0='http://domino.localhost:3000/api/bff/callback'
 $env:Catalog__ExpectedDatabase=$credentials.Catalog.Database
 $env:Catalog__BootstrapTenant=$BootstrapTenant.ToString()
 dotnet run --project (Join-Path $root 'src/Services/Identity/PizzaERP.Identity.Api') -- --initialize-identity
 if($LASTEXITCODE -ne 0){throw 'Identity initialization failed; inspect the new databases before retry.'}
 dotnet run --project (Join-Path $root 'src/Services/Catalog/PizzaERP.Catalog.Api') -- --initialize-catalog
 if($LASTEXITCODE -ne 0){throw 'Catalog initialization failed; inspect the new databases before retry.'}
 foreach($service in @('Identity','Catalog')) {
  $entry=$credentials[$service];$schema=if($service -eq 'Identity'){'Saas'}else{'Catalog'}
  $dbConnection=New-Object System.Data.SqlClient.SqlConnection($entry.Admin);$dbConnection.Open()
  try {
   $grants=if($service -eq 'Identity'){"GRANT SELECT,INSERT,UPDATE,DELETE,EXECUTE ON SCHEMA::Saas TO [$($entry.Login)];"}else{"GRANT SELECT,EXECUTE ON SCHEMA::Catalog TO [$($entry.Login)]; GRANT INSERT ON Catalog.Quotes TO [$($entry.Login)]; DENY EXECUTE ON Catalog.SaveProductCore TO [$($entry.Login)]; DENY EXECUTE ON Catalog.PublishImportedSnapshot TO [$($entry.Login)];"}
   $command=$dbConnection.CreateCommand();$command.CommandText="CREATE USER [$($entry.Login)] FOR LOGIN [$($entry.Login)]; $grants GRANT VIEW DEFINITION TO [$($entry.Login)];"
   [void]$command.ExecuteNonQuery()
  } finally {$dbConnection.Dispose()}
 }
 $directory=Join-Path $root '.local';New-Item -ItemType Directory -Force -Path $directory | Out-Null
 $output=@{IdentityConnection=$credentials.Identity.App;CatalogConnection=$credentials.Catalog.App;BffSecret=$env:Oidc__BffSecret;BootstrapTenant=$BootstrapTenant.ToString()}
 $output | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory "$Prefix-extraction-secrets.json") -Encoding UTF8
 Write-Output 'Created independent Identity/Catalog databases and restricted logins. Secrets saved only in ignored .local/<prefix>-extraction-secrets.json.'
} finally {foreach($key in $saved.Keys){[Environment]::SetEnvironmentVariable($key,$saved[$key],'Process')}}
