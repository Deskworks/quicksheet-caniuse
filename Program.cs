using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuickSheetCanIUse;

// Can I Use browser compatibility lookup.
// Uses the caniuse-db JSON data fetched from the jsDelivr CDN (free, no API key).
// Caches results for 1 hour.
class Program
{
    // Partial data index fetched from jsDelivr CDN — lightweight features list with support data
    const string DataUrl = "https://cdn.jsdelivr.net/npm/caniuse-db@1/fulldata-json/data-2.0.json";

    // Browser display names (subset of most common)
    static readonly (string Key, string Label)[] Browsers = new[]
    {
        ("chrome", "Chrome"), ("firefox", "Firefox"), ("safari", "Safari"),
        ("edge", "Edge"), ("opera", "Opera"), ("samsung", "Samsung"),
        ("ios_saf", "iOS Safari"), ("and_chr", "Android Chr"),
    };

    static CanIUseData? _cachedData;
    static DateTime _cacheExpiry = DateTime.MinValue;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    static string _activationId = "";
    static int _anchorRow = 0;
    static int _anchorCol = 0;

    static async Task Main()
    {
        var sb = new StringBuilder();
        await foreach (var line in ReadLinesAsync())
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var msg = JsonDocument.Parse(line);
                var type = msg.RootElement.GetProperty("type").GetString();

                if (type == "init")
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        type = "register",
                        name = "quicksheet-caniuse",
                        version = "1.0.0",
                        prefix = "caniuse"
                    }));
                }
                else if (type == "activate")
                {
                    _activationId = msg.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    _anchorRow = msg.RootElement.TryGetProperty("row", out var rEl) ? rEl.GetInt32() : 0;
                    _anchorCol = msg.RootElement.TryGetProperty("col", out var cEl) ? cEl.GetInt32() : 0;

                    var query = "";
                    if (msg.RootElement.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
                    {
                        var parts = paramsEl.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
                        query = string.Join(" ", parts).Trim();
                    }
                    else if (msg.RootElement.TryGetProperty("value", out var valEl))
                    {
                        // value is like "caniuse: css-grid" — strip prefix
                        var raw = valEl.GetString() ?? "";
                        var colon = raw.IndexOf(':');
                        query = colon >= 0 ? raw[(colon + 1)..].Trim() : raw.Trim();
                    }

                    var cells = await LookupAsync(query);
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        type = "write",
                        id = _activationId,
                        cells
                    }));
                }
            }
            catch { /* ignore malformed */ }
        }
    }

    static async Task<object[]> LookupAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return MakeCells(new[] { "Usage: caniuse: <feature>", "e.g.  caniuse: css-grid", "      caniuse: flexbox", "      caniuse: webassembly" });

        try
        {
            var data = await GetDataAsync();
            if (data == null)
                return MakeCells(new[] { "⚠ Could not load caniuse-db data", "Check network connection" });

            // Find matching features
            var q = query.ToLowerInvariant().Trim();
            var matches = data.Features
                .Where(f =>
                    f.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    f.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    f.Key.Replace("-", " ").Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Key.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 :
                              f.Key.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .Take(1)
                .ToList();

            if (matches.Count == 0)
            {
                // Try fuzzy: any word match
                var words = q.Split(' ', '-');
                matches = data.Features
                    .Where(f => words.All(w =>
                        f.Key.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                        f.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    .Take(1)
                    .ToList();
            }

            if (matches.Count == 0)
            {
                // Show top suggestions
                var suggestions = data.Features
                    .Where(f => f.Key.Contains(q.Split(' ')[0], StringComparison.OrdinalIgnoreCase) ||
                                f.Title.Contains(q.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .Select(f => $"  • {f.Key}")
                    .ToList();
                var lines = new List<string> { $"❌ No match for: {query}" };
                if (suggestions.Count > 0)
                {
                    lines.Add("Similar features:");
                    lines.AddRange(suggestions);
                }
                return MakeCells(lines.ToArray());
            }

            var feat = matches[0];
            var lines2 = new List<string>();
            lines2.Add($"🌐 {feat.Title}");
            lines2.Add($"   ID: {feat.Key}  |  Status: {feat.Status}");
            lines2.Add($"   Usage: {feat.UsageGlobal:P1} of all users");
            if (!string.IsNullOrWhiteSpace(feat.Spec))
                lines2.Add($"   Spec: {TruncUrl(feat.Spec, 60)}");
            lines2.Add("");

            // Browser support table
            lines2.Add("  Browser        Support");
            lines2.Add("  ─────────────────────────────────");
            foreach (var (key, label) in Browsers)
            {
                if (feat.Support.TryGetValue(key, out var support))
                {
                    var (emoji, since) = ParseSupport(support);
                    lines2.Add($"  {label,-14} {emoji}  {since}");
                }
            }

            if (!string.IsNullOrWhiteSpace(feat.Notes))
            {
                lines2.Add("");
                lines2.Add("  Notes:");
                foreach (var note in WrapText(feat.Notes, 55))
                    lines2.Add($"    {note}");
            }

            return MakeCells(lines2.ToArray());
        }
        catch (Exception ex)
        {
            return MakeCells(new[] { $"⚠ Error: {ex.Message}" });
        }
    }

    static (string emoji, string label) ParseSupport(string support)
    {
        // support values: "y 1.0", "n", "a 12", "p", "u", "x", "d"
        if (string.IsNullOrEmpty(support)) return ("❓", "unknown");
        var first = support[0];
        var version = support.Length > 2 ? support[2..].Trim() : "";
        return first switch
        {
            'y' => ("✅", string.IsNullOrEmpty(version) ? "Supported" : $"Since {version}"),
            'a' => ("🟡", string.IsNullOrEmpty(version) ? "Partial" : $"Partial since {version}"),
            'n' => ("❌", "Not supported"),
            'p' => ("🔌", "Via polyfill"),
            'u' => ("❓", "Unknown"),
            'x' => ("⚙️", "Prefixed"),
            'd' => ("🚫", "Disabled"),
            _ => ("❓", support)
        };
    }

    static object[] MakeCells(string[] lines)
    {
        return lines.Select((text, i) => (object)new { r = _anchorRow + i, c = _anchorCol, v = text }).ToArray();
    }

    static string TruncUrl(string url, int max)
        => url.Length <= max ? url : url[..max] + "…";

    static IEnumerable<string> WrapText(string text, int width)
    {
        // Strip HTML tags
        text = Regex.Replace(text, "<[^>]+>", "");
        var words = text.Split(' ');
        var line = new StringBuilder();
        foreach (var word in words)
        {
            if (line.Length + word.Length + 1 > width)
            {
                if (line.Length > 0) { yield return line.ToString(); line.Clear(); }
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    static async Task<CanIUseData?> GetDataAsync()
    {
        if (_cachedData != null && DateTime.UtcNow < _cacheExpiry)
            return _cachedData;

        var json = await Http.GetStringAsync(DataUrl);
        var root = JsonDocument.Parse(json).RootElement;

        var features = new List<FeatureInfo>();
        if (root.TryGetProperty("data", out var dataEl))
        {
            foreach (var feat in dataEl.EnumerateObject())
            {
                var title = feat.Value.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? feat.Name : feat.Name;
                var status = feat.Value.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "" : "";
                var spec = feat.Value.TryGetProperty("spec", out var specEl) ? specEl.GetString() ?? "" : "";
                var notes = feat.Value.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? "" : "";

                // Global usage
                double usage = 0;
                if (feat.Value.TryGetProperty("usage_perc_y", out var uEl))
                    usage = uEl.TryGetDouble(out var d) ? d : 0;

                // Support per browser
                var support = new Dictionary<string, string>();
                if (feat.Value.TryGetProperty("stats", out var statsEl))
                {
                    foreach (var (bKey, _) in Browsers)
                    {
                        if (statsEl.TryGetProperty(bKey, out var bEl))
                        {
                            // Get the latest version support value
                            string? latest = null;
                            foreach (var ver in bEl.EnumerateObject().Reverse())
                            {
                                var v = ver.Value.GetString() ?? "";
                                // Pick the most recent non-unknown entry
                                if (!string.IsNullOrEmpty(v) && v != "u")
                                {
                                    latest = $"{v[0]} {ver.Name}";
                                    break;
                                }
                            }
                            support[bKey] = latest ?? "u";
                        }
                    }
                }

                features.Add(new FeatureInfo(feat.Name, title, status, spec, notes, usage / 100.0, support));
            }
        }

        _cachedData = new CanIUseData(features);
        _cacheExpiry = DateTime.UtcNow.AddHours(1);
        return _cachedData;
    }

    static async IAsyncEnumerable<string> ReadLinesAsync()
    {
        while (true)
        {
            var line = await Console.In.ReadLineAsync();
            if (line == null) yield break;
            yield return line;
        }
    }
}

record FeatureInfo(string Key, string Title, string Status, string Spec, string Notes, double UsageGlobal, Dictionary<string, string> Support);
record CanIUseData(List<FeatureInfo> Features);
