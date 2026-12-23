using System.Collections.Concurrent;
using LogAnalyzer.Contracts;
using LogAnalyzer.ControlPlane;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LogAnalyzer.Storage.Raw;

public sealed record UploadReport(int SegmentsProcessed, int ObjectsWritten, int SegmentsDeleted);

/// <param name="Attempted">Kurtarılmaya çalışılan nesne sayısı.</param>
/// <param name="Recovered">Yeniden yazılıp doğrulanan nesne sayısı.</param>
/// <param name="Unrecoverable">
/// Kurtarılamadığı <b>kesinleşen</b> nesneler: kaynak segment yok, yeniden
/// kurulan içerik manifest'le uyuşmuyor, ya da deneme üst sınırı doldu.
/// </param>
public sealed record RecoveryReport(int Attempted, int Recovered, int Unrecoverable);

/// <summary>
/// WAL segmentlerini ham arşive taşır ve manifest'i yazar (F1 §7.0, §7.1).
///
/// <para>
/// Sıralama, RustFS'in veri kaybetmesini <b>varsayarak</b> kuruldu:
/// yükle → <b>geri oku</b> → sha256 karşılaştır → manifest'e <c>verified_at</c>
/// yaz → segmenti saklama süresi dolunca sil. Doğrulanmamış bir segment asla
/// silinmez; yazma başarılı görünüp içerik bozulmuşsa yerel kopya hâlâ elde.
/// </para>
///
/// <para>
/// Kesinti dayanıklılığı: her nesne yazılıp geri okunarak doğrulandıktan hemen
/// sonra manifest satırı veritabanına kaydedilir. Tur yarıda kesilirse daha
/// önce kaydedilmiş nesneler sonraki turda sha256 özetinden tanınarak atlanır;
/// segmentin tamamı yazılmadan segment tamamlanmış sayılmaz ve silinmez.
/// </para>
/// </summary>
public sealed class RawArchiveUploader(
    IRawSegmentSource segments,
    IRawObjectStore store,
    IDbContextFactory<ControlPlaneDbContext> factory,
    SourceDirectory sources,
    IRawRefSink refSink,
    IOptions<RawStoreOptions> options,
    ILogger<RawArchiveUploader> logger,
    TimeProvider? timeProvider = null)
{
    private readonly RawStoreOptions _options = options.Value;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, byte> _completedSegments = new(StringComparer.Ordinal);

    public async Task<UploadReport> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await sources.RefreshAsync(cancellationToken);

        var pending = segments.ListPending();
        PruneCompletedCache(pending);

        var processed = 0;
        var written = 0;

        foreach (var segment in pending)
        {
            written += await UploadSegmentAsync(segment, cancellationToken);
            processed++;
        }

        var deleted = await DeleteExpiredSegmentsAsync(pending, cancellationToken);
        return new UploadReport(processed, written, deleted);
    }

    private void PruneCompletedCache(IReadOnlyList<PendingSegment> pending)
    {
        if (_completedSegments.IsEmpty)
        {
            return;
        }

        var active = new HashSet<string>(pending.Count, StringComparer.Ordinal);
        foreach (var segment in pending)
        {
            active.Add(segment.Id);
        }

        foreach (var key in _completedSegments.Keys)
        {
            if (!active.Contains(key))
            {
                _completedSegments.TryRemove(key, out _);
            }
        }
    }

    private async Task<int> UploadSegmentAsync(PendingSegment segment, CancellationToken cancellationToken)
    {
        if (_completedSegments.ContainsKey(segment.Id))
        {
            return 0;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var existingSha256s = await db.RawManifest
            .AsNoTracking()
            .Where(m => m.WalSegment == segment.Id)
            .Select(m => m.Sha256)
            .ToListAsync(cancellationToken);

        var recordedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sha256 in existingSha256s)
        {
            recordedCounts[sha256] = recordedCounts.TryGetValue(sha256, out var count)
                ? count + 1
                : 1;
        }

        var written = 0;

        foreach (var (groupKey, built) in BuildObjects(segment.Id))
        {
            if (recordedCounts.TryGetValue(built.Sha256, out var remaining) && remaining > 0)
            {
                recordedCounts[built.Sha256] = remaining - 1;
                continue;
            }

            await StoreAsync(groupKey, built, segment.Id, db, cancellationToken);
            written++;
        }

        _completedSegments.TryAdd(segment.Id, 0);
        return written;
    }

    /// <summary>
    /// Segmentteki satırları arşiv nesnelerine dönüştürür — <b>depoya yazmadan</b>.
    ///
    /// <para>
    /// Yükleme ile kurtarma (T40) bu tek yolu paylaşıyor. İkinci bir kurulum
    /// yolu yazmak §9'un yasakladığı kopya olurdu ve ayrışma tam olarak
    /// kurtarmanın yakalayamayacağı yerde ortaya çıkardı: yeniden kurulan nesne
    /// farklı bir sha256 üretir, kurtarma "manifest yanlış" diye durur ve gerçek
    /// sebep başka bir dosyada aranırdı.
    /// </para>
    ///
    /// <para>
    /// <b>Belirlenimci olmak zorunda:</b> aynı segment aynı satırları aynı
    /// sırayla aynı gruplara koyup aynı yerlerde bölmeli. Kurtarmanın nesneyi
    /// sha256'sından tanıması buna dayanıyor. Açık tüm kurucuların toplam
    /// sıkıştırılmamış bayt miktarı <see cref="RawStoreOptions.SegmentBuildBudgetBytes"/>
    /// ile sınırlanır: yeni satır eklendiğinde bütçe aşılacaksa, satır eklenmeden
    /// önce en büyük <see cref="RawObjectBuilder.UncompressedBytes"/> değerine
    /// sahip kurucu (eşitlikte grup anahtarı artan ordinal sırada:
    /// <c>OwnerGroup</c>, <c>Hour</c>, <c>SourceClass</c>) kapatılıp üretilir.
    /// Satır eklendikten sonra <see cref="RawStoreOptions.TargetObjectBytes"/>
    /// veya bütçe aşılırsa (tek satırın bütçeden büyük olması durumu dahil) ilgili
    /// kurucu hemen kapatılıp üretilir; segment sonunda kalan kurucular grup
    /// anahtarı sırasıyla kapatılır.
    /// </para>
    /// </summary>
    internal IEnumerable<(RawObjectKey GroupKey, BuiltRawObject Built)> BuildObjects(
        string segmentId,
        Action<long>? onOpenBytesChanged = null)
    {
        var budget = _options.SegmentBuildBudgetBytes;
        if (budget <= 0)
        {
            throw new InvalidOperationException($"{nameof(RawStoreOptions.SegmentBuildBudgetBytes)} pozitif olmalıdır.");
        }

        var builders = new Dictionary<RawObjectKey, RawObjectBuilder>();
        long openUncompressedBytes = 0;

        foreach (var line in segments.ReadLines(segmentId))
        {
            RawRecord record;
            try
            {
                record = RawRecordCodec.Read(line.Span);
            }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException)
            {
                // Tek bozuk satır yüzünden segmentin tamamını arşivsiz bırakmayız.
                logger.LogWarning(ex, "Segment {Segment} içinde çözülemeyen satır atlandı.", segmentId);
                continue;
            }

            var resolved = sources.Resolve(record.SourceKey);
            var timestamp = record.ObservedAt ?? record.ReceivedAt;
            var groupKey = new RawObjectKey(
                resolved.OwnerGroup,
                new DateTimeOffset(timestamp.UtcDateTime.Date.AddHours(timestamp.UtcDateTime.Hour), TimeSpan.Zero),
                resolved.SourceClass,
                string.Empty);

            // Çözülen kimlikler satıra geri yazılıyor: arşivdeki satır kendi
            // başına anlamlı olmalı, manifest'e bakmadan hangi gruba ait olduğu
            // okunabilmeli.
            var enriched = record with { OwnerGroup = resolved.OwnerGroup, SourceId = resolved.SourceId };
            var encodedLine = RawRecordCodec.ToLine(enriched);
            var lineBytes = encodedLine.Length + 1L;

            while (openUncompressedBytes > 0 && openUncompressedBytes + lineBytes > budget)
            {
                var victimKey = SelectEvictionVictim(builders);
                var victim = builders[victimKey];
                builders.Remove(victimKey);
                openUncompressedBytes -= victim.UncompressedBytes;
                onOpenBytesChanged?.Invoke(openUncompressedBytes);

                if (!victim.IsEmpty)
                {
                    yield return (victimKey, victim.Build(_options.CompressionLevel));
                }
            }

            if (!builders.TryGetValue(groupKey, out var builder))
            {
                builder = new RawObjectBuilder();
                builders[groupKey] = builder;
            }

            builder.Add(record.EventId, timestamp, encodedLine);
            openUncompressedBytes += lineBytes;
            onOpenBytesChanged?.Invoke(openUncompressedBytes);

            if (builder.UncompressedBytes >= _options.TargetObjectBytes || openUncompressedBytes > budget)
            {
                builders.Remove(groupKey);
                openUncompressedBytes -= builder.UncompressedBytes;
                onOpenBytesChanged?.Invoke(openUncompressedBytes);
                yield return (groupKey, builder.Build(_options.CompressionLevel));
            }
        }

        if (builders.Count == 0)
        {
            yield break;
        }

        var remainingKeys = builders.Keys.ToList();
        remainingKeys.Sort(CompareGroupKeys);

        foreach (var groupKey in remainingKeys)
        {
            var builder = builders[groupKey];
            builders.Remove(groupKey);
            openUncompressedBytes -= builder.UncompressedBytes;
            onOpenBytesChanged?.Invoke(openUncompressedBytes);

            if (builder.IsEmpty)
            {
                continue;
            }

            yield return (groupKey, builder.Build(_options.CompressionLevel));
        }
    }

    private static RawObjectKey SelectEvictionVictim(Dictionary<RawObjectKey, RawObjectBuilder> builders)
    {
        RawObjectKey? bestKey = null;
        long bestBytes = -1;

        foreach (var (key, builder) in builders)
        {
            var bytes = builder.UncompressedBytes;
            if (bytes > bestBytes || (bytes == bestBytes && bestKey is not null && CompareGroupKeys(key, bestKey) < 0))
            {
                bestKey = key;
                bestBytes = bytes;
            }
        }

        return bestKey ?? throw new InvalidOperationException("Tahliye edilecek açık kurucu yok.");
    }

    private static int CompareGroupKeys(RawObjectKey left, RawObjectKey right)
    {
        var groupCmp = string.CompareOrdinal(left.OwnerGroup, right.OwnerGroup);
        if (groupCmp != 0)
        {
            return groupCmp;
        }

        var hourCmp = left.Hour.CompareTo(right.Hour);
        if (hourCmp != 0)
        {
            return hourCmp;
        }

        return string.CompareOrdinal(left.SourceClass, right.SourceClass);
    }

    /// <summary>
    /// Kurulmuş nesneyi depoya yazar, geri okuyup doğrular ve manifest satırını
    /// ekler.
    /// </summary>
    private async Task StoreAsync(
        RawObjectKey groupKey,
        BuiltRawObject built,
        string segmentId,
        ControlPlaneDbContext db,
        CancellationToken cancellationToken)
    {
        var key = (groupKey with { Id = Guid.CreateVersion7(built.TsFrom).ToString("N") }).Value;

        await store.PutAsync(key, built.Compressed, cancellationToken);

        // GERİ OKUMA: "yazdım" ile "yazıldı" aynı şey değil. RustFS 1.0-rc olduğu
        // için bu adım atlanmaz — doğrulanmadan segment silinemez.
        var readBack = await store.GetAsync(key, cancellationToken);
        var verified = readBack is not null
            && string.Equals(Sha256Of(readBack), built.Sha256, StringComparison.Ordinal);

        if (!verified)
        {
            logger.LogError(
                "Ham nesne {Key} geri okumada doğrulanamadı — segment {Segment} silinmeyecek.",
                key,
                segmentId);
        }

        var now = _time.GetUtcNow();
        db.RawManifest.Add(new RawManifestEntity
        {
            ObjectKey = key,
            OwnerGroup = groupKey.OwnerGroup,
            Sha256 = built.Sha256,
            ByteSize = built.ByteSize,
            EventCount = built.EventCount,
            TsFrom = built.TsFrom,
            TsTo = built.TsTo,
            UploadedAt = now,
            VerifiedAt = verified ? now : null,
            State = verified ? RawObjectState.Verified : RawObjectState.ChecksumMismatch,
            WalSegment = segmentId,
        });

        // Nesne bazlı manifest kaydı: tur yarıda kesilirse tamamlanan nesneler
        // sonraki turda yeniden yazılmaz (öksüz nesne ve mükerrer PutAsync önlenir).
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        await refSink.RecordAsync(key, built.Refs, cancellationToken);
    }

    /// <summary>
    /// Kayıp ya da bozuk nesneleri yerel WAL segmentinden geri yükler (T40).
    ///
    /// <para>
    /// <b>Neden tespitten tetikleniyor, kendi takviminden değil:</b> bağlayıcı
    /// kısıt saklama penceresi. Kurtarma ayrı bir zamanlamayla koşsaydı tespit
    /// ile kurtarma arasına ikinci bir gecikme girerdi ve 48 saatlik bütçe iki
    /// bağımsız periyot arasında bölünürdü — kimsenin toplamını tutmadığı bir
    /// bütçe. Scrub bir nesneyi <c>Missing</c> işaretlediği turda kurtarma da
    /// koşuyor, yani pencerenin tamamı tespite kalıyor.
    /// </para>
    ///
    /// <para>
    /// <b>Nesne sha256'sından tanınıyor.</b> Segment birden çok nesne üretmiş
    /// olabilir ve manifest hangisinin hangisi olduğunu ayrıca söylemiyor;
    /// yeniden kurulan adaylardan sha256'sı tutan, tanım gereği aranan nesne.
    /// Tutan aday yoksa <b>hiçbir şey yazılmıyor</b>: manifest'in kaydı doğru
    /// kabul ediliyor, sapan taraf kurtarmadır ve yanlış içerikle üzerine
    /// yazmak kaybı sessiz bir bozulmaya çevirirdi.
    /// </para>
    /// </summary>
    public async Task<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        await sources.RefreshAsync(cancellationToken);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var broken = await db.RawManifest
            .Where(m => m.State == RawObjectState.Missing || m.State == RawObjectState.ChecksumMismatch)
            .Where(m => m.RecoveryAttempts < _options.MaxRecoveryAttempts)
            .OrderBy(m => m.RecoveryAttempts)
            .Take(_options.ScrubSampleSize)
            .ToListAsync(cancellationToken);

        var recovered = 0;
        var unrecoverable = 0;

        // Segment başına tek kurulum: aynı segmentten iki nesne kaybolduysa
        // satırları iki kez okumanın anlamı yok ve kurulum en pahalı adım.
        foreach (var group in broken.GroupBy(m => m.WalSegment, StringComparer.Ordinal))
        {
            var needed = new HashSet<string>(group.Select(static m => m.Sha256), StringComparer.Ordinal);
            var candidates = TryBuild(group.Key, needed);

            foreach (var entry in group)
            {
                entry.RecoveryAttempts++;

                if (candidates is null || !candidates.TryGetValue(entry.Sha256, out var match))
                {
                    if (Exhausted(entry))
                    {
                        unrecoverable++;
                    }

                    continue;
                }

                await store.PutAsync(entry.ObjectKey, match.Compressed, cancellationToken);

                var readBack = await store.GetAsync(entry.ObjectKey, cancellationToken);
                var verified = readBack is not null
                    && string.Equals(Sha256Of(readBack), entry.Sha256, StringComparison.Ordinal);

                if (!verified)
                {
                    logger.LogError(
                        "Kurtarılan nesne {Key} geri okumada doğrulanamadı.", entry.ObjectKey);

                    if (Exhausted(entry))
                    {
                        unrecoverable++;
                    }

                    continue;
                }

                entry.State = RawObjectState.Verified;
                entry.VerifiedAt = _time.GetUtcNow();
                recovered++;

                logger.LogInformation(
                    "Ham nesne {Key} segment {Segment}'ten geri yüklendi.",
                    entry.ObjectKey,
                    group.Key);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return new RecoveryReport(broken.Count, recovered, unrecoverable);
    }

    /// <summary>
    /// Deneme hakkı bittiyse durumu kesinleştirir.
    ///
    /// <para>
    /// Sessizce yeniden denemeye devam etmek, bozuk bir S3 yapılandırmasında
    /// sonsuz yeniden yazma döngüsü demekti — ve operatör için "hâlâ deniyor"
    /// ile "artık denemiyor" arasındaki fark, bakması gereken tek şey.
    /// </para>
    /// </summary>
    private bool Exhausted(RawManifestEntity entry)
    {
        if (entry.RecoveryAttempts < _options.MaxRecoveryAttempts)
        {
            return false;
        }

        entry.State = RawObjectState.Unrecoverable;

        logger.LogError(
            "Ham nesne {Key} kurtarılamadı ({Attempts} deneme). Kaynak segment: {Segment}.",
            entry.ObjectKey,
            entry.RecoveryAttempts,
            string.IsNullOrEmpty(entry.WalSegment) ? "(kayıt yok)" : entry.WalSegment);

        return true;
    }

    /// <summary>
    /// Segmenti yeniden kurup yalnızca aranan sha256 özetlerine uyan adayları
    /// tutar. Segment yoksa ya da hiç nesne üretmezse <see langword="null"/>.
    /// </summary>
    private Dictionary<string, BuiltRawObject>? TryBuild(string segmentId, HashSet<string> neededSha256s)
    {
        if (string.IsNullOrEmpty(segmentId))
        {
            return null;
        }

        try
        {
            var matches = new Dictionary<string, BuiltRawObject>(StringComparer.Ordinal);
            var anyBuilt = false;

            foreach (var (_, built) in BuildObjects(segmentId))
            {
                anyBuilt = true;
                if (neededSha256s.Contains(built.Sha256))
                {
                    matches.TryAdd(built.Sha256, built);
                }
            }

            return anyBuilt ? matches : null;
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Segment {Segment} okunamadı; kurtarma bu tur atlanıyor.", segmentId);
            return null;
        }
    }

    /// <summary>
    /// Saklama süresi dolmuş ve <b>tamamı doğrulanmış</b> segmentleri siler
    /// (F1 §7.0 koruma #3).
    /// </summary>
    private async Task<int> DeleteExpiredSegmentsAsync(
        IReadOnlyList<PendingSegment> pending,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var cutoff = _time.GetUtcNow() - _options.SegmentRetention;
        var deleted = 0;

        foreach (var segment in pending)
        {
            // Yarıda kalmış bir segment, ilk nesnelerinin saklama süresi dolmuş
            // olsa bile tamamlanmadan silinmez.
            if (!_completedSegments.ContainsKey(segment.Id))
            {
                continue;
            }

            var rows = await db.RawManifest
                .AsNoTracking()
                .Where(m => m.WalSegment == segment.Id)
                .Select(m => new { m.VerifiedAt, m.State })
                .ToListAsync(cancellationToken);

            // Hiç satır yoksa segment henüz yüklenmemiş demektir — silinmez.
            if (rows.Count == 0)
            {
                continue;
            }

            if (rows.Any(r => r.VerifiedAt is null || r.VerifiedAt > cutoff))
            {
                continue;
            }

            // DURUM da bakılıyor, yalnızca damga değil (T40).
            //
            // Önce doğrulanıp sonra kaybolan bir nesnenin `VerifiedAt`'i dolu
            // kalıyor; yalnızca damgaya bakan kapı o satırı "doğrulanmış ve
            // süresi dolmuş" sayıp segmenti siliyordu. Yani kaybın TESPİT
            // EDİLMİŞ olması kurtarma kaynağını korumuyordu ve kurtarma
            // mekanizması kendi kaynağını sildirebilirdi.
            if (rows.Any(r => r.State is RawObjectState.Missing or RawObjectState.ChecksumMismatch))
            {
                logger.LogWarning(
                    "Segment {Segment} silinmiyor: bağlı nesnelerden biri kayıp ya da bozuk, " +
                    "kurtarmanın kaynağı bu segment.",
                    segment.Id);
                continue;
            }

            segments.Delete(segment.Id);
            _completedSegments.TryRemove(segment.Id, out _);
            deleted++;
        }

        return deleted;
    }

    private static string Sha256Of(byte[] content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
}
