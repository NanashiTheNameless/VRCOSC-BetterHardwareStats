using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using BetterHardwareStats.Core.Model;

namespace BetterHardwareStats.Core.Output;

// A GPU that has its own set of ChatBox variables. Id is a UUID that never changes, so clips keep
// working when the GPU is remapped to another adapter (StableKey) or renamed.
public sealed record RememberedGpu(string Id, string? StableKey, string? DetectedName, string? CustomName)
{
    public const string UnnamedGpu = "Unnamed GPU";

    // Custom names are used exactly as entered; detected names are shortened. Never shows the Id:
    // users only see IDs when editing gpus.json.
    public string BaseName => !string.IsNullOrWhiteSpace(CustomName) ? CustomName : ShortDetectedName ?? UnnamedGpu;

    public string? ShortDetectedName => ShortName(DetectedName);

    private static readonly Regex Noise = new(@"\bNVIDIA\b|\bGeForce\b|\bAMD\b|\(TM\)|\(R\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Family = new(@"\bRadeon\b|\bIntel\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    // "NVIDIA GeForce RTX 4090" -> "RTX 4090", "NVIDIA RTX A4000" -> "RTX A4000", "AMD Radeon RX 7900 XTX" -> "RX 7900 XTX",
    // "Intel(R) Arc(TM) A770 Graphics" -> "Arc A770 Graphics". Keeps "Radeon"/"Intel" when only "Graphics"
    // would be left (basic integrated graphics), and falls back to the full name if nothing would be left.
    public static string? ShortName(string? detected)
    {
        if (string.IsNullOrWhiteSpace(detected)) return null;
        string Clean(string s) => Spaces.Replace(s, " ").Trim();
        var withoutBrand = Clean(Noise.Replace(detected, " "));
        var shortened = Clean(Family.Replace(withoutBrand, " "));
        if (shortened.Length > 0 && !shortened.Equals("Graphics", StringComparison.OrdinalIgnoreCase)) return shortened;
        return withoutBrand.Length > 0 ? withoutBrand : detected.Trim();
    }
}

public sealed record PresentGpu(string StableKey, string Name);

// SeenKeys holds every adapter ever added automatically or mapped, so a GPU the user deleted or
// unmapped is not added back on the next tick. Only brand-new adapters are added automatically.
public sealed record RememberedGpuState(IReadOnlyList<RememberedGpu> Gpus, IReadOnlySet<string> SeenKeys)
{
    public static RememberedGpuState Empty { get; } = new([], new HashSet<string>(StringComparer.Ordinal));
}

public sealed record GpuMetric(string Suffix, ChatBoxValueType Type, string DisplaySuffix);

// Per-GPU ChatBox variables. VRCOSC refuses to load the whole ChatBox when a saved clip references a
// variable that is missing at load, so remembered GPUs are only removed on request (DeleteVariable also
// strips them from clips), never because the GPU is absent.
public static class RememberedGpus
{
    public const string FileName = "gpus.json";

    public static IReadOnlyList<GpuMetric> Metrics { get; } =
    [
        new("Name", ChatBoxValueType.String, "Name"),
        new("Usage", ChatBoxValueType.Int, "Usage (%)"),
        new("Temp", ChatBoxValueType.Int, "Temp"),
        new("Power", ChatBoxValueType.Int, "Power (W)"),
        new("VRAMUsed", ChatBoxValueType.Float, "VRAM Used"),
        new("VRAMTotal", ChatBoxValueType.Float, "VRAM Total"),
    ];

    public static string Lookup(string id, GpuMetric metric) => $"GPU_{id}_{metric.Suffix}";

    public static string NewId() => Guid.NewGuid().ToString("D");

    // Labels, with " #n" added when several GPUs share a name.
    public static IReadOnlyDictionary<string, string> Labels(IReadOnlyList<RememberedGpu> gpus)
    {
        var total = gpus.GroupBy(g => g.BaseName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var g in gpus)
        {
            var name = g.BaseName;
            seen[name] = seen.GetValueOrDefault(name) + 1;
            labels[g.Id] = total[name] > 1 ? $"{name} #{seen[name]}" : name;
        }
        return labels;
    }

    public static string DisplayName(string label, GpuMetric metric) => $"{label} {metric.DisplaySuffix}";

    // Adds GPUs never seen before (only when two or more GPUs exist, where per-GPU values mean
    // something) and refreshes detected names. Returns the same instance when nothing changed.
    public static RememberedGpuState Observe(RememberedGpuState state, IReadOnlyList<PresentGpu> present, Func<string>? newId = null)
    {
        List<RememberedGpu>? gpus = null;
        HashSet<string>? seen = null;
        for (var i = 0; i < state.Gpus.Count; i++)
        {
            var g = state.Gpus[i];
            if (g.StableKey is null) continue;
            var p = present.FirstOrDefault(x => x.StableKey == g.StableKey);
            if (p is null || string.IsNullOrWhiteSpace(p.Name) || p.Name == g.DetectedName) continue;
            gpus ??= [.. state.Gpus];
            gpus[i] = g with { DetectedName = p.Name };
        }
        if (present.Count >= 2)
        {
            foreach (var p in present)
            {
                if (state.SeenKeys.Contains(p.StableKey) || (seen?.Contains(p.StableKey) ?? false)) continue;
                gpus ??= [.. state.Gpus];
                seen ??= new HashSet<string>(state.SeenKeys, StringComparer.Ordinal);
                seen.Add(p.StableKey);
                if (gpus.Any(g => g.StableKey == p.StableKey)) continue;
                gpus.Add(new((newId ?? NewId)(), p.StableKey, p.Name, null));
            }
        }
        return gpus is null && seen is null ? state : new(gpus ?? state.Gpus, seen ?? state.SeenKeys);
    }

