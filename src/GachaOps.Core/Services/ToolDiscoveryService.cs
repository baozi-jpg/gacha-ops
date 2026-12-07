using System.Globalization;
using System.Text.Json;

namespace GachaOps.Core.Services;

public abstract record DiscoveryOutcome
{
    private protected DiscoveryOutcome()
    {
    }

    public sealed record Success : DiscoveryOutcome
    {
        internal Success(IReadOnlyList<string> candidates)
        {
            Candidates = candidates;
        }

        public IReadOnlyList<string> Candidates { get; }
    }

    public sealed record Failure : DiscoveryOutcome
    {
        internal Failure(string error)
        {
            Error = error;
        }

        public string Error { get; }
    }

    internal static DiscoveryOutcome FromCandidates(IReadOnlyList<string> candidates) =>
        new Success(candidates);

    internal static DiscoveryOutcome FromError(string error) => new Failure(error);
}

public static class ToolDiscoveryService
{
    private const string MaaEndKillProcessTaskName = "__MXU_KILLPROC__";
    private const string MaaEndSelfExitOptionName = "__MXU_KILLPROC_SELF_OPTION__";
    private static readonly ConfigFileCache<MaaConfig> MaaConfigs = new(8, ParseMaaConfig,
        canCache: config => config.Valid);
    private static readonly ConfigFileCache<MaaEndConfig> MaaEndConfigs = new(8, ParseMaaEndConfig,
        canCache: config => config.Valid);
    private static readonly object ScriptGroupGate = new();
    private static readonly Dictionary<string, ScriptGroupListing> ScriptGroups = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static DiscoveryOutcome DiscoverBetterGiProfiles(string executablePath, string mode)
    {
        if (!TryGetInstallationRoot(executablePath, out var root))
        {
            return DiscoveryOutcome.FromError("找不到 BetterGI 配置目录。");
        }

        var scriptGroups = string.Equals(mode, "ScriptGroups", StringComparison.OrdinalIgnoreCase);
        var folder = Path.Combine(root, "User", scriptGroups ? "ScriptGroup" : "OneDragon");
        return DiscoverJsonFileNames(folder, scriptGroups);
    }

    public static DiscoveryOutcome DiscoverMaaProfiles(string executablePath) =>
        DiscoverMaaProfiles(executablePath, out _);

    internal static DiscoveryOutcome DiscoverMaaProfiles(string executablePath, out MaaConfig? config)
    {
        config = null;
        if (!TryGetInstallationRoot(executablePath, out var root))
        {
            return DiscoveryOutcome.FromError("找不到 MAA 配置文件。");
        }

        try
        {
            config = MaaConfigs.Read(Path.Combine(root, "config", "gui.new.json"));
            return config.Valid
                ? DiscoveryOutcome.FromCandidates(Array.AsReadOnly(config.Names
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray()))
                : DiscoveryOutcome.FromError("MAA 配置文件结构无效。");
        }
        catch (JsonException)
        {
            return DiscoveryOutcome.FromError("MAA 配置文件已损坏。");
        }
        catch (FileNotFoundException)
        {
            return DiscoveryOutcome.FromError("找不到 MAA 配置文件。");
        }
        catch (DirectoryNotFoundException)
        {
            return DiscoveryOutcome.FromError("找不到 MAA 配置文件。");
        }
        catch (UnauthorizedAccessException)
        {
            return DiscoveryOutcome.FromError("MAA 配置文件无法访问。");
        }
        catch (IOException)
        {
            return DiscoveryOutcome.FromError("MAA 配置文件无法读取。");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return DiscoveryOutcome.FromError("找不到 MAA 配置文件。");
        }
    }

