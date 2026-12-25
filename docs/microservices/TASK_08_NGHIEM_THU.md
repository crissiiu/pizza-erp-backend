# Task 08 — Store, projection và cách tự nghiệm thu

Nhánh: `feat/task-08-store-context`. Runtime .NET 8. Đây là hướng dẫn thao tác để bạn tự quan sát HTTP, SQL và Kafka; không cần tin vào kết quả unit test.

## 1. Phạm vi và quy tắc đã triển khai

- Store sở hữu DB/API chi nhánh, timezone, lịch hoạt động, capabilities và công tắc nhận đơn. Chi nhánh mới luôn đóng. Một khoảng giờ/ngày, hỗ trợ qua đêm; ngày không khai báo là ngày nghỉ. Giờ đóng là cận loại trừ. `00:00–23:59` không có nghĩa mở 24 giờ: phút cuối ngày đóng.
- `TenantId` là GUID tenant, `Id` là GUID chi nhánh, `StoreNumber` là số chi nhánh tương thích claim `store` của Identity. Không dùng TenantId thay StoreId. Import giữ nguyên số cũ; không tự cấp số mới cho chi nhánh đã có membership.
- JWT phải đúng issuer/audience `pizza-store`, scope `store`, tenant host và permission. `store.read` chỉ đọc, `store.write` ghi; quyền cũ `tenant.stores` được chấp nhận để tương thích. `all_stores=true` cho mọi chi nhánh trong **tenant của token**, không phải mọi tenant. Chỉ người có all_stores mới tạo chi nhánh.
- PUT yêu cầu `If-Match: "<version>"`. Thiếu: 428; sai định dạng: 400; version cũ: 412. Hai cập nhật cùng version chỉ một thành công. Gửi lại đúng trạng thái hiện tại không tăng version và không phát event mới.
- Thay đổi và Outbox commit cùng transaction. Events `StoreUpdated.v1`, `StoreOpened.v1`, `StoreClosed.v1` mang full snapshot. Topic `pizza.store.events.v1`; key `tenant:N:store:N`.
- Ordering có DB projection riêng, Inbox cùng transaction cập nhật projection, chỉ commit Kafka offset sau transaction. Event version cũ bị bỏ qua; cùng version khác state bị parking; cùng version/snapshot chỉ gia hạn khi timestamp nguồn mới hơn. Timestamp tương lai quá 5 giây bị parking. Không dùng thời điểm consumer nhận event làm freshness.
- Store worker xác nhận snapshot mỗi 20 giây (poll 5 giây, tối đa 100 chi nhánh/lượt). Heartbeat không đổi business version/ETag. Nhiều replica dùng khóa SQL chung với cập nhật. Nếu backlog lớn, cửa hàng có thể hết freshness và bị chặn nhận đơn; không hứa freshness khi quá tải.
- Admission dùng ngưỡng tối đa 60 giây, cho phép caller chọn ngắn hơn. Đúng mốc 60 giây là stale. Thiếu/stale projection chặn đơn mới. Khi Store API dừng nhưng Store worker còn chạy, nguồn xác nhận vẫn hoạt động; muốn kiểm outage nguồn phải dừng cả hai hoặc không gọi `verify` trong lab.
- Đóng cửa và admission serialize trên **projection local**. Nếu admission khóa trước, nó có thể được chấp nhận trước khi đóng được áp dụng. Nếu đóng áp dụng trước, admission bị từ chối. Event đóng còn trên Kafka chưa được consume thì projection có độ trễ; không cam kết đóng tức thì toàn hệ thống.

**Task 10 phải gọi `StoreProjection.CheckAdmissionAsync` bằng cùng connection/transaction lưu order, rồi commit order trước khi thả khóa.** Chưa có checkout/Saga thật; Ordering API vẫn readiness 503. Không gọi lab admission là E2E checkout.

## 2. Chuẩn bị lab độc lập

