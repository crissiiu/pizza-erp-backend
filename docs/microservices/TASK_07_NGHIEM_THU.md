# Task 07 — Messaging bền vững và cách tự nghiệm thu

Ngày triển khai: 25/12/2026. Nhánh: `feat/task-07-reliable-messaging`.

## 1. Thay đổi và giới hạn

Outbox lưu cùng transaction nghiệp vụ, có claim/lease/ack và DeliverySequence. Một event chưa sent sẽ chặn claim event sau cùng topic/key. Key khác vẫn có thể được claim. Lease 60 giây; Kafka producer dùng idempotence, ACK All và timeout mặc định 15 giây.

Inbox khóa theo consumer + tenant + messageId; effect và reply Outbox cùng transaction. TenantId từ envelope được đặt vào SESSION_CONTEXT trước khi handler chạy. Consumer chỉ commit offset sau DB hoặc parking commit. Lỗi permanent (InvalidDataException) được parking ngay; lỗi khác retry tối đa 5 lần mặc định với backoff/jitter rồi parking. Trong lúc retry, consumer pause assignment và tiếp tục polling.

Quarantine là parking/DLQ SQL bền vững, giữ group/topic/partition/offset/key/envelope/reason/attempts. Parking thất bại thì offset không được commit; supervisor cần restart worker. Cảnh báo gồm log, counter `pizza.messaging.parked` và Prometheus rule. Rule chưa gửi thông báo đến email/Slack.

Replay lưu audit và Outbox cùng transaction; RequestId chống tạo replay trùng. Không đổi tenant/topic/key/payload/MessageId; không xóa Inbox. DatabasePrincipal được SQL ghi bằng ORIGINAL_LOGIN(); Actor là thông tin operator bổ sung. Cần tài khoản operator riêng, không cung cấp replay qua endpoint công khai. Audit chưa phải kho bất biến chống DBA chỉnh sửa.

Catalog có dispatcher riêng, đặt tenant context cho từng tenant trong allowlist, giữ RLS. MessageId bằng Id Catalog.Outbox, không đổi khi restart. Mặc định dispatcher tắt; không tự chạy migration khi host khởi động.

## 2. Hợp đồng, topic và ordering

Schema ở `contracts/events`, topology ở `contracts/topics.v1.json`. Topic: `pizza.<owner>.events.v1` hoặc `pizza.<owner>.commands.v1`. Group: `pizza.<environment>.<consumer-owner>.<role>.v1`. Replica cùng role chia sẻ group; projection khác dùng group khác. Key: tenant GUID dạng N + dấu `:` + aggregate GUID dạng N.

Local: 3 partition, replication 1. Production đề xuất replication 3, min ISR 2, ACK All. Bootstrap topic mới đặt retention 7 ngày, cleanup delete. Không tăng partition tùy tiện vì có thể đổi ánh xạ key và ordering. Không có job tự xóa Outbox/Inbox/parking/audit; Inbox phải được giữ lâu hơn cửa sổ retention và replay. Retention hết khi consumer chưa xử lý kịp vẫn có thể làm mất dữ liệu; phải theo dõi lag.

Catalog giữ productId int trong payload. Wire aggregateId: productId 10 thành `00000000-0000-0000-0000-00000000000a`. Tenant nằm trong key. Envelope AggregateVersion dùng DeliverySequence tăng có thể có khoảng trống, không phải RowVersion SQL. Product/recipe version vẫn ở payload. Type hiện tại: ProductPublished.v1, PriceChanged.v1, RecipePublished.v1.

Envelope validation kiểm schemaVersion 1, GUID, version, payload object và key. Handler có thể cấu hình allowlist SupportedTypes; handler vẫn phải kiểm payload theo schema tương ứng trước khi cập nhật nghiệp vụ. Compatibility gate bảo thủ: thêm property tùy chọn được chấp nhận; thay rule/type/const/oneOf hoặc thêm required cần version mới. Đây là quy ước additive của dự án, không phải bộ suy luận JSON Schema đầy đủ.

