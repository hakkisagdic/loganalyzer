using System.Text.RegularExpressions;

namespace LogAnalyzer.Lite.Services;

/// <summary>
/// Trafik günlüğüne yazılmadan ÖNCE sır ve kişisel veriyi maskeler. Günlük
/// diske yazıldığı ve arayüzde gösterildiği için ham değer hiçbir yerde
/// tutulmaz. Maskeleme "en iyi çaba"dır ama alan bazında açıktır:
/// başlıklar, JSON yükleri, sorgu dizgesi / serbest metin ve metadata.
/// </summary>
internal static partial class TrafficRedactor
{
    public const string Mask = "***";
    public const int MaxPayloadChars = 32768;

    /// <summary>Değeri sır ya da kişisel veri olan alan adları (JSON anahtarı / metadata anahtarı).</summary>
    private const string SensitiveKeys =
        "password|parola|sifre|şifre|passphrase|apiKey|api_key|secret|clientSecret|client_secret|webhookSecret|" +
        "accessToken|access_token|refreshToken|refresh_token|idToken|token|authorization|pfxPassword|donglePin|pin|" +
        "cloudHsmApiKey|restApiToken|integratorPassword|cvv|cvc|cardNumber|card_number|pan|iban|" +
        "tckn|tcKimlikNo|identityNumber|nationalId|email|e-?mail|phone|telefon|gsm|msisdn";

    [GeneratedRegex("\"(?<k>" + SensitiveKeys + ")\"\\s*:\\s*(\"[^\"]*\"|[-+]?\\d[\\d.]*|true|false)", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSecret();

    [GeneratedRegex(@"(?m)^((?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Api-Key|X-Session-Token|X-Support-Service-Token|X-LogAnalyzer-Ingest-Token|X-LogAnalyzer-Admin-Token|[^\r\n:]*?(?:Secret|Password|Token|Api-Key|Pin)))\s*:\s*.*$", RegexOptions.IgnoreCase)]
    private static partial Regex SecretHeader();

    // Sorgu dizgesi ve serbest metindeki key=value / key: value biçimi.
    [GeneratedRegex("(?<k>\\b(?:" + SensitiveKeys + "))(?<sep>\\s*[=:]\\s*)(?<v>[^\\s&;,\"']+)", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex AuthScheme();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}\b")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"\bTR\d{2}(?:\s?\d{4}){5}\s?\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Iban();

    // 13-19 haneli kart numarası (boşluk / tire ayraçlı olabilir).
    [GeneratedRegex(@"\b(?:\d[ -]?){13,19}\b")]
    private static partial Regex CardNumber();

    private static bool IsSensitiveKey(string key) =>
        SensitiveKeyExact().IsMatch(key.Trim());

    [GeneratedRegex("^(?:" + SensitiveKeys + ")$", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveKeyExact();

    public static string? RedactHeaders(string? headers) =>
        string.IsNullOrWhiteSpace(headers) ? headers : RedactText(SecretHeader().Replace(headers, "$1: " + Mask));

    /// <summary>Serbest metin, uç adresi, hata iletisi, yığın izi.</summary>
    public static string? RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var result = AuthScheme().Replace(text, "${scheme} " + Mask);
        result = Jwt().Replace(result, Mask);
        result = KeyValueSecret().Replace(result, "${k}${sep}" + Mask);
        result = Email().Replace(result, Mask);
        result = Iban().Replace(result, Mask);
        result = CardNumber().Replace(result, m => LooksLikeCard(m.Value) ? Mask : m.Value);
        return result;
    }

    public static string? RedactPayload(string? payload, out bool truncated)
    {
        truncated = false;

        if (string.IsNullOrEmpty(payload))
        {
            return payload;
        }

        var result = JsonSecret().Replace(payload, m => $"\"{m.Groups["k"].Value}\":\"{Mask}\"");
        result = RedactText(result)!;

        if (result.Length > MaxPayloadChars)
        {
            result = result[..MaxPayloadChars] + "\n... [KIRPILDI: 32KB Limit]";
            truncated = true;
        }

        return result;
    }

    public static Dictionary<string, string> RedactMetadata(Dictionary<string, string>? metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (metadata is null)
        {
            return result;
        }

        foreach (var (key, value) in metadata)
        {
            result[key] = IsSensitiveKey(key) ? Mask : RedactText(value) ?? string.Empty;
        }

        return result;
    }

    // Luhn: rastgele uzun sayıları (sipariş no, zaman damgası) kart sanmamak için.
    private static bool LooksLikeCard(string candidate)
    {
        var digits = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();

        if (digits.Length is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var alternate = false;

        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i];

            if (alternate)
            {
                d *= 2;

                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            alternate = !alternate;
        }

        return sum % 10 == 0;
    }
}