Cần .NET SDK đọc được solution, runtime .NET/ASP.NET Core 8, SQL cho phép tạo/drop DB lab và Kafka tại `localhost:19092`. Mở PowerShell:

```powershell
Set-Location E:\workspace\dotnet\github.com\crissiiu\pizza-erp-backend
dotnet build tools/PizzaERP.Store.Lab
dotnet build src/Services/Store/PizzaERP.Store.slnx
$lab = '.\tools\PizzaERP.Store.Lab\bin\Debug\net8.0\PizzaERP.Store.Lab.dll'
$db = 'PizzaERP_StoreLab_' + (Get-Date -Format yyyyMMddHHmmss)
$projection = 'PizzaERP_OrderingStoreLab_' + (Get-Date -Format yyyyMMddHHmmss)
$topic = 'pizza.lab.store.' + (Get-Date -Format yyyyMMddHHmmss)
$tenant = [guid]::NewGuid().ToString()
$otherTenant = [guid]::NewGuid().ToString()
dotnet $lab init --database $db --projection $projection
$db; $projection; $topic; $tenant; $otherTenant
```

Ghi lại năm giá trị này để dùng trong các terminal khác. Lab mặc định SQL `Server=localhost;Integrated Security=true;TrustServerCertificate=true`. Nếu dùng instance khác, đặt `PIZZA_LAB_SQL` trong từng terminal; không ghi mật khẩu vào Git. Nếu init lỗi, dừng tại đây; không thay bằng DB nghiệp vụ.

Terminal A: issuer thử nghiệm chỉ bind loopback, khóa RSA tạo trong RAM, token 5 phút:

```powershell
dotnet $lab authority
```

Issuer này cho phép chủ động chọn claims để kiểm quyền. **Chỉ dùng với DB lab và API lab**. Không cấu hình service đang dùng dữ liệu thật tin issuer này. Đây không phải đăng nhập Identity production; bài test OIDC thực riêng được nêu ở phần 8.

Terminal B: khởi động API lab (thay `$db` bằng tên đã ghi lại nếu terminal chưa có biến):

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Authentication__Authority = 'http://127.0.0.1:5490'
$env:Authentication__AllowHttpDevelopment = 'true'
$env:ConnectionStrings__Store = "Server=localhost;Integrated Security=true;TrustServerCertificate=true;Database=$db"
dotnet .\src\Services\Store\PizzaERP.Store.Api\bin\Debug\net8.0\PizzaERP.Store.Api.dll --urls http://127.0.0.1:5493
```

Trong Postman, dùng base URL `http://127.0.0.1:5493`, header **Host: domino.localhost** cho tất cả request API. Không dùng header X-Tenant-Id để cấp quyền. Có thể import collection đi kèm `postman/task08-store.postman_collection.json`.

## 3. Test API bằng Postman, đối chiếu SSMS

1. GET `http://127.0.0.1:5490/token?tenant=<tenant>` → lấy `access_token`; đặt Bearer Token cho các request API. Không chia sẻ token này.
2. GET `/health/ready` → 200. GET `/api/stores` không token → 401.
3. POST `/api/stores`, JSON:

```json
{
  "code": "LAB-A",
  "name": "Chi nhanh thu nghiem",
  "timeZoneId": "UTC",
  "hours": [
    {"day":0,"opens":"00:00:00","closes":"23:59:00"},
    {"day":1,"opens":"00:00:00","closes":"23:59:00"},
    {"day":2,"opens":"00:00:00","closes":"23:59:00"},
    {"day":3,"opens":"00:00:00","closes":"23:59:00"},
    {"day":4,"opens":"00:00:00","closes":"23:59:00"},
    {"day":5,"opens":"00:00:00","closes":"23:59:00"},
    {"day":6,"opens":"00:00:00","closes":"23:59:00"}
  ],
  "capabilities": ["delivery"]
}
```

