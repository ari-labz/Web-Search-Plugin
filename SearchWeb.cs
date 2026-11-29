using System.Net;
using System.Text;
using System.Text.Json;

/// <summary>search_web: asks SearXNG, one engine at a time in the order set on the plugin's page, and returns numbered results ("[1] Title / URL: … / snippet"). Results that share no word with the
/// query are dropped, because engines pad an empty answer with unrelated pages. Card "web_search" makes ARI draw the search card and count
/// the call against her search budget; a result starting "No relevant results for" tells ARI the search found nothing.</summary>
[Tool("search_web", "Search the web for current results (titles, URLs, snippets). Search a thing by its exact name ('Qwen3.6-35B-A3B'), short and one subject at a time, without filler like 'model' or 'vs'. Add site:reddit.com for opinions. Then read the best pages with fetch_page rather than searching again.",
      Access = ToolAccess.Read, Card = "web_search", TimeoutSeconds = 30)]
public class SearchWeb : Tool
{
    [Param("The search query. Short and literal beats descriptive. Supports operators like site:reddit.com, filetype:pdf.")]
    public string Query = "";

    [Param("Number of results to return (1-10). Defaults to 5.", Optional = true)]
    public int NumResults;

    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(15) };

    public override async Task<string> Run()
    {
        string query = Query.Trim();
        if (query.Length == 0) return "Error: 'query' is required.";
        int count = NumResults > 0 ? Math.Clamp(NumResults, 1, 10) : 5;

        if (ScriptPlugin.Get("websearch") is not WebSearchPlugin { Endpoint: { } endpoint })
            return "Web search isn't available right now: SearXNG is still starting or isn't reachable. See the Web Search plugin's page.";

        // Engines are tried one at a time, in the order set on the plugin's page: the first that returns relevant results answers. An empty
        // list asks SearXNG for all its engines at once, as before.
        List<string> order = WebSearchPlugin.EngineOrder(ScriptPlugin.Get("websearch") as WebSearchPlugin);
        List<string> tried = new();
        List<string> terms = DistinctiveTerms(query);
        int droppedTotal = 0;

        foreach (string engine in order.Count > 0 ? order : [""])
        {
            string url = $"{endpoint}/search?q={Uri.EscapeDataString(query)}&format=json&pageno=1" + (engine.Length > 0 ? $"&engines={Uri.EscapeDataString(engine)}" : "");
            string json;
            try { json = await Http.GetStringAsync(url, Cancelled); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { tried.Add($"{Label(engine)} ({ex.Message})"); continue; }

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("results", out JsonElement results)) { tried.Add($"{Label(engine)} (no results)"); continue; }

            List<(string Title, string Url, string Snippet)> kept = new();
            int dropped = 0;
            foreach (JsonElement r in results.EnumerateArray())
            {
                // With one engine asked for, SearXNG can still answer from another; only that engine's results count here.
                if (engine.Length > 0 && !FromEngine(r, engine)) continue;
                string title   = r.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? "" : "";
                string link    = r.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
                string snippet = r.TryGetProperty("content", out JsonElement c) ? c.GetString() ?? "" : "";
                if (terms.Count > 0 && !terms.Any(term => $"{title} {link} {snippet}".Contains(term, StringComparison.OrdinalIgnoreCase))) { dropped++; continue; }
                if (kept.Count < count) kept.Add((title, link, snippet));
            }
            droppedTotal += dropped;

            if (kept.Count == 0)
            {
                string why = Unresponsive(root, engine) is { Length: > 0 } reason ? reason : dropped > 0 ? "nothing relevant" : "no results";
                tried.Add($"{Label(engine)} ({why})");
                continue;
            }

            StringBuilder sb = new();
            for (int i = 0; i < kept.Count; i++)
            {
                sb.AppendLine($"[{i + 1}] {kept[i].Title}");
                sb.AppendLine($"    URL: {kept[i].Url}");
                if (kept[i].Snippet.Length > 0) sb.AppendLine($"    {kept[i].Snippet}");
                sb.AppendLine();
            }
            if (dropped > 0) sb.AppendLine($"({dropped} unrelated result(s) hidden — they matched none of the search terms.)");
            if (engine.Length > 0) sb.AppendLine($"(via {engine}{(tried.Count > 0 ? $"; tried first: {string.Join(", ", tried)}" : "")})");
            else if (EngineHealth(root, results) is { Length: > 0 } health) { sb.AppendLine(); sb.Append(health); }
            return sb.ToString().TrimEnd();
        }

        StringBuilder none = new();
        none.AppendLine($"No relevant results for \"{query}\".");
        if (droppedTotal > 0)
            none.AppendLine($"{droppedTotal} result(s) came back but none mentioned the search terms at all — that is the search engine padding an empty result set, not evidence about the subject.");
        none.AppendLine();
        none.AppendLine("Do NOT rewrite this query and search again — rephrasing an unindexed term returns the same filler. " +
                        "Do NOT conclude the term is a typo, misremembered, or non-existent: a search finding nothing is a fact about the index, not about the world, " +
                        "and the term is very likely newer than your training data. Either search the exact canonical identifier if you have not yet " +
                        "(e.g. 'Qwen3.6-35B-A3B' rather than 'Qwen 3.6 35B A3B'), or tell the user plainly that your search found nothing and ask them for a source.");
        if (tried.Any(t => !t.EndsWith("(nothing relevant)") && !t.EndsWith("(no results)")))
            none.AppendLine().Append($"[Search degraded: tried {string.Join(", ", tried)}. Treat a missing result as this tool failing, not as proof something does not exist, " +
                                     "and tell the user your search is rate limited so they know why the answer is thin.]");
        return none.ToString().TrimEnd();
    }

    private static string Label(string engine) => engine.Length > 0 ? engine : "all engines";

    private static bool FromEngine(JsonElement result, string engine)
    {
        if (result.TryGetProperty("engines", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            return list.EnumerateArray().Any(e => string.Equals(e.GetString(), engine, StringComparison.OrdinalIgnoreCase));
        return result.TryGetProperty("engine", out JsonElement one) && string.Equals(one.GetString(), engine, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Why SearXNG says this engine didn't answer ("CAPTCHA", "too many requests"), or "" if it isn't listed as down.</summary>
    private static string Unresponsive(JsonElement root, string engine)
    {
        if (!root.TryGetProperty("unresponsive_engines", out JsonElement down) || down.ValueKind != JsonValueKind.Array) return "";
        foreach (JsonElement e in down.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0 && string.Equals(e[0].GetString(), engine, StringComparison.OrdinalIgnoreCase))
                return e.GetArrayLength() > 1 ? e[1].GetString() ?? "down" : "down";
        return "";
    }

    // Words with no identifying power: without them "Qwen3.6 model" is judged on "qwen3.6" alone.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","and","are","about","at","best","between","by","can","community","compare","comparison",
        "difference","differences","do","does","for","from","how","in","is","it","latest","new","news","of",
        "on","or","other","review","reviews","sentiment","should","site","that","the","their","this","to",
        "up","use","using","versus","vs","what","when","where","which","who","why","with","model","models",
        "release","released","version","reddit","com","org","net","www","http","https",
    };

    private static List<string> DistinctiveTerms(string query)
    {
        List<string> terms = new();
        foreach (string raw in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string term = raw.Trim('"', '\'', '(', ')', ',', '.', '?', '!', ':', ';');
            if (term.Contains(':') || term.Length < 2 || Filler.Contains(term) || !term.Any(char.IsLetterOrDigit)) continue;
            terms.Add(term);
            if (term.Contains('-') || term.Contains('/'))   // "Qwen3.6-35B-A3B" also matches pages that write the parts apart
                foreach (string part in term.Split('-', '/', StringSplitOptions.RemoveEmptyEntries))
                    if (part.Length >= 2 && !Filler.Contains(part)) terms.Add(part);
        }
        return terms;
    }

    private static string EngineHealth(JsonElement root, JsonElement results)
    {
        if (!root.TryGetProperty("unresponsive_engines", out JsonElement down) || down.ValueKind != JsonValueKind.Array) return "";
        List<string> blocked = new();
        foreach (JsonElement e in down.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() == 0) continue;
            string engine = e[0].GetString() ?? "", reason = e.GetArrayLength() > 1 ? e[1].GetString() ?? "" : "";
            if (engine.Length > 0) blocked.Add(reason.Length > 0 ? $"{engine} ({reason})" : engine);
        }
        if (blocked.Count == 0) return "";
        HashSet<string> working = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement r in results.EnumerateArray())
            if (r.TryGetProperty("engine", out JsonElement en) && en.GetString() is { Length: > 0 } name) working.Add(name);
        int total = working.Count + blocked.Count;
        return $"[Search degraded: {blocked.Count} of {total} engines are rate limited or CAPTCHA'd ({string.Join(", ", blocked)}). " +
               "Results are thinner and lower quality than normal. Treat a missing result as this tool failing, not as proof something does not exist — " +
               "and tell the user your search is rate limited so they know why the answer is thin.]";
    }
}
