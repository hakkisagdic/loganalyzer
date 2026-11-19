using System.Text.Json;
using LogAnalyzer.Lite.Configuration;
using LogAnalyzer.Lite.Models;

namespace LogAnalyzer.Lite.Services;

/// <summary>
/// Olay halka tamponu ve disk spool'u.
///
/// <para>
/// <b>Spool tek bir arka plan döngüsünden yazılıyor</b> ve kapanışta son bir
/// kez boşaltılıyor (<see cref="StopAsync"/>). Eski hâli her olay için ayrı
/// bir <c>Task.Run</c> açıyordu; kapanış sırasında yarım kalan yazımın ya da
/// son olayın kaybolmadığını söyleyen hiçbir şey yoktu.
/// </para>
///
/// <para>
/// <b>Boş depoya örnek olay eklenmiyor.</b> Eski hâli depo boşsa
/// <c>TRK-INIT-*</c> adında sahte bir olay yazıyordu; birim yanlış
/// bağlandığında "1 olay" görünüyor ve sessizce boş başlamayı
/// maskeliyordu. Boş depo artık boş görünüyor ve açılışta kaç olay
/// yüklendiği loglanıyor.
/// </para>
///
/// <para>
/// <b>Tam trafik günlüğü:</b> gelen ve giden çağrıların hepsi (başarılı olanlar
/// dahil) saklanıyor; <see cref="LiteSettings.MaxEvents"/> ve
/// <see cref="LiteSettings.RetentionHours"/> sınırlıyor. Hiçbir alan ham olarak
/// saklanmaz: bkz. <see cref="TrafficRedactor"/>.
/// </para>
/// </summary>
internal sealed class IncidentFlightRecorder : IHostedService, IDisposable
{
    public const string StorageFileName = "incidents-flight-recorder.json";

    private const int MaxQueryLimit = 1000;

    private static readonly JsonSerializerOptions StorageJson = new() { WriteIndented = true };

    private readonly AlertWebhookNotifier _notifier;
    private readonly LiteStorage _storage;
    private readonly ILogger<IncidentFlightRecorder> _logger;
    private readonly LiteSettings _settings;
    private readonly List<IncidentRecord> _events = new();
    private readonly DateTime _startTime = DateTime.UtcNow;
    private readonly object _diskLock = new();

    // En fazla bir bekleyen yazım: iki olay arka arkaya gelirse tek yazım yeter.
    private readonly SemaphoreSlim _saveSignal = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private Task _saveLoop = Task.CompletedTask;
    private int _stopRequested;

    private long _totalIngested;
    private long _successfulRequests;
    private long _errorCount;
    private long _inboundCount;
    private long _outboundCount;
    private long _purgedCount;
    private long _diskWriteFailures;
    private double _totalDurationMs;
    private DateTime? _lastIncidentTime;

    public IncidentFlightRecorder(AlertWebhookNotifier notifier, LiteStorage storage, LiteSettings settings, ILogger<IncidentFlightRecorder> logger)
    {
        _notifier = notifier;
        _settings = settings;
        _storage = storage;
        _logger = logger;

        // Diskten mevcut kaydedilmiş olayları geri yükle (Persistence / Spool recovery)
        LoadFromDisk();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _saveLoop = Task.Run(() => SaveLoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Döngüyü durdurur ve son boşaltmayı yapar. <b>İdempotent ve
    /// <see cref="Dispose"/>'dan sonra da güvenli</b>: barındırıcı bu yöntemi
    /// birden fazla kez çağırabiliyor ve sıra garanti değil (ölçüldü:
    /// <c>WebApplicationFactory</c> kapanışında <c>RunAsync</c>'in kendi
    /// durdur+at yolu fabrikanın <c>StopAsync</c>'iyle yarışıyor). İptal yalnızca
    /// bir kez yapılıyor; son boşaltma her çağrıda — yazım kilitli ve aynı
    /// içeriği yazıyor.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (TryRequestStop())
        {
            try
            {
                await _saveLoop.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Döngü iptalle bitiyor; son boşaltma aşağıda.
            }
        }

        SaveToDisk();
    }

    public void Dispose()
    {
        // StopAsync hiç çağrılmadıysa döngü asılı kalmasın.
        TryRequestStop();
        _stopping.Dispose();
        _saveSignal.Dispose();
    }

    /// <returns>Durdurmayı bu çağrı istediyse <c>true</c>.</returns>
    private bool TryRequestStop()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
        {
            return false;
        }

        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Eşzamanlı bir Dispose kaynağı çoktan bıraktı; döngü de onunla bitti.
        }