Phải trả 201, ETag `"1"`, `data.isOpen=false`. Ghi lại `data.id` thành `$store` và `data.storeNumber` để thử quyền. POST trùng code → 409, không thêm Outbox. Timezone không hợp lệ → 400, không thêm dữ liệu.

4. GET `/api/stores/<store>/availability?capability=delivery` → `acceptsOrders=false`, reason `store_closed`.
5. PUT `/api/stores/<store>/status`, body `{"isOpen":true}`, header `If-Match: "1"` → 200, ETag `"2"`. Availability chuyển thành true nếu đang trong giờ UTC đã khai báo.
6. Gửi lại request với `If-Match: "1"` → 412. Xóa header → 428. Dùng `If-Match: *` → 400.
7. Dùng hai tab Postman gửi hai thay đổi khác nhau với cùng ETag hiện tại. Chỉ một được 200; còn lại 412. Đọc lại GET và SSMS để biết thay đổi nào thắng.
8. Dừng API bằng Ctrl+C, chạy lại cùng cấu hình: GET vẫn đọc được chi nhánh/version. Không có initialize tự động khi API khởi động.

SSMS: chọn **đúng DB `$db`**, chạy lại sau mỗi thao tác:

```sql
SELECT DB_NAME() AS DatabaseUnderTest;
SELECT TenantId,Id,StoreNumber,Code,Version,VerifiedAt,
       JSON_VALUE(Snapshot,'$.isOpen') AS IsOpen FROM Store.Branches;
SELECT DeliverySequence,MessageKey,SentAt,Attempts,
       JSON_VALUE(Envelope,'$.messageId') AS MessageId,
       JSON_VALUE(Envelope,'$.type') AS EventType,
       JSON_VALUE(Envelope,'$.aggregateVersion') AS Version,
       JSON_VALUE(Envelope,'$.payload.verifiedAt') AS SourceVerifiedAt
FROM Messaging.Outbox ORDER BY DeliverySequence;
```

## 4. Tự thử quyền, không chỉ xem status thành công

Tạo token mới ở issuer bằng các query dưới đây, thay Bearer Token trong Postman rồi đọc/sửa cùng `$store`:

| Claims thử | Kết quả cần thấy |
|---|---|
| `tenant=<otherTenant>` | GET/PUT chi nhánh tenant đầu → 404; DB không đổi |
| `tenant=<tenant>&allStores=false&stores=<số không được cấp>` | GET/PUT → 404; POST chi nhánh mới → 403 |
| `tenant=<tenant>&allStores=false&stores=<storeNumber>&permissions=store.read` | GET → 200; PUT → 403 |
| `tenant=<tenant>&audience=pizza-catalog` | API Store → 401 |
| `tenant=<tenant>&scope=catalog` | API Store → 403 |
| Token hợp lệ nhưng header Host đổi `other.localhost` | 401 |
| Bỏ token, thêm X-Tenant-Id/X-User-Id | 401 |

Trả 404 cho chi nhánh không thuộc phạm vi nhằm tránh tiết lộ sự tồn tại. Test không chỉ dựa vào status: truy vấn lại SQL để bảo đảm version/Outbox không đổi.

## 5. Tự kiểm tra Kafka/projection, event cũ và freshness

Terminal C (dùng đúng biến đã ghi):

```powershell
dotnet $lab dispatch --database $db --topic $topic
dotnet $lab consume --projection $projection --topic $topic
```

Consumer chạy đến Ctrl+C. Trong SSMS chọn DB `$projection`:

```sql
SELECT DB_NAME() AS DatabaseUnderTest;
SELECT TenantId,StoreId,Version,VerifiedAt,ReceivedAt,
       JSON_VALUE(Snapshot,'$.isOpen') AS IsOpen FROM Ordering.StoreProjection;
SELECT * FROM Messaging.Inbox;
SELECT * FROM Messaging.Quarantine;
```

Đối chiếu MessageId với source Outbox. Projection phải cùng tenant/store/version với nguồn, không phải chỉ có một row bất kỳ.

Terminal D:

