using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Storage;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";
    public const string S3Provider = "S3";
    public const string FileSystemProvider = "FileSystem";

    public string? Provider { get; set; }

    /// <summary>
    /// Absolute base URL of the public bucket; a public object is served at <c>{PublicBaseUrl}/{key}</c>.
    /// Supabase: <c>https://&lt;ref&gt;.supabase.co/storage/v1/object/public/&lt;public-bucket&gt;</c>.
    /// FileSystem default: <c>{App:ApiBaseUrl}/storage/public</c>.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    public int SignedUrlTtlMinutes { get; set; } = 5;

    public S3StorageOptions S3 { get; set; } = new();

    public FileSystemStorageOptions FileSystem { get; set; } = new();

    public bool UsesFileSystem => string.Equals(Provider, FileSystemProvider, StringComparison.OrdinalIgnoreCase);

    public bool UsesS3 => string.Equals(Provider, S3Provider, StringComparison.OrdinalIgnoreCase);

    public static bool IsLocalEnvironment(IHostEnvironment environment) =>
        environment.IsDevelopment() || environment.IsEnvironment("Testing");
}

public sealed class S3StorageOptions
{
    public string? ServiceUrl { get; set; }

    public string? Region { get; set; }

    public string? AccessKeyId { get; set; }

    public string? SecretAccessKey { get; set; }

    public string? PublicBucket { get; set; }

    public string? PrivateBucket { get; set; }

    public bool ForcePathStyle { get; set; } = true;
}

public sealed class FileSystemStorageOptions
{
    public string? RootPath { get; set; }
}

public sealed class StorageOptionsDefaults(IHostEnvironment environment, IConfiguration configuration)
    : IPostConfigureOptions<StorageOptions>
{
    public void PostConfigure(string? name, StorageOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Provider))
        {
            options.Provider = StorageOptions.IsLocalEnvironment(environment)
                ? StorageOptions.FileSystemProvider
                : StorageOptions.S3Provider;
        }

        if (!options.UsesFileSystem)
            return;

        if (string.IsNullOrWhiteSpace(options.FileSystem.RootPath))
            options.FileSystem.RootPath = Path.Combine(environment.ContentRootPath, "App_Data", "storage");

        if (string.IsNullOrWhiteSpace(options.PublicBaseUrl)
            && configuration["App:ApiBaseUrl"] is { Length: > 0 } apiBaseUrl)
        {
            options.PublicBaseUrl = $"{apiBaseUrl.TrimEnd('/')}{FileSystemFileStorage.PublicRequestPath}";
        }
    }
}

public sealed class StorageOptionsValidator(IHostEnvironment environment) : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        var failures = new List<string>();

        if (options.UsesFileSystem)
        {
            if (!StorageOptions.IsLocalEnvironment(environment))
            {
                failures.Add(
                    $"Storage:Provider=FileSystem is allowed only in Development and Testing (current environment: {environment.EnvironmentName}). " +
                    "Configure Supabase Storage (Storage:Provider=S3), see docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura.");
            }

            if (!IsAbsoluteHttpUrl(options.PublicBaseUrl, requireHttps: false))
                failures.Add("Storage:PublicBaseUrl (or App:ApiBaseUrl) must be an absolute http(s) URL for the FileSystem provider.");
        }
        else if (options.UsesS3)
        {
            var requireHttps = !StorageOptions.IsLocalEnvironment(environment);
            var s3 = options.S3;
            if (!IsAbsoluteHttpUrl(s3.ServiceUrl, requireHttps))
                failures.Add("Storage:S3:ServiceUrl is required (absolute https URL of the S3 endpoint).");
            Require(failures, s3.Region, "Storage:S3:Region");
            Require(failures, s3.AccessKeyId, "Storage:S3:AccessKeyId");
            Require(failures, s3.SecretAccessKey, "Storage:S3:SecretAccessKey");
            Require(failures, s3.PublicBucket, "Storage:S3:PublicBucket");
            Require(failures, s3.PrivateBucket, "Storage:S3:PrivateBucket");
            if (!string.IsNullOrWhiteSpace(s3.PublicBucket)
                && string.Equals(s3.PublicBucket, s3.PrivateBucket, StringComparison.Ordinal))
            {
                failures.Add("Storage:S3:PublicBucket and Storage:S3:PrivateBucket must be two different buckets.");
            }

            if (!IsAbsoluteHttpUrl(options.PublicBaseUrl, requireHttps))
                failures.Add("Storage:PublicBaseUrl is required (absolute https public URL of the public bucket).");
        }
        else
        {
            failures.Add($"Storage:Provider '{options.Provider}' is not supported: use S3 or FileSystem.");
        }

        if (options.SignedUrlTtlMinutes is < 1 or > 60)
            failures.Add("Storage:SignedUrlTtlMinutes must be between 1 and 60.");

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void Require(List<string> failures, string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            failures.Add($"{key} is required.");
    }

    private static bool IsAbsoluteHttpUrl(string? value, bool requireHttps) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (!requireHttps && uri.Scheme == Uri.UriSchemeHttp));
}
