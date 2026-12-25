# Hệ thống xử lý video bất đồng bộ

Ứng dụng minh họa giao tiếp đồng bộ bằng gRPC và bất đồng bộ bằng ASP.NET Core Web API, .NET Worker Service, RabbitMQ, SQLite, SignalR và lưu file trên máy.

## Thành phần

- `MediaApi`: phục vụ API, nhận upload, lưu video, tạo job và Outbox; BackgroundService gửi message đến RabbitMQ.
- `VideoProcessing.GrpcService`: kiểm tra đồng bộ file nguồn còn tồn tại, đọc được, có phần mở rộng được hỗ trợ và không vượt quá 100 MB trước khi API tạo job.
- `MediaWorker`: nhận message, cập nhật tiến trình trong SQLite và ghi file kết quả.
- `frontend`: giao diện HTML/CSS/JavaScript được Media API phục vụ tại cùng địa chỉ.
- SignalR hub: đẩy trạng thái job theo thời gian thực đến frontend.
- `storage/uploads`: file video đã upload.
- `storage/outputs`: file JSON mô tả kết quả xử lý.
- `storage/media.db`: SQLite database, được Media API tạo khi khởi động lần đầu.

## Yêu cầu

- .NET 10 SDK.
- Docker Desktop đang chạy.
- PowerShell trong VS Code.
- Một file video để thử upload. API nhận `.mp4`, `.mov`, `.mkv`, `.avi`, `.webm`, tối đa 100 MB.

## Giao tiếp giữa các thành phần

```text
Client --REST/GraphQL--> MediaApi --gRPC unary--> VideoProcessing.GrpcService
                              |
                              +--RabbitMQ--> MediaWorker
                                                  |
                                                  +--HTTP callback--> MediaApi --SignalR--> Frontend
```

- REST tiếp tục phục vụ upload, tạo job và truy vấn dữ liệu; GraphQL tiếp tục phục vụ truy vấn đọc.
- gRPC dùng cho bước preflight đồng bộ trước khi ghi job. `VideoProcessing.GrpcService` không giải mã hay chuyển mã video; nó xác nhận file nguồn được lưu có thể truy cập và phù hợp với giới hạn hiện tại.
- Hợp đồng nằm tại `VideoProcessing.GrpcService/Protos/video_preflight.proto`. API sinh gRPC Client từ hợp đồng này; project gRPC sinh gRPC Server.
- RabbitMQ tiếp tục vận chuyển job bất đồng bộ đến Worker. gRPC không thay thế queue và không mang tác vụ xử lý video nền.
- `Messaging.Contracts` chứa hợp đồng `VideoJobMessage` và tên queue dùng chung giữa API và Worker.
- Khi tạo Job, API ghi Job và OutboxMessage trong cùng transaction SQLite rồi trả `202 Accepted`; dispatcher publish sau đó và chỉ ghi nhận đã gửi khi RabbitMQ xác nhận.
- Worker tiếp tục gửi trạng thái về API qua endpoint HTTP nội bộ; API tiếp tục phát SignalR. GraphQL, REST và SignalR không bị thay thế.
- Các package gRPC được dùng: `Grpc.AspNetCore` 2.85.0, `Grpc.Net.Client` 2.85.0, `Grpc.Tools` 2.86.0 và `Google.Protobuf` 3.37.1.

| Cơ chế | Vai trò |
|---|---|
| REST | Upload video, tạo job và truy vấn tài nguyên qua HTTP. |
| GraphQL | Truy vấn đọc video/job cho Client. |
| gRPC | Preflight đồng bộ giữa MediaApi và dịch vụ nội bộ. |
| RabbitMQ | Gửi job bất đồng bộ từ MediaApi đến MediaWorker. |
| SignalR | Đẩy trạng thái job theo thời gian thực đến frontend. |

## Chạy hệ thống

Mở PowerShell tại thư mục `VideoProcessingSystem`.

### 1. Khởi động RabbitMQ