```powershell
dotnet $lab admit --projection $projection --tenant $tenant --store $store
```

Nếu source vừa mở và mới xác nhận dưới 60 giây → `allowed=true`, `storeVersion` đúng version đã mở. Nếu đã quá 60 giây, xác nhận nguồn rồi dispatch:

```powershell
dotnet $lab verify --database $db
dotnet $lab dispatch --database $db --topic $topic
```

`verify` chỉ phát khi lần xác nhận trước cách ít nhất 20 giây. Heartbeat không đổi business version. Lab không tự chạy heartbeat, để bạn chủ động kiểm outage.

Các tình huống cần tự thử:

1. **Consumer dừng:** Ctrl+C terminal C, đổi trạng thái qua Postman, dispatch. Source Outbox đã SentAt nhưng projection chưa đổi. Bật consume lại → projection bắt kịp.
2. **Dispatcher chưa chạy:** đổi Store, chưa gọi dispatch → source DB/Outbox đã đổi, projection chưa đổi. Sau dispatch + consume mới đồng bộ.
3. **Duplicate:** ghi lại DeliverySequence của event mở. `dotnet $lab replay --database $db --topic $topic --sequence <số>` rồi dispatch → Inbox không thêm effect cho cùng MessageId.
4. **Event cũ:** đóng chi nhánh qua Postman bằng ETag mới nhất, dispatch, đợi projection đóng. Replay event mở cũ với `--new-id`, dispatch → Inbox có thể thêm MessageId nhưng projection vẫn đóng ở version mới. Việc “event đã consume” khác với “state bị ghi đè”.
5. **Freshness:** mở lại, verify/dispatch khi đến hạn, xác nhận admit=true. Dừng API, không gọi verify nữa, chờ hơn 60 giây từ `VerifiedAt`. Admit → `store_projection_stale`. Replay event mở cũ với `--new-id` không được gia hạn. Không sửa timestamp SQL để giả lập kết quả này.
6. **Không gọi Store mỗi request:** trong khoảng freshness, dừng API rồi admit vẫn có thể true. Sau freshness phải stale. Đây là đọc DB Ordering, không truy vấn DB Store.

## 6. Tự thử đóng cửa tranh chấp với bước admission

Đảm bảo projection đang mở và đủ mới. Terminal D:

```powershell
dotnet $lab admit --projection $projection --tenant $tenant --store $store --hold-seconds 20
```

Ngay khi thấy `Holding admission transaction`, ở Postman đóng Store, ở terminal khác dispatch. Source đóng thành công; consumer projection phải chờ khóa của admission. Sau 20 giây transaction thả khóa, projection mới áp dụng đóng. Admit tiếp phải `store_closed`.

Đổi thứ tự: đóng/dispatch, chờ SQL projection đã đóng, rồi admit → từ chối ngay. Đây là hai kết quả hợp lệ theo thứ tự transaction local; không tuyên bố đã test checkout/payment thật.

## 7. Khởi động service thật và chuẩn bị cutover

Schema không tự migrate khi host start. Tạo DB/login riêng trước, rồi chạy rõ ràng:

```powershell
# ConnectionStrings__Store và Store__ExpectedDatabase phải cùng DB PizzaERP_Store...
dotnet run --project src/Services/Store/PizzaERP.Store.Api --no-launch-profile -- --initialize-store
# ConnectionStrings__Ordering và Ordering__ExpectedDatabase phải cùng DB PizzaERP_Ordering...
dotnet run --project src/Services/Ordering/PizzaERP.Ordering.Worker -- --initialize-store-projection
```

Store worker cần `ConnectionStrings__Store`, `Kafka__BootstrapServers`. Ordering worker cần `ConnectionStrings__Ordering`, `Kafka__BootstrapServers`, `StoreProjection__Group=pizza.local.ordering.store.v1`. Topic production theo topology hiện có; group khác môi trường, cùng group giữa các replica cùng role. Các service khác cần projection thì có handler/DB/group riêng; Task 8 chỉ cài consumer thật tại Ordering, không giả vờ mọi service đã tích hợp.

