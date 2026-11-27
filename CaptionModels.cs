using System.Net.Http;
using System.Threading;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace VideoConcat;

/// <summary>Lists vision-capable models from the local Ollama and llama.cpp servers for the Auto Caption model selector.</summary>
public static class CaptionModels
{
    public const string OllamaUrl = "http://127.0.0.1:11434";
    public const string LlamaCppUrl = "http://127.0.0.1:8080";

    /// <summary>Dropdown values look like 'ollama/name' or 'llamacpp/name' (backend is split on the first '/').</summary>
    public record Selection(string Backend, string Model, string ServerUrl);

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly object CacheLock = new();
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    private static List<string> CachedValues = [];
    private static DateTimeOffset CacheTime = DateTimeOffset.MinValue;

    internal static Func<string, CancellationToken, Task<JObject>> JsonFetcher = GetJson;

    internal static void ResetCache()
    {
        lock (CacheLock)
        {
            CachedValues = [];
            CacheTime = DateTimeOffset.MinValue;
        }
    }

    public static Selection Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        int labelSep = value.IndexOf("///", StringComparison.Ordinal);
        string raw = (labelSep >= 0 ? value[..labelSep] : value).Trim();
        if (string.IsNullOrWhiteSpace(raw) || raw == "None")
        {
            return null;
        }
        int slash = raw.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }
        string backend = raw[..slash].Trim();
        string model = raw[(slash + 1)..].Trim();
        if (backend.Length == 0 || model.Length == 0)
        {
            return null;
        }
        return backend switch
        {
            "ollama" => new Selection("ollama", model, OllamaUrl),
            "llamacpp" => new Selection("llamacpp", model, LlamaCppUrl),
            _ => null
        };
    }

    public static List<string> List()
    {
        lock (CacheLock)
        {
            if (DateTimeOffset.Now - CacheTime < CacheLifetime)
            {
                return [.. CachedValues];
            }
        }
        RefreshLock.Wait();
        try
        {
            lock (CacheLock)
            {
                if (DateTimeOffset.Now - CacheTime < CacheLifetime)
                {
                    return [.. CachedValues];
                }
            }
            Task<List<string>> ollamaTask = Task.Run(() => Query("Ollama", ListOllama));
            Task<List<string>> llamaCppTask = Task.Run(() => Query("llama.cpp", ListLlamaCpp));
            List<string>[] results = Task.WhenAll(ollamaTask, llamaCppTask).GetAwaiter().GetResult();
            List<string> values = ["None"];
            foreach (List<string> part in results)
            {
                values.AddRange(part);
            }
            lock (CacheLock)
            {
                CachedValues = values;
                CacheTime = DateTimeOffset.Now;
                return [.. values];
            }
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    /// <summary>Runs a listing with a short timeout so an offline server never stalls the UI.</summary>
    private static List<string> Query(string backendName, Func<CancellationToken, Task<List<string>>> lister)
    {
        try
        {
            using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(2));
            return lister(cancel.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Logs.Debug($"[VideoConcat] {backendName} caption model listing failed: {ex.Message}");
            return [];
        }
    }

    private static async Task<JObject> GetJson(string url, CancellationToken cancel)
    {
        using HttpResponseMessage response = await Utilities.UtilWebClient.GetAsync(url, cancel);
        response.EnsureSuccessStatusCode();
        return JObject.Parse(await response.Content.ReadAsStringAsync(cancel));
    }

    private static async Task<List<string>> ListOllama(CancellationToken cancel)
    {
        JObject json = await JsonFetcher($"{OllamaUrl}/api/tags", cancel);
        return [.. (json["models"] as JArray ?? [])
            .Where(m => m["capabilities"] is not JArray caps || caps.Any(c => $"{c}" == "vision"))
            .Select(m => $"{m["name"]}")
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Order()
            .Select(name => $"ollama/{name}///Ollama: {name}")];
    }

    private static async Task<List<string>> ListLlamaCpp(CancellationToken cancel)
    {
        JObject json = await JsonFetcher($"{LlamaCppUrl}/v1/models", cancel);
        // Router mode exposes each model's launch args: only those with an mmproj can see images.
        return [.. (json["data"] as JArray ?? [])
            .Where(m => m["status"]?["args"] is not JArray args || args.Any(a => $"{a}" == "--mmproj"))
            .Select(m => $"{m["id"]}")
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Order()
            .Select(id => $"llamacpp/{id}///llama.cpp: {id}")];
    }
}