        return true;
    }

    public IngestResponse Ingest(IngestRequest request)
    {
        var duration = request.DurationMs ?? 0;
        var status = request.HttpStatus ?? 200;
        var isError = status >= 400
                      || request.IsBusinessFailure
                      || string.Equals(request.Level, "Error", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(request.Level, "Fatal", StringComparison.OrdinalIgnoreCase)
                      || (!string.IsNullOrWhiteSpace(request.ErrorMessage) && !string.Equals(request.Level, "Info", StringComparison.OrdinalIgnoreCase));

        var metadata = TrafficRedactor.RedactMetadata(request.Metadata);

        var trackingId = string.IsNullOrWhiteSpace(request.TrackingId)
            ? $"{(isError ? "ERR" : "TRK")}-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}"
            : request.TrackingId!;

        var direction = !string.IsNullOrWhiteSpace(request.Direction)
            ? request.Direction!
            : (metadata.TryGetValue("direction", out var mdDir) && !string.IsNullOrWhiteSpace(mdDir) ? mdDir : "Inbound");

        var level = !string.IsNullOrWhiteSpace(request.Level)
            ? request.Level!
            : (status >= 500 ? "Fatal" : (isError ? "Error" : "Info"));

        var requestPayload = TrafficRedactor.RedactPayload(request.RequestPayload, out var requestTruncated);
        var responsePayload = TrafficRedactor.RedactPayload(request.ResponsePayload, out var responseTruncated);

        var record = new IncidentRecord
        {
            Id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id!,
            TrackingId = trackingId,
            CorrelationId = request.CorrelationId ?? (metadata.TryGetValue("correlationId", out var cid) ? cid : null),
            TraceId = request.TraceId ?? (metadata.TryGetValue("traceId", out var tid) ? tid : null),
            TenantId = request.TenantId ?? (metadata.TryGetValue("tenantId", out var tnt) ? tnt : "default"),
            Direction = direction,
            Provider = request.Provider ?? (metadata.TryGetValue("provider", out var prv) ? prv : null),
            Operation = request.Operation ?? (metadata.TryGetValue("operation", out var op) ? op : null),
            Timestamp = request.Timestamp ?? DateTime.UtcNow,
            Level = level,
            IsIncident = isError,
            IsBusinessFailure = request.IsBusinessFailure,
            Source = request.Source ?? "IntegrationGateway",
            Endpoint = TrafficRedactor.RedactText(request.Endpoint) ?? "/",
            HttpMethod = request.HttpMethod ?? "POST",
            HttpStatus = status,
            DurationMs = duration,
            ClientIp = request.ClientIp,
            ErrorMessage = TrafficRedactor.RedactText(isError ? (request.ErrorMessage ?? $"HTTP Error {status}") : request.ErrorMessage),
            ExceptionType = request.ExceptionType,
            StackTrace = TrafficRedactor.RedactText(request.StackTrace),
            RequestHeaders = TrafficRedactor.RedactHeaders(request.RequestHeaders),
            RequestPayload = requestPayload,
            ResponsePayload = responsePayload,
            RequestBytes = request.RequestBytes,
            ResponseBytes = request.ResponseBytes,
            RequestSha256 = request.RequestSha256,
            ResponseSha256 = request.ResponseSha256,
            RequestCaptureComplete = (request.RequestCaptureComplete ?? true) && !requestTruncated,
            ResponseCaptureComplete = (request.ResponseCaptureComplete ?? true) && !responseTruncated,
            Metadata = metadata,
        };

        RecordEvent(record);

        return new IngestResponse
        {
            Success = true,
            TrackingId = trackingId,
            IsIncident = isError,
            Message = isError
                ? "Incident captured and persisted in flight recorder."
                : "Event captured and persisted in flight recorder.",
        };
    }

    private void RecordEvent(IncidentRecord record)
    {
        lock (_diskLock)
        {
            var existing = _events.FindIndex(e => string.Equals(e.Id, record.Id, StringComparison.OrdinalIgnoreCase));

            if (existing >= 0)
            {
                _events[existing] = record;
            }
            else
            {
                _events.Add(record);
                _totalIngested++;
                _totalDurationMs += record.DurationMs;

                if (string.Equals(record.Direction, "Outbound", StringComparison.OrdinalIgnoreCase))
                {
                    _outboundCount++;
                }
                else
                {
                    _inboundCount++;
                }

                if (record.IsIncident)
                {
                    _errorCount++;
                    _lastIncidentTime = record.Timestamp;
                }
                else
                {
                    _successfulRequests++;
                }

                ApplyRetentionLocked();
            }
        }

        // Arka planda diske spool et (tek döngü, birleştirilmiş yazım)
        ScheduleSave();

        // Slack / Discord Webhook alarm bildirimi
        if (record.IsIncident)
        {
            _notifier.NotifyIncident(record);
        }
    }

    private void ApplyRetentionLocked()
    {
        var cutoff = DateTime.UtcNow.AddHours(-_settings.RetentionHours);
        var expired = _events.RemoveAll(e => e.Timestamp < cutoff);
        _purgedCount += expired;

        while (_events.Count > _settings.MaxEvents)
        {
            // Kapasite baskısında önce en eski başarılı kayıt gider; olaylar daha uzun yaşar.
            var idx = _events.FindIndex(e => !e.IsIncident);
            _events.RemoveAt(idx < 0 ? 0 : idx);
            _purgedCount++;
        }
    }

    public IReadOnlyList<IncidentRecord> GetIncidents(
        int limit = 50,
        string? search = null,
        string? level = null,
        string? source = null,
        string? direction = null,
        string? tenantId = null,
        bool? incidentsOnly = null)
    {
        List<IncidentRecord> snapshot;

        lock (_diskLock)
        {
            snapshot = _events.ToList();
        }

        var query = snapshot.AsEnumerable();

        if (incidentsOnly == true)
        {
            query = query.Where(i => i.IsIncident);
        }

        if (!string.IsNullOrWhiteSpace(level))
        {
            query = query.Where(i => string.Equals(i.Level, level, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(direction))
        {
            query = query.Where(i => string.Equals(i.Direction, direction, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(tenantId) && !string.Equals(tenantId, "all", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(i => string.Equals(i.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            query = query.Where(i => i.Source.Contains(source, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(i =>
                i.TrackingId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (i.CorrelationId != null && i.CorrelationId.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                i.Endpoint.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (i.Provider != null && i.Provider.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                (i.Operation != null && i.Operation.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                (i.ErrorMessage != null && i.ErrorMessage.Contains(search, StringComparison.OrdinalIgnoreCase)));
        }

        return query.OrderByDescending(i => i.Timestamp).Take(Math.Clamp(limit, 1, MaxQueryLimit)).ToList();
    }

    public IncidentRecord? GetIncident(string idOrTrackingId)
    {
        if (string.IsNullOrWhiteSpace(idOrTrackingId))
        {
            return null;
        }

        lock (_diskLock)
        {
            return _events.FirstOrDefault(i =>
                string.Equals(i.Id, idOrTrackingId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.TrackingId, idOrTrackingId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.CorrelationId, idOrTrackingId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public FlightRecorderStats GetStats()
    {
        lock (_diskLock)
        {
            var avgDuration = _totalIngested > 0 ? (_totalDurationMs / _totalIngested) : 0;

            return new FlightRecorderStats
            {
                TotalIngested = _totalIngested,
                SuccessfulRequests = _successfulRequests,
                ErrorCount = _errorCount,
                ActiveIncidents = _events.Count(e => e.IsIncident),
                StoredEvents = _events.Count,
                InboundCount = _inboundCount,
                OutboundCount = _outboundCount,
                PurgedCount = _purgedCount,
                DiskWriteFailures = Interlocked.Read(ref _diskWriteFailures),
                RetentionHours = _settings.RetentionHours,
                MaxEvents = _settings.MaxEvents,
                AvgDurationMs = Math.Round(avgDuration, 2),
                UptimeSeconds = (long)(DateTime.UtcNow - _startTime).TotalSeconds,
                LastIncidentTime = _lastIncidentTime,
                Mode = "Lite (Full Traffic & Incident Flight Recorder - Spool Active)",
            };
        }
    }

    public PurgeResponse Purge(PurgeRequest request)
    {
        PurgeResponse response;

        lock (_diskLock)
        {
            var cutoff = DateTime.UtcNow.AddHours(-Math.Max(1, request.KeepLastHours));
            var removed = _events.RemoveAll(i => i.Timestamp < cutoff || !i.IsIncident);
            _purgedCount += removed;

            if (request.ResetStats)
            {
                _successfulRequests = 0;
                _errorCount = _events.Count;
            }

            response = new PurgeResponse
            {
                PurgedIncidents = removed,
                RemainingIncidents = _events.Count,
                Message = $"Purge complete. Removed {removed} records; retained {_events.Count} within SLA window.",
            };
        }

        SaveToDisk();

        return response;
    }

    private void ScheduleSave()
    {
        try
        {
            _saveSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Zaten bekleyen bir yazım var; o yazım bu olayı da kapsayacak.
        }
        catch (ObjectDisposedException)
        {
            // Kapanış sonrası gelen olay; son boşaltma çoktan yapıldı.
        }
    }

    private async Task SaveLoopAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await _saveSignal.WaitAsync(stopping);
            SaveToDisk();
        }
    }

    private void SaveToDisk()
    {
        try
        {
            lock (_diskLock)
            {
                _storage.WriteAtomic(StorageFileName, JsonSerializer.Serialize(_events, StorageJson));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Sunucuyu düşürmüyor ama artık sessiz de değil.
            Interlocked.Increment(ref _diskWriteFailures);
            _logger.LogError(error, "Incident spool could not be written to {File}.", StorageFileName);
        }
    }

    private void LoadFromDisk()
    {
        string? json;

        try
        {
            json = _storage.ReadText(StorageFileName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Incident spool '{StorageFileName}' cannot be read.", error);
        }

        if (json is null)
        {
            _logger.LogInformation("No incident spool found in the data directory; starting empty.");
            return;
        }

        List<IncidentRecord>? items;

        try
        {
            items = JsonSerializer.Deserialize<List<IncidentRecord>>(json);
        }
        catch (JsonException)
        {
            // Bozuk dosyanın üstüne yazmak veri kaybı; kenara alınıyor.
            var quarantined = _storage.Quarantine(StorageFileName);
            _logger.LogError("Incident spool could not be parsed; moved aside as {File}. Starting empty.", quarantined);
            return;
        }

        if (items is null)
        {
            return;
        }

        lock (_diskLock)
        {
            foreach (var item in items)
            {
                _events.Add(item with
                {
                    IsIncident = item.IsIncident
                                 || item.HttpStatus >= 400
                                 || item.IsBusinessFailure
                                 || string.Equals(item.Level, "Error", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(item.Level, "Fatal", StringComparison.OrdinalIgnoreCase),
                });
            }

            _totalIngested = _events.Count;
            _errorCount = _events.Count(x => x.IsIncident);
            _successfulRequests = _events.Count - _errorCount;
            _inboundCount = _events.Count(x => !string.Equals(x.Direction, "Outbound", StringComparison.OrdinalIgnoreCase));
            _outboundCount = _events.Count - _inboundCount;
            _totalDurationMs = _events.Sum(x => x.DurationMs);
            _lastIncidentTime = _events.Where(x => x.IsIncident).OrderByDescending(x => x.Timestamp).FirstOrDefault()?.Timestamp;
        }

        _logger.LogInformation("Loaded {Count} incidents from the incident spool.", items.Count);
    }
}
