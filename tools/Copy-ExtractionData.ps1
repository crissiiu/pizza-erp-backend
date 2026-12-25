[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidateSet('Identity','Catalog')][string]$Service,
 [Parameter(Mandatory)][string]$ExpectedTargetDatabase,
 [Guid]$TenantId,
 [Parameter(Mandatory)][switch]$SourceWriterStopped,
 [string]$ReportPath='.local/extraction-reconciliation.json'
)
# Connections are read only from the process environment. Never pass secrets on the command line.
# This is an offline, all-or-nothing copy into a newly initialized service DB, not dual-write or CDC.
$ErrorActionPreference='Stop'
if(-not $SourceWriterStopped){throw 'Stop the source writer before offline backfill.'}
$sourceInfo=New-Object System.Data.SqlClient.SqlConnectionStringBuilder(($env:EXTRACTION_SOURCE_CONNECTION -replace '(?i)Trust Server Certificate','TrustServerCertificate'))
$targetInfo=New-Object System.Data.SqlClient.SqlConnectionStringBuilder(($env:EXTRACTION_TARGET_CONNECTION -replace '(?i)Trust Server Certificate','TrustServerCertificate'))
if(-not $ExpectedTargetDatabase -or $targetInfo.InitialCatalog -ne $ExpectedTargetDatabase -or
 $targetInfo.InitialCatalog -eq $sourceInfo.InitialCatalog -or $targetInfo.InitialCatalog -in @('master','model','msdb','tempdb','PizzaERP_DB')){throw 'Source/target database boundary is invalid.'}
