using System.Globalization;
using System.Text.Json;

namespace UniversalAI.Benchmarks;

/// <summary>Independent Open-Meteo reference requests, separate from the agent and MCP server.</summary>
internal sealed class Day17WeatherOracle(HttpClient client)
{
    internal const string SourceUrl = "https://open-meteo.com/en/docs/historical-weather-api";
    internal const string TemperatureField = "temperature_2m_max";
    internal const string PrecipitationField = "precipitation_sum";

    internal async Task<Day17WeatherBenchmark.Location[]> FindAsync(string city,
        List<Day17WeatherBenchmark.HttpEvidence> evidence, CancellationToken ct)
    {
        string url = "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(city) +
            "&count=20&language=ru&format=json";
        using var document = await ReadAsync(url, evidence, ct);
        return document.RootElement.GetProperty("results").EnumerateArray().Select(x =>
            new Day17WeatherBenchmark.Location(x.GetProperty("id").GetInt32(), Text(x, "name"),
                Text(x, "admin1"), Text(x, "country"), Text(x, "country_code"),
                x.GetProperty("latitude").GetDouble(), x.GetProperty("longitude").GetDouble(),
                Text(x, "timezone"))).ToArray();
    }

    internal async Task<Day17WeatherBenchmark.WeatherReading> ReadWeatherAsync(Day17WeatherBenchmark.Location place,
        string date, List<Day17WeatherBenchmark.HttpEvidence> evidence, CancellationToken ct)
    {
        string url = FormattableString.Invariant(
            $"https://archive-api.open-meteo.com/v1/archive?latitude={place.Latitude:R}&longitude={place.Longitude:R}&start_date={date}&end_date={date}&daily={TemperatureField},{PrecipitationField}&timezone={Uri.EscapeDataString(place.Timezone)}");
        using var document = await ReadAsync(url, evidence, ct);
        var day = document.RootElement.GetProperty("daily");
        var units = document.RootElement.GetProperty("daily_units");
        if (day.GetProperty("time").EnumerateArray().Single().GetString() != date)
            throw new InvalidDataException("Прямой запрос к Open-Meteo вернул другую дату.");
        return new(place, date, day.GetProperty(TemperatureField).EnumerateArray().Single().GetDecimal(),
            Text(units, TemperatureField), day.GetProperty(PrecipitationField).EnumerateArray().Single().GetDecimal(),
            Text(units, PrecipitationField), SourceUrl);
    }

    private async Task<JsonDocument> ReadAsync(string url, List<Day17WeatherBenchmark.HttpEvidence> evidence,
        CancellationToken ct)
    {
        int? statusCode = null;
        string? body = null;
        string? error = null;
        try
        {
            using var response = await client.GetAsync(url, ct);
            statusCode = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(body);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally { evidence.Add(new(url, statusCode, body, error)); }
    }

    private static string Text(JsonElement value, string field) =>
        value.TryGetProperty(field, out var property) ? property.GetString() ?? "" : "";
}
