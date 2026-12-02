using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NomNa.Application.Common.Interfaces;

namespace NomNa.Infrastructure.Services;

public class S3FileStorageService : IFileStorageService
{
    private readonly IAmazonS3? _s3Client;
    private readonly string? _bucketName;
    private readonly string? _region;
    private readonly string? _serviceUrl;
    private readonly string? _publicBaseUrl;
    private readonly FileStorageService _fallbackLocalStorage;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<S3FileStorageService> _logger;

    public S3FileStorageService(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<S3FileStorageService> logger)
    {
        _logger = logger;
        _environment = environment;
        _fallbackLocalStorage = new FileStorageService(environment);

        var s3Section = configuration.GetSection("AwsS3");
        _bucketName = s3Section["BucketName"] ?? Environment.GetEnvironmentVariable("AWS_S3_BUCKET_NAME");
        _region = s3Section["Region"] ?? Environment.GetEnvironmentVariable("AWS_REGION") ?? "ap-southeast-1";
        var accessKey = s3Section["AccessKey"] ?? Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        var secretKey = s3Section["SecretKey"] ?? Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
        _serviceUrl = s3Section["ServiceUrl"] ?? Environment.GetEnvironmentVariable("AWS_S3_SERVICE_URL");
        _publicBaseUrl = s3Section["PublicBaseUrl"] ?? Environment.GetEnvironmentVariable("AWS_S3_PUBLIC_BASE_URL");
        var forcePathStyle = s3Section.GetValue<bool>("ForcePathStyle", !string.IsNullOrEmpty(_serviceUrl));

        var hasAwsKeys = !string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey);
        var hasCustomEndpoint = !string.IsNullOrWhiteSpace(_serviceUrl);