At-least-once cho phép duplicate, kể cả bản cũ đến sau bản mới khi producer cũ sống quá lease. Claim ordering không phải fencing phân tán. Projection phải tự chặn version cũ trong business transaction. Sau parking, partition có thể tiếp tục; replay không tự khôi phục lịch sử có thứ tự. Command cần thứ tự tuyệt đối phải dừng luồng liên quan và hòa giải nghiệp vụ trước replay; không chỉ so sánh version rồi bỏ command.

## 3. Chuẩn bị lab của bạn

Mở PowerShell tại repo. Cần SQL cho phép tạo DB lab, Kafka Compose localhost:19092 và runtime .NET/ASP.NET Core 8. Lab không gọi API nghiệp vụ và không ghi PizzaERP_DB.

```powershell
Set-Location E:\workspace\dotnet\github.com\crissiiu\pizza-erp-backend
dotnet build tools/PizzaERP.Messaging.Lab
$lab = '.\tools\PizzaERP.Messaging.Lab\bin\Debug\net8.0\PizzaERP.Messaging.Lab.dll'
$runtime = (Get-Command dotnet).Source
if (Test-Path '.\.local\dotnet8\dotnet.exe') {
    $runtime = (Resolve-Path '.\.local\dotnet8\dotnet.exe').Path
}
$db = 'PizzaERP_MessagingLab_Manual_' + (Get-Date -Format yyyyMMddHHmmss)
$topic = 'pizza.lab.' + $db.ToLowerInvariant()
$group = $topic + '.effects.v1'
$env:PIZZA_TEST_KAFKA = 'localhost:19092'
& $runtime $lab init --database $db
```

SQL mặc định: `Server=localhost;Integrated Security=true;TrustServerCertificate=true`. Nếu dùng SQL khác, đặt PIZZA_LAB_SQL trong môi trường riêng, không đưa mật khẩu vào Git. CLI chỉ nhận tên DB bắt đầu PizzaERP_MessagingLab_. Nếu init lỗi, dừng tại đây, không đổi sang DB nghiệp vụ để thử.

Trong phiên triển khai này, runtime 8.0.34 đã được đặt riêng trong `.local/dotnet8` vì host hệ thống không có runtime 8. Thư mục này không được commit. Trên máy mới cần cài runtime .NET/ASP.NET Core 8 hoặc dùng môi trường Docker .NET 8; không đổi target hay roll-forward sang .NET 10 để che việc thiếu runtime.

Mở SSMS, kết nối cùng SQL, chọn đúng DB `$db` trong dropdown. Giữ cửa sổ query này và chạy lại sau mỗi thao tác:

```sql
SELECT DB_NAME() AS DatabaseUnderTest; -- phải là PizzaERP_MessagingLab_...
SELECT DeliverySequence,Id,Topic,MessageKey,SentAt,LeaseOwner,LeaseUntil,Attempts,Envelope
FROM Messaging.Outbox ORDER BY DeliverySequence;
SELECT * FROM Messaging.Inbox;
SELECT * FROM dbo.LabEffects ORDER BY AppliedAt;
SELECT * FROM Messaging.Quarantine ORDER BY CreatedAt;
SELECT * FROM Messaging.ReplayAudit ORDER BY RequestedAt;
```

Có thể đối chiếu thêm `& $runtime $lab inspect --database $db`; SSMS là cách quan sát độc lập với CLI.

## 4. Tự kiểm duplicate

Chưa chạy dispatcher/consumer. Enqueue hai Outbox rows cùng MessageId:

```powershell
& $runtime $lab enqueue --database $db --copies 2
```

SSMS phải thấy 2 Outbox, chưa có Inbox/effect. Mở PowerShell thứ hai, gán lại `$runtime`, `$lab`, `$db` đúng giá trị rồi chạy dispatcher. Cửa sổ thứ ba cũng gán ba biến này, chạy consumer:

```powershell
# Cửa sổ thứ hai
& $runtime $lab dispatch --database $db
# Cửa sổ thứ ba
& $runtime $lab consume --database $db
```

Sau vài giây: **2 Outbox có SentAt, nhưng chỉ 1 Inbox và 1 LabEffects**. Nếu effects là 2 hoặc worker liên tục lỗi duplicate key SQL, chống trùng đang sai. Dừng hai worker bằng Ctrl+C trước tình huống tiếp theo.

Quan sát Kafka độc lập trong cửa sổ thứ tư, gán `$topic`/`$group` đúng giá trị:

```powershell
docker exec pizzaerp-microservices-kafka-1 /opt/kafka/bin/kafka-console-consumer.sh --bootstrap-server kafka:9092 --topic $topic --from-beginning --max-messages 2 --timeout-ms 15000 --property print.key=true --property print.partition=true --property print.offset=true
docker exec pizzaerp-microservices-kafka-1 /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:9092 --group $group --describe
```

Hai record phải cùng MessageId/key/partition. Lag bằng 0 ở partition có dữ liệu. Partition rỗng có CURRENT-OFFSET `-`, LOG-END-OFFSET `0`, LAG `-` là bình thường.

## 5. Tự làm crash sau publish, trước SentAt

Dùng DB lab mới: đổi `$db`, tính lại `$topic`/`$group`, chạy init như mục 3.

```powershell
& $runtime $lab enqueue --database $db
& $runtime $lab dispatch --database $db --crash after-publish
$LASTEXITCODE # phải là 77
```

Kafka đã có event; SQL Outbox vẫn SentAt NULL, LeaseUntil có giá trị. Nếu SentAt đã có thì checkpoint đặt sai. Chạy dispatcher và consumer bình thường ở hai cửa sổ khác. **Đợi lease 60 giây thật hết hạn, không sửa timestamp bằng SQL.** Cuối cùng có thể thấy hai Kafka deliveries cùng MessageId nhưng một effect/Inbox và Outbox có SentAt.

## 6. Tự làm crash sau DB commit, trước offset

Dùng DB lab mới, init, enqueue một message và chạy dispatcher bình thường. Chưa chạy consumer thường.

```powershell
& $runtime $lab consume --database $db --crash after-db
$LASTEXITCODE # phải là 78
```

SSMS phải có 1 effect và 1 Inbox. Dùng lệnh consumer-groups ở mục 4 để thấy record chưa được commit offset. Chạy lại consume bình thường. Kafka giao lại; lag cuối cùng về 0 nhưng effect/Inbox vẫn 1. Nếu effect tăng, transaction/Inbox sai. Checkpoint chỉ nối trong Lab/test, không đăng ký trong production.

## 7. Tự kiểm parking và replay có audit

Dùng DB lab mới, init, enqueue poison, chạy dispatcher và consumer bình thường ở hai cửa sổ riêng:

```powershell
& $runtime $lab enqueue --database $db --poison true
```

SSMS phải có 1 Quarantine, reason permanent-handler-error, đúng source key/topic/partition/offset; **0 effect, 0 Inbox**. Kafka offset được commit sau parking. Giữ nguyên row gốc. Dừng consumer, khởi động lại với giả lập nguyên nhân đã sửa:

```powershell
& $runtime $lab consume --database $db --accept-poison true
```

Ở cửa sổ khác, lấy PartitionId/OffsetId từ SSMS. Các số 0/0 dưới đây phải thay bằng số thực tế:

```powershell
$request = [Guid]::NewGuid().ToString()
& $runtime $lab replay --database $db --request $request --partition 0 --offset 0 --reason 'Da kiem tra va sua nguyen nhan poison'
# Chạy lại nguyên lệnh với cùng request: phải trả cùng OutboxId
& $runtime $lab replay --database $db --request $request --partition 0 --offset 0 --reason 'Da kiem tra va sua nguyen nhan poison'
```

