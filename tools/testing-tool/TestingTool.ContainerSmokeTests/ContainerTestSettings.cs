namespace TestingTool.ContainerSmokeTests;

using System.Text.Json;

/// <summary>
/// Everything the suite takes from the environment. Settings are passed to the containers untouched.
/// The suite reads only the transport, which it shares with the containers, and the audit storage type, which decides
/// whether the large audit body check is skipped.
/// </summary>
sealed class ContainerTestSettings
{
    const string Prefix = "SC_CONTAINER_TESTS_";
    const string DefaultRegistry = "ghcr.io/particular";

    public string? Tag { get; private init; }
    public string Registry { get; private init; } = DefaultRegistry;
    public IReadOnlyDictionary<string, string> Common { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Primary { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Audit { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Monitoring { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyList<Mount> Mounts { get; private init; } = [];

    /// <summary>The transport of the tests' own endpoint is the common one, the same one every container gets unless it overrides it.</summary>
    public string? TransportType => Find(Common, "TRANSPORTTYPE");
    public string? TransportConnectionString => Find(Common, "CONNECTIONSTRING");

    /// <summary>The audit instance's persistence, from the same merged settings the audit container receives.</summary>
    public string? AuditStorageType
    {
        get
        {
            var settings = Merge(new Dictionary<string, string>(), Common, Audit);
            return settings.GetValueOrDefault("SERVICECONTROL_AUDIT_STORAGETYPE") ?? settings.GetValueOrDefault("STORAGETYPE");
        }
    }

    public record Mount(string HostPath, string ContainerPath, bool ReadOnly);

    public static ContainerTestSettings Load(IReadOnlyDictionary<string, string> env)
    {
        var common = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // The names the container workflow already uses, so one set of variables serves both.
        foreach (var key in new[] { "TRANSPORTTYPE", "CONNECTIONSTRING" })
        {
            if (env.TryGetValue(key, out var value))
            {
                common[key] = value;
            }
        }

        if (env.TryGetValue(Prefix + "CONFIG", out var file) && !string.IsNullOrWhiteSpace(file))
        {
            foreach (var (key, value) in ReadConfigFile(file))
            {
                common[key] = value;
            }
        }

        return new ContainerTestSettings
        {
            Tag = env.GetValueOrDefault(Prefix + "TAG"),
            Registry = env.GetValueOrDefault(Prefix + "REGISTRY") is { Length: > 0 } registry ? registry.TrimEnd('/') : DefaultRegistry,
            Common = common,
            Primary = WithPrefix(env, Prefix + "PRIMARY_"),
            Audit = WithPrefix(env, Prefix + "AUDIT_"),
            Monitoring = WithPrefix(env, Prefix + "MONITORING_"),
            Mounts = ParseMounts(env.GetValueOrDefault(Prefix + "MOUNTS"))
        };
    }

    public static ContainerTestSettings LoadFromEnvironment() =>
        Load(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value?.ToString() ?? string.Empty));

    /// <summary>Why the suite cannot run meaningfully, or null. Containers cannot share a Learning transport folder with the tests.</summary>
    public string? FindProblem()
    {
        if (string.IsNullOrWhiteSpace(TransportType) || string.IsNullOrWhiteSpace(TransportConnectionString))
        {
            return "TRANSPORTTYPE and CONNECTIONSTRING must both be set (as environment variables or in SC_CONTAINER_TESTS_CONFIG). Without them the tests would fall back to the Learning transport, which the containers cannot read.";
        }

        if (TransportType.Contains("Learning", StringComparison.OrdinalIgnoreCase))
        {
            return "The Learning transport keeps its queues in a folder inside each container, so the tests cannot send to it. Use a transport that both the containers and this process can reach.";
        }

        return null;
    }

    /// <summary>Suite defaults, then the common settings, then the instance's own. Later wins.</summary>
    public static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> defaults, IReadOnlyDictionary<string, string> common, IReadOnlyDictionary<string, string> instance)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { defaults, common, instance })
        {
            foreach (var (key, value) in source)
            {
                merged[key] = value;
            }
        }

        return merged;
    }

    static string? Find(IReadOnlyDictionary<string, string> settings, string name) =>
        settings.FirstOrDefault(s => s.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || s.Key.Equals("SERVICECONTROL_" + name, StringComparison.OrdinalIgnoreCase)).Value;

    static Dictionary<string, string> WithPrefix(IReadOnlyDictionary<string, string> env, string prefix) =>
        env.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal) && e.Key.Length > prefix.Length)
            .ToDictionary(e => e.Key[prefix.Length..], e => e.Value, StringComparer.OrdinalIgnoreCase);

    static Dictionary<string, string> ReadConfigFile(string path)
    {
        var text = File.ReadAllText(path);

        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? [], StringComparer.OrdinalIgnoreCase);
        }

        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..];
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                throw new FormatException($"'{line}' in {path} is not KEY=VALUE.");
            }

            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                value = value[1..^1];
            }

            settings[line[..separator].Trim()] = value;
        }

        return settings;
    }

    // host:container[:ro], separated by ';' or new lines, so Windows drive letters are not supported.
    static List<Mount> ParseMounts(string? value) =>
        (value ?? string.Empty).Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry =>
            {
                var parts = entry.Split(':');
                return parts.Length is 2 or 3 && (parts.Length == 2 || parts[2] is "ro" or "rw")
                    ? new Mount(parts[0], parts[1], parts.Length == 3 && parts[2] == "ro")
                    : throw new FormatException($"Mount '{entry}' is not host:container[:ro|rw].");
            })
            .ToList();
}
