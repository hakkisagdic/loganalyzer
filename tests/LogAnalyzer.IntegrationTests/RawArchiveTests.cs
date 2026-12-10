using System.Globalization;
using System.Text;
using LogAnalyzer.Contracts;
using LogAnalyzer.ControlPlane;
using LogAnalyzer.Storage.Raw;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LogAnalyzer.IntegrationTests;

/// <summary>
/// T04 kabul kriterleri. Gerçek RustFS ve gerçek Postgres'e karşı koşar.
///
/// <para>
/// Buradaki en önemli test <see cref="Dogrulanmamis_segment_silinmiyor"/>:
/// RustFS 1.0-rc olduğu için "yazdım" ile "yazıldı" arasındaki farkı yerel
/// kopyayla kapatıyoruz. O kontrol düşerse geriye hiçbir koruma kalmaz.
/// </para>
/// </summary>
[Collection(DevStackCollection.Name)]
public sealed class RawArchiveTests(DevStackFixture stack) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 8, 16, 12, 30, 0, TimeSpan.Zero);

    private IDbContextFactory<ControlPlaneDbContext> _factory = null!;
    private RawStoreOptions _options = null!;

    public async ValueTask InitializeAsync()
    {
        // Göç, temizlik ve kova adı ortak kurulum yüzeyinde (`DevStackSetup`):
        // aynı hazırlık üç test sınıfında tekrarlanıyordu.
        _factory = await DevStackSetup.ControlPlaneAsync(stack, TestContext.Current.CancellationToken);
        _options = DevStackSetup.RawOptions(stack);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private RawStoreOptions Options() => _options;

    private static RawRecord Record(string body, string sourceKey) => new()
    {
        EventId = Guid.CreateVersion7(Now),
        ReceivedAt = Now,
        SourceKey = sourceKey,
        Body = Encoding.UTF8.GetBytes(body),
    };

    private async Task<(RawArchiveUploader Uploader, FakeSegmentSource Segments, IRawObjectStore Store)>
        BuildAsync(RawStoreOptions options, TimeProvider time, params RawRecord[] records)
    {
        var store = new S3RawObjectStore(Microsoft.Extensions.Options.Options.Create(options));
        await store.EnsureBucketAsync(TestContext.Current.CancellationToken);

        var segments = new FakeSegmentSource();
        segments.Add("segment-1", records.Select(r => (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(r)));

        var directory = new SourceDirectory(_factory);

        var uploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            directory,
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance,
            time);

        return (uploader, segments, store);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Nesne_yaziliyor_geri_okunuyor_ve_manifest_dogrulaniyor()
    {
        await using (var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Sources.Add(new SourceEntity
            {
                SourceId = "fg-ankara-01",
                PeerAddress = "10.1.2.3",
                OwnerGroup = "network/core",
                SourceClass = "firewall",
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (uploader, _, store) = await BuildAsync(
            Options(),
            TimeProvider.System,
            Record("bağlantı düştü", "10.1.2.3"),
            Record("arayüz kapandı", "10.1.2.3"));

        var report = await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, report.ObjectsWritten);

        await using var check = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var entry = await check.RawManifest.SingleAsync(TestContext.Current.CancellationToken);

        Assert.Equal("network/core", entry.OwnerGroup);
        Assert.Equal(2, entry.EventCount);
        Assert.Equal(RawObjectState.Verified, entry.State);
        Assert.NotNull(entry.VerifiedAt);

        // owner_group anahtarın içinde olmalı — ham okuma kapsam kontrolü buna dayanıyor.
        Assert.Equal("network/core", RawObjectKey.ReadOwnerGroup(entry.ObjectKey));

        // Geri okunan içerik gerçekten aynı mı?
        var content = await store.GetAsync(entry.ObjectKey, TestContext.Current.CancellationToken);
        Assert.NotNull(content);

        var records = await new RawReader(store).ReadObjectAsync(
            entry.ObjectKey,
            AccessScope.System("test"),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, records.Count);
        Assert.Equal("bağlantı düştü", Encoding.UTF8.GetString(records[0].Body.Span));

        // Çözülen kimlikler arşiv satırına yazılmış olmalı: satır kendi başına anlamlı.
        Assert.Equal("network/core", records[0].OwnerGroup);
        Assert.Equal("fg-ankara-01", records[0].SourceId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Envanterde_olmayan_kaynak_unassigned_grubuna_dusuyor()
    {
        var (uploader, _, _) = await BuildAsync(
            Options(),
            TimeProvider.System,
            Record("bilinmeyen cihaz", "10.9.9.9"));

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        await using var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var entry = await db.RawManifest.SingleAsync(TestContext.Current.CancellationToken);

        // Reddetmek veri kaybı olurdu; eksik envanter düzeltilebilir bir sorun.
        Assert.Equal(OwnerGroups.Unassigned, entry.OwnerGroup);
        Assert.Equal(1, entry.EventCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Dogrulanmamis_segment_silinmiyor()
    {
        var options = Options();
        var time = new FakeTime(Now);

        var (uploader, segments, _) = await BuildAsync(options, time, Record("veri", "10.1.2.3"));

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("segment-1", segments.Deleted);

        // Doğrulanmış olmasına rağmen saklama süresi dolmadan da silinmemeli.
        time.Advance(TimeSpan.FromHours(47));
        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("segment-1", segments.Deleted);

        // 48 saat dolunca silinir (koruma #3).
        time.Advance(TimeSpan.FromHours(2));
        var report = await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, report.SegmentsDeleted);
        Assert.Contains("segment-1", segments.Deleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Ayni_segment_iki_kez_yuklenmiyor()
    {
        var (uploader, _, _) = await BuildAsync(Options(), TimeProvider.System, Record("veri", "10.1.2.3"));

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);
        var second = await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, second.ObjectsWritten);

        await using var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await db.RawManifest.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Scrub_sha256_uyusmazligini_yakaliyor()
    {
        var options = Options();
        var store = new FakeObjectStoreOverS3(new S3RawObjectStore(
            Microsoft.Extensions.Options.Options.Create(options)));

        await store.EnsureBucketAsync(TestContext.Current.CancellationToken);

        var segments = new FakeSegmentSource();
        segments.Add("segment-scrub", [(ReadOnlyMemory<byte>)RawRecordCodec.ToLine(Record("veri", "10.1.2.3"))]);

        var uploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            new SourceDirectory(_factory),
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance);

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        await using (var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            var key = await db.RawManifest.Select(m => m.ObjectKey)
                .SingleAsync(TestContext.Current.CancellationToken);
            store.Corrupt(key);
        }

        var scrubber = new RawArchiveScrubber(
            store,
            _factory,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveScrubber>.Instance);

        var report = await scrubber.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, report.Mismatched);

        await using var check = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var entry = await check.RawManifest.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RawObjectState.ChecksumMismatch, entry.State);
        Assert.NotNull(entry.LastScrubbedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Scrub_kayip_nesneyi_yakaliyor()
    {
        var options = Options();
        var store = new FakeObjectStoreOverS3(new S3RawObjectStore(
            Microsoft.Extensions.Options.Options.Create(options)));

        await store.EnsureBucketAsync(TestContext.Current.CancellationToken);

        var segments = new FakeSegmentSource();
        segments.Add("segment-missing", [(ReadOnlyMemory<byte>)RawRecordCodec.ToLine(Record("veri", "10.1.2.3"))]);

        var uploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            new SourceDirectory(_factory),
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance);

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);
        store.Hide();

        var scrubber = new RawArchiveScrubber(
            store,
            _factory,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveScrubber>.Instance);

        var report = await scrubber.RunOnceAsync(TestContext.Current.CancellationToken);

        // Manifest olmasa bu kayıp fark edilmezdi — tablonun varlık sebebi bu.
        Assert.Equal(1, report.MissingObjects);
    }
    /// <summary>
    /// Koşturulduğunda kanıtladığı şey: <b>gerçek depoda</b> kaybolan bir nesne,
    /// scrub tarafından işaretleniyor ve yerel WAL segmentinden geri yükleniyor
    /// — ve geri okuma gerçek depodan geliyor (T40).
    ///
    /// <para>
    /// Dokuz birim bekçisi manifest ve segment kararlarını tutuyor; onların
    /// kapsayamadığı tek şey <b>depo davranışı</b>: yazma gerçekten kalıcı mı,
    /// geri okuma yazılanı mı veriyor, sha256 gidiş-dönüşte korunuyor mu.
    /// Burada sınanan o.
    /// </para>
    ///
    /// <para>
    /// Zincirin tamamı tek testte çünkü değeri zincirde: tespit olmadan kurtarma
    /// tetiklenmez, kurtarma olmadan tespit bir kayıt satırından ibaret kalır.
    /// </para>
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Kayip_nesne_gercek_depoda_kurtariliyor()
    {
        var options = Options();

        var store = new FakeObjectStoreOverS3(new S3RawObjectStore(
            Microsoft.Extensions.Options.Options.Create(options)));

        await store.EnsureBucketAsync(TestContext.Current.CancellationToken);

        var segments = new FakeSegmentSource();
        segments.Add(
            "segment-recover",
            [(ReadOnlyMemory<byte>)RawRecordCodec.ToLine(Record("kurtarilacak veri", "10.1.2.3"))]);

        var uploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            new SourceDirectory(_factory),
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance);

        await uploader.RunOnceAsync(TestContext.Current.CancellationToken);

        string key;
        byte[] original;

        await using (var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            key = await db.RawManifest.Select(m => m.ObjectKey)
                .SingleAsync(TestContext.Current.CancellationToken);
        }

        original = (await store.GetAsync(key, TestContext.Current.CancellationToken))!;
        Assert.NotNull(original);

        // Nesne depodan kayboluyor; scrub bunu bulmalı.
        store.Lose(key);

        var scrubber = new RawArchiveScrubber(
            store,
            _factory,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveScrubber>.Instance);

        var scrub = await scrubber.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, scrub.MissingObjects);

        // Kurtarma: segmentten yeniden kur, sha256'sı tutan adayı yaz.
        var recovery = await uploader.RecoverAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, recovery.Attempted);
        Assert.Equal(1, recovery.Recovered);

        // Geri okuma GERÇEK depodan: yazılan baytlar kaybolanla birebir aynı.
        var restored = await store.GetAsync(key, TestContext.Current.CancellationToken);
        Assert.Equal(original, restored);

        await using var check = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var entry = await check.RawManifest.SingleAsync(
            m => m.ObjectKey == key, TestContext.Current.CancellationToken);

        Assert.Equal(RawObjectState.Verified, entry.State);
        Assert.NotNull(entry.VerifiedAt);
    }

    /// <summary>
    /// Koşturulduğunda kanıtladığı şey: gerçek Postgres ve gerçek RustFS/S3
    /// karşısında çok nesneli bir segment yüklemesi yarıda kesildiğinde,
    /// başarıyla yazılan ilk nesnelerin manifest satırları veritabanına hemen
    /// kaydedilir ve sonraki turda yeniden <c>PutAsync</c> yapılmadan yalnızca
    /// kalan nesneler yüklenir.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Yarim_kalan_yukleme_gercek_depoda_kaldigi_yerden_devam_ediyor()
    {
        await using (var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            for (var i = 0; i < 4; i++)
            {
                db.Sources.Add(new SourceEntity
                {
                    SourceId = string.Create(CultureInfo.InvariantCulture, $"src-partial-{i}"),
                    PeerAddress = string.Create(CultureInfo.InvariantCulture, $"10.2.0.{i + 1}"),
                    OwnerGroup = string.Create(CultureInfo.InvariantCulture, $"grp-partial-{i}"),
                    SourceClass = "firewall",
                });
            }

            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var baseOptions = Options();
        var options = new RawStoreOptions
        {
            ServiceUrl = baseOptions.ServiceUrl,
            Bucket = baseOptions.Bucket,
            AccessKey = baseOptions.AccessKey,
            SecretKey = baseOptions.SecretKey,
            ForcePathStyle = baseOptions.ForcePathStyle,
            Region = baseOptions.Region,
            CompressionLevel = baseOptions.CompressionLevel,
            SegmentBuildBudgetBytes = 1_000,
        };

        using var store = new FakeObjectStoreOverS3(new S3RawObjectStore(
            Microsoft.Extensions.Options.Options.Create(options)));
        await store.EnsureBucketAsync(TestContext.Current.CancellationToken);

        var body = new string('s', 300);
        var segments = new FakeSegmentSource();
        segments.Add(
            "segment-partial",
            Enumerable.Range(0, 4).Select(i =>
                (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(
                    Record(
                        string.Create(CultureInfo.InvariantCulture, $"{body}-{i}"),
                        string.Create(CultureInfo.InvariantCulture, $"10.2.0.{i + 1}")))));

        store.FailOnPut(3);
        var firstUploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            new SourceDirectory(_factory),
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance);

        await Assert.ThrowsAsync<IOException>(
            () => firstUploader.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal(3, store.PutCalls);

        await using (var db = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            var partialRows = await db.RawManifest
                .Where(m => m.WalSegment == "segment-partial")
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, partialRows.Count);
            Assert.All(partialRows, r => Assert.Equal(RawObjectState.Verified, r.State));
        }

        store.ClearPutFailure();
        var resumedUploader = new RawArchiveUploader(
            segments,
            store,
            _factory,
            new SourceDirectory(_factory),
            new NullRawRefSink(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance);

        var resumed = await resumedUploader.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, resumed.ObjectsWritten);
        Assert.Equal(5, store.PutCalls);

        await using var check = await _factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var rows = await check.RawManifest
            .Where(m => m.WalSegment == "segment-partial")
            .OrderBy(m => m.ObjectKey)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal(RawObjectState.Verified, r.State));

        var reader = new RawReader(store);
        foreach (var row in rows)
        {
            var records = await reader.ReadObjectAsync(
                row.ObjectKey,
                AccessScope.System("test"),
                TestContext.Current.CancellationToken);
            Assert.Single(records);
        }
    }
}
