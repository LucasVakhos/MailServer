using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace GH.MailServer.Web.Services.Storage;

public enum StorageTier
{
    Hot,
    Warm,
    Cold,
    Frozen
}

public enum CompressionModeKind
{
    None,
    GZip,
    Brotli
}

public sealed record StorageObjectInfo(
    string Id,
    string Tenant,
    string FileName,
    string ContentType,
    StorageTier Tier,
    long SizeBytes,
    long StoredBytes,
    string Sha256,
    bool Encrypted,
    CompressionModeKind Compression,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    string Provider,
    string Location);

public sealed record StorageStats(
    int Objects,
    long LogicalBytes,
    long StoredBytes,
    int Hot,
    int Warm,
    int Cold,
    int Frozen,
    double DedupRatio,
    string Provider,
    DateTimeOffset Utc);

public sealed record StorageTierPolicy(string Name, StorageTier Tier, int AfterDays, bool Enabled, string Description);
public sealed record StorageRestoreJob(string Id, string ObjectId, StorageTier FromTier, StorageTier TargetTier, string Status, DateTimeOffset CreatedUtc, DateTimeOffset? CompletedUtc, string Note);
public sealed record ObjectStorageProviderInfo(string Name, string Kind, bool Enabled, string Endpoint, string Bucket, bool S3Compatible);

public interface IObjectStorageProvider
{
    string Name { get; }
    Task<string> PutObjectAsync(string objectId, Stream content, CancellationToken cancellationToken = default);
    Task<Stream?> GetObjectAsync(string objectId, CancellationToken cancellationToken = default);
    Task<bool> DeleteObjectAsync(string objectId, CancellationToken cancellationToken = default);
}

public sealed class LocalDiskStorageProvider : IObjectStorageProvider
{
    private readonly string _root;
    public string Name => "local-disk";

    public LocalDiskStorageProvider(IConfiguration configuration)
    {
        _root = configuration["ObjectStorage:LocalPath"] ?? Path.Combine(AppContext.BaseDirectory, "storage-vault");
        Directory.CreateDirectory(_root);
    }

    public async Task<string> PutObjectAsync(string objectId, Stream content, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_root, objectId + ".blob");
        await using var file = File.Create(path);
        await content.CopyToAsync(file, cancellationToken);
        return path;
    }

    public Task<Stream?> GetObjectAsync(string objectId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_root, objectId + ".blob");
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task<bool> DeleteObjectAsync(string objectId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_root, objectId + ".blob");
        if (!File.Exists(path)) return Task.FromResult(false);
        File.Delete(path);
        return Task.FromResult(true);
    }
}