if($Service -eq 'Catalog' -and $TenantId -eq [Guid]::Empty){throw 'Catalog requires an explicit legacy tenant mapping.'}
$tables=if($Service -eq 'Catalog'){@('Ingredients','Categories','Products','ProductVariants','ProductRecipes','Toppings')}else{@('AspNetUsers','AspNetRoles','AspNetUserClaims','AspNetUserLogins','AspNetUserTokens','AspNetRoleClaims','AspNetUserRoles','Tenants','TenantDomain','Memberships')}
# EF uses DbSet names for Domains/Memberships; fix names explicitly rather than infer from CLR names.
if($Service -eq 'Identity'){$tables=@('AspNetUsers','AspNetRoles','AspNetUserClaims','AspNetUserLogins','AspNetUserTokens','AspNetRoleClaims','AspNetUserRoles','Tenants','Domains','Memberships')}
$schema=if($Service -eq 'Catalog'){'Catalog'}else{'Saas'}
$source=New-Object System.Data.SqlClient.SqlConnection($sourceInfo.ConnectionString)
$target=New-Object System.Data.SqlClient.SqlConnection($targetInfo.ConnectionString)
function Invoke-Table([System.Data.SqlClient.SqlConnection]$Connection,[System.Data.SqlClient.SqlTransaction]$Transaction,[string]$Sql){
 $command=$Connection.CreateCommand();$command.Transaction=$Transaction;$command.CommandText=$Sql;$command.CommandTimeout=120
 $table=New-Object System.Data.DataTable;$adapter=New-Object System.Data.SqlClient.SqlDataAdapter($command)
 try{[void]$adapter.Fill($table);return ,$table}finally{$adapter.Dispose();$command.Dispose()}
}
function Digest([System.Data.DataTable]$Table){
 $hash=[Security.Cryptography.SHA256]::Create()
 try{
  foreach($row in $Table.Rows){foreach($column in $Table.Columns){
   $value=$row[$column]
   $text=if($value -is [DBNull]){'NULL'}elseif($value -is [byte[]]){[Convert]::ToBase64String($value)}elseif($value -is [DateTime]){$value.ToString('O',[Globalization.CultureInfo]::InvariantCulture)}else{[Convert]::ToString($value,[Globalization.CultureInfo]::InvariantCulture)}
   $bytes=[Text.Encoding]::UTF8.GetBytes($text.Length.ToString()+':'+$text)
   [void]$hash.TransformBlock($bytes,0,$bytes.Length,$bytes,0)
  }}
  [void]$hash.TransformFinalBlock((New-Object byte[] 0),0,0)
  return [BitConverter]::ToString($hash.Hash).Replace('-','')
 }finally{$hash.Dispose()}
}
$sourceTx=$null;$targetTx=$null
try{
 $source.Open();$target.Open()
 if($Service -eq 'Catalog'){
  foreach($connection in @($source,$target)){$cmd=$connection.CreateCommand();$cmd.CommandText="EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant";[void]$cmd.Parameters.AddWithValue('@tenant',$TenantId);[void]$cmd.ExecuteNonQuery();$cmd.Dispose()}
 }
 $sourceTx=$source.BeginTransaction([Data.IsolationLevel]::Serializable)
 $targetTx=$target.BeginTransaction([Data.IsolationLevel]::Serializable)
 $report=@()
 if($Service -eq 'Catalog'){
  $existing=Invoke-Table $target $targetTx 'SELECT COUNT(*) n FROM Catalog.Products'
  if($existing.Rows[0].n -ne 0){throw 'Target tenant already has products; refusing overwrite.'}
  $cmd=$target.CreateCommand();$cmd.Transaction=$targetTx;$cmd.CommandText='DELETE Catalog.Categories';[void]$cmd.ExecuteNonQuery();$cmd.Dispose()
 }
 foreach($name in $tables){
  $qualified="[$schema].[$name]"
  $existing=Invoke-Table $target $targetTx "SELECT COUNT(*) n FROM $qualified"
  if($existing.Rows[0].n -ne 0){throw "Target $qualified is not empty; refusing overwrite."}
  $metadata=Invoke-Table $target $targetTx "SELECT name FROM sys.columns WHERE object_id=OBJECT_ID('$schema.$name') AND is_computed=0 AND system_type_id<>189 ORDER BY column_id"
  $sourceMeta=Invoke-Table $source $sourceTx "SELECT name FROM sys.columns WHERE object_id=OBJECT_ID('$schema.$name') AND is_computed=0 AND system_type_id<>189"
  if($sourceMeta.Rows.Count -eq 0){throw "Missing source table $qualified."}
  $columns=@($metadata.Rows | ForEach-Object{$_.name} | Where-Object{$_ -in @($sourceMeta.Rows | ForEach-Object{$_.name})})
  # IsActive on Identity users is newly defaulted true. Every other mapped field must be copied verbatim.
  $mapTenant=$Service -eq 'Catalog' -and 'TenantId' -notin $columns
  $missing=@($metadata.Rows | ForEach-Object{$_.name} | Where-Object{$_ -notin $columns -and -not($Service -eq 'Identity' -and $name -eq 'AspNetUsers' -and $_ -eq 'IsActive') -and -not($Service -eq 'Catalog' -and $name -eq 'ProductVariants' -and $_ -eq 'RecipeVersion') -and -not($mapTenant -and $_ -eq 'TenantId')})
  if($missing.Count){throw "Source lacks target columns in ${qualified}: $($missing -join ',')"}
  $select=($columns | ForEach-Object{'['+$_.Replace(']',']]')+']'}) -join ','
  $order=$select
  $rows=Invoke-Table $source $sourceTx "SELECT $select FROM $qualified WITH(TABLOCK,HOLDLOCK) ORDER BY $order"
  if($mapTenant){[void]$rows.Columns.Add('TenantId',[Guid]);foreach($row in $rows.Rows){$row.TenantId=$TenantId};$columns+=@('TenantId');$select+=',[TenantId]'}
  $bulk=New-Object System.Data.SqlClient.SqlBulkCopy($target,([System.Data.SqlClient.SqlBulkCopyOptions]::KeepIdentity -bor [System.Data.SqlClient.SqlBulkCopyOptions]::CheckConstraints),$targetTx)
  try{$bulk.DestinationTableName=$qualified;$bulk.BulkCopyTimeout=120;foreach($column in $columns){[void]$bulk.ColumnMappings.Add($column,$column)};$bulk.WriteToServer($rows)}finally{$bulk.Dispose()}
  $copied=Invoke-Table $target $targetTx "SELECT $select FROM $qualified ORDER BY $order"
  $before=Digest $rows;$after=Digest $copied
  if($rows.Rows.Count -ne $copied.Rows.Count -or $before -ne $after){throw "Reconciliation failed: $qualified"}
  $excluded=@($sourceMeta.Rows | ForEach-Object{$_.name} | Where-Object{$_ -notin $columns})
  if($excluded.Count -and -not($Service -eq 'Catalog' -and $name -eq 'Ingredients' -and @($excluded | Where-Object{$_ -notin @('Category','StandardCost')}).Count -eq 0)){throw "Unreviewed source columns would be lost from ${qualified}: $($excluded -join ',')"}
  $report+=@{table=$qualified;sourceCount=$rows.Rows.Count;targetCount=$copied.Rows.Count;sha256=$after;excludedInventoryOwnedColumns=$excluded;explicitTenantMapping=$mapTenant}
 }
 if($Service -eq 'Catalog'){$cmd=$target.CreateCommand();$cmd.Transaction=$targetTx;$cmd.CommandText='EXEC Catalog.PublishImportedSnapshot';[void]$cmd.ExecuteNonQuery();$cmd.Dispose()}
 $targetTx.Commit();$targetTx=$null;$sourceTx.Commit();$sourceTx=$null
 $directory=Split-Path -Parent $ReportPath;if($directory){New-Item -ItemType Directory -Force -Path $directory | Out-Null}
 @{service=$Service;target=$ExpectedTargetDatabase;tenant=$TenantId;verifiedAtUtc=[DateTime]::UtcNow.ToString('O');tables=$report;sessionPolicy='Legacy sessions and invitations are not imported; sign in again. Catalog rowversions are regenerated; reload ETags.'} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
 Write-Output "Backfill verified. Reconciliation saved to $ReportPath. No gateway route was changed."
}catch{if($targetTx){$targetTx.Rollback()};if($sourceTx){$sourceTx.Rollback()};throw}finally{$source.Dispose();$target.Dispose()}
