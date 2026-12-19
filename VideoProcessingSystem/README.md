# Hệ thống xử lý video bất đồng bộ

Ứng dụng minh họa giao tiếp đồng bộ bằng gRPC và bất đồng bộ bằng ASP.NET Core Web API, .NET Worker Service, RabbitMQ, SQLite, SignalR và lưu file trên máy.

## Thành phần

- `MediaApi`: phục vụ API, nhận upload, lưu video, tạo job và gửi message đến RabbitMQ.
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

Để thử lỗi khi gRPC Server không chạy, dừng server rồi gửi yêu cầu tạo job cho một video còn trong database. API trả `503 VIDEO_PREFLIGHT_UNAVAILABLE`; yêu cầu không tạo job và không publish RabbitMQ. Khi server chạy nhưng file nguồn đã bị xóa, RPC trả kết quả kiểm tra không hợp lệ và API trả `400 VIDEO_PREFLIGHT_FAILED`. Chỉ xóa file trong một môi trường dữ liệu thử nghiệm.

Deadline mặc định là 5 giây (`GrpcService:DeadlineSeconds` trong MediaApi). Nếu hết hạn, API trả `504 VIDEO_PREFLIGHT_TIMEOUT`. Nếu HTTP request bị hủy, MediaApi truyền cancellation token vào RPC để dừng cuộc gọi.

Chạy kiểm thử client gRPC:

```powershell
dotnet test .\VideoProcessingSystem.sln
```

Các kiểm thử tự động (xUnit 2.9.3, `Microsoft.NET.Test.Sdk` 18.13.0) xác nhận deadline và cancellation token được truyền vào RPC, đồng thời kiểm tra cách client giữ lại `UNAVAILABLE`/`DEADLINE_EXCEEDED` và chuyển `CANCELLED` do request bị hủy thành cancellation .NET.

Trong lần xác minh hiện tại, `dotnet build .\VideoProcessingSystem.sln` thành công và bộ kiểm thử trên có 4 kiểm thử đạt. Smoke test Kestrel thật xác nhận REST/GraphQL còn hoạt động, RPC preflight trả kết quả hợp lệ/không hợp lệ đúng, và API trả `503 VIDEO_PREFLIGHT_UNAVAILABLE` khi gRPC Server dừng. RabbitMQ/Worker end-to-end chưa thể xác minh trong môi trường này vì Docker daemon không chạy.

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

Các lỗi đầu vào phổ biến trả `400 Bad Request`; video/job không tồn tại trả `404 Not Found`; API không gửi được message đến RabbitMQ trả `503 Service Unavailable`.

## Kiểm tra RabbitMQ và dữ liệu

Để thấy message đang chờ trong queue, tạm thời chưa khởi động Worker, upload video và tạo job rồi chạy:

```powershell
docker exec video-processing-rabbitmq rabbitmqctl list_queues -p / name messages_ready messages_unacknowledged
```

Sau đó khởi động Worker. Worker nhận message, cập nhật trạng thái và xác nhận message sau khi xử lý thành công. SQLite nằm tại `storage\media.db`; video và file kết quả nằm trong `storage\uploads` và `storage\outputs`.

## Giới hạn của bản thực hành

`SimulatedTranscode` chỉ mô phỏng xử lý nền: Worker chờ giữa các mốc tiến trình, sau đó ghi JSON mô tả kết quả. Chương trình **không giải mã, tạo thumbnail hoặc chuyển đổi video thật**. Video upload được lưu nguyên file; kết quả mô phỏng được ghi riêng trong `storage/outputs`.

## Dừng RabbitMQ

```powershell
docker compose down
```

Lệnh trên dừng container nhưng giữ lại volume RabbitMQ. Không dùng `docker compose down -v` nếu muốn giữ volume đó.