    public static DiscoveryOutcome DiscoverMaaEndInstances(string executablePath)
    {
        if (!TryGetInstallationRoot(executablePath, out var root))
        {
            return DiscoveryOutcome.FromError("找不到 MaaEnd 配置文件。");
        }

        try
        {
            var config = MaaEndConfigs.Read(Path.Combine(root, "config", "mxu-MaaEnd.json"));
            return config.Valid
                ? DiscoveryOutcome.FromCandidates(config.Names)
                : DiscoveryOutcome.FromError("MaaEnd 配置文件结构无效。");
        }
        catch (JsonException)
        {
            return DiscoveryOutcome.FromError("MaaEnd 配置文件已损坏。");
        }
        catch (FileNotFoundException)
        {
            return DiscoveryOutcome.FromError("找不到 MaaEnd 配置文件。");
        }
        catch (DirectoryNotFoundException)
        {
            return DiscoveryOutcome.FromError("找不到 MaaEnd 配置文件。");
        }
        catch (UnauthorizedAccessException)
        {
            return DiscoveryOutcome.FromError("MaaEnd 配置文件无法访问。");
        }
        catch (IOException)
        {
            return DiscoveryOutcome.FromError("MaaEnd 配置文件无法读取。");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return DiscoveryOutcome.FromError("找不到 MaaEnd 配置文件。");
        }
    }

