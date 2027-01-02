namespace Mod04.IndexingApi.Configuration;

public sealed class IndexingApiOptions
{
    public const string SectionName = "IndexingApi";

    public string PostgresConnectionString { get; set; } =
        "Host=10.10.10.7;Port=5432;Database=hyperdigit;Username=mod03_app;Password=CHANGE_ME";

    public string RedisConnectionString { get; set; } =
        "10.10.10.7:6379,password=CHANGE_ME,abortConnect=false";

    public string S3EndpointUrl { get; set; } = "http://10.10.10.7:9002";
    public string S3AccessKey { get; set; } = "mod02-ocr";
    public string S3SecretKey { get; set; } = "CHANGE_ME";
    public string S3Region { get; set; } = "us-east-1";
    public string S3BucketRaw { get; set; } = "raw-scan";
    public string S3BucketClean { get; set; } = "pdfa-clean";
    public string S3BucketSigned { get; set; } = "signed";
    public string S3BucketPackages { get; set; } = "packages-sip-aip-dip";

    /// <summary>Base URL of MOD-03 Orchestrator (:5030) for Re-OCR enqueue, job cancel &amp; RabbitMQ queue purge.</summary>
    public string Mod03BaseUrl { get; set; } = "http://10.10.10.7:5030";

    /// <summary>Pessimistic lock TTL in seconds (SRS 5.4: 10 minutes = 600s).</summary>
    public int LockTtlSeconds { get; set; } = 600;

    /// <summary>Optional path to Server HSM/PFX certificate (.pfx/.p12) for centralized MOD-06 signing.</summary>
    public string? SigningPfxPath { get; set; }
    public string? SigningPfxPassword { get; set; }
    public string DefaultSignerOrg { get; set; } = "CÔNG TY TNHH HYPERBPO";
    public bool AllowStagingSelfSignedCert { get; set; } = true;

    /// <summary>HS256 secret key for JWT authentication tokens (set via IndexingApi__JwtSecret in .env).</summary>
    public string JwtSecret { get; set; } = "HyperDigitSystemPro-TT05-Staging-JwtSecret-ChangeInProd-2026!";
    public int JwtExpireMinutes { get; set; } = 720; // 12 hours
    public string SeedAdminPassword { get; set; } = "Admin@123456";
}