        if (!string.IsNullOrWhiteSpace(_bucketName) && hasAwsKeys)
        {
            try
            {
                Amazon.AWSConfigsS3.UseSignatureVersion4 = true;
                var s3Config = new AmazonS3Config();
                if (hasCustomEndpoint)
                {
                    s3Config.ServiceURL = _serviceUrl;
                    s3Config.ForcePathStyle = forcePathStyle;
                    s3Config.AuthenticationRegion = string.IsNullOrWhiteSpace(_region) ? "auto" : _region;
                }
                else
                {
                    s3Config.RegionEndpoint = RegionEndpoint.GetBySystemName(_region);
                }

                var credentials = new BasicAWSCredentials(accessKey, secretKey);
                _s3Client = new AmazonS3Client(credentials, s3Config);

                _logger.LogInformation("AWS S3 File Storage initialized successfully for bucket '{Bucket}' in region '{Region}'.", _bucketName, _region);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize AWS S3 Client. Falling back to local file storage.");
                _s3Client = null;
            }
        }
        else
        {
            _logger.LogInformation("AWS S3 credentials or custom endpoint not configured. Using local server storage directly.");
            _s3Client = null;
        }
    }

    public async Task<string> SaveFileAsync(
        Stream fileStream,
        string fileName,
        string folder,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        // PERF-01: Avoid Large Object Heap (LOH) exhaustion caused by MemoryStream buffer doubling for files up to 100MB.
        // If stream is already seekable, use it directly. Otherwise, buffer to a temporary file on disk with an 80KB buffer.
        Stream uploadStream;
        string? tempFilePath = null;

        if (fileStream.CanSeek)
        {
            uploadStream = fileStream;
            uploadStream.Position = 0;
        }
        else
        {
            tempFilePath = Path.Combine(Path.GetTempPath(), $"nomna_up_{Guid.CreateVersion7():N}.tmp");
            var tempFs = new FileStream(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
            await fileStream.CopyToAsync(tempFs, cancellationToken);
            tempFs.Position = 0;
            uploadStream = tempFs;
        }

        try
        {
            // If S3 client or bucket is not active -> fail fast in production, use local storage in dev
            if (_s3Client == null || string.IsNullOrWhiteSpace(_bucketName))
            {
                if (_environment.IsProduction())
                {
                    _logger.LogError("Production Error: S3 client is unconfigured. Rejecting file upload to prevent multi-instance storage divergence.");
                    throw new InvalidOperationException("File storage service is unavailable. S3 must be configured in production.");
                }
                return await _fallbackLocalStorage.SaveFileAsync(uploadStream, fileName, folder, contentType, cancellationToken);
            }

            var extension = Path.GetExtension(fileName).ToLowerInvariant();
            var uniqueFileName = $"{Guid.CreateVersion7():N}{extension}";
            var cleanFolder = folder.Trim().Trim('/');
            var s3Key = string.IsNullOrEmpty(cleanFolder) ? uniqueFileName : $"{cleanFolder}/{uniqueFileName}";

            var resolvedContentType = contentType ?? GetContentType(extension);

            var putRequest = new PutObjectRequest
            {
                BucketName = _bucketName,
                Key = s3Key,
                InputStream = uploadStream,
                ContentType = resolvedContentType,
                AutoCloseStream = false
            };

            try
            {
                await _s3Client.PutObjectAsync(putRequest, cancellationToken);

                // Construct public access URL
                if (!string.IsNullOrWhiteSpace(_publicBaseUrl))
                {
                    return $"{_publicBaseUrl.TrimEnd('/')}/{s3Key}";
                }

                if (!string.IsNullOrWhiteSpace(_serviceUrl))
                {
                    return $"{_serviceUrl.TrimEnd('/')}/{_bucketName}/{s3Key}";
                }

                return $"https://{_bucketName}.s3.{_region}.amazonaws.com/{s3Key}";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error uploading file '{FileName}' to AWS S3.", fileName);

                if (_environment.IsProduction())
                {
                    throw new InvalidOperationException($"Failed to upload file to S3: {ex.Message}", ex);
                }

                // Fallback to local storage (Development environment only)
                _logger.LogWarning("Falling back to local file storage (Development environment only).");
                uploadStream.Position = 0;
                return await _fallbackLocalStorage.SaveFileAsync(uploadStream, fileName, folder, contentType, cancellationToken);
            }
        }
        finally
        {
            if (tempFilePath != null)
            {
                await uploadStream.DisposeAsync();
                try
                {
                    if (File.Exists(tempFilePath))
                    {
                        File.Delete(tempFilePath);
                    }
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogDebug(cleanupEx, "Failed to delete temp upload file {TempFile}", tempFilePath);
                }
            }
        }
    }

    public async Task DeleteFileAsync(string fileUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileUrl))
            return;

        if (_s3Client == null || string.IsNullOrWhiteSpace(_bucketName))
        {
            if (_environment.IsProduction())
            {
                _logger.LogWarning("Production Warning: S3 client unconfigured during file deletion.");
                return;
            }

            await _fallbackLocalStorage.DeleteFileAsync(fileUrl, cancellationToken);
            return;
        }

        try
        {
            // Extract key from URL
            var key = ExtractKeyFromUrl(fileUrl, _bucketName);
            if (!string.IsNullOrEmpty(key))
            {
                await _s3Client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = _bucketName,
                    Key = key
                }, cancellationToken);
            }
            else
            {
                // Fallback delete if local path
                await _fallbackLocalStorage.DeleteFileAsync(fileUrl, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete file from S3: '{FileUrl}'", fileUrl);
        }
    }

    public Task<PresignedUploadResult?> GeneratePresignedUploadUrlAsync(
        string fileName,
        string folder,
        string contentType,
        long fileSize,
        CancellationToken cancellationToken = default)
    {
        if (_s3Client == null || string.IsNullOrWhiteSpace(_bucketName))
        {
            return Task.FromResult<PresignedUploadResult?>(null);
        }

        var safeFileName = Path.GetFileName(fileName);
        var uniqueId = Guid.CreateVersion7();
        var objectKey = $"{folder.Trim('/')}/{uniqueId}-{safeFileName}";
        var expiresAt = DateTime.UtcNow.AddSeconds(120);

        var presignRequest = new GetPreSignedUrlRequest
        {
            BucketName = _bucketName,
            Key = objectKey,
            Verb = HttpVerb.PUT,
            Expires = expiresAt,
            ContentType = contentType
        };

        try
        {
            var uploadUrl = _s3Client.GetPreSignedURL(presignRequest);
            var publicUrl = !string.IsNullOrWhiteSpace(_publicBaseUrl)
                ? $"{_publicBaseUrl.TrimEnd('/')}/{objectKey}"
                : !string.IsNullOrWhiteSpace(_serviceUrl)
                    ? $"{_serviceUrl.TrimEnd('/')}/{_bucketName}/{objectKey}"
                    : $"https://{_bucketName}.s3.{_region}.amazonaws.com/{objectKey}";

            return Task.FromResult<PresignedUploadResult?>(
                new PresignedUploadResult(uploadUrl, publicUrl, objectKey, expiresAt));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to generate presigned upload URL for '{FileName}'. Falling back to standard upload.", safeFileName);
            return Task.FromResult<PresignedUploadResult?>(null);
        }
    }

    private static string? ExtractKeyFromUrl(string url, string bucketName)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.TrimStart('/');
            if (path.StartsWith(bucketName + "/", StringComparison.OrdinalIgnoreCase))
            {
                return path.Substring(bucketName.Length + 1);
            }
            return path;
        }
        return null;
    }

    private static string GetContentType(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            // Images
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",

            // Videos (extensible for high-definition streaming & storage)
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".m4v" => "video/x-m4v",

            // Audio
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",

            // Documents & files
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".json" => "application/json",
            ".zip" => "application/zip",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",

            _ => "application/octet-stream"
        };
    }
}