```powershell
docker compose up -d
docker compose ps
```

Chờ RabbitMQ có trạng thái `healthy`. RabbitMQ Management UI: <http://localhost:15672>  
Tài khoản demo: `video_demo` / `video_demo_password`.
Nếu máy đã có RabbitMQ chiếm cổng `5672`, hãy dùng broker đó với credential phù hợp hoặc đổi port mapping trong Compose và cấu hình `RabbitMq:Port` ở cả MediaApi lẫn MediaWorker. Nếu đổi `QueueName`, hai cấu hình phải trùng nhau.

### 2. Khởi động gRPC Server

Mở terminal PowerShell thứ hai tại `VideoProcessingSystem`:

```powershell
dotnet run --project .\VideoProcessing.GrpcService\VideoProcessing.GrpcService.csproj --no-launch-profile
```

Server dùng HTTP/2 không mã hóa trên `http://localhost:5001` trong môi trường phát triển. `Storage:RootPath` phải trỏ tới cùng thư mục storage mà MediaApi sử dụng.

### 3. Khởi động Media API

Mở terminal PowerShell thứ ba tại `VideoProcessingSystem`:

```powershell
dotnet run --project .\MediaApi\MediaApi.csproj --no-launch-profile -- --urls http://localhost:5000
```

API cũng phục vụ giao diện tại <http://localhost:5000/>. Khi khởi động lần đầu, API tạo SQLite database và các thư mục storage.

### 4. Khởi động Media Worker

Mở terminal PowerShell thứ tư tại `VideoProcessingSystem`:

```powershell
dotnet run --project .\MediaWorker\MediaWorker.csproj --no-launch-profile
```

Giữ gRPC Server, API và Worker đang chạy trong khi sử dụng ứng dụng.

## Kiểm thử gRPC

MediaApi gọi `InspectVideo` khi nhận `POST /videos/{videoId}/jobs`. Vì vậy, tạo job thành công khi RabbitMQ hoạt động xác nhận đường đi Client → gRPC Server đã chạy. Dùng một video thử nghiệm còn tồn tại trong storage:

```powershell
$body = @{ taskType = 'SimulatedTranscode' } | ConvertTo-Json
$job = Invoke-RestMethod `
    -Uri "http://localhost:5000/videos/$($video.id)/jobs" `
    -Method Post `
    -ContentType 'application/json' `
    -Body $body
$job
```

RPC kiểm tra file tồn tại, có thể mở để đọc, có phần mở rộng hỗ trợ và kích thước hợp lệ. Đây là kiểm tra trạng thái/metadata của file, không phải xác thực codec hay nội dung video thực.

Để thử lỗi khi gRPC Server không chạy, dừng server rồi gửi yêu cầu tạo job cho một video còn trong database. API trả `503 VIDEO_PREFLIGHT_UNAVAILABLE`; yêu cầu không tạo job. Khi server chạy nhưng file nguồn đã bị xóa, RPC trả kết quả kiểm tra không hợp lệ và API trả `400 VIDEO_PREFLIGHT_FAILED`. Chỉ xóa file trong một môi trường dữ liệu thử nghiệm.

Deadline mặc định là 5 giây (`GrpcService:DeadlineSeconds` trong MediaApi). Nếu hết hạn, API trả `504 VIDEO_PREFLIGHT_TIMEOUT`. Nếu HTTP request bị hủy, MediaApi truyền cancellation token vào RPC để dừng cuộc gọi.

Chạy kiểm thử client gRPC:

```powershell
dotnet test .\VideoProcessingSystem.sln
```

Các kiểm thử tự động (xUnit 2.9.3, `Microsoft.NET.Test.Sdk` 18.13.0) xác nhận deadline và cancellation token được truyền vào RPC, đồng thời kiểm tra cách client giữ lại `UNAVAILABLE`/`DEADLINE_EXCEEDED` và chuyển `CANCELLED` do request bị hủy thành cancellation .NET.