Dispatcher gửi replay. SSMS phải có **1 ReplayAudit, 1 effect, 1 Inbox**; Quarantine gốc còn nguyên. Hai lần gọi cùng request chỉ tạo một replay Outbox. Audit giữ Actor, DatabasePrincipal, lý do, RequestId, MessageId và OutboxId. RequestId cũ với lý do khác phải bị từ chối.

Malformed JSON/key sai không được replay: sửa producer, phát event mới qua quy trình nghiệp vụ và giữ nguồn lỗi để đối chiếu. Replay về topic nguồn nên group khác có thể nhận lại; mọi group cần Inbox. Không xóa Inbox, sửa dữ liệu parking hoặc reset cả group để ép chạy lại.

## 8. Tự kiểm ordering, schema và quyền

Ordering: lab mới, enqueue `--version 1`, sau đó `--version 2` cùng key. Chạy một dispatcher `--crash after-publish`, rồi hai dispatcher thường. Trong lease 60 giây của version 1, version 2 không được claim (Attempts vẫn 0). Sau khi version 1 được ACK, version 2 mới được gửi. Kafka có thể có duplicate version 1; đây không phải cam kết fencing khi process cũ treo quá lease.

```powershell
python tools/Test-MessageContracts.py --base-ref main --self-test
.\tools\Test-MessagingAcl.ps1
```

Compatibility self-test phải từ chối 4 breaking fixtures. Bạn có thể đổi tạm schemaVersion.const từ 1 thành 2 trong schema v1: gate phải fail; khôi phục ngay sau thử. CI dùng base SHA của PR/push, không dùng snapshot sửa cùng PR. Breaking change cần schema version mới và migration consumer trước producer.

ACL script phải báo: Catalog publish và reader consume được phép, ghi sang Payment và đọc không có quyền bị từ chối. Fixture dùng broker riêng, credentials công khai chỉ dành cho lab; tự dừng/xóa container/network pizzaerp-messaging-acl. SASL_PLAINTEXT local không chứng minh TLS/HA production.

Tự động lặp lại hai crash process thật, chờ lease thật, kiểm SQL và Kafka offset độc lập:

```powershell
.\tools\Test-MessagingProcessCrash.ps1
```

Script dùng Windows PowerShell, SQL local và container Kafka hiện có. Nó tự dừng đúng hai worker, drop đúng DB/topic ngẫu nhiên vừa tạo. Log ở `.local/task07-<suffix>-*.log`. Script tự chọn runtime riêng nếu có `.local/dotnet8/dotnet.exe`. Cách thủ công ở mục 4–8 giữ bằng chứng để bạn kiểm từng bước.

## 9. Bật Catalog dispatcher trên môi trường riêng

Chỉ sau khi review/apply schema trên DB Catalog riêng. DB Catalog cũ cần `003_Dispatch.sql`; tạo DB mới qua CatalogSchema đã bao gồm migration này. Messaging store chung có script `src/BuildingBlocks/PizzaERP.Messaging.Kafka/Database/001_Messaging.sql`, không dùng để thay Catalog.Outbox. Không có migration tự chạy khi host startup.

```powershell
$env:Catalog__DispatchEnabled = 'true'
$env:Catalog__DispatchTenants__0 = '<tenant-guid-da-xac-nhan>'
$env:Kafka__BootstrapServers = 'localhost:19092'
# Giữ ConnectionStrings__Catalog và Authentication của môi trường riêng đã thiết lập.
dotnet run --project src/Services/Catalog/PizzaERP.Catalog.Api
```

