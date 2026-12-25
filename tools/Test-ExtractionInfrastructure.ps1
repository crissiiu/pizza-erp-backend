[CmdletBinding()]
param([string]$RepositoryRoot=(Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $RepositoryRoot).Path
$compose=Join-Path $root 'deploy/compose/compose.yaml'
$line=Get-Content -LiteralPath (Join-Path $root 'deploy/compose/.env') | Where-Object{$_ -match '^PIZZA_SQL_ADMIN_PASSWORD='} | Select-Object -First 1
if(-not $line){throw 'Configure the ignored Compose .env first.'}
$info=New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$info['Data Source']='127.0.0.1,14333';$info['Initial Catalog']='master';$info['User ID']='sa';$info['Password']=$line.Substring($line.IndexOf('=')+1).Trim('"',"'");$info['TrustServerCertificate']=$true;$info['Connect Timeout']=3
function Open-Sql([string]$Connection){for($i=0;$i -lt 30;$i++){try{$c=New-Object System.Data.SqlClient.SqlConnection($Connection);$c.Open();return $c}catch{if($c){$c.Dispose()};Start-Sleep -Seconds 2}};throw 'Compose SQL was not ready.'}
$suffix=[Guid]::NewGuid().ToString('N');$database='PizzaERP_InfrastructureTest_'+$suffix;$topic='pizza.infrastructure.smoke.'+$suffix
$connection=Open-Sql $info.ConnectionString
try{$command=$connection.CreateCommand();$command.CommandText="CREATE DATABASE [$database];";[void]$command.ExecuteNonQuery()}finally{$connection.Dispose()}
try{
 $info['Initial Catalog']=$database;$connection=Open-Sql $info.ConnectionString
 try{$command=$connection.CreateCommand();$command.CommandText='CREATE TABLE dbo.Marker(Id int PRIMARY KEY);INSERT dbo.Marker VALUES(42)';[void]$command.ExecuteNonQuery()}finally{$connection.Dispose()}
 & docker compose -f $compose restart sql redis | Out-Null
 if($LASTEXITCODE -ne 0){throw 'Stack restart failed.'}
 $connection=Open-Sql $info.ConnectionString
 try{$command=$connection.CreateCommand();$command.CommandText='SELECT Id FROM dbo.Marker';if($command.ExecuteScalar() -ne 42){throw 'SQL persistence failed.'}}finally{$connection.Dispose()}
 & docker compose -f $compose exec -T redis redis-cli SET "pizza:smoke:$suffix" $suffix | Out-Null
 & docker compose -f $compose restart redis | Out-Null
 $marker=& docker compose -f $compose exec -T redis redis-cli GET "pizza:smoke:$suffix"
 if($marker.Trim() -ne $suffix){throw 'Redis AOF persistence failed.'}
 & docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --create --topic $topic --partitions 1 --replication-factor 1 | Out-Null
 $suffix | & docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server kafka:9092 --topic $topic
 $received=& docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server kafka:9092 --topic $topic --from-beginning --max-messages 1 --timeout-ms 10000
 if($received -notcontains $suffix){throw 'Kafka publish/consume failed.'}
 Write-Output 'SQL restart persistence, Redis AOF restart persistence, Kafka publish/consume: PASS.'
}finally{
 $info['Initial Catalog']='master';$connection=Open-Sql $info.ConnectionString
 try{if(-not $database.StartsWith('PizzaERP_InfrastructureTest_')){throw 'Unexpected test database.'};$command=$connection.CreateCommand();$command.CommandText="ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [$database]";[void]$command.ExecuteNonQuery()}finally{$connection.Dispose()}
 & docker compose -f $compose exec -T redis redis-cli DEL "pizza:smoke:$suffix" | Out-Null
 & docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --delete --topic $topic | Out-Null
}
