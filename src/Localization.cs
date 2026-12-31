using System.Text.Json;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// Loads Blacksmith Orders JSON localization files (en, fr, pl, ru) with fallback to English.
/// Zero file I/O after initialization; lookup is O(1) dictionary hit.
/// </summary>
public sealed class ModLocale
{
    readonly Dictionary<string, string> _en = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _active = new(StringComparer.Ordinal);
    readonly string _folder;
    string _resolvedLanguage = "en";

    public ModLocale(string modFolder, string gameLanguage)
    {
        _folder = Path.Combine(modFolder, "Localization");
        LoadFile("en", _en);
        SetLanguage("auto", gameLanguage);
    }

    public string ActiveLanguage => _resolvedLanguage;

    public void SetLanguage(string preference, string gameLanguage)
    {
        string code = Normalize(preference, gameLanguage);
        if (string.Equals(code, _resolvedLanguage, StringComparison.Ordinal) && _active.Count > 0) return;

        _resolvedLanguage = code;
        _active.Clear();
        if (code != "en")
            LoadFile(code, _active);
    }

    public string Get(string key)
    {
        if (_active.TryGetValue(key, out string? value) && !string.IsNullOrEmpty(value)) return value;
        if (_en.TryGetValue(key, out string? fallback) && !string.IsNullOrEmpty(fallback)) return fallback;
        return key;
    }

    public string Format(string key, string placeholder, string value) =>
        Get(key).Replace(placeholder, value, StringComparison.Ordinal);

    public string GradeName(int tierIndex) => Get($"artisan.grade.{Math.Clamp(tierIndex, 0, 5)}");

    public string CategoryName(int category) => Get($"artisan.category.{category}");

    public static string Normalize(string preference, string gameLanguage)
    {
        string candidate = string.IsNullOrWhiteSpace(preference) || preference.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? gameLanguage
            : preference;

        if (candidate.StartsWith("fr", StringComparison.OrdinalIgnoreCase)) return "fr";
        if (candidate.StartsWith("pl", StringComparison.OrdinalIgnoreCase)) return "pl";
        if (candidate.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) return "ru";
        return "en";
    }

    void LoadFile(string code, Dictionary<string, string> target)
    {
        string path = Path.Combine(_folder, $"{code}.json");
        if (!File.Exists(path)) return;

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith('_')) continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                    target[prop.Name] = prop.Value.GetString() ?? "";
            }
        }
        catch
        {
            // Keep previously loaded entries or fall back to English keys.
        }
    }
}