Identity cần đăng ký lại BFF client (`--register-oidc-client`), BFF yêu cầu scope `store`, đăng nhập lại để lấy token có audience mới. Sau khi import/đối chiếu, cấu hình `Store__DirectoryMode=extracted`, `Store__Api=<Store API URL>` tại Identity. Endpoint tạo Store cũ trả 409 `use_store_api`; tạo qua POST `/api/stores` với lịch/timezone.

Gateway chỉ bật khi đã sẵn sàng: `Gateway__StoreExtracted=true`, `Gateway__StoreAddress=<Store API URL>`, `Gateway__IdentityAddress=<Identity API URL>`. Mặc định không chuyển traffic. Route `/api/stores/*` có auth policy, còn `/api/tenant/stores/*` chuyển về Identity adapter khi bật cờ này.

**Offline import:** dừng writer legacy bằng `Store__WriterEnabled=false` trên legacy API và kiểm POST `/api/tenant/stores` trả 409 `store_writer_disabled`. Xuất mapping đã duyệt thành JSON array của StoreSnapshot, giữ nguyên StoreNumber/tenant cũ, cấp GUID ổn định, giữ `definition.address`/`definition.phone` từ nguồn, điền timezone/hours/capabilities; version=1, isOpen=false. Address/Phone là trường tùy chọn (255/20 ký tự); nguồn có dữ liệu thì phải giữ khi đối chiếu. Giờ hoạt động không có trong nguồn phải được nghiệp vụ xác nhận, không tự đoán.

Ví dụ một row (thay GUID thực và bổ sung giờ):

```json
[
  {"id":"11111111-1111-1111-1111-111111111111","tenantId":"22222222-2222-2222-2222-222222222222","storeNumber":17,"version":1,"isOpen":false,
   "definition":{"code":"OLD-17","name":"Chi nhanh cu","timeZoneId":"Asia/Ho_Chi_Minh","address":"Dia chi cu","phone":"0900000017","hours":[],"capabilities":["delivery"]}}
]
```

Đặt `Store__ImportFile=<path>`, `Store__ImportTenant=<tenant>`, `Store__SourceWriterStopped=true`, `Store__ExpectedDatabase=<target>` và ConnectionStrings__Store; chạy API với `--import-store`. Target tenant phải rỗng; toàn bộ batch và initial Outbox commit hoặc rollback cùng nhau. Đối chiếu từng StoreNumber/Code với nguồn và membership, không chỉ count. API không tự đọc DB owner khác. Giữ file mapping để đối chiếu và rollback; không đưa dữ liệu nhạy cảm lên Git.

Rollback trước nhận traffic ghi: tắt route extracted, trả Identity directory về legacy, chỉ bật lại writer cũ sau đối chiếu. **Sau khi Store mới có ghi, rollback image/config đơn thuần không đồng bộ dữ liệu về legacy**; phải dừng ghi và hòa giải trước. Không chạy hai writer trên cùng luồng nghiệp vụ.

Chưa thực hiện migrate/backfill/cutover dữ liệu đang dùng, deploy production, kiểm frontend BFF với scope mới hoặc checkout Task 10.

## 8. Kiểm tra tự động và bản đồ source

```powershell
dotnet test tests/PizzaERP.Store.UnitTests --logger 'trx;LogFileName=task08.trx'
dotnet test tests/PizzaERP.Extraction.Tests --filter IdentityIssuesStoreAudience
dotnet build PizzaERP.slnx
./tools/Test-PizzaArchitecture.ps1
python tools/Test-MessageContracts.py --base-ref feat/task-07-reliable-messaging --self-test
docker build -f src/Services/Store/PizzaERP.Store.Api/Dockerfile -t pizzaerp-store:task08 .
docker build -f src/Services/Ordering/PizzaERP.Ordering.Api/Dockerfile -t pizzaerp-ordering:task08 .
```