Trong lần xác minh hiện tại, build solution thành công và 6 kiểm thử đạt (4 kiểm thử gRPC, 2 kiểm thử schema/idempotency). Smoke test Kestrel xác nhận upload REST, gRPC preflight, POST Job trả `202` cùng URL truy vấn, GET REST và GraphQL vẫn hoạt động. Khi broker không chấp nhận thông tin đăng nhập demo, Job và Outbox vẫn được lưu, `SentAtUtc` vẫn rỗng và số lần thử publish tăng. Docker daemon không chạy và thông tin demo không được RabbitMQ cục bộ chấp nhận, vì vậy các kiểm thử broker/Worker end-to-end, DLQ và redelivery cần chạy lại trong môi trường RabbitMQ được cấu hình đúng.

## Thử bằng giao diện

1. Mở <http://localhost:5000/>.
2. Chọn file video rồi tải lên.
3. Tạo job với loại tác vụ `SimulatedTranscode`.
4. Giao diện hiển thị tiến trình và tự làm mới trạng thái đến khi job hoàn tất.
5. Chọn làm mới danh sách để xem video và kết quả đã lưu.

Giao diện kết nối SignalR tại `/hubs/video-processing`. Sau khi tạo job, frontend tự gọi
`WatchJob` để nhận sự kiện `JobStatusChanged` của đúng Job ID; các trạng thái `Pending`,
`Processing`, `Completed` và `Failed` được cập nhật trên giao diện ngay khi Worker hoặc API
phát thông báo. Kết nối SignalR có cơ chế tự kết nối lại và polling 5 giây được giữ làm
cơ chế dự phòng.

## Thử bằng ApiClient

Sau khi khởi động Media API và Media Worker, chạy từ thư mục `VideoProcessingSystem`:

```powershell
dotnet run --project .\ApiClient\ApiClient.csproj
```

ApiClient mặc định gọi `http://localhost:5000`. Client chạy các truy vấn GraphQL đọc
danh sách video, chi tiết video/job và kiểm tra lỗi GraphQL, sau đó tiếp tục các ví dụ
REST hiện có. Các chuỗi query nằm trong `ApiClient/Program.cs` để có thể sửa danh sách
trường khi thử tính linh hoạt của GraphQL. Có thể truyền URL API và ID video tùy chọn:

```powershell
dotnet run --project .\ApiClient\ApiClient.csproj -- http://localhost:5000 <video-id>
```

Client đọc danh sách video, tạo job cho video đầu tiên (hoặc ID được truyền vào), đọc lại job,
rồi thử loại job không hỗ trợ, request thiếu `TaskType` và ID video không tồn tại. Các lỗi HTTP
được hiển thị cùng mã lỗi và thông điệp; lỗi kết nối và JSON không hợp lệ được báo riêng.
Nếu chưa có video, hãy tải video lên bằng frontend trước. API trả DTO công khai, không trả
đường dẫn lưu trữ nội bộ của file.

## Thử API bằng PowerShell

Thay đường dẫn ví dụ bên dưới bằng đường dẫn đến file video của bạn:

```powershell
$videoPath = 'C:\Videos\sample.mp4'
$uploadJson = curl.exe --fail-with-body -sS -F "file=@$videoPath" http://localhost:5000/videos
$video = $uploadJson | ConvertFrom-Json
$video
```

Tạo job:

```powershell
$body = @{ taskType = 'SimulatedTranscode' } | ConvertTo-Json
$job = Invoke-RestMethod `
    -Uri "http://localhost:5000/videos/$($video.id)/jobs" `
    -Method Post `
    -ContentType 'application/json' `
    -Body $body
$job
```

Tra cứu trạng thái, video và danh sách video:

```powershell
Invoke-RestMethod -Uri "http://localhost:5000/jobs/$($job.id)"
Invoke-RestMethod -Uri "http://localhost:5000/videos/$($video.id)"
Invoke-RestMethod -Uri 'http://localhost:5000/videos'
```

