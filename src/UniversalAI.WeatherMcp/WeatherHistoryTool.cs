using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UniversalAI.WeatherMcp;

internal sealed class WeatherHistoryTool(OpenMeteoClient archive) : McpServerTool
{
    private const string SourceUrl = "https://open-meteo.com/en/docs/historical-weather-api";

    public override Tool ProtocolTool { get; } = new()
    {
        Name = "get_weather_history",
        Description = "Получает из Open-Meteo максимальную температуру и сумму осадков за одну прошедшую дату по местному времени города. " +
            "Если город неоднозначен, возвращает варианты с регионами и странами для уточнения. " +
            "При уточнении передай название города, исходную дату и выбранный регион или страну.",
        InputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                city = new { type = "string", description = "Название города, например Москва или Спрингфилд." },
                date = new { type = "string", format = "date", description = "Одна прошедшая дата в формате YYYY-MM-DD." },
                region = new { type = "string", description = "Уточнение региона, например Иллинойс. Передаётся только если регион указан." },
                country = new { type = "string", description = "Название страны или код ISO alpha-2. Передаётся только если страна указана." }
            },
            required = new[] { "city", "date" },
            additionalProperties = false
        }),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        }
    };

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var args = request.Params?.Arguments;
        string? city = ReadText(args, "city");
        string? dateText = ReadText(args, "date");
        if (city == null || city.Length < 2)
            return Send(new { status = "error", message = "Укажите название города." }, isError: true);
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return Send(new { status = "error", message = "Укажите одну прошедшую дату в формате YYYY-MM-DD." }, isError: true);
        if (date > DateOnly.FromDateTime(DateTime.UtcNow))
            return Send(new { status = "error", message = "В архиве погоды доступны прошедшие даты." }, isError: true);

        string? region = ReadText(args, "region");
        string? country = ReadText(args, "country");
        string? countryCode = country is { Length: 2 } && country.All(char.IsAsciiLetter)
            ? country.ToUpperInvariant() : null;

        try
        {
            string? qualifier = region ?? (countryCode == null ? country : null);
            var candidates = await archive.SearchAsync(city, qualifier, countryCode, ct);
            // The public search endpoint permits one name qualifier. When both
            // written fields are present, both constrain the same GeoNames ID.
            if (candidates.Length > 0 && region != null && country != null && countryCode == null)
            {
                var countryMatches = await archive.SearchAsync(city, country, null, ct);
                var countryIds = countryMatches.Select(place => place.Id).ToHashSet();
                candidates = candidates.Where(place => countryIds.Contains(place.Id)).ToArray();
            }

            if (candidates.Length == 0)
            {
                return Send(new
                {
                    status = "not_found",
                    message = "Open-Meteo не нашёл город с таким названием и уточнениями."
                }, isError: true);
            }
            if (candidates.Length > 1)
            {
                return Send(new
                {
                    status = "ambiguous", date = dateText, candidates,
                    message = "Уточните город: укажите регион и страну одного из найденных вариантов."
                });
            }

            WeatherLocation location = candidates[0];
            DateTime utcNow = DateTime.UtcNow;
            DateTime localNow = TimeZoneInfo.TryFindSystemTimeZoneById(location.Timezone, out var timezone)
                ? TimeZoneInfo.ConvertTimeFromUtc(utcNow, timezone) : utcNow;
            if (date >= DateOnly.FromDateTime(localNow))
                return Send(new { status = "error", message = "Укажите прошедшую дату по местному времени выбранного города." }, isError: true);

            WeatherReading? reading = await archive.GetDayAsync(location, dateText!, ct);
            if (reading == null)
            {
                return Send(new
                {
                    status = "not_found", date = dateText, location,
                    message = "Open-Meteo не вернул полные данные о температуре и осадках за эту дату."
                }, isError: true);
            }

            return Send(new
            {
                status = "ok", date = dateText, location,
                maximumTemperature = reading.Temperature, reading.TemperatureUnit,
                precipitationSum = reading.Precipitation, reading.PrecipitationUnit,
                sourceUrl = SourceUrl
            });
        }
        catch (OpenMeteoException e)
        {
            return Send(new { status = "error", message = e.Message }, isError: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Send(new { status = "error", message = "Истекло время ожидания ответа Open-Meteo." }, isError: true);
        }
        catch (HttpRequestException)
        {
            return Send(new { status = "error", message = "Не удалось подключиться к Open-Meteo." }, isError: true);
        }
        catch (JsonException)
        {
            return Send(new { status = "error", message = "Open-Meteo вернул ответ неизвестного формата." }, isError: true);
        }
    }

    private static CallToolResult Send<T>(T value, bool isError = false)
    {
        JsonElement result = JsonSerializer.SerializeToElement(value, OpenMeteoClient.Json);
        return new()
        {
            StructuredContent = result,
            Content = [new TextContentBlock { Text = result.GetRawText() }],
            IsError = isError
        };
    }

    private static string? ReadText(IDictionary<string, JsonElement>? args, string name)
    {
        if (args?.TryGetValue(name, out var value) != true || value.ValueKind != JsonValueKind.String)
            return null;
        string? text = value.GetString()?.Trim();
        return text is { Length: > 0 and <= 100 } ? text : null;
    }
}
