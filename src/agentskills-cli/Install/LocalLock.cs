using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSkills.Install;

public sealed class LocalLockEntry
{
    [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
    [JsonPropertyName("sourceType")] public string SourceType { get; set; } = string.Empty;
    [JsonPropertyName("ref")] public string? Ref { get; set; }
    [JsonPropertyName("skillPath")] public string? SkillPath { get; set; }

    /// <summary>
    /// Where the source was fetched from: the NuGet feed or npm registry for packages, the clone
    /// URL for git sources, a <c>file://</c> URI for a local package file. Lets <c>restore</c> and
    /// <c>update</c> go back to the same place (e.g. a self-hosted GitLab, or a private feed).
    /// Same meaning as the global lock's <c>sourceUrl</c>.
    /// </summary>
    [JsonPropertyName("sourceUrl")] public string? SourceUrl { get; set; }

    /// <summary>SHA-256 content hash of the skill folder at install time (<see cref="LocalLock.ComputeFolderHash"/>).</summary>
    [JsonPropertyName("computedHash")] public string ComputedHash { get; set; } = string.Empty;

    /// <summary>The skill's name in its source when installed under an alias (<c>add --as</c>); null otherwise.</summary>
    [JsonPropertyName("originalName")] public string? OriginalName { get; set; }

    /// <summary>Fields written by other tools; kept so a rewrite never drops them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class LocalLockDocument
{
    [JsonPropertyName("version")] public int Version { get; set; } = LocalLock.CurrentVersion;
    [JsonPropertyName("skills")] public SortedDictionary<string, LocalLockEntry> Skills { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Set when the file was written by a newer tool; saving is refused.</summary>
    [JsonIgnore] public string? ReadOnlyReason { get; set; }
}

/// <summary>
/// The project lock (<c>./skills-lock.json</c>). Tracks <b>project-scope</b> installs only;
/// meant to be committed so <c>agentskills-cli restore</c> can rebuild a checkout.
/// Format is shared with upstream <c>vercel-labs/skills</c>.
/// </summary>
public static class LocalLock
{
    public const string FileName = "skills-lock.json";
    public const int CurrentVersion = 1;

    public static string GetLockPath(string? cwd = null) =>
        Path.Combine(cwd ?? Directory.GetCurrentDirectory(), FileName);

    public static LocalLockDocument Load(string? cwd = null)
    {
        var path = GetLockPath(cwd);
        var (status, doc) = LockFileIO.Read<LocalLockDocument>(path);
        if (status != LockFileIO.ReadStatus.Ok || doc is null)
        {
            return new LocalLockDocument();
        }

        doc.Skills ??= new SortedDictionary<string, LocalLockEntry>(StringComparer.Ordinal);
        var root = ProjectRoot(cwd);
        foreach (var entry in doc.Skills.Values)
        {
            if (IsLocal(entry)) entry.Source = FromStoredSource(entry.Source, root);
        }
        if (doc.Version > CurrentVersion)
        {
            doc.ReadOnlyReason =
                $"{path} uses lock format v{doc.Version}, newer than this tool supports (v{CurrentVersion}). " +
                "Upgrade agentskills-cli before changing project skills.";
        }
        return doc;
    }

    public static void Save(LocalLockDocument doc, string? cwd = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var path = GetLockPath(cwd);
        if (doc.ReadOnlyReason is not null)
        {
            throw new LockFileException(path, doc.ReadOnlyReason);
        }

        // Local skill folders are kept absolute in memory (so every source comparison works
        // unchanged) but written relative to the project root, because the lock is committed.
        var root = ProjectRoot(cwd);
        var absolute = new List<(LocalLockEntry Entry, string Source)>();
        foreach (var entry in doc.Skills.Values)
        {
            if (!IsLocal(entry)) continue;
            absolute.Add((entry, entry.Source));
            entry.Source = ToStoredSource(entry.Source, root);
        }
        try
        {
            LockFileIO.WriteAtomic(path, doc, JsonOptions);
        }
        finally
        {
            foreach (var (entry, source) in absolute) entry.Source = source;
        }
    }

    /// <summary>
    /// The value a local skill folder is written as: <c>./relative/path</c> when it sits inside
    /// the project root, otherwise the absolute path as given.
    /// </summary>
    internal static string ToStoredSource(string source, string projectRoot)
    {
        if (string.IsNullOrEmpty(source) || !Path.IsPathRooted(source)) return source;
        var root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, root, StringComparison.Ordinal)) return ".";
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "./" + Path.GetRelativePath(root, full).Replace('\\', '/')
            : source;
    }

    /// <summary>True when a local skill folder is written relative to the project root, so the lock works in any checkout.</summary>
    internal static bool IsPortableSource(string source, string projectRoot) =>
        !Path.IsPathRooted(ToStoredSource(source, projectRoot));

    /// <summary>Inverse of <see cref="ToStoredSource"/>: resolves a relative local source against the project root.</summary>
    internal static string FromStoredSource(string source, string projectRoot) =>
        string.IsNullOrEmpty(source) || Path.IsPathRooted(source) ? source : Path.GetFullPath(source, projectRoot);

    private static bool IsLocal(LocalLockEntry entry) => string.Equals(entry.SourceType, "local", StringComparison.Ordinal);

    private static string ProjectRoot(string? cwd) => Path.GetFullPath(cwd ?? Directory.GetCurrentDirectory());

    public static void Remove(string skillName, string? cwd = null)
    {
        var doc = Load(cwd);
        if (doc.Skills.Remove(skillName))
        {
            Save(doc, cwd);
        }
    }

    public static string ComputeFolderHash(string dir)
    {
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        using var ms = new MemoryStream();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            ms.Write(Encoding.UTF8.GetBytes(rel + "\0"));
            ms.Write(File.ReadAllBytes(file));
            ms.WriteByte(0);
        }
        ms.Position = 0;
        return Convert.ToHexString(SHA256.HashData(ms)).ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
