using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model.Serialization;

namespace Cohesive.Semantics;

/// <summary>Exports derived execution documents with a reproducible, explicitly declared input boundary.</summary>
/// <remarks>Run inside the application's build/export process. No application code is executed by inspection.</remarks>
public static class SemanticWorkspaceExport
{
    internal const string Schema = "cohesive-workspace/v1";
    internal const int MaximumFileBytes = 16 * 1024 * 1024;
    internal const int MaximumDefinitions = 256;
    internal const int MaximumInputs = 4096;
    internal static readonly JsonSerializerOptions JsonOptions = StrictDocumentJson.CreateOptions();

    /// <summary>Reads canonical documents from a selected group of typed execution declarations.</summary>
    /// <typeparam name="TGroup">The declared group type whose public properties form the export boundary.</typeparam>
    /// <param name="group">Initialized authoring group, for example the application's order transitions.</param>
    /// <returns>Documents in ordinal property-name order. Properties that alias the same document contribute once.</returns>
    /// <remarks>Reads public instance getters declared as execution models. Indexers, static members,
    /// unrelated properties and nested objects are outside this boundary. No application assembly scan is performed.</remarks>
    /// <exception cref="ArgumentNullException">The group is null.</exception>
    /// <exception cref="InvalidOperationException">A selected member has no initialized declaration.</exception>
    public static ImmutableArray<ExecutionDefinitionDocument> ExecutionMembers<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TGroup>(TGroup group)
        where TGroup : class
    {
        ArgumentNullException.ThrowIfNull(group);
        return Members(group, Properties(typeof(TGroup)));
    }

    /// <summary>Collect direct declarations, one level of declaration groups and selected execution sources.</summary>
    /// <remarks>Use only during a trusted export. Reads a nested property only when its declared type
    /// exposes a public execution member. No assembly scan, recursive graph walk or host activation occurs.</remarks>
    /// <param name="domain">Initialized domain containing direct or grouped execution members.</param>
    /// <param name="models">Standalone declarations such as a process.</param>
    /// <param name="sources">Initialized service bindings and integration models to inspect.</param>
    /// <returns>Unique documents in definition ID order. Conflicting references fail the export.</returns>
    [RequiresUnreferencedCode("Preserve the domain and declaration groups' public properties for inspection.")]
    public static ImmutableArray<ExecutionDefinitionDocument> ExecutionCatalog(object domain,
        IEnumerable<IExecutionDefinitionModel> models, IEnumerable<IExecutionDocumentSource> sources)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(sources);
        var selected = new Dictionary<ExecutionDefinitionId, ExecutionDefinitionDocument>();
        var properties = Properties(domain.GetType()).ToArray();
        Add(Members(domain, properties));
        foreach (var property in properties)
        {
            if (IsModel(property)) continue;
            var members = Properties(property.PropertyType).Where(IsModel).ToArray();
            if (members.Length == 0) continue;
            var group = property.GetValue(domain)
                ?? throw new InvalidOperationException($"Execution group '{property.Name}' is missing.");
            Add(Members(group, members));
        }
        Add(models.Select(model => model.Document));
        foreach (var source in sources)
            Add(source.ExecutionDocuments);
        return [.. selected.Values.OrderBy(document => document.Metadata.DefinitionId.Value, StringComparer.Ordinal)];

