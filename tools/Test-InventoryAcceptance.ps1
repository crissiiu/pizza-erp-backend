$ErrorActionPreference='Stop'
$p=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$dotnet=if(Test-Path -LiteralPath "$p\.local\dotnet8\dotnet.exe"){"$p\.local\dotnet8\dotnet.exe"}else{(Get-Command dotnet -ErrorAction Stop).Source}
$null=New-Item -ItemType Directory -Path "$p\.local" -Force
$lab="$p\tools\PizzaERP.Inventory.Lab\bin\Debug\net8.0\PizzaERP.Inventory.Lab.dll"
$api="$p\src\Services\Inventory\PizzaERP.Inventory.Api\bin\Debug\net8.0\PizzaERP.Inventory.Api.dll"
$worker="$p\src\Services\Inventory\PizzaERP.Inventory.Worker\bin\Debug\net8.0\PizzaERP.Inventory.Worker.dll"
$database='PizzaERP_InventoryLab_'+[Guid]::NewGuid().ToString('N')
$tenant=[Guid]::NewGuid().ToString();$store=[Guid]::NewGuid().ToString();$recipe=[Guid]::NewGuid().ToString();$order=[Guid]::NewGuid().ToString()
$started=@();$created=$false
$envNames=@('ConnectionStrings__Inventory','Inventory__ExpectedDatabase','Inventory__InternalHttpEnabled','Authentication__Authority','Authentication__AllowHttpDevelopment','ASPNETCORE_ENVIRONMENT','ASPNETCORE_URLS','Inventory__Expiry__PollMilliseconds')
$saved=@{};foreach($name in $envNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
foreach($port in @(5495,5496)){$listener=[System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback,$port);try{$listener.Start()}finally{$listener.Stop()}}
try {
 & $dotnet $lab init --database $database
 if($LASTEXITCODE -ne 0){throw 'Lab init failed'};$created=$true
 & $dotnet $lab seed --database $database --tenant $tenant --store $store --recipe $recipe
 if($LASTEXITCODE -ne 0){throw 'Lab seed failed'}
 $authorityProcess=Start-Process -FilePath $dotnet -ArgumentList @($lab,'authority') -WindowStyle Hidden -PassThru -RedirectStandardOutput "$p\.local\task09-authority.log" -RedirectStandardError "$p\.local\task09-authority.err";$started+=@{Process=$authorityProcess;Dll=$lab}
 $baseConnection=if($env:PIZZA_LAB_SQL){$env:PIZZA_LAB_SQL}else{'Server=localhost;Integrated Security=true;TrustServerCertificate=true'}
 $connectionBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder(($baseConnection -replace '(?i)Trust Server Certificate','TrustServerCertificate'))
 $connectionBuilder['Initial Catalog']=$database
 $env:ConnectionStrings__Inventory=$connectionBuilder.ConnectionString
 $env:Inventory__ExpectedDatabase=$database;$env:Inventory__InternalHttpEnabled='true';$env:Authentication__Authority='http://127.0.0.1:5495';$env:Authentication__AllowHttpDevelopment='true';$env:ASPNETCORE_ENVIRONMENT='Development';$env:ASPNETCORE_URLS='http://127.0.0.1:5496'
 $apiProcess=Start-Process -FilePath $dotnet -ArgumentList @($api) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$p\.local\task09-api.log" -RedirectStandardError "$p\.local\task09-api.err";$started+=@{Process=$apiProcess;Dll=$api}
 $limit=[DateTimeOffset]::UtcNow.AddSeconds(20)
 do {try{$token=(Invoke-RestMethod "http://127.0.0.1:5495/token?tenant=$tenant" -TimeoutSec 2).access_token;$ready=Invoke-WebRequest 'http://127.0.0.1:5496/health/ready' -UseBasicParsing -TimeoutSec 2;break}catch{if([DateTimeOffset]::UtcNow -gt $limit){throw};Start-Sleep -Milliseconds 200}} while($true)
 $headers=@{Host='domino.localhost';Authorization="Bearer $token"};$base="http://127.0.0.1:5496/api/inventory/stores/$store"
 $before=Invoke-RestMethod "$base/stock" -Headers $headers
 $expires=[DateTimeOffset]::UtcNow.AddMinutes(10).ToString('o')
 $body=@{storeId=$store;orderId=$order;expiresAt=$expires;lines=@(@{variantId=1;recipeVersion=$recipe;quantity=3})}|ConvertTo-Json -Depth 6
 $held=Invoke-RestMethod "$base/reservations" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
 $repeat=Invoke-RestMethod "$base/reservations" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
 $null=Invoke-RestMethod "$base/reservations/$order/commit" -Headers $headers -Method Post
 $afterCommit=Invoke-RestMethod "$base/stock" -Headers $headers
 $shortOrder=[Guid]::NewGuid().ToString();$body=@{storeId=$store;orderId=$shortOrder;expiresAt=[DateTimeOffset]::UtcNow.AddSeconds(2).ToString('o');lines=@(@{variantId=1;recipeVersion=$recipe;quantity=1})}|ConvertTo-Json -Depth 6
 $null=Invoke-RestMethod "$base/reservations" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
 Start-Sleep -Seconds 3
 $env:Inventory__Expiry__PollMilliseconds='100'
 $workerProcess=Start-Process -FilePath $dotnet -ArgumentList @($worker) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$p\.local\task09-worker.log" -RedirectStandardError "$p\.local\task09-worker.err";$started+=@{Process=$workerProcess;Dll=$worker}
 $limit=[DateTimeOffset]::UtcNow.AddSeconds(15)
 do {$expired=Invoke-RestMethod "$base/reservations/$shortOrder" -Headers $headers;if($expired.data.status -eq 'Expired'){break};if([DateTimeOffset]::UtcNow -gt $limit){throw 'Expiry worker did not finish'};Start-Sleep -Milliseconds 100}while($true)
 $stock=Invoke-RestMethod "$base/stock" -Headers $headers;$ledger=Invoke-RestMethod "$base/ledger" -Headers $headers
 if($stock.data[0].onHand -ne 94 -or $stock.data[0].reserved -ne 0){throw 'Unexpected stock balance'}
 $evidence=@{readiness=$ready.StatusCode;initialOnHand=$before.data[0].onHand;reservation=$held.data.status;retry=$repeat.data.status;afterCommit=$afterCommit.data[0].onHand;expired=$expired.data.status;finalOnHand=$stock.data[0].onHand;finalReserved=$stock.data[0].reserved;ledgerRows=$ledger.data.Count;database=$database}
 $evidence|ConvertTo-Json|Set-Content -LiteralPath "$p\.local\task09-manual-evidence.json" -Encoding UTF8
 $evidence|ConvertTo-Json
} finally {
 foreach($entry in $started){$process=$entry.Process;if(-not $process.HasExited){$live=Get-CimInstance Win32_Process -Filter "ProcessId=$($process.Id)";if($live.CommandLine.Contains($entry.Dll)){Stop-Process -Id $process.Id -Force;$process.WaitForExit()}}}
 foreach($name in $envNames){[Environment]::SetEnvironmentVariable($name,$saved[$name],'Process')}
 if($created){& $dotnet $lab drop --database $database;if($LASTEXITCODE -ne 0){throw 'Lab cleanup failed'}}
}
