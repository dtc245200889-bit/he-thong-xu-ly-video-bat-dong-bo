namespace VideoProcessing.GrpcService;

public sealed class VideoPreflightInspector(
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private static readonly HashSet<string> SupportedExtensions = new(
        [".mp4", ".mov", ".mkv", ".avi", ".webm"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<VideoInspectionResult> InspectAsync(
        Guid videoId,
        string fileExtension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var extension = fileExtension.Trim().ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension))
        {
            return new VideoInspectionResult(
                false,
                0,
                extension,
                "Định dạng file không được hỗ trợ.");
        }

        var storageRoot = Path.GetFullPath(
            configuration["Storage:RootPath"] ?? "../storage",
            environment.ContentRootPath);
        var filePath = Path.Combine(
            storageRoot,
            "uploads",
            $"{videoId:N}{extension}");

        try
        {
            await using var file = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                useAsync: true);

            var sizeBytes = file.Length;
            if (sizeBytes == 0)
            {
                return new VideoInspectionResult(
                    false,
                    0,
                    extension,
                    "File video rỗng.");
            }

            if (sizeBytes > 100L * 1024 * 1024)
            {
                return new VideoInspectionResult(
                    false,
                    sizeBytes,
                    extension,
                    "Kích thước file vượt quá giới hạn 100 MB.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new VideoInspectionResult(
                true,
                sizeBytes,
                extension,
                "File tồn tại, đọc được và có định dạng được hỗ trợ.");
        }
        catch (FileNotFoundException)
        {
            return new VideoInspectionResult(
                false,
                0,
                extension,
                "Không tìm thấy file video trong storage.");
        }
        catch (DirectoryNotFoundException)
        {
            return new VideoInspectionResult(
                false,
                0,
                extension,
                "Không tìm thấy thư mục storage của video.");
        }
        catch (UnauthorizedAccessException)
        {
            return new VideoInspectionResult(
                false,
                0,
                extension,
                "Không có quyền đọc file video.");
        }
        catch (IOException)
        {
            return new VideoInspectionResult(
                false,
                0,
                extension,
                "Không thể đọc file video.");
        }
    }
}

public sealed record VideoInspectionResult(
    bool CanBeProcessed,
    long FileSizeBytes,
    string FileExtension,
    string Message);