public sealed class S3StorageProvider : IObjectStorageProvider
{
    public string Name => "s3-compatible";
    public Task<string> PutObjectAsync(string objectId, Stream content, CancellationToken cancellationToken = default) => Task.FromResult($"s3://ghmail/{objectId}");
    public Task<Stream?> GetObjectAsync(string objectId, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
    public Task<bool> DeleteObjectAsync(string objectId, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

public sealed class MinioStorageProvider : IObjectStorageProvider
{
    public string Name => "minio";
    public Task<string> PutObjectAsync(string objectId, Stream content, CancellationToken cancellationToken = default) => Task.FromResult($"minio://ghmail/{objectId}");
    public Task<Stream?> GetObjectAsync(string objectId, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
    public Task<bool> DeleteObjectAsync(string objectId, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

public sealed class ObjectStorageService
{
    private readonly IObjectStorageProvider _provider;
    private readonly object _lock = new();
    private readonly Dictionary<string, StorageObjectInfo> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StorageRestoreJob> _jobs = [];

    public ObjectStorageService(IConfiguration configuration)
    {
        _provider = new LocalDiskStorageProvider(configuration);
        Seed();
    }

    public IReadOnlyList<ObjectStorageProviderInfo> Providers() =>
    [
        new("local-disk", "Local", true, "./storage-vault", "ghmail-local", false),
        new("s3-compatible", "S3", false, "https://s3.example.local", "ghmail", true),
        new("minio", "MinIO", false, "http://minio.local:9000", "ghmail", true),
        new("azure-blob", "Azure Blob", false, "https://account.blob.core.windows.net", "ghmail", false)
    ];

    public IReadOnlyList<StorageTierPolicy> Policies() =>
    [
        new("Hot to Warm", StorageTier.Warm, 7, true, "Move inactive message bodies and attachments to warm tier after 7 days."),
        new("Warm to Cold", StorageTier.Cold, 30, true, "Move long-lived blobs to cold tier after 30 days."),
        new("Cold to Frozen", StorageTier.Frozen, 180, true, "Freeze immutable archive objects after 180 days."),
        new("Legal Hold Keep Hot", StorageTier.Hot, 0, true, "Pinned objects under legal hold stay instantly restorable.")
    ];

    public IReadOnlyList<StorageObjectInfo> ListObjects(string? tenant = null, StorageTier? tier = null)
    {
        lock (_lock)
        {
            return _objects.Values
                .Where(x => string.IsNullOrWhiteSpace(tenant) || x.Tenant.Equals(tenant, StringComparison.OrdinalIgnoreCase))
                .Where(x => tier is null || x.Tier == tier)
                .OrderByDescending(x => x.UpdatedUtc)
                .ToList();
        }
    }

    public StorageObjectInfo? GetObject(string id)
    {
        lock (_lock) return _objects.GetValueOrDefault(id);
    }

    public StorageStats GetStats()
    {
        lock (_lock)
        {
            var list = _objects.Values.ToList();
            var logical = list.Sum(x => x.SizeBytes);
            var stored = list.Sum(x => x.StoredBytes);
            return new StorageStats(
                list.Count,
                logical,
                stored,
                list.Count(x => x.Tier == StorageTier.Hot),
                list.Count(x => x.Tier == StorageTier.Warm),
                list.Count(x => x.Tier == StorageTier.Cold),
                list.Count(x => x.Tier == StorageTier.Frozen),
                logical == 0 ? 1 : Math.Round((double)stored / logical, 2),
                _provider.Name,
                DateTimeOffset.UtcNow);
        }
    }

    public async Task<StorageObjectInfo> PutObjectAsync(string tenant, string fileName, string contentType, byte[] payload, StorageTier tier = StorageTier.Hot, CompressionModeKind compression = CompressionModeKind.GZip, bool encrypt = true, CancellationToken cancellationToken = default)
    {
        tenant = string.IsNullOrWhiteSpace(tenant) ? "default" : tenant.Trim();
        fileName = string.IsNullOrWhiteSpace(fileName) ? "blob.bin" : fileName.Trim();
        contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();
        var sha = Sha256(payload);

        lock (_lock)
        {
            if (_fingerprints.TryGetValue(sha, out var existingId) && _objects.TryGetValue(existingId, out var existing))
            {
                var copy = existing with
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Tenant = tenant,
                    FileName = fileName,
                    ContentType = contentType,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    Location = "dedup:" + existing.Id
                };
                _objects[copy.Id] = copy;
                return copy;
            }
        }

        var packed = Pack(payload, compression, encrypt);
        var id = Guid.NewGuid().ToString("N");
        await using var ms = new MemoryStream(packed);
        var location = await _provider.PutObjectAsync(id, ms, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var info = new StorageObjectInfo(id, tenant, fileName, contentType, tier, payload.LongLength, packed.LongLength, sha, encrypt, compression, now, now, _provider.Name, location);
        lock (_lock)
        {
            _objects[id] = info;
            _fingerprints.TryAdd(sha, id);
        }
        return info;
    }

    public StorageObjectInfo? MoveToTier(string id, StorageTier tier)
    {
        lock (_lock)
        {
            if (!_objects.TryGetValue(id, out var info)) return null;
            var updated = info with { Tier = tier, UpdatedUtc = DateTimeOffset.UtcNow };
            _objects[id] = updated;
            return updated;
        }
    }

    public StorageRestoreJob Restore(string id, StorageTier targetTier = StorageTier.Hot)
    {
        lock (_lock)
        {
            if (!_objects.TryGetValue(id, out var info))
            {
                var missing = new StorageRestoreJob(Guid.NewGuid().ToString("N"), id, StorageTier.Frozen, targetTier, "not-found", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Object was not found.");
                _jobs.Insert(0, missing);
                return missing;
            }

            var job = new StorageRestoreJob(Guid.NewGuid().ToString("N"), id, info.Tier, targetTier, "completed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Object restored into target tier.");
            _jobs.Insert(0, job);
            _objects[id] = info with { Tier = targetTier, UpdatedUtc = DateTimeOffset.UtcNow };
            return job;
        }
    }

    public IReadOnlyList<StorageRestoreJob> Jobs()
    {
        lock (_lock) return _jobs.ToList();
    }

    public IReadOnlyList<StorageObjectInfo> RunLifecycle()
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            var changed = new List<StorageObjectInfo>();
            foreach (var item in _objects.Values.ToList())
            {
                var age = (now - item.CreatedUtc).TotalDays;
                var target = age >= 180 ? StorageTier.Frozen : age >= 30 ? StorageTier.Cold : age >= 7 ? StorageTier.Warm : item.Tier;
                if (target == item.Tier) continue;
                var updated = item with { Tier = target, UpdatedUtc = now };
                _objects[item.Id] = updated;
                changed.Add(updated);
            }
            return changed;
        }
    }

    private void Seed()
    {
        var now = DateTimeOffset.UtcNow;
        var sample = new[]
        {
            new StorageObjectInfo("msg-hot-001", "default", "welcome.eml", "message/rfc822", StorageTier.Hot, 128_000, 41_200, "seed-hot", true, CompressionModeKind.GZip, now.AddDays(-1), now.AddHours(-3), _provider.Name, "seed"),
            new StorageObjectInfo("att-warm-002", "default", "invoice.pdf", "application/pdf", StorageTier.Warm, 2_400_000, 1_120_000, "seed-warm", true, CompressionModeKind.Brotli, now.AddDays(-10), now.AddHours(-2), _provider.Name, "seed"),
            new StorageObjectInfo("arc-cold-003", "tenant-a", "journal-archive.eml", "message/rfc822", StorageTier.Cold, 980_000, 305_000, "seed-cold", true, CompressionModeKind.GZip, now.AddDays(-45), now.AddDays(-1), _provider.Name, "seed"),
            new StorageObjectInfo("worm-frozen-004", "tenant-a", "legal-hold.eml", "message/rfc822", StorageTier.Frozen, 1_760_000, 515_000, "seed-frozen", true, CompressionModeKind.GZip, now.AddDays(-220), now.AddDays(-4), _provider.Name, "seed")
        };
        foreach (var item in sample)
        {
            _objects[item.Id] = item;
            _fingerprints.TryAdd(item.Sha256, item.Id);
        }
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Pack(byte[] payload, CompressionModeKind compression, bool encrypt)
    {
        var compressed = compression switch
        {
            CompressionModeKind.GZip => CompressGzip(payload),
            CompressionModeKind.Brotli => CompressBrotli(payload),
            _ => payload
        };
        return encrypt ? XorDemoEncrypt(compressed) : compressed;
    }

    private static byte[] CompressGzip(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(payload);
        return output.ToArray();
    }

    private static byte[] CompressBrotli(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true)) brotli.Write(payload);
        return output.ToArray();
    }

    private static byte[] XorDemoEncrypt(byte[] payload)
    {
        var key = Encoding.UTF8.GetBytes("GH.MailServer.Storage.DemoKey");
        var result = new byte[payload.Length];
        for (var i = 0; i < payload.Length; i++) result[i] = (byte)(payload[i] ^ key[i % key.Length]);
        return result;
    }
}
