[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$compose=Join-Path (Split-Path $PSScriptRoot -Parent) 'deploy/messaging/compose.acl.yaml'
function Kafka([string]$Script,[string[]]$Arguments) {
 $ErrorActionPreference='Continue' # Windows PowerShell wraps native stderr as ErrorRecord even on exit 0.
 $result=& docker compose -f $compose exec -T kafka "/opt/kafka/bin/$Script" @Arguments 2>&1
 if($LASTEXITCODE -ne 0){throw ($result -join "`n")}
 return $result
}
try {
 & docker compose -f $compose up -d --wait --wait-timeout 180
 if($LASTEXITCODE -ne 0){throw 'ACL broker failed to start'}
 foreach($topic in @('pizza.catalog.events.v1','pizza.payment.events.v1')) {
  Kafka 'kafka-topics.sh' @('--bootstrap-server','kafka:9092','--command-config','/clients/admin.properties','--create','--topic',$topic,'--partitions','3','--replication-factor','1') | Out-Null
 }
 Kafka 'kafka-acls.sh' @('--bootstrap-server','kafka:9092','--command-config','/clients/admin.properties','--add','--allow-principal','User:catalog','--operation','Write','--operation','Describe','--topic','pizza.catalog.events.v1') | Out-Null
 Kafka 'kafka-acls.sh' @('--bootstrap-server','kafka:9092','--command-config','/clients/admin.properties','--add','--allow-principal','User:reader','--operation','Read','--operation','Describe','--topic','pizza.catalog.events.v1') | Out-Null
 Kafka 'kafka-acls.sh' @('--bootstrap-server','kafka:9092','--command-config','/clients/admin.properties','--add','--allow-principal','User:reader','--operation','Read','--group','pizza.lab.reader.v1') | Out-Null
 'acl-positive' | & docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server kafka:9092 --producer.config /clients/catalog.properties --producer-property enable.idempotence=false --topic pizza.catalog.events.v1
 if($LASTEXITCODE -ne 0){throw 'Allowed catalog publish failed'}
 $received=Kafka 'kafka-console-consumer.sh' @('--bootstrap-server','kafka:9092','--consumer.config','/clients/reader.properties','--group','pizza.lab.reader.v1','--topic','pizza.catalog.events.v1','--from-beginning','--max-messages','1','--timeout-ms','15000')
 if(($received -join "`n") -notmatch 'acl-positive'){throw 'Allowed read did not receive evidence'}
 # Some console producer releases log delivery errors yet return exit 0: assert broker error text.
 $ErrorActionPreference='Continue'
 $denied='acl-negative' | & docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server kafka:9092 --producer.config /clients/catalog.properties --producer-property enable.idempotence=false --topic pizza.payment.events.v1 2>&1
 if(($denied -join "`n") -notmatch 'TopicAuthorizationException|TOPIC_AUTHORIZATION_FAILED'){throw 'Cross-owner write was not denied'}
 $deniedRead=& docker compose -f $compose exec -T kafka /opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server kafka:9092 --consumer.config /clients/catalog.properties --group pizza.lab.denied.v1 --topic pizza.catalog.events.v1 --from-beginning --max-messages 1 --timeout-ms 10000 2>&1
 if(($deniedRead -join "`n") -notmatch 'GroupAuthorizationException|TopicAuthorizationException|AUTHORIZATION_FAILED'){throw 'Unauthorized read was not denied'}
 $ErrorActionPreference='Stop'
 Write-Output 'PASS: Catalog write/reader consume allowed; cross-owner write and unauthorized read denied.'
}
finally {
 & docker compose -f $compose down
 if($LASTEXITCODE -ne 0){Write-Warning 'ACL fixture cleanup failed; inspect only pizzaerp-messaging-acl containers.'}
}
