using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;

namespace Mod04.IndexingApi.Services;

public sealed class RustFsStorageService : IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucketRaw;
    private readonly string _bucketClean;
    private readonly string _bucketSigned;
    private readonly string _bucketPackages;

    public RustFsStorageService(IOptions<IndexingApiOptions> options)
    {
        var opts = options.Value;
        _bucketRaw = opts.S3BucketRaw;
        _bucketClean = opts.S3BucketClean;
        _bucketSigned = opts.S3BucketSigned;
        _bucketPackages = opts.S3BucketPackages;
        var cfg = new AmazonS3Config
        {
            ServiceURL = opts.S3EndpointUrl,
            ForcePathStyle = true,
            AuthenticationRegion = opts.S3Region
        };
        var creds = new BasicAWSCredentials(opts.S3AccessKey, opts.S3SecretKey);
        _client = new AmazonS3Client(creds, cfg);
    }

    public async Task<(byte[] Data, string ContentType)> DownloadCleanObjectAsync(string objectKey, CancellationToken ct = default)
    {
        using var resp = await _client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _bucketClean,
            Key = objectKey
        }, ct);

        await using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms, ct);
        return (ms.ToArray(), resp.Headers.ContentType ?? "application/octet-stream");
    }

    public async Task UploadCleanObjectAsync(string objectKey, byte[] data, string contentType, CancellationToken ct = default)
    {
        using var ms = new MemoryStream(data);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucketClean,
            Key = objectKey,
            InputStream = ms,
            ContentType = contentType
        }, ct);
    }

    public async Task TryDeleteCleanObjectAsync(string objectKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(objectKey)) return;
        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = _bucketClean,
                Key = objectKey
            }, ct);
        }
        catch
        {
            // Best-effort cleanup of replaced/merged objects
        }
    }

    public async Task<(byte[] Data, string ContentType)> DownloadSignedObjectAsync(string objectKey, CancellationToken ct = default)
    {
        using var resp = await _client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _bucketSigned,
            Key = objectKey
        }, ct);

        await using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms, ct);
        return (ms.ToArray(), resp.Headers.ContentType ?? "application/pdf");
    }

    public async Task UploadSignedPdfAsync(string objectKey, byte[] pdfBytes, CancellationToken ct = default)
    {
        try
        {
            await _client.PutBucketAsync(new PutBucketRequest { BucketName = _bucketSigned }, ct);
        }
        catch
        {
            // Bucket already exists or user only has object write permission
        }

        using var ms = new MemoryStream(pdfBytes);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucketSigned,
            Key = objectKey,
            InputStream = ms,
            ContentType = "application/pdf"
        }, ct);
    }

    public async Task UploadPackageZipAsync(string objectKey, byte[] zipBytes, CancellationToken ct = default)
    {
        try
        {
            await _client.PutBucketAsync(new PutBucketRequest { BucketName = _bucketPackages }, ct);
        }
        catch
        {
            // Bucket already exists or object-only policy
        }

        using var ms = new MemoryStream(zipBytes);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucketPackages,
            Key = objectKey,
            InputStream = ms,
            ContentType = "application/zip"
        }, ct);
    }

    public async Task<(byte[] Data, string ContentType)> DownloadPackageZipAsync(string objectKey, CancellationToken ct = default)
    {
        using var resp = await _client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _bucketPackages,
            Key = objectKey
        }, ct);

        await using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms, ct);
        return (ms.ToArray(), "application/zip");
    }

    private string ResolveBucket(string bucketKind) => bucketKind switch
    {
        "raw" => _bucketRaw,
        "clean" => _bucketClean,
        "signed" => _bucketSigned,
        "packages" => _bucketPackages,
        _ => bucketKind
    };

    public async Task<int> DeleteObjectKeysAsync(string bucketKind, IEnumerable<string> keys, CancellationToken ct = default)
    {
        var bucket = ResolveBucket(bucketKind);
        var distinct = keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList();
        if (distinct.Count == 0) return 0;

        int deleted = 0;
        const int chunkSize = 500;
        for (int i = 0; i < distinct.Count; i += chunkSize)
        {
            var chunk = distinct.Skip(i).Take(chunkSize).Select(k => new KeyVersion { Key = k }).ToList();
            try
            {
                await _client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucket,
                    Objects = chunk,
                    Quiet = true
                }, ct);
                deleted += chunk.Count;
            }
            catch
            {
                // Best-effort per-chunk deletion (bucket or key might not exist)
            }
        }
        return deleted;
    }

    public async Task<int> DeleteObjectsByPrefixAsync(string bucketKind, string? prefix, CancellationToken ct = default)
    {
        var bucket = ResolveBucket(bucketKind);
        int totalDeleted = 0;
        try
        {
            string? continuation = null;
            do
            {
                var listResp = await _client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = bucket,
                    Prefix = string.IsNullOrWhiteSpace(prefix) ? null : prefix,
                    MaxKeys = 1000,
                    ContinuationToken = continuation
                }, ct);

                var objs = listResp.S3Objects;
                if (objs is { Count: > 0 })
                {
                    await _client.DeleteObjectsAsync(new DeleteObjectsRequest
                    {
                        BucketName = bucket,
                        Objects = objs.Select(o => new KeyVersion { Key = o.Key }).ToList(),
                        Quiet = true
                    }, ct);
                    totalDeleted += objs.Count;
                }
                continuation = listResp.IsTruncated ? listResp.NextContinuationToken : null;
            } while (!string.IsNullOrEmpty(continuation));
        }
        catch
        {
            // Bucket may not exist yet; keep cleanup resilient
        }
        return totalDeleted;
    }

    public Task<int> PurgeBucketAsync(string bucketKind, CancellationToken ct = default) =>
        DeleteObjectsByPrefixAsync(bucketKind, null, ct);

    public void Dispose() => _client.Dispose();
}

