using System.Globalization;
using System.Text;
using System.Threading.Channels;
using LogAnalyzer.Contracts;
using LogAnalyzer.ControlPlane;
using LogAnalyzer.Storage.Raw;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace LogAnalyzer.UnitTests;

public sealed class RawArchiveUploaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryControlPlaneFactory _factory = new();
    private readonly CountingFailingObjectStore _store = new();
    private readonly InMemorySegmentSource _segments = new();
    private readonly FakeTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RawArchiveUploader CreateUploader(RawStoreOptions options, IRawSegmentSource? segmentSource = null) => new(
        segmentSource ?? _segments,
        _store,
        _factory,
        new SourceDirectory(_factory),
        new NoOpRawRefSink(),
        Options.Create(options),
        NullLogger<RawArchiveUploader>.Instance,
        _time);

    private async Task SeedSourcesAsync(int count, string groupPrefix = "grp")
    {
        await using var db = await _factory.CreateDbContextAsync(Ct);
        for (var i = 0; i < count; i++)
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"src-{i:D2}");
            var group = string.Create(CultureInfo.InvariantCulture, $"{groupPrefix}-{i:D2}");
            db.Sources.Add(new SourceEntity
            {
                SourceId = id,
                PeerAddress = id,
                OwnerGroup = group,
                SourceClass = "firewall",
            });
        }

        await db.SaveChangesAsync(Ct);
    }

    private static RawRecord MakeRecord(string sourceKey, DateTimeOffset timestamp, byte[] body, int sequence) => new()
    {
        EventId = new Guid(
            sequence,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0),
        ReceivedAt = timestamp,
        SourceKey = sourceKey,
        Body = body,
    };

    [Fact]
    public async Task Yuz_yirmi_sekiz_megabaytlik_segmentte_acik_kurucu_butcesi_asilmiyor()
    {
        const int GroupCount = 16;
        const int Hours = 4;
        const int LineCount = 32_768;

        await SeedSourcesAsync(GroupCount);

        var options = new RawStoreOptions(); // Varsayılan SegmentBuildBudgetBytes (16 MiB)
        var body = new byte[3_000];
        Array.Fill(body, (byte)'x');

        var source = new StreamingSyntheticSegmentSource(
            "segment-128m",
            Now,
            () => Enumerable.Range(0, LineCount).Select(i =>
            {
                var sourceKey = string.Create(CultureInfo.InvariantCulture, $"src-{i % GroupCount:D2}");
                var ts = Now.AddHours(i % Hours);
                return (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(MakeRecord(sourceKey, ts, body, i));
            }));

        var sources = new SourceDirectory(_factory);
        await sources.RefreshAsync(Ct);

        var uploader = new RawArchiveUploader(
            source,
            _store,
            _factory,
            sources,
            new NoOpRawRefSink(),
            Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance,
            _time);

        long peakOpenBytes = 0;
        long totalUncompressedBytes = 0;
        var totalEvents = 0;
        var objectCount = 0;

        foreach (var (_, built) in uploader.BuildObjects(
                     "segment-128m",
                     openBytes =>
                     {
                         if (openBytes > peakOpenBytes)
                         {
                             peakOpenBytes = openBytes;
                         }
                     }))
        {
            objectCount++;
            totalEvents += built.EventCount;
            foreach (var r in built.Refs)
            {
                totalUncompressedBytes += r.Length + 1L;
            }
        }

        Assert.Equal(LineCount, totalEvents);
        Assert.True(
            totalUncompressedBytes >= 128L * 1024 * 1024,
            string.Create(CultureInfo.InvariantCulture, $"Toplam bayt={totalUncompressedBytes}"));
        Assert.True(
            objectCount > 8,
            string.Create(CultureInfo.InvariantCulture, $"Nesne sayısı={objectCount}"));
        Assert.True(peakOpenBytes > 0);
        Assert.True(
            peakOpenBytes <= options.SegmentBuildBudgetBytes,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Açık kurucu bütçesi aşıldı: tepe={peakOpenBytes}, bütçe={options.SegmentBuildBudgetBytes}"));
    }

    [Fact]
    public async Task Ayni_segment_iki_kez_kuruldugunda_sinirlar_ve_sha256_birebir_ayni()
    {
        await SeedSourcesAsync(6);

        var body = Encoding.UTF8.GetBytes(new string('a', 350));
        var lines = Enumerable.Range(0, 24)
            .Select(i =>
            {
                var sourceKey = string.Create(CultureInfo.InvariantCulture, $"src-{i % 6:D2}");
                var ts = Now.AddHours(i % 2);
                return (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(MakeRecord(sourceKey, ts, body, i));
            })
            .ToArray();

        _segments.Add("seg-det", lines);

        var sources = new SourceDirectory(_factory);
        await sources.RefreshAsync(Ct);

        var options = new RawStoreOptions { SegmentBuildBudgetBytes = 2_000 };
        var uploader = new RawArchiveUploader(
            _segments,
            _store,
            _factory,
            sources,
            new NoOpRawRefSink(),
            Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance,
            _time);

        var first = uploader.BuildObjects("seg-det").ToList();
        var second = uploader.BuildObjects("seg-det").ToList();

        Assert.True(first.Count > 4);
        Assert.Equal(first.Count, second.Count);

        for (var i = 0; i < first.Count; i++)
        {
            Assert.Equal(first[i].GroupKey, second[i].GroupKey);
            Assert.Equal(first[i].Built.Sha256, second[i].Built.Sha256);
            Assert.Equal(first[i].Built.ByteSize, second[i].Built.ByteSize);
            Assert.Equal(first[i].Built.EventCount, second[i].Built.EventCount);
            Assert.Equal(first[i].Built.Refs, second[i].Built.Refs);
        }
    }

    [Fact]
    public async Task Butce_esitliginde_grup_anahtari_sirasi_belirlenimci_kazaniyor()
    {
        await using (var db = await _factory.CreateDbContextAsync(Ct))
        {
            db.Sources.AddRange(
                new SourceEntity { SourceId = "src-a", PeerAddress = "src-a", OwnerGroup = "alpha", SourceClass = "firewall" },
                new SourceEntity { SourceId = "src-b", PeerAddress = "src-b", OwnerGroup = "betaa", SourceClass = "firewall" },
                new SourceEntity { SourceId = "src-c", PeerAddress = "src-c", OwnerGroup = "gamma", SourceClass = "firewall" });
            await db.SaveChangesAsync(Ct);
        }

        var body = Encoding.UTF8.GetBytes(new string('z', 300));
        var lineA = (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(MakeRecord("src-a", Now, body, 1));
        var lineB = (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(MakeRecord("src-b", Now, body, 2));
        var lineC = (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(MakeRecord("src-c", Now, body, 3));

        // İki satır açık kalabilir (~1220 B <= 1500 B), üçüncü gelince eşit
        // boyuttaki ikiliden ordinal sırası küçük olan "alpha" önce tahliye edilmeli.
        _segments.Add("seg-ab", [lineA, lineB, lineC]);
        _segments.Add("seg-ba", [lineB, lineA, lineC]);

        var sources = new SourceDirectory(_factory);
        await sources.RefreshAsync(Ct);

        var uploader = new RawArchiveUploader(
            _segments,
            _store,
            _factory,
            sources,
            new NoOpRawRefSink(),
            Options.Create(new RawStoreOptions { SegmentBuildBudgetBytes = 1_500 }),
            NullLogger<RawArchiveUploader>.Instance,
            _time);

        var firstOrder = uploader.BuildObjects("seg-ab").ToList();
        var reversedOrder = uploader.BuildObjects("seg-ba").ToList();

        Assert.Equal(3, firstOrder.Count);
        Assert.Equal(3, reversedOrder.Count);
        Assert.Equal("alpha", firstOrder[0].GroupKey.OwnerGroup);
        Assert.Equal("alpha", reversedOrder[0].GroupKey.OwnerGroup);
    }

    [Fact]
    public async Task Butce_altinda_kurtarma_kayip_nesneyi_sha256_ile_geri_yukluyor()
    {
        await SeedSourcesAsync(5);

        var body = Encoding.UTF8.GetBytes(new string('r', 300));
        var lines = Enumerable.Range(0, 5)
            .Select(i => (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(
                MakeRecord(string.Create(CultureInfo.InvariantCulture, $"src-{i:D2}"), Now, body, i)))
            .ToArray();

        _segments.Add("seg-recover", lines);

        var options = new RawStoreOptions { SegmentBuildBudgetBytes = 1_000 };
        var uploader = CreateUploader(options);
        var uploaded = await uploader.RunOnceAsync(Ct);
        Assert.Equal(5, uploaded.ObjectsWritten);

        RawManifestEntity target;
        await using (var db = await _factory.CreateDbContextAsync(Ct))
        {
            target = (await db.RawManifest
                .Where(m => m.WalSegment == "seg-recover")
                .OrderBy(m => m.ObjectKey)
                .ToListAsync(Ct))[2];
        }

        var original = await _store.GetAsync(target.ObjectKey, Ct);
        Assert.NotNull(original);

        _store.Inner.Lose(target.ObjectKey);
        await using (var db = await _factory.CreateDbContextAsync(Ct))
        {
            var row = await db.RawManifest.SingleAsync(m => m.ObjectKey == target.ObjectKey, Ct);
            row.State = RawObjectState.Missing;
            await db.SaveChangesAsync(Ct);
        }

        var recovery = await CreateUploader(options).RecoverAsync(Ct);
        Assert.Equal(1, recovery.Attempted);
        Assert.Equal(1, recovery.Recovered);
        Assert.Equal(original, await _store.GetAsync(target.ObjectKey, Ct));
    }

    [Fact]
    public async Task Yarim_kalan_tur_sonraki_turda_yazilan_nesneleri_yeniden_yazmiyor()
    {
        await SeedSourcesAsync(5);

        var body = Encoding.UTF8.GetBytes(new string('p', 300));
        var lines = Enumerable.Range(0, 5)
            .Select(i => (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(
                MakeRecord(string.Create(CultureInfo.InvariantCulture, $"src-{i:D2}"), Now, body, i)))
            .ToArray();

        _segments.Add("seg-partial", lines);

        var options = new RawStoreOptions { SegmentBuildBudgetBytes = 1_000 };
        _store.FailOnPut(3);

        var uploader = CreateUploader(options);
        await Assert.ThrowsAsync<IOException>(() => uploader.RunOnceAsync(Ct));

        Assert.Equal(3, _store.PutCalls);
        Assert.Equal(2, _store.Inner.Written.Count);

        await using (var db = await _factory.CreateDbContextAsync(Ct))
        {
            // İlk iki nesnenin manifest satırı hemen yazılmış olmalı (öksüz yok).
            Assert.Equal(2, await db.RawManifest.CountAsync(m => m.WalSegment == "seg-partial", Ct));
        }

        _store.ClearFailure();
        var resumed = await uploader.RunOnceAsync(Ct);

        Assert.Equal(3, resumed.ObjectsWritten);
        Assert.Equal(6, _store.PutCalls);

        await using (var db = await _factory.CreateDbContextAsync(Ct))
        {
            Assert.Equal(5, await db.RawManifest.CountAsync(m => m.WalSegment == "seg-partial", Ct));
        }

        // Aynı örnek ve yeniden başlatmayı taklit eden yeni örnek tekrar yazmamalı.
        var third = await uploader.RunOnceAsync(Ct);
        var restarted = await CreateUploader(options).RunOnceAsync(Ct);

        Assert.Equal(0, third.ObjectsWritten);
        Assert.Equal(0, restarted.ObjectsWritten);
        Assert.Equal(6, _store.PutCalls);
    }

    [Fact]
    public async Task Yarim_yuklenmis_segment_suresi_dolsa_da_silinmiyor()
    {
        await SeedSourcesAsync(5);

        var body = Encoding.UTF8.GetBytes(new string('t', 300));
        var lines = Enumerable.Range(0, 5)
            .Select(i => (ReadOnlyMemory<byte>)RawRecordCodec.ToLine(
                MakeRecord(string.Create(CultureInfo.InvariantCulture, $"src-{i:D2}"), Now, body, i)))
            .ToArray();

        _segments.Add("seg-retention", lines);

        var options = new RawStoreOptions
        {
            SegmentBuildBudgetBytes = 1_000,
            SegmentRetention = TimeSpan.FromHours(48),
        };

        _store.FailOnPut(3);
        var uploader = CreateUploader(options);
        await Assert.ThrowsAsync<IOException>(() => uploader.RunOnceAsync(Ct));

        // İlk 2 nesnenin süresi dolsa da segment yarım kaldığı için silinmemeli.
        _time.Advance(TimeSpan.FromHours(49));
        _store.FailOnPut(4);
        await Assert.ThrowsAsync<IOException>(() => uploader.RunOnceAsync(Ct));
        Assert.DoesNotContain("seg-retention", _segments.Deleted);

        // Kalan nesne de yüklendikten hemen sonra: yeni nesnelerin saklama süresi
        // yeni başladığı için segment hâlâ silinmez.
        _store.ClearFailure();
        var completed = await uploader.RunOnceAsync(Ct);
        Assert.Equal(3, completed.ObjectsWritten);
        Assert.Equal(0, completed.SegmentsDeleted);
        Assert.DoesNotContain("seg-retention", _segments.Deleted);

        // Tüm nesnelerin saklama penceresi dolunca silinir.
        _time.Advance(TimeSpan.FromHours(49));
        var expired = await uploader.RunOnceAsync(Ct);
        Assert.Equal(1, expired.SegmentsDeleted);
        Assert.Contains("seg-retention", _segments.Deleted);
    }

    [Fact]
    public async Task Basarisiz_turlarda_geri_cekilme_ustel_buyur_ve_basarida_sifirlanir()
    {
        var time = new TrackingFakeTimeProvider(Now);
        var options = new RawStoreOptions
        {
            UploadInterval = TimeSpan.FromSeconds(30),
            MaxFailureBackoff = TimeSpan.FromMinutes(10),
        };

        var uploader = new RawArchiveUploader(
            _segments,
            _store,
            _factory,
            new SourceDirectory(_factory),
            new NoOpRawRefSink(),
            Options.Create(options),
            NullLogger<RawArchiveUploader>.Instance,
            time);

        var scrubber = new RawArchiveScrubber(
            _store,
            _factory,
            Options.Create(options),
            NullLogger<RawArchiveScrubber>.Instance,
            time);

        using var service = new RawArchiveService(
            uploader,
            scrubber,
            _store,
            _factory,
            Options.Create(options),
            NullLogger<RawArchiveService>.Instance,
            time);

        var shouldFail = true;
        var attempts = 0;

        using var cts = new CancellationTokenSource();
        var loopTask = service.RunLoopAsync(
            "yükleyici",
            options.UploadInterval,
            _ =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref shouldFail))
                {
                    throw new IOException("depo erişilemiyor");
                }

                return Task.CompletedTask;
            },
            cts.Token);

        var expectedBackoffs = new[]
        {
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(120),
            TimeSpan.FromSeconds(240),
            TimeSpan.FromSeconds(480),
            TimeSpan.FromSeconds(600),
            TimeSpan.FromSeconds(600),
        };

        // İlk hata -> 60s; 59s ilerletme 2. denemeyi başlatmamalı, +1s başlatmalı.
        var firstDelay = await time.Delays.Reader.ReadAsync(Ct);
        Assert.Equal(expectedBackoffs[0], firstDelay);
        time.Advance(TimeSpan.FromSeconds(59));
        await Task.Yield();
        Assert.Equal(1, Volatile.Read(ref attempts));
        time.Advance(TimeSpan.FromSeconds(1));

        for (var i = 1; i < expectedBackoffs.Length; i++)
        {
            var delay = await time.Delays.Reader.ReadAsync(Ct);
            Assert.Equal(expectedBackoffs[i], delay);
            if (i == expectedBackoffs.Length - 1)
            {
                Volatile.Write(ref shouldFail, false);
            }

            time.Advance(delay);
        }

        // Başarılı tur: aralık 30s'ye sıfırlanmalı.
        var successDelay = await time.Delays.Reader.ReadAsync(Ct);
        Assert.Equal(TimeSpan.FromSeconds(30), successDelay);

        // Tekrar hata: geri çekilme yeniden 60s'den başlamalı.
        Volatile.Write(ref shouldFail, true);
        time.Advance(successDelay);
        var restartDelay = await time.Delays.Reader.ReadAsync(Ct);
        Assert.Equal(TimeSpan.FromSeconds(60), restartDelay);

        await cts.CancelAsync();
        await loopTask;
    }

    [Fact]
    public void Scrub_araligi_ust_sinirdan_buyukse_geri_cekilme_araligi_kisaltmiyor()
    {
        var maxBackoff = TimeSpan.FromMinutes(10);

        Assert.Equal(
            TimeSpan.FromHours(6),
            RawArchiveService.ComputeNextDelay(TimeSpan.FromHours(6), maxBackoff, 3));

        Assert.Equal(
            maxBackoff,
            RawArchiveService.ComputeNextDelay(TimeSpan.FromSeconds(30), maxBackoff, 1_000));
    }

    public void Dispose() => _factory.Dispose();

    private sealed class StreamingSyntheticSegmentSource(
        string segmentId,
        DateTimeOffset sealedAt,
        Func<IEnumerable<ReadOnlyMemory<byte>>> lineFactory) : IRawSegmentSource
    {
        public IReadOnlyList<PendingSegment> ListPending() => [new PendingSegment(segmentId, sealedAt)];

        public IEnumerable<ReadOnlyMemory<byte>> ReadLines(string id) =>
            string.Equals(id, segmentId, StringComparison.Ordinal) ? lineFactory() : [];

        public void Delete(string id)
        {
        }
    }

    private sealed class CountingFailingObjectStore : IRawObjectStore
    {
        private int _putCalls;
        private int? _failOnPut;

        public InMemoryObjectStore Inner { get; } = new();

        public int PutCalls => Volatile.Read(ref _putCalls);

        public void FailOnPut(int putNumber) => _failOnPut = putNumber;

        public void ClearFailure() => _failOnPut = null;

        public Task EnsureBucketAsync(CancellationToken cancellationToken = default) =>
            Inner.EnsureBucketAsync(cancellationToken);

        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _putCalls);
            if (_failOnPut == call)
            {
                throw new IOException(
                    string.Create(CultureInfo.InvariantCulture, $"Simulated failure on PutAsync #{call}"));
            }

            return Inner.PutAsync(key, content, cancellationToken);
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Inner.GetAsync(key, cancellationToken);

        public Task<RawObjectInfo?> HeadAsync(string key, CancellationToken cancellationToken = default) =>
            Inner.HeadAsync(key, cancellationToken);
    }

    private sealed class TrackingFakeTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public Channel<TimeSpan> Delays { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > TimeSpan.Zero)
            {
                Delays.Writer.TryWrite(dueTime);
            }

            return timer;
        }
    }
}