Job được tạo bất đồng bộ, vì vậy phản hồi tạo job là `202 Accepted`. Gọi `GET /jobs/{id}` nhiều lần để xem `Pending`, `Processing`, rồi `Completed` hoặc `Failed`.

## API

| Phương thức | Endpoint | Mô tả |
|---|---|---|
| `POST` | `/videos` | Upload multipart/form-data, tên field là `file`; trả `201 Created`. |
| `GET` | `/videos` | Lấy danh sách video, bao gồm job và kết quả. |
| `GET` | `/videos/{id}` | Lấy thông tin một video, bao gồm job và kết quả. |
| `POST` | `/videos/{id}/jobs` | Tạo job; JSON body: `{"taskType":"SimulatedTranscode"}`; trả `202 Accepted`. |
| `GET` | `/jobs/{id}` | Tra cứu trạng thái, tiến trình và kết quả job. |
| `GET` | `/hubs/video-processing` | SignalR Hub; frontend dùng để theo dõi job bằng các hàm `WatchJob` và `StopWatchingJob`. |
| `POST` | `/internal/jobs/{id}/status` | Endpoint nội bộ cho Media Worker gửi trạng thái để MediaApi phát sự kiện SignalR. |
| `POST` | `/graphql` | GraphQL chỉ đọc: `videos`, `video(id)`, `jobs`, `job(id)`. |

### Thử GraphQL

GraphQL dùng chung SQLite và các service của MediaApi. Upload và tạo job tiếp tục dùng
REST; RabbitMQ, Media Worker và SignalR không thay đổi.

Lấy danh sách video với các trường cơ bản:

```graphql
query {
  videos {
    id
    fileName
    createdAtUtc
  }
}
```

Lấy video cùng job và kết quả liên quan:

```graphql
query VideoDetails($id: UUID!) {
  video(id: $id) {
    id
    fileName
    createdAtUtc
    jobs {
      id
      status
      progress
      result {
        metadataJson
      }
    }
  }
}
```

Truy vấn toàn bộ job bằng `jobs { id videoId taskType status progress createdAtUtc }`;
truy vấn một job bằng `job(id: $id) { id status progress errorMessage }`. ID video/job
không tồn tại trả về `null` ở trường tương ứng. Phản hồi có thể chứa `errors` ngay cả
khi HTTP status là thành công; client cần kiểm tra cả hai.

Các lỗi đầu vào phổ biến trả `400 Bad Request`; video/job không tồn tại trả `404 Not Found`. RabbitMQ tạm thời không khả dụng không làm Job thất bại: API vẫn trả `202 Accepted` sau khi Job và Outbox được commit vào SQLite; dispatcher tự retry publish.

## Chương 6: Outbox, Worker, retry và DLQ

Luồng xử lý:

```text
REST POST
  -> transaction SQLite: Job(Pending) + OutboxMessage
  -> MediaApi OutboxDispatcher (lease + publisher confirm)
  -> durable video-processing queue (persistent message)
  -> MediaWorker (autoAck=false, claim lease theo JobId)
  -> SQLite result/status commit
  -> manual ACK
```

