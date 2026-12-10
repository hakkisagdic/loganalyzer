using System.Globalization;
using LogAnalyzer.ControlPlane;
using LogAnalyzer.Storage.Raw;
using Microsoft.EntityFrameworkCore;

namespace LogAnalyzer.IntegrationTests;

/// <summary>
/// Uygulamayla <b>aynı</b> yapılandırmayı kullanan bağlam fabrikası. Ayrışırsa
/// göç bir yerde çalışıp başka yerde çalışmaz — snake_case dahil.
/// </summary>
public sealed class ControlPlaneFactory(string connectionString)
    : IDbContextFactory<ControlPlaneDbContext>
{
    private readonly DbContextOptions<ControlPlaneDbContext> _options = Build(connectionString);

    private static DbContextOptions<ControlPlaneDbContext> Build(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        ControlPlaneServiceCollectionExtensions.Configure(builder, connectionString);
        return (DbContextOptions<ControlPlaneDbContext>)builder.Options;
    }

    public ControlPlaneDbContext CreateDbContext() => new(_options);
}

/// <summary>Bellek içi WAL taklidi — testin segment üzerinde tam denetimi olsun diye.</summary>
public sealed class FakeSegmentSource : IRawSegmentSource
{
    private readonly Dictionary<string, List<ReadOnlyMemory<byte>>> _segments = new(StringComparer.Ordinal);

    public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);

    public void Add(string id, IEnumerable<ReadOnlyMemory<byte>> lines) =>
        _segments[id] = lines.ToList();

    public IReadOnlyList<PendingSegment> ListPending() => _segments.Keys
        .Where(k => !Deleted.Contains(k))
        .Select(k => new PendingSegment(k, DateTimeOffset.UnixEpoch))
        .ToArray();

    public IEnumerable<ReadOnlyMemory<byte>> ReadLines(string segmentId) =>
        _segments.TryGetValue(segmentId, out var lines) ? lines : [];

    public void Delete(string segmentId) => Deleted.Add(segmentId);
}

/// <summary>
/// Gerçek S3 deposunu sarar ve üstüne bozulma/kaybolma senaryosu ekler.
///
/// <para>
/// Sarmalayıcı olmasının sebebi: yükleme yolu gerçek RustFS'e karşı koşsun,
/// yalnızca <b>bozulma</b> taklit edilsin. Tamamen sahte bir depo kullanmak,
/// scrub'ın gerçek depoda çalıştığını göstermezdi.
/// </para>
/// </summary>
public sealed class FakeObjectStoreOverS3(S3RawObjectStore inner) : IRawObjectStore, IDisposable
{
    private readonly Dictionary<string, byte[]> _corrupted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private bool _hidden;
    private int _putCalls;
    private int? _failOnPut;

    public int PutCalls => Volatile.Read(ref _putCalls);

    public void FailOnPut(int putNumber) => _failOnPut = putNumber;

    public void ClearPutFailure() => _failOnPut = null;

    public Task EnsureBucketAsync(CancellationToken cancellationToken = default) =>
        inner.EnsureBucketAsync(cancellationToken);

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _putCalls);
        if (_failOnPut == call)
        {
            throw new IOException(
                string.Create(CultureInfo.InvariantCulture, $"Simulated S3 put failure on call #{call}"));
        }

        // Yazma kaybı GERİ ALIYOR: kurtarma (T40) nesneyi yeniden yazdığında
        // artık kayıp değil. Kalıcı olsaydı kurtarmanın geri okuma doğrulaması
        // hiçbir zaman geçemez ve test kurtarmayı değil taklidi ölçerdi.
        _lost.Remove(key);
        return inner.PutAsync(key, content, cancellationToken);
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        if (_hidden)
        {
            return null;
        }

        if (_lost.Contains(key))
        {
            return null;
        }

        return _corrupted.TryGetValue(key, out var bad)
            ? bad
            : await inner.GetAsync(key, cancellationToken);
    }

    public Task<RawObjectInfo?> HeadAsync(string key, CancellationToken cancellationToken = default) =>
        _hidden || _lost.Contains(key)
            ? Task.FromResult<RawObjectInfo?>(null)
            : inner.HeadAsync(key, cancellationToken);

    public void Corrupt(string key) => _corrupted[key] = "bozuk"u8.ToArray();

    /// <summary>Nesnelerin kaybolduğu durumu taklit eder.</summary>
    public void Hide() => _hidden = true;

    /// <summary>
    /// <b>Tek bir nesneyi</b> kaybeder — <see cref="Hide"/>'ın aksine geri
    /// yazılabilir. T40'ın kurtarma yolu tam olarak bunu istiyor: nesne
    /// kayboluyor, kurtarma onu yeniden yazıyor, ve geri okuma <b>gerçek
    /// depodan</b> geliyor.
    /// </summary>
    public void Lose(string key) => _lost.Add(key);

    public void Dispose() => inner.Dispose();
}

/// <summary>İlerletilebilir saat — saklama süresi testleri gerçek 48 saat bekleyemez.</summary>
public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}
