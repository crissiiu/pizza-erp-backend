[CmdletBinding()]
param([Parameter(Mandatory)][Guid]$TenantId,[Parameter(Mandatory)][string]$OutputFile,[switch]$SourceWriterStopped)
$ErrorActionPreference='Stop'
if (-not $SourceWriterStopped) { throw 'Stop and verify the Catalog source writer before offline export.' }
if ($TenantId -eq [Guid]::Empty) { throw 'Tenant required.' }
# Connection is supplied through environment, never printed or written into the snapshot.
$connectionText=$env:PIZZA_CATALOG_EXPORT_CONNECTION -replace '(?i)Trust Server Certificate','TrustServerCertificate'
if (-not $connectionText) { throw 'Set PIZZA_CATALOG_EXPORT_CONNECTION to a read-only Catalog connection.' }
$builder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connectionText)
if (-not $builder.InitialCatalog.StartsWith('PizzaERP_Catalog',[StringComparison]::Ordinal)) { throw 'Extracted Catalog database required; legacy DB forbidden.' }
$c=New-Object System.Data.SqlClient.SqlConnection($connectionText)
try {
 $c.Open()
 $context=$c.CreateCommand();$context.CommandText="EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant";$null=$context.Parameters.AddWithValue('@tenant',$TenantId);$null=$context.ExecuteNonQuery()
 $tx=$c.BeginTransaction([System.Data.IsolationLevel]::Serializable)
 try {
  $cmd=$c.CreateCommand();$cmd.Transaction=$tx
  $cmd.CommandText=@"
SELECT ISNULL(MAX(DeliverySequence),0) FROM Catalog.Outbox WHERE TenantId=@tenant;
SELECT COUNT(*) FROM Catalog.ProductVariants WHERE TenantId=@tenant;
;WITH latest AS (
 SELECT o.*,ROW_NUMBER() OVER(PARTITION BY JSON_VALUE(Payload,'$.variantId') ORDER BY DeliverySequence DESC) rn
 FROM Catalog.Outbox o WHERE TenantId=@tenant AND EventType='RecipePublished.v1')
SELECT o.Id,o.AggregateId,o.DeliverySequence,o.OccurredAtUtc,o.Payload FROM latest o
JOIN Catalog.ProductVariants v ON v.TenantId=o.TenantId AND v.VariantId=TRY_CONVERT(int,JSON_VALUE(o.Payload,'$.variantId'))
 AND v.RecipeVersion=TRY_CONVERT(uniqueidentifier,JSON_VALUE(o.Payload,'$.recipeVersion'))
WHERE o.rn=1 ORDER BY o.DeliverySequence;
"@
  $null=$cmd.Parameters.AddWithValue('@tenant',$TenantId)
  $r=$cmd.ExecuteReader();$null=$r.Read();$watermark=$r.GetInt64(0);$null=$r.NextResult();$null=$r.Read();$expected=$r.GetInt32(0);$null=$r.NextResult()
  $messages=@()
  while($r.Read()) {
   $id=$r.GetGuid(0);$product=$r.GetInt32(1)
   $aggregate=[Guid]::Parse(('00000000-0000-0000-0000-{0:x12}' -f $product))
   $messages+=@{messageId=$id;type='RecipePublished.v1';schemaVersion=1;tenantId=$TenantId;aggregateId=$aggregate;aggregateVersion=$r.GetInt64(2);correlationId=$id;causationId=$null;occurredAtUtc=$r.GetDateTimeOffset(3).ToString('o');traceParent=$null;payload=($r.GetString(4)|ConvertFrom-Json)}
  }
  $r.Close()
  if ($messages.Count -ne $expected) { throw 'Outbox does not cover the current variant snapshot. Prepare a reviewed Catalog.PublishImportedSnapshot publication before exporting; do not infer missing recipe versions.' }
  $tx.Commit()
 } catch { $tx.Rollback();throw } finally { $tx.Dispose() }
 @{sourceDatabase=$builder.InitialCatalog;tenantId=$TenantId;watermark=$watermark;messages=@($messages)}|ConvertTo-Json -Depth 30|Set-Content -LiteralPath $OutputFile -Encoding UTF8
 Write-Output "Exported $($messages.Count) recipes at watermark $watermark. No source writes performed."
} finally { $c.Dispose() }