        void Add(IEnumerable<ExecutionDefinitionDocument> documents)
        {
            foreach (var document in documents)
            {
                var id = document.Metadata.DefinitionId;
                if (!selected.TryAdd(id, document) && selected[id].Reference != document.Reference)
                    throw new InvalidOperationException($"Conflicting execution definitions for '{id.Value}'.");
            }
        }
    }

    static IEnumerable<PropertyInfo> Properties(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.Name, StringComparer.Ordinal);

    static bool IsModel(PropertyInfo property) =>
        typeof(IExecutionDefinitionModel).IsAssignableFrom(property.PropertyType);

    static ImmutableArray<ExecutionDefinitionDocument> Members(object group, IEnumerable<PropertyInfo> properties)
    {
        var documents = ImmutableArray.CreateBuilder<ExecutionDefinitionDocument>();
        var seen = new HashSet<ExecutionDefinitionDocument>(ReferenceEqualityComparer.Instance);
        foreach (var property in properties.Where(IsModel))
        {
            if (property.GetValue(group) is not IExecutionDefinitionModel model || model.Document is not { } document)
                throw new InvalidOperationException($"Execution declaration '{property.DeclaringType?.Name}.{property.Name}' is missing.");
            if (seen.Add(document)) documents.Add(document);
        }
        return documents.ToImmutable();
    }

    /// <summary>Discovers C# build inputs under explicitly selected directories using deterministic conventions.</summary>
    /// <param name="root">Repository root.</param>
    /// <param name="sourceDirectories">Repository-relative directories to traverse without following symbolic links.</param>
    /// <param name="additionalFiles">Explicit repository-relative inputs, such as root props and dependency locks.</param>
    /// <returns>Ordinally sorted, unique paths; includes C#, project, props, targets and JSON files, excluding bin, obj and .git directories.</returns>
    /// <exception cref="ArgumentException">A selected path escapes the root, traverses a symbolic link, or exceeds the input count limit.</exception>
    /// <exception cref="ArgumentNullException">The source directory collection is null.</exception>
    /// <exception cref="IOException">A selected directory or file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to a selected input is denied.</exception>
    /// <remarks>This convention does not prove dependency completeness; callers must include external contracts and effective configuration.</remarks>
    public static ImmutableArray<string> DiscoverInputs(string root, IEnumerable<string> sourceDirectories, IEnumerable<string>? additionalFiles = null)
    {
        ArgumentNullException.ThrowIfNull(sourceDirectories);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var directory in sourceDirectories)
            Visit(ResolvePath(root, directory));
        foreach (var file in additionalFiles ?? [])
            Add(ResolvePath(root, file));
        return [.. paths];

        void Add(string path)
        {
            paths.Add(Path.GetRelativePath(Path.GetFullPath(root), path).Replace('\\', '/'));
            if (paths.Count > MaximumInputs)
                throw new ArgumentException($"At most {MaximumInputs} declared inputs are supported.", nameof(sourceDirectories));
        }

        void Visit(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (Path.GetFileName(entry) is "bin" or "obj" or ".git") continue;
                var path = ResolvePath(root, Path.GetRelativePath(Path.GetFullPath(root), entry));
                if (Directory.Exists(path)) Visit(path);
                else if (Path.GetExtension(path) is ".cs" or ".csproj" or ".props" or ".targets" or ".json") Add(path);
            }
        }
    }

    /// <summary>Lowers and atomically publishes a derived bundle using a temporary file in the destination directory.</summary>
    /// <param name="root">Repository root.</param>
    /// <param name="outputPath">Repository-relative output file, distinct from every declared input.</param>
    /// <param name="inputPaths">Complete declared authoring and build inputs.</param>
    /// <param name="producerVersion">Exact producer/compiler revision.</param>
    /// <param name="lower">Lowering callback receiving the declared-input revision.</param>
    /// <returns>Absolute published bundle path.</returns>
    /// <exception cref="ArgumentException">The output escapes the root, traverses a link, or names a declared input.</exception>
    /// <exception cref="ArgumentNullException">The input collection or lowering callback is null.</exception>
    /// <exception cref="IOException">Input capture or atomic file replacement fails.</exception>
    /// <exception cref="UnauthorizedAccessException">File access is denied.</exception>
    /// <exception cref="InvalidOperationException">Lowering produces invalid or oversized bundle contents.</exception>
    /// <remarks>Lowering and serialization failures propagate; an existing destination is preserved until replacement succeeds.</remarks>
    public static string Write(string root, string outputPath, IEnumerable<string> inputPaths, string producerVersion,
        Func<string, IReadOnlyList<ExecutionDefinitionDocument>> lower)
    {
        ArgumentNullException.ThrowIfNull(lower);
        return WriteDocuments(root, outputPath, inputPaths, producerVersion, revision => Serialize(lower(revision)));
    }

    /// <summary>Atomically publishes original domain JSON documents with declared-input freshness checks.</summary>
    /// <param name="root">Repository root.</param><param name="outputPath">Relative output, distinct from inputs.</param>
    /// <param name="inputPaths">Declared inputs.</param><param name="producerVersion">Exact producer version.</param>
    /// <param name="lower">Produces original domain JSON; corresponding schema readers must be registered.</param>
    /// <returns>Absolute published path.</returns>
    /// <exception cref="ArgumentException">Paths or inputs are invalid.</exception>
    /// <exception cref="ArgumentNullException">Inputs or lowering callback are null.</exception>
    /// <exception cref="UnauthorizedAccessException">Input or output access is denied.</exception>
    /// <exception cref="IOException">Capture or publication fails.</exception>
    /// <exception cref="InvalidOperationException">The document or byte bound is exceeded.</exception>
    public static string WriteDocuments(string root, string outputPath, IEnumerable<string> inputPaths, string producerVersion,
        Func<string, IReadOnlyList<JsonElement>> lower)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);
        var output = ResolvePath(root, outputPath);
        var inputs = inputPaths.ToImmutableArray();
        if (inputs.Any(input => string.Equals(ResolvePath(root, input), output, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("An exported bundle cannot replace an authoring input.", nameof(outputPath));
        var json = CreateDocuments(root, inputs, producerVersion, lower);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return output;
    }

    /// <summary>Captures declared inputs around lowering and returns a derived, portable inspection bundle.</summary>
    /// <param name="root">Repository directory; declared files must remain inside it without symbolic links.</param>
    /// <param name="inputPaths">Repository-relative source, contract, build, convention and configuration files.</param>
    /// <param name="producerVersion">Exact compiler/exporter version or source revision.</param>
    /// <param name="lower">Authoring/lowering operation receiving the declared input revision and returning documents to inspect.</param>
    /// <returns>JSON to write atomically as a build artifact; never an editable semantic authority.</returns>
    /// <exception cref="ArgumentException">Inputs are empty, duplicated, outside the root, or symbolic links.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="lower"/> is null.</exception>
    /// <exception cref="IOException">A file is unreadable, too large, or changes during lowering.</exception>
    /// <exception cref="InvalidOperationException">Documents have duplicate identities or exceed the bundle limit.</exception>
    /// <remarks>Exceptions from the supplied lowering operation propagate unchanged. Input completeness is producer-declared.</remarks>
    public static string Create(
        string root,
        IEnumerable<string> inputPaths,
        string producerVersion,
        Func<string, IReadOnlyList<ExecutionDefinitionDocument>> lower)
    {
        ArgumentNullException.ThrowIfNull(lower);
        return CreateDocuments(root, inputPaths, producerVersion, revision => Serialize(lower(revision)));
    }

    static IReadOnlyList<JsonElement> Serialize(IReadOnlyList<ExecutionDefinitionDocument> documents)
    {
        if (documents is null) throw new InvalidOperationException("Lowering must return a document collection.");
        if (documents.Count > MaximumDefinitions) throw new InvalidOperationException($"A bundle supports at most {MaximumDefinitions} documents.");
        if (documents.Any(d => d is null) || documents.Select(d => d.Metadata.DefinitionId).Distinct().Count() != documents.Count)
            throw new InvalidOperationException("A bundle must contain unique, non-null definitions.");
        return [.. documents.OrderBy(d => d.Metadata.DefinitionId.Value, StringComparer.Ordinal)
            .Select(d => JsonSerializer.Deserialize<JsonElement>(ExecutionDefinitionJsonSerializer.Serialize(d)))];
    }

    /// <summary>Captures inputs around lowering original domain documents, without replacing their wire contracts.</summary>
    /// <param name="root">Repository root.</param><param name="inputPaths">Declared relative input paths.</param>
    /// <param name="producerVersion">Exact producer revision.</param><param name="lower">Original domain JSON producer.</param>
    /// <returns>Portable inspection bundle; readers validate domain identity and integrity when loaded.</returns>
    /// <exception cref="ArgumentException">Inputs or producer version are invalid.</exception>
    /// <exception cref="ArgumentNullException">Inputs or lowering callback are null.</exception>
    /// <exception cref="UnauthorizedAccessException">An input cannot be accessed.</exception>
    /// <exception cref="IOException">Inputs cannot be read or change during lowering.</exception>
    /// <exception cref="InvalidOperationException">The document or byte bound is exceeded.</exception>
    public static string CreateDocuments(string root, IEnumerable<string> inputPaths, string producerVersion,
        Func<string, IReadOnlyList<JsonElement>> lower)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(producerVersion);
        ArgumentNullException.ThrowIfNull(lower);
        var before = Capture(root, inputPaths);
        if (before.Count == 0)
            throw new ArgumentException("Declare at least one authoring input.", nameof(inputPaths));
        var lowered = lower(InputRevision(producerVersion, before))
            ?? throw new InvalidOperationException("Lowering must return a document collection.");
        if (lowered.Count > MaximumDefinitions || lowered.Any(d => d.ValueKind != JsonValueKind.Object))
            throw new InvalidOperationException($"A bundle supports at most {MaximumDefinitions} document objects.");
        // Byte ordering is only export determinism, not a parallel semantic identity authority.
        // Dictionary enumeration can vary between exporter processes. Normalize before
        // sorting the documents while preserving numeric tokens and authored array order.
        var documents = lowered
            .Select(d => CanonicalJsonWriter.GetCanonicalSequenceText(d, CanonicalJsonSequenceProfile.PreserveLexical))
            .Order(StringComparer.Ordinal)
            .Select(text => JsonSerializer.Deserialize<JsonElement>(text))
            .ToImmutableArray();
        var after = Capture(root, before.Keys);
        if (!before.SequenceEqual(after))
            throw new IOException("Declared inputs changed during lowering. Rebuild before exporting.");
        var bundle = new WorkspaceBundle(Schema, producerVersion, before,
            documents);
        var json = JsonSerializer.Serialize(bundle, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaximumFileBytes)
            throw new InvalidOperationException("Workspace bundle exceeds 16 MiB; split the export scope.");
        return json;
    }

    internal static ImmutableSortedDictionary<string, string> Capture(string root, IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var fullPath = ResolvePath(root, path);
            var normalized = Path.GetRelativePath(Path.GetFullPath(root), fullPath).Replace('\\', '/');
            if (!result.TryAdd(normalized, DigestFile(fullPath)))
                throw new ArgumentException($"Duplicate input '{normalized}'.", nameof(paths));
            if (result.Count > MaximumInputs)
                throw new ArgumentException($"At most {MaximumInputs} declared inputs are supported.", nameof(paths));
        }
        return result.ToImmutable();
    }

    internal static string ResolvePath(string root, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, path));
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (Path.IsPathRooted(path) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)
            || relative.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
            throw new ArgumentException("Paths must identify files inside the workspace root.", nameof(path));
        var current = fullRoot;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Symbolic links are not supported in workspace input paths.", nameof(path));
        }
        return fullPath;
    }

    internal static byte[] ReadBounded(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumFileBytes)
            throw new IOException("Workspace files must be at most 16 MiB.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new IOException("File changed while being read.");
        return bytes;
    }

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    // Hash bounded file contents without allocating a file-sized managed buffer.
    internal static string DigestFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        var remaining = stream.Length;
        if (remaining > MaximumFileBytes)
            throw new IOException("Workspace files must be at most 16 MiB.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        while (remaining > 0)
        {
            var count = stream.Read(buffer[..(int)Math.Min(remaining, buffer.Length)]);
            if (count == 0) throw new IOException("File changed while being read.");
            hash.AppendData(buffer[..count]);
            remaining -= count;
        }
        if (stream.ReadByte() != -1) throw new IOException("File changed while being read.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    internal static string InputRevision(string producerVersion, ImmutableSortedDictionary<string, string> inputs)
        => Convert.ToHexStringLower(StrictDocumentJson.ComputeCanonicalSha256(new { Schema, ProducerVersion = producerVersion, Inputs = inputs }, JsonOptions));
}

internal sealed record WorkspaceBundle(
    string SchemaVersion,
    string ProducerVersion,
    ImmutableSortedDictionary<string, string> Inputs,
    ImmutableArray<JsonElement> Documents);
