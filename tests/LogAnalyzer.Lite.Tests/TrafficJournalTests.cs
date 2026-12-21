using System.Net.Http.Json;
using System.Text.Json;

namespace LogAnalyzer.Lite.Tests;

/// <summary>
/// <b>Trafik günlüğü.</b> Gelen ve giden çağrıların hepsi (başarılı olanlar
/// dahil) saklanır; sır ve kişisel veri depoya yazılmadan önce maskelenir.
/// </summary>
public sealed class TrafficJournalTests
{
    // Açıkça sahte değerler.
    private const string FakeBearer = "fake-bearer-value-123456";
    private const string FakePassword = "fake-pass-value";
    private const string FakeEmail = "someone@example.invalid";
    private const string FakeCard = "4111 1111 1111 1111";
    private const string FakeIban = "TR330006100519786457841326";
    private const string FakeTckn = "10000000146";

    private static async Task Post(HttpClient client, object body, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/ingest", body, ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Gelen_ve_giden_cagrilar_basarili_olanlar_dahil_kaydediliyor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDataDirectory();
        await using var app = new LiteAppFactory(dir.DataPath);
        var client = app.CreateClient();

        await Post(client, new { trackingId = "TRK-IN", direction = "Inbound", httpStatus = 200, endpoint = "/in" }, ct);
        await Post(client, new { trackingId = "TRK-OUT", direction = "Outbound", httpStatus = 200, endpoint = "/out" }, ct);
        await Post(client, new { trackingId = "TRK-OUT-ERR", direction = "Outbound", httpStatus = 504, endpoint = "/out" }, ct);

        var all = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/events?limit=100", ct) ?? [];
        Assert.Equal(3, all.Length);

        var outbound = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/events?direction=Outbound", ct) ?? [];
        Assert.Equal(2, outbound.Length);

        var onlyIncidents = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/events?incidentsOnly=true", ct) ?? [];
        Assert.Equal("TRK-OUT-ERR", Assert.Single(onlyIncidents).GetProperty("trackingId").GetString());

        var stats = await client.GetFromJsonAsync<JsonElement>("/api/v1/stats", ct);
        Assert.Equal(1, stats.GetProperty("inboundCount").GetInt64());
        Assert.Equal(2, stats.GetProperty("outboundCount").GetInt64());
    }

    [Fact]
    public async Task Sirlar_ve_kisisel_veri_depoya_yazilmadan_maskeleniyor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDataDirectory();
        string spool;

        await using (var app = new LiteAppFactory(dir.DataPath))
        {
            var client = app.CreateClient();

            await Post(client, new
            {
                trackingId = "TRK-PII",
                direction = "Outbound",
                httpStatus = 500,
                endpoint = $"/pay?token={FakeBearer}&order=7",
                errorMessage = $"Failed for {FakeEmail}, iban {FakeIban}, card {FakeCard}",
                stackTrace = $"at X() password={FakePassword}",
                requestHeaders = $"Authorization: Bearer {FakeBearer}\nContent-Type: application/json",
                requestPayload = $"{{\"password\":\"{FakePassword}\",\"tckn\":\"{FakeTckn}\",\"email\":\"{FakeEmail}\",\"amount\":10}}",
                responsePayload = $"{{\"accessToken\":\"{FakeBearer}\",\"note\":\"Bearer {FakeBearer}\"}}",
                metadata = new Dictionary<string, string> { ["apiKey"] = FakePassword, ["note"] = FakeEmail },
            }, ct);

            // Diske değil, API yanıtına da ham değer çıkmamalı.
            var api = await client.GetStringAsync("/api/v1/events", ct);
            AssertMasked(api);
        }

        spool = await File.ReadAllTextAsync(dir.File(Services.IncidentFlightRecorder.StorageFileName), ct);
        AssertMasked(spool);
        using var parsed = JsonDocument.Parse(spool);
        var stored = Assert.Single(parsed.RootElement.EnumerateArray());
        Assert.Contains("\"amount\":10", stored.GetProperty("requestPayload").GetString(), StringComparison.Ordinal); // sır olmayan alan korunuyor
        Assert.Contains("Content-Type: application/json", stored.GetProperty("requestHeaders").GetString(), StringComparison.Ordinal);
    }

    private static void AssertMasked(string json)
    {
        foreach (var raw in new[] { FakeBearer, FakePassword, FakeEmail, FakeIban, FakeCard, FakeTckn })
        {
            Assert.DoesNotContain(raw, json, StringComparison.Ordinal);
        }

        Assert.Contains("***", json, StringComparison.Ordinal);
    }
}