Store suite có domain tests và integration thật, không chỉ unit dù project giữ tên cũ. SQL mặc định localhost Windows auth; có thể đổi `PIZZA_TEST_SQL`. Kafka dùng `PIZZA_TEST_KAFKA`, mặc định localhost:19092. Tests tạo/drop DB và topic ngẫu nhiên riêng, không dùng DB nghiệp vụ. Test HTTP/JWT Store dùng signing key fixture, còn Extraction test dùng OIDC code/PKCE của Identity thật và JWT/JWKS do Identity phát.

Các file cần review:

- `src/Services/Store/...Domain/StoreSnapshot.cs`, `OpeningHours.cs`: định nghĩa dữ liệu và giờ hoạt động.
- `...Store.Application/StorePorts.cs`: port repository, kiểm tenant/chi nhánh.
- `...Store.Infrastructure/StoreRepository.cs`: khóa version, transaction+Outbox, offline import, source verification.
- `...Store.Api/Program.cs`: JWT/host/scope/permissions, HTTP/ETag, CLI init/import.
- `...Store.Worker/Program.cs`: heartbeat và durable dispatcher.
- `src/Services/Ordering/...Domain/StoreAvailability.cs`: freshness/hours/capability decision.
- `...Ordering.Infrastructure/StoreProjection.cs`: validation/version guard/SQL upsert/admission lock.
- `...Ordering.Worker/Program.cs`: durable consumer, Inbox/retry/parking của Task 7.
- `contracts/events/store-snapshot.v1.schema.json`: hợp đồng full snapshot.
- `tests/PizzaERP.Store.UnitTests/StoreIntegrationTests.cs`: tình huống SQL/HTTP/Kafka/race/import.

## 9. Dọn lab

Ctrl+C issuer, Store API và consumer ở đúng terminal đã mở; không dừng SQL/Kafka đang phục vụ các việc khác. Drop đúng hai DB lab:

```powershell
dotnet $lab drop --database $db --projection $projection
```

Topic riêng xóa bằng `dotnet $lab drop-topic --projection $projection --topic $topic` sau khi consumer đã dừng. Nếu worker bị kill thay vì Ctrl+C, lệnh chờ tối đa 60 giây để Kafka session hết hạn rồi xóa group. Lab từ chối tên DB/topic ngoài prefix được cho phép. Không xóa topic `pizza.store.events.v1`.

## 10. Bằng chứng lượt triển khai 25/12/2026

- Store suite cuối: 13/13 đạt, không skip, có gateway opt-in và malformed Store event parking.
- Snapshot chỉ gồm file đã stage: Store 13/13 đạt. Import kiểm round-trip Address/Phone; API từ chối thiếu day/giờ/isOpen.
- Hai bài Identity OIDC/Store directory và legacy writer guard chạy lại: 2/2 đạt.
- Full regression trước khi thêm bài gateway Store: 90 đạt, 2 skip, 92 tổng; skip gồm SQL-login và frontend/BFF+Redis opt-in. Store 13/13 và Identity 2/2 được chạy sau thay đổi cuối, không gọi đây là một lượt full-suite mới.
- Build toàn solution 0 warnings/0 errors, architecture check và schema compatibility đạt.
- Docker images Store/Ordering build đạt. Store smoke trên runtime 8.0.34, UID 1654, filesystem read-only: live 200, thiếu DB readiness 503. Container đã xóa; đây không phải deploy hoặc xác nhận kết nối SQL trong container.
- Lab HTTP process thật: 201 create, 404 cross-tenant, 412 ETag cũ; Kafka consumer cập nhật projection, open cũ không ghi đè close v3. API dừng vẫn admit từ projection mới v4; đợi hơn 60 giây thật chuyển sang store_projection_stale. Không sửa timestamp SQL.
- Toàn bộ process, hai DB và topic/group của lab đã được dọn. Không có migration/cutover dữ liệu nghiệp vụ.