Thay GUID placeholder bằng tenant thực đã xác nhận. Không bật trên DB đang dùng để thử lab. Runtime chỉ cần SELECT/UPDATE Catalog.Outbox, không dùng quyền DDL/db_owner để dispatch. Kafka ProducerConfig hỗ trợ bind SecurityProtocol/SaslMechanism và credentials/certificates qua cấu hình/secret store.

Dùng Postman tạo/sửa product theo API Task 06. Đặt tenant session trong SSMS rồi đối chiếu Kafka topic pizza.catalog.events.v1:

```sql
EXEC sys.sp_set_session_context @key=N'TenantId',@value='<tenant-guid>';
SELECT DeliverySequence,EventType,AggregateId,Id,SentAt,Attempts
FROM Catalog.Outbox ORDER BY DeliverySequence;
```

MessageId phải bằng Id Outbox, payload đúng productId, key chứa tenant đã chọn. Tenant ngoài allowlist phải còn pending. API rollback không được để lại event mới. Envelope AggregateVersion tăng theo sequence, không đối chiếu bằng RowVersion binary.

## 10. Vận hành, rollback và bằng chứng

Prometheus rules tại deploy/observability/messaging-alerts.yaml đã được mount vào Compose. Host cần OTEL_EXPORTER_OTLP_ENDPOINT để collector nhận metrics. PizzaMessagingParked yêu cầu operator tra Quarantine/logs; PizzaMessagingFailures báo lỗi lặp lại. Không có metric sample không có nghĩa hệ thống khỏe. Chưa có exporter SQL backlog riêng; dùng SQL/Kafka theo dõi pending/lag. Rule chưa được triển khai lên production hoặc nối hệ thống gửi cảnh báo.

Khi có cảnh báo: ghi group/topic/partition/offset; kiểm reason/attempts/envelope, schema, SQL/Kafka và log; sửa nguyên nhân; xác nhận ảnh hưởng ordering/nghiệp vụ; replay với RequestId và lý do; kiểm audit/effect/offset. Replay không thay compensation hoặc version guard của từng context.

Rollback: tắt Catalog:DispatchEnabled, dừng worker mới, giữ additive columns/indexes và pending/audit/inbox. Không quay về dispatcher cũ khi còn cần ordering mới. Không đánh dấu pending thành sent để giảm backlog. Trước upgrade DB cũ, dừng writers/dispatchers, drain hoặc reconcile pending: thêm IDENTITY vào rows cũ không phục hồi thứ tự lịch sử. Nếu còn pending cũ phải backfill sequence có kiểm duyệt. Không có cutover/backup DB thật trong phiên này.

Dọn lab thủ công: Ctrl+C đúng worker, lưu bằng chứng, xác nhận tên DB/topic có tiền tố lab, drop đúng DB qua SSMS và xóa đúng topic bằng kafka-topics.sh --delete. Không dùng compose down -v hoặc xóa DB nghiệp vụ để dọn lab.

Bằng chứng local chi tiết tại TIEN_DO.md: Messaging 11/11; Extraction regression 10 đạt, 2 skip (SQL-login và frontend/BFF opt-in chưa bật); crash process thật và ACL fixture đạt. Snapshot chỉ gồm staged files cũng qua Messaging 11/11, Catalog 2/2 và lab build trên runtime 8 riêng. Payment 12/12, Inventory 6/6; promtool xác nhận 2 alert rules hợp lệ. Test DB/topic, snapshot và worker đã được dọn; runtime riêng giữ lại cho bạn dùng.

CI tại .github/workflows/messaging.yml chạy compatibility gate, SQL/Kafka Messaging và Catalog atomic Outbox/dispatcher. Workflow đã chuẩn bị, chưa chạy GitHub trong phiên này. Test sources/workflow được add rõ ràng vì ignore rules loại tests/.github; không dựa vào file local bị bỏ qua.

Chưa xác minh staging/production TLS, replication/HA, SLO hoặc rebalance tải dài hạn. Cần nghiệm thu các phần này trên môi trường thật trước khi coi production-ready.