    public static RememberedGpuState Add(RememberedGpuState state, string? stableKey, string? detectedName, Func<string>? newId = null) =>
        new([.. Unmap(state.Gpus, stableKey), new((newId ?? NewId)(), stableKey, detectedName, null)], Seen(state, stableKey));

    public static RememberedGpuState Remove(RememberedGpuState state, string id) =>
        state with { Gpus = state.Gpus.Where(g => g.Id != id).ToList() };

    // Points a remembered GPU at another adapter (null unmaps it). An adapter belongs to at most one entry.
    public static RememberedGpuState Remap(RememberedGpuState state, string id, string? stableKey, string? detectedName) =>
        new(Unmap(state.Gpus, stableKey).Select(g => g.Id == id ? g with { StableKey = stableKey, DetectedName = detectedName ?? g.DetectedName } : g).ToList(),
            Seen(state, stableKey));

    // Empty or whitespace clears the custom name, going back to the detected name.
    public static RememberedGpuState Rename(RememberedGpuState state, string id, string? name) =>
        state with { Gpus = state.Gpus.Select(g => g.Id == id ? g with { CustomName = string.IsNullOrWhiteSpace(name) ? null : name } : g).ToList() };

    private static IReadOnlyList<RememberedGpu> Unmap(IReadOnlyList<RememberedGpu> gpus, string? stableKey) =>
        stableKey is null ? gpus : gpus.Select(g => g.StableKey == stableKey ? g with { StableKey = null } : g).ToList();

    private static IReadOnlySet<string> Seen(RememberedGpuState state, string? stableKey) =>
        stableKey is null || state.SeenKeys.Contains(stableKey) ? state.SeenKeys
            : new HashSet<string>(state.SeenKeys, StringComparer.Ordinal) { stableKey };

    public static List<(string Lookup, object Value)> Build(IReadOnlyList<RememberedGpu> gpus, HardwareSnapshot s, ChatBoxSettings cs, IReadOnlyDictionary<string, string> labels)
    {
        var list = new List<(string, object)>(gpus.Count * Metrics.Count);
        foreach (var g in gpus)
        {
            var a = g.StableKey is null ? null : s.Gpu.Find(g.StableKey);
            foreach (var m in Metrics)
            {
                object value = m.Suffix switch
                {
                    "Name" => ChatBoxModel.StrValue(labels.GetValueOrDefault(g.Id, g.BaseName)),
                    "Usage" => ChatBoxModel.IntValue(a?.UtilizationPercent?.Value),
                    "Temp" => ChatBoxModel.IntValue(ChatBoxModel.Temperature(cs, a?.TemperatureC?.Value)),
                    "Power" => ChatBoxModel.IntValue(a?.PowerWatts?.Value),
                    "VRAMUsed" => ChatBoxModel.FloatValue(ChatBoxModel.Memory(cs, a?.VramUsedBytes?.Value)),
                    "VRAMTotal" => ChatBoxModel.FloatValue(ChatBoxModel.Memory(cs, a?.VramTotalBytes?.Value)),
                    _ => ChatBoxModel.MissingText,
                };
                list.Add((Lookup(g.Id, m), value));
            }
        }
        return list;
    }

    // File format

    private sealed record FileModel(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("gpus")] List<FileGpu>? Gpus,
        [property: JsonPropertyName("seenStableKeys")] List<string>? SeenStableKeys);

    private sealed record FileGpu(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("stableKey")] string? StableKey,
        [property: JsonPropertyName("detectedName")] string? DetectedName,
        [property: JsonPropertyName("customName")] string? CustomName);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static string Serialize(RememberedGpuState state) =>
        JsonSerializer.Serialize(new FileModel(1, state.Gpus.Select(g => new FileGpu(g.Id, g.StableKey, g.DetectedName, g.CustomName)).ToList(),
            state.SeenKeys.Order(StringComparer.Ordinal).ToList()), JsonOptions);

    // Invalid entries (missing or duplicate ids) are skipped; a malformed file throws JsonException.
    public static RememberedGpuState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return RememberedGpuState.Empty;
        var model = JsonSerializer.Deserialize<FileModel>(json, JsonOptions);
        var list = new List<RememberedGpu>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in model?.Gpus ?? [])
        {
            if (g is null || string.IsNullOrWhiteSpace(g.Id) || !ids.Add(g.Id.Trim())) continue;
            var key = string.IsNullOrWhiteSpace(g.StableKey) || !keys.Add(g.StableKey) ? null : g.StableKey;
            list.Add(new(g.Id.Trim(), key, g.DetectedName, string.IsNullOrWhiteSpace(g.CustomName) ? null : g.CustomName));
        }
        var seen = new HashSet<string>(model?.SeenStableKeys?.Where(k => !string.IsNullOrWhiteSpace(k)) ?? [], StringComparer.Ordinal);
        seen.UnionWith(list.Where(g => g.StableKey is not null).Select(g => g.StableKey!));
        return new(list, seen);
    }
}
