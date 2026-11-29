using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniversalAI.WeatherMcp;

internal sealed class OpenMeteoClient(HttpClient http, string? traceFile) : IDisposable
{
    private const string GeocodingApi = "https://geocoding-api.open-meteo.com/v1/search";
    private const string ArchiveApi = "https://archive-api.open-meteo.com/v1/archive";
    private readonly SemaphoreSlim _traceLock = new(1);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<WeatherLocation[]> SearchAsync(string city, string? qualifier, string? countryCode,
        CancellationToken ct)
    {
        string term = qualifier == null ? city : $"{city}, {qualifier}";
        string url = $"{GeocodingApi}?name={Uri.EscapeDataString(term)}&count=20&language=ru&format=json";
        if (countryCode != null) url += $"&countryCode={countryCode}";
        var response = await ReadAsync<GeocodingResponse>(new Uri(url), ct);
        return (response.Results ?? [])
            .Where(place => place.FeatureCode?.StartsWith("PPL", StringComparison.Ordinal) == true &&
                place.Id > 0 && !string.IsNullOrWhiteSpace(place.Name) &&
                place.Latitude is >= -90 and <= 90 && place.Longitude is >= -180 and <= 180 &&
                !string.IsNullOrWhiteSpace(place.Timezone))
            .DistinctBy(place => place.Id)
            .Select(place => new WeatherLocation(place.Id, place.Name!, place.Region ?? "Регион не указан",
                place.Country ?? place.CountryCode ?? "Страна не указана", place.CountryCode, place.Latitude!.Value,
                place.Longitude!.Value, place.Timezone!))
            .ToArray();
    }

    public async Task<WeatherReading?> GetDayAsync(WeatherLocation place, string date, CancellationToken ct)
    {
        var url = new Uri(FormattableString.Invariant(
            $"{ArchiveApi}?latitude={place.Latitude:R}&longitude={place.Longitude:R}&start_date={date}&end_date={date}&daily=temperature_2m_max,precipitation_sum&timezone={Uri.EscapeDataString(place.Timezone)}"));
        var result = await ReadAsync<ArchiveResponse>(url, ct);
        var day = result.Daily;
        var units = result.Units;
        if (day?.Dates is not [var actualDate] || actualDate != date ||
            day.MaximumTemperatures is not [double temperature] || !double.IsFinite(temperature) ||
            day.PrecipitationTotals is not [double precipitation] || !double.IsFinite(precipitation) ||
            units == null || string.IsNullOrWhiteSpace(units.Temperature) || string.IsNullOrWhiteSpace(units.Precipitation))
        {
            return null;
        }
        return new(temperature, units.Temperature, precipitation, units.Precipitation);
    }

    private async Task<T> ReadAsync<T>(Uri uri, CancellationToken ct)
    {
        string? body = null;
        string? error = null;
        int? statusCode = null;
        try
        {
            using var response = await http.GetAsync(uri, ct);
            statusCode = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new OpenMeteoException($"Open-Meteo вернул HTTP {statusCode}.");
            return JsonSerializer.Deserialize<T>(body, Json) ??
                throw new OpenMeteoException("Open-Meteo вернул пустой ответ.");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException or OpenMeteoException)
        {
            error = e.Message;
            throw;
        }
        finally
        {
            if (traceFile != null)
            {
                var row = JsonSerializer.Serialize(new { uri = uri.AbsoluteUri, statusCode, body, error }, Json);
                await _traceLock.WaitAsync();
                try { await File.AppendAllTextAsync(traceFile, row + "\n"); }
                finally { _traceLock.Release(); }
            }
        }
    }

    public void Dispose() => _traceLock.Dispose();

    private sealed record GeocodingResponse(GeocodingPlace[]? Results);
    private sealed record GeocodingPlace(long Id, string? Name, double? Latitude, double? Longitude, string? Timezone,
        [property: JsonPropertyName("feature_code")] string? FeatureCode,
        [property: JsonPropertyName("admin1")] string? Region,
        string? Country,
        [property: JsonPropertyName("country_code")] string? CountryCode);

    private sealed record ArchiveResponse(ArchiveDay? Daily,
        [property: JsonPropertyName("daily_units")] ArchiveUnits? Units);

    private sealed record ArchiveDay([property: JsonPropertyName("time")] string[]? Dates,
        [property: JsonPropertyName("temperature_2m_max")] double?[]? MaximumTemperatures,
        [property: JsonPropertyName("precipitation_sum")] double?[]? PrecipitationTotals);

    private sealed record ArchiveUnits([property: JsonPropertyName("temperature_2m_max")] string? Temperature,
        [property: JsonPropertyName("precipitation_sum")] string? Precipitation);
}

internal sealed record WeatherLocation(long Id, string City, string Region, string Country, string? CountryCode,
    double Latitude, double Longitude, string Timezone);

internal sealed record WeatherReading(double Temperature, string TemperatureUnit, double Precipitation, string PrecipitationUnit);

internal sealed class OpenMeteoException(string message) : Exception(message);

/// <summary>Replays explicit saved source responses in the offline test process.</summary>
internal sealed class FixtureWeatherHandler : HttpMessageHandler
{
    private readonly Dictionary<string, FixtureResponse> _responses;

    public FixtureWeatherHandler(string path)
    {
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path), OpenMeteoClient.Json)
            ?? throw new InvalidDataException("Пустой файл контрольных ответов Open-Meteo.");
        _responses = fixture.Responses.ToDictionary(item => new Uri(item.Uri).AbsoluteUri, StringComparer.Ordinal);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_responses.TryGetValue(request.RequestUri!.AbsoluteUri, out var fixture))
            throw new HttpRequestException($"Нет контрольного ответа Open-Meteo для {request.RequestUri.AbsoluteUri}.");

        return Task.FromResult(new HttpResponseMessage((HttpStatusCode)fixture.StatusCode)
        {
            Content = new StringContent(fixture.Body.GetRawText(), Encoding.UTF8, "application/json")
        });
    }

    private sealed record Fixture(FixtureResponse[] Responses);
    private sealed record FixtureResponse(string Uri, int StatusCode, JsonElement Body);
}
