param([string]$ManagementUrl = 'http://localhost:15672')
$ErrorActionPreference = 'Stop'
foreach ($name in @('RABBITMQ_ADMIN_USER','RABBITMQ_ADMIN_PASSWORD','RABBITMQ_DISPATCHER_PASSWORD','RABBITMQ_WORKER_PASSWORD','RABBITMQ_RESULT_PASSWORD')) {
    if (-not [Environment]::GetEnvironmentVariable($name)) { throw "Set environment variable $name." }
}
$bytes = [Text.Encoding]::UTF8.GetBytes($env:RABBITMQ_ADMIN_USER + ':' + $env:RABBITMQ_ADMIN_PASSWORD)
$headers = @{ Authorization = 'Basic ' + [Convert]::ToBase64String($bytes) }
function Put-Resource([string]$Path, $Body) {
    Invoke-RestMethod -Method Put -Uri ($ManagementUrl + '/api/' + $Path) -Headers $headers -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 10) | Out-Null
}
Put-Resource 'vhosts/pizzaerp' @{}
Put-Resource 'exchanges/pizzaerp/sample.events' @{type='direct';durable=$true;auto_delete=$false;arguments=@{}}
Put-Resource 'exchanges/pizzaerp/sample.dlx' @{type='topic';durable=$true;auto_delete=$false;arguments=@{}}
foreach ($key in @('requested','completed')) {
    Put-Resource ('queues/pizzaerp/sample.' + $key) @{durable=$true;auto_delete=$false;arguments=@{'x-queue-type'='quorum';'x-dead-letter-exchange'='sample.dlx';'x-dead-letter-routing-key'=$key;'x-max-length'=10000;'x-overflow'='reject-publish'}}
    Invoke-RestMethod -Method Post -Uri ($ManagementUrl + '/api/bindings/pizzaerp/e/sample.events/q/sample.' + $key) -Headers $headers -ContentType 'application/json' -Body (@{routing_key=$key;arguments=@{}} | ConvertTo-Json) | Out-Null
}
Put-Resource 'queues/pizzaerp/sample.dead-letter' @{durable=$true;auto_delete=$false;arguments=@{'x-queue-type'='quorum'}}
Invoke-RestMethod -Method Post -Uri ($ManagementUrl + '/api/bindings/pizzaerp/e/sample.dlx/q/sample.dead-letter') -Headers $headers -ContentType 'application/json' -Body (@{routing_key='#';arguments=@{}} | ConvertTo-Json) | Out-Null
foreach ($role in @('dispatcher','worker','result')) {
    Put-Resource ('users/sample-' + $role) @{password=[Environment]::GetEnvironmentVariable('RABBITMQ_' + $role.ToUpperInvariant() + '_PASSWORD');tags=''}
    $read = if ($role -eq 'worker') { '^sample\.requested$' } elseif ($role -eq 'result') { '^sample\.completed$' } else { '^$' }
    $write = if ($role -eq 'dispatcher') { '^sample\.events$' } else { '^$' }
    Put-Resource ('permissions/pizzaerp/sample-' + $role) @{configure='^$';write=$write;read=$read}
}
Write-Output 'Provisioned pizzaerp vhost, durable queues and least-privilege service users.'
