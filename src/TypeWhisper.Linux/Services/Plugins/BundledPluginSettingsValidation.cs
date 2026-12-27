using System.Globalization;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services.Plugins;

/// <summary>
///     The SDK validates saved settings. Check the bundled providers’ numeric
///     and endpoint rules before the first write. Other providers may use
///     different rules for fields with the same keys.
/// </summary>
internal static class BundledPluginSettingsValidation
{
    private const string Compatible = "com.typewhisper.openai-compatible";

    internal static string? Check(string pluginId, (string Key, string? Value)[] fields)
    {
        var maxTemperature = pluginId switch
        {
            Compatible or "com.typewhisper.cerebras" or "com.typewhisper.fireworks" => 2,
            "com.typewhisper.voxtral" => 1.5,
            _ => 0,
        };
        if (maxTemperature == 0)
            return null;

        foreach (var (key, value) in fields)
        {
            switch (key)
            {
                case "llmRequestTimeoutSeconds" when pluginId == Compatible:
                    // The plugin clamps integer input to 5–3600 seconds.
                    if (!int.TryParse(value, out _))
                        return Loc.Instance["Plugins.InvalidLlmRequestTimeout"];
                    break;
                case "batchEndpoint" when pluginId == Compatible && value == "deployment-scoped":
                    var version = fields.FirstOrDefault(field => field.Key == "apiVersion").Value?.Trim();
                    if (version is not { Length: >= 10 }
                        || !DateOnly.TryParseExact(version.AsSpan(0, 10), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        return Loc.Instance["Plugins.DatedApiVersionRequired"];
                    break;
                case "temperatureMode" when pluginId == "com.typewhisper.fireworks"
                    && value is not ("custom" or "provider-default"):
                    return Loc.Instance["Plugins.InvalidTemperatureMode"];
                case "temperature":
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature)
                        || !double.IsFinite(temperature) || temperature < 0 || temperature > maxTemperature)
                        return Loc.Instance.GetString("Plugins.InvalidTemperature",
                            maxTemperature.ToString(CultureInfo.InvariantCulture));
                    break;
            }
        }

        return null;
    }
}