- `Messaging.Contracts` là project Class Library trong solution hiện tại. Cả API và Worker dùng cùng `VideoJobMessage`/`VideoJobQueues`; cấu trúc JSON hiện tại được giữ nguyên để tương thích message đã publish.
- Schema được cập nhật theo hướng cộng thêm: MediaApi tiếp tục `EnsureCreated`, sau đó tạo `OutboxMessages` và `JobProcessingLeases` bằng `CREATE TABLE IF NOT EXISTS`. Không xóa hay tạo lại `storage\media.db`; bản ghi Outbox đã gửi được giữ lại để đối soát. Nên thiết lập chính sách lưu trữ/archival riêng khi lượng Outbox tăng.
- Dispatcher claim Outbox bằng cập nhật có điều kiện và lease để nhiều instance MediaApi không gửi đồng thời cùng một bản ghi. Lỗi publish dùng backoff tăng dần, tối đa 30 giây. Nếu broker đã nhận message nhưng API chưa kịp ghi `SentAtUtc`, message có thể được gửi lại; đây là at-least-once.
- Queue `video-processing` vẫn được khai báo durable như trước, không thêm arguments vào queue hiện hữu. Message publish persistent và publisher chờ confirm. Retry/DLQ dùng queue/exchange bổ sung: `video-processing.retry`, `video-processing.retry.exchange`, `video-processing.dead-letter` và `video-processing.dead-letter.exchange`.
- Worker dùng `autoAck=false`. Sau khi xử lý và commit kết quả/trạng thái, Worker ACK. Lỗi tạm thời được chuyển có confirm tới retry queue với delay 5, 10, 20, 40, tối đa 60 giây; tối đa 5 lần retry sau lần xử lý đầu. Message lỗi định dạng/không thể xử lý được chuyển sang DLQ. Nếu không thể publish sang retry/DLQ, delivery gốc chưa được ACK và được giữ để RabbitMQ giao lại.
- Lease Job có heartbeat; redelivery khi lease còn hiệu lực được hoãn tới retry queue thay vì ACK mất message hoặc chạy đồng thời. Job terminal được bỏ qua; `JobResults.JobId` vẫn unique và ghi kiểu upsert để chống trùng.
- Nếu DB vẫn không truy cập được khi hết retry, message được giữ trong DLQ nhưng Worker không thể cập nhật Job thành `Failed` trong lúc DB unavailable. Khi đó cần kiểm tra DLQ/DB và redrive thủ công sau khi khắc phục.
- RabbitMQ.Client hiện tại là 6.8.1 nên Worker dùng `BasicAck`/`BasicNack` đồng bộ trong async consumer callback; không nâng package chỉ để đổi API. `AutomaticRecoveryEnabled` vẫn bật; Worker cũng retry kết nối ban đầu với backoff và cancellation khi shutdown.

### Kiểm tra RabbitMQ và Outbox

Để thấy message đang chờ trong queue, tạm thời chưa khởi động Worker, upload video và tạo job rồi chạy:

```powershell
docker exec video-processing-rabbitmq rabbitmqctl list_queues -p / name messages_ready messages_unacknowledged
```

Có thể xem queue retry/DLQ cùng lệnh trên. Tắt RabbitMQ, tạo Job trong khi API và gRPC đang chạy: API vẫn trả `202`; Outbox chưa gửi sẽ có `SentAtUtc` rỗng và `Attempts` tăng dần. Khi RabbitMQ phục hồi, dispatcher publish và đặt `SentAtUtc`. Sau đó khởi động Worker để theo dõi trạng thái Job và kết quả.

SQLite nằm tại `storage\media.db`; video và file kết quả nằm trong `storage\uploads` và `storage\outputs`. Để kiểm tra Outbox bằng Python có sẵn trên Windows:

```powershell
python -c "import sqlite3; c=sqlite3.connect(r'storage\media.db'); print(c.execute('SELECT Id, Type, Attempts, SentAtUtc, LastError FROM OutboxMessages ORDER BY CreatedAtUtc DESC LIMIT 10').fetchall())"
```

Chạy build và kiểm thử:

```powershell
dotnet build .\VideoProcessingSystem.sln
dotnet test .\VideoProcessingSystem.sln
```

## Giới hạn của bản thực hành

`SimulatedTranscode` chỉ mô phỏng xử lý nền: Worker chờ giữa các mốc tiến trình, sau đó ghi JSON mô tả kết quả. Chương trình **không giải mã, tạo thumbnail hoặc chuyển đổi video thật**. Video upload được lưu nguyên file; kết quả mô phỏng được ghi riêng trong `storage/outputs`.

## Dừng RabbitMQ

```powershell
docker compose down
```

Lệnh trên dừng container nhưng giữ lại volume RabbitMQ. Không dùng `docker compose down -v` nếu muốn giữ volume đó.
