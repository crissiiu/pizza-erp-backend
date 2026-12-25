[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$lab=Join-Path $PSScriptRoot 'PizzaERP.Messaging.Lab/bin/Debug/net8.0/PizzaERP.Messaging.Lab.dll'
if(-not(Test-Path -LiteralPath $lab)){throw 'Build tools/PizzaERP.Messaging.Lab first.'}
$runtime=(Get-Command dotnet).Source
$privateRuntime=Join-Path $root '.local/dotnet8/dotnet.exe'
if(Test-Path -LiteralPath $privateRuntime){$runtime=$privateRuntime}
$suffix=[Guid]::NewGuid().ToString('N')
$database='PizzaERP_MessagingLab_'+$suffix
$topic='pizza.lab.'+$database.ToLowerInvariant()
$raw=$env:PIZZA_LAB_SQL
if(-not $raw){$raw='Server=localhost;Integrated Security=true;TrustServerCertificate=true'}
$builder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder $raw
$builder['Initial Catalog']=$database
$workers=@()
function Query([string]$Sql) {
 $c=New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
 try{$c.Open();$cmd=$c.CreateCommand();$cmd.CommandText=$Sql;return $cmd.ExecuteScalar()}
 finally{$c.Dispose()}
}
function Worker([string[]]$Arguments,[string]$Name) {
 $start=@{FilePath=$runtime;ArgumentList=@($lab)+$Arguments;PassThru=$true;
  RedirectStandardOutput=(Join-Path $root ".local/task07-$suffix-$Name.out.log");
  RedirectStandardError=(Join-Path $root ".local/task07-$suffix-$Name.err.log")}
 if($env:OS -eq 'Windows_NT'){$start.WindowStyle='Hidden'}
 return Start-Process @start
}
try {
 & $runtime $lab init --database $database
 if($LASTEXITCODE -ne 0){throw 'Lab init failed'}
 & $runtime $lab enqueue --database $database --copies 2
 if($LASTEXITCODE -ne 0){throw 'Enqueue failed'}
 & $runtime $lab dispatch --database $database --crash after-publish
 if($LASTEXITCODE -ne 77){throw 'Publish checkpoint did not terminate the process'}
 if((Query 'SELECT COUNT(*) FROM Messaging.Outbox WHERE SentAt IS NULL') -ne 2){throw 'Publish crash incorrectly acknowledged Outbox'}
 & $runtime $lab consume --database $database --crash after-db
 if($LASTEXITCODE -ne 78){throw 'DB checkpoint did not terminate the process'}
 if((Query 'SELECT COUNT(*) FROM dbo.LabEffects') -ne 1){throw 'DB commit effect missing'}
 $workers+=Worker @('dispatch','--database',$database) 'dispatcher'
 $workers+=Worker @('consume','--database',$database) 'consumer'
 $deadline=[DateTime]::UtcNow.AddSeconds(120)
 # Wait for the real 60-second lease expiry: no test-only UPDATE of lease timestamps.
 while((Query 'SELECT COUNT(*) FROM Messaging.Outbox WHERE SentAt IS NULL') -gt 0) {
  if([DateTime]::UtcNow -gt $deadline){throw 'Timed out recovering publish crash'}
  Start-Sleep -Milliseconds 250
 }
 # Independently inspect committed offsets, not just the worker counter.
 $expected=''
 do {
  $expected=& docker exec pizzaerp-microservices-kafka-1 /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:9092 --group "$topic.effects.v1" --describe 2>&1
  if($LASTEXITCODE -ne 0){throw 'Kafka offset inspection failed'}
  $rows=@($expected | Where-Object {"$_" -match [regex]::Escape($topic) -and "$_" -notmatch '^GROUP'})
  $lagging=@($rows | Where-Object {
   $fields=("$_".Trim() -split '\s+')
   # Kafka has no committed offset on an empty partition: CURRENT='-', END=0, LAG='-'.
   -not (($fields[4] -eq '0' -and $fields[3] -eq '-') -or $fields[5] -eq '0')
  })
  if([DateTime]::UtcNow -gt $deadline){throw 'Timed out waiting for committed Kafka offsets'}
 }while($rows.Count -lt 3 -or $lagging.Count -gt 0)
 if((Query 'SELECT COUNT(*) FROM dbo.LabEffects') -ne 1 -or (Query 'SELECT COUNT(*) FROM Messaging.Inbox') -ne 1){throw 'Duplicate business effect after crash'}
 if((Query 'SELECT COUNT(*) FROM Messaging.Quarantine') -ne 0){throw 'Unexpected parking'}
 $rows | Write-Output
 Write-Output 'PASS: real exits 77/78; lease recovered; two duplicate Outbox rows produce one effect/Inbox; consumer lag zero.'
}
finally {
 foreach($worker in $workers){if(-not $worker.HasExited){$worker.Kill();$worker.WaitForExit()}}
 if($database -notmatch '^PizzaERP_MessagingLab_[a-f0-9]{32}$'){throw 'Unsafe cleanup target'}
 [System.Data.SqlClient.SqlConnection]::ClearAllPools()
 $builder['Initial Catalog']='master'
 $c=New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
 try{$c.Open();$cmd=$c.CreateCommand();$cmd.CommandText="IF DB_ID('$database') IS NOT NULL BEGIN ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$database]; END";$cmd.ExecuteNonQuery() | Out-Null}
 finally{$c.Dispose()}
 & docker exec pizzaerp-microservices-kafka-1 /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --delete --topic $topic
 if($LASTEXITCODE -ne 0){Write-Warning "Inspect leftover lab topic $topic"}
}