    public static bool HasEnabledMaaEndSelfExitTask(string executablePath, string instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName) || !TryGetInstallationRoot(executablePath, out var root))
        {
            return false;
        }

        try
        {
            var config = MaaEndConfigs.Read(Path.Combine(root, "config", "mxu-MaaEnd.json"));
            return config.SelfExit.TryGetValue(instanceName, out var enabled) && enabled == true;
        }
        catch (Exception exception) when (exception is JsonException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsEnabledMaaEndSelfExitTask(JsonElement task, string? controllerName)
    {
        if (task.ValueKind != JsonValueKind.Object
            || !task.TryGetProperty("taskName", out var taskName)
            || taskName.ValueKind != JsonValueKind.String
            || !string.Equals(taskName.GetString(), MaaEndKillProcessTaskName, StringComparison.Ordinal)
            || !task.TryGetProperty("enabled", out var enabled)
            || enabled.ValueKind != JsonValueKind.True
            || !task.TryGetProperty("optionValues", out var optionValues)
            || optionValues.ValueKind != JsonValueKind.Object
            || !optionValues.TryGetProperty(MaaEndSelfExitOptionName, out var selfExitOption)
            || selfExitOption.ValueKind != JsonValueKind.Object
            || !selfExitOption.TryGetProperty("value", out var selfExitEnabled)
            || selfExitEnabled.ValueKind != JsonValueKind.True)
        {
            return false;
        }

        if (!task.TryGetProperty("enabledByController", out var enabledByController))
        {
            return true;
        }

        if (enabledByController.ValueKind != JsonValueKind.Object
            || string.IsNullOrWhiteSpace(controllerName))
        {
            return false;
        }

        return enabledByController.TryGetProperty(controllerName, out var enabledForController)
            && enabledForController.ValueKind == JsonValueKind.True;
    }

    private static DiscoveryOutcome DiscoverJsonFileNames(string folder, bool scriptGroups)
    {
        try
        {
            return DiscoveryOutcome.FromCandidates(scriptGroups
                ? ReadScriptGroupListing(folder)
                : SortFileNames(Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly)));
        }
        catch (DirectoryNotFoundException)
        {
            return DiscoveryOutcome.FromError("找不到 BetterGI 配置目录。");
        }
        catch (UnauthorizedAccessException)
        {
            return DiscoveryOutcome.FromError("BetterGI 配置目录无法访问。");
        }
        catch (IOException)
        {
            return DiscoveryOutcome.FromError("BetterGI 配置目录无法读取。");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return DiscoveryOutcome.FromError("找不到 BetterGI 配置目录。");
        }
    }

    private static bool TryGetInstallationRoot(string executablePath, out string root)
    {
        root = Path.GetDirectoryName(executablePath) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(root);
    }

    internal static MaaProfile ReadMaaProfile(string root, string name) =>
        MaaConfigs.Read(Path.Combine(root, "config", "gui.new.json")).Profiles.GetValueOrDefault(name);

    private static MaaConfig ParseMaaConfig(JsonElement root)
    {
        var names = new List<string>();
        var profiles = new Dictionary<string, MaaProfile>(StringComparer.Ordinal);
        var valid = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("Configurations", out var configurationsNode)
            && configurationsNode.ValueKind == JsonValueKind.Object;
        if (!valid) return new MaaConfig(false, [], profiles);

        foreach (var profile in root.GetProperty("Configurations").EnumerateObject())
        {
            names.Add(profile.Name);
            if (profile.Value.ValueKind != JsonValueKind.Object)
            {
                profiles[profile.Name] = default;
                valid = false;
                continue;
            }

            var hasGui = profile.Value.TryGetProperty("Gui", out var gui) && gui.ValueKind == JsonValueKind.Object;
            var runDirectly = hasGui && gui.TryGetProperty("StartUpSettings", out var startup)
                && startup.ValueKind == JsonValueKind.Object
                && startup.TryGetProperty("RunDirectly", out var direct) && direct.ValueKind == JsonValueKind.True;
            var exitSelf = hasGui && gui.TryGetProperty("PostActions", out var postActions)
                && postActions.ValueKind == JsonValueKind.String
                && postActions.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains("ExitSelf", StringComparer.OrdinalIgnoreCase);
            profiles[profile.Name] = new MaaProfile(hasGui, runDirectly, exitSelf);
        }
        return new MaaConfig(valid, names.AsReadOnly(), profiles);
    }

    private static MaaEndConfig ParseMaaEndConfig(JsonElement root)
    {
        var names = new List<string>();
        var selfExit = new Dictionary<string, bool?>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Array)
        {
            return new MaaEndConfig(false, Array.AsReadOnly(Array.Empty<string>()), selfExit);
        }

        var valid = true;
        foreach (var instance in instances.EnumerateArray())
        {
            if (instance.ValueKind != JsonValueKind.Object
                || !instance.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(name.GetString()))
            {
                valid = false;
                continue;
            }

            var instanceName = name.GetString()!;
            var controller = instance.TryGetProperty("controllerName", out var controllerName)
                && controllerName.ValueKind == JsonValueKind.String ? controllerName.GetString() : null;
            var enabled = instance.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array
                && tasks.EnumerateArray().Any(task => IsEnabledMaaEndSelfExitTask(task, controller));
            if (selfExit.TryAdd(instanceName, enabled)) names.Add(instanceName);
            else selfExit[instanceName] = null;
        }
        return new MaaEndConfig(valid, names.AsReadOnly(), selfExit);
    }

    private static IReadOnlyList<string> ReadScriptGroupListing(string folder)
    {
        var directory = new DirectoryInfo(folder);
        lock (ScriptGroupGate)
        {
            var lastWrite = directory.LastWriteTimeUtc;
            var culture = CultureInfo.CurrentCulture;
            var files = directory.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                .Select(file => new ScriptGroupFile(file.Name, ConfigFileStamp.Read(file))).ToArray();
            if (ScriptGroups.TryGetValue(directory.FullName, out var cached)
                && cached.LastWriteUtc == lastWrite && cached.Culture.Equals(culture)
                && files.AsSpan().SequenceEqual(cached.Files))
            {
                return cached.Names;
            }

            var names = SortFileNames(files.Select(file => file.Name));
            directory.Refresh();
            if (directory.LastWriteTimeUtc == lastWrite)
            {
                if (!ScriptGroups.ContainsKey(directory.FullName) && ScriptGroups.Count == 8)
                    ScriptGroups.Remove(ScriptGroups.Keys.First());
                ScriptGroups[directory.FullName] = new ScriptGroupListing(lastWrite, culture, files, names);
            }
            return names;
        }
    }

    private static IReadOnlyList<string> SortFileNames(IEnumerable<string> paths) =>
        Array.AsReadOnly(paths.Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray());

    internal readonly record struct MaaProfile(bool HasGui, bool RunDirectly, bool ExitSelf);
    internal sealed record MaaConfig(bool Valid, IReadOnlyList<string> Names, IReadOnlyDictionary<string, MaaProfile> Profiles);

    private sealed record MaaEndConfig(bool Valid, IReadOnlyList<string> Names, IReadOnlyDictionary<string, bool?> SelfExit);
    private readonly record struct ScriptGroupFile(string Name, ConfigFileStamp Stamp);
    private sealed record ScriptGroupListing(
        DateTime LastWriteUtc, CultureInfo Culture, ScriptGroupFile[] Files, IReadOnlyList<string> Names);
}
