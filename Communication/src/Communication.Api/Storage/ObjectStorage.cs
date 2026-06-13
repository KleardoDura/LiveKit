using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Communication.Options;

namespace Communication.Storage;

public interface IObjectStorage
{
    string GetPresignedGetUrl(string bucket, string key, int ttlSeconds);
    Task DownloadAsync(string bucket, string key, string destPath, CancellationToken ct = default);
    Task UploadAsync(string bucket, string key, string srcPath, string contentType = "video/mp4", CancellationToken ct = default);
}

public sealed class S3ObjectStorage : IObjectStorage, IDisposable
{
    private readonly IAmazonS3 _s3;

    public S3ObjectStorage(CommunicationOptions options)
    {
        var cfg = new AmazonS3Config
        {
            ServiceURL = options.S3.Endpoint,
            ForcePathStyle = true,
            AuthenticationRegion = options.S3.Region,
        };
        _s3 = new AmazonS3Client(
            new BasicAWSCredentials(options.S3.AccessKey, options.S3.Secret), cfg);
    }

    public string GetPresignedGetUrl(string bucket, string key, int ttlSeconds) =>
        _s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddSeconds(ttlSeconds),
        });

    public async Task DownloadAsync(string bucket, string key, string destPath, CancellationToken ct = default)
    {
        using var response = await _s3.GetObjectAsync(
            new GetObjectRequest { BucketName = bucket, Key = key }, ct);
        await response.WriteResponseStreamToFileAsync(destPath, append: false, ct);
    }

    public async Task UploadAsync(string bucket, string key, string srcPath,
        string contentType = "video/mp4", CancellationToken ct = default)
    {
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            FilePath = srcPath,
            ContentType = contentType,
        }, ct);
    }

    public void Dispose() => _s3.Dispose();
}
