// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Path identity, output sharing, comparison, and build-context checks over evaluated project graphs
/// (<see cref="DotnetWatchProjectGraphResult"/>).
/// </summary>
internal static class DotnetWatchProjectGraph
{
    private const int MaxReportedDifferences = 8;

    /// <summary>
    /// Gets the properties that a file-based app's watcher gets so that the hot reload agent can load
    /// (<c>StartupHookSupport</c> and <c>MetadataUpdaterSupport</c>; the file-based app defaults turn both off). Only the
    /// app's runtime configuration uses them, so <see cref="FindBuildContextChanges"/> checks them on the root only.
    /// </summary>
    public static IReadOnlyList<string> FileBasedAppAdaptationPropertyNames { get; } = ["StartupHookSupport", "MetadataUpdaterSupport"];

    /// <summary>
    /// Gets the comparer for normalized paths: ordinal, except on Windows. Normalization resolves the on-disk casing on
    /// macOS and Windows, so case-sensitive macOS volumes keep distinct paths distinct.
    /// </summary>
    public static StringComparer PathComparer => StringComparers.FileSystemPath;

    /// <summary>
    /// Returns the full path with separators of the current platform, symbolic links resolved, the casing of existing
    /// segments as on disk, and no trailing separator. On macOS, temporary folders resolve to <c>/private/var/...</c>.
    /// </summary>
    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveToFilesystemPath(Path.GetFullPath(ReplaceSeparators(path))));

    /// <summary>
    /// Returns <see cref="Normalize"/> of <paramref name="path"/>, which MSBuild evaluated relative to
    /// <paramref name="directory"/> when it is not absolute.
    /// </summary>
    public static string NormalizeRelative(string path, string directory) =>
        Normalize(Path.GetFullPath(ReplaceSeparators(path), directory));

    /// <summary>
    /// Returns whether the normalized path <paramref name="path"/> is <paramref name="directory"/> or inside it.
    /// </summary>
    /// <remarks>
    /// Outputs often do not exist yet, so normalization cannot recover their on-disk casing. On macOS, where most volumes
    /// are case-insensitive, such paths are compared case-insensitively, which can group two folders that a
    /// case-sensitive volume keeps apart but never misses two spellings of one folder.
    /// </remarks>
    public static bool ContainsPath(string directory, string path)
    {
        var comparison = OperatingSystem.IsWindows() ||
            (OperatingSystem.IsMacOS() && (!Path.Exists(directory) || !Path.Exists(path)))
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        return string.Equals(trimmed, Path.TrimEndingDirectorySeparator(path), comparison) ||
            path.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Returns whether two graphs share a physical project, or an output of one is inside an output of the other, so
    /// their builds can write the same files.
    /// </summary>
    public static bool SharesOutputs(DotnetWatchProjectGraphResult left, DotnetWatchProjectGraphResult right)
    {
        if (SharedProjects(left, right).Count > 0)
        {
            return true;
        }

        var rightOutputs = right.Projects.Values.SelectMany(static project => project.Outputs).ToList();
        return left.Projects.Values
            .SelectMany(static project => project.Outputs)
            .Any(leftOutput => rightOutputs.Any(rightOutput => ContainsPath(leftOutput, rightOutput) || ContainsPath(rightOutput, leftOutput)));
    }

    /// <summary>
    /// Returns the physical projects that both graphs contain, in order.
    /// </summary>
    public static IReadOnlyList<string> SharedProjects(DotnetWatchProjectGraphResult left, DotnetWatchProjectGraphResult right) =>
        [.. left.Projects.Keys.Where(right.Projects.ContainsKey).Order(PathComparer)];

    /// <summary>
    /// Returns the projects that <paramref name="root"/> builds: itself and every project it references, directly or not.
    /// </summary>
    public static IReadOnlyList<string> GetClosure(DotnetWatchProjectGraphResult graph, string root)
    {
        var closure = new List<string>();
        var visited = new HashSet<string>(PathComparer);
        var pending = new Stack<string>();
        pending.Push(Normalize(root));
        while (pending.TryPop(out var path))
        {
            if (!visited.Add(path) || !graph.Projects.TryGetValue(path, out var node))
            {
                continue;
            }

            closure.Add(path);
            foreach (var reference in node.References.Reverse())
            {
                pending.Push(reference);
            }
        }

        return closure;
    }

    /// <summary>
    /// Compares a graph with the graph that another build of the same roots evaluates, for example the build of the
    /// watcher's temporary solution, and returns what differs, without values.
    /// </summary>
    /// <remarks>
    /// The SDK, the projects, and each project's references, imports, outputs, target frameworks, capabilities, reported
    /// properties, issues, and passed-value changes are compared. <c>MSBuildStartupDirectory</c> is expected to differ
    /// between builds that start in different directories and is ignored; what is derived from it is not.
    /// </remarks>
    public static DotnetWatchGraphComparison Compare(DotnetWatchProjectGraphResult expected, DotnetWatchProjectGraphResult actual)
    {
        var differences = new List<string>();
        if (!PathComparer.Equals(expected.SdkDirectory, actual.SdkDirectory) || expected.SdkVersion != actual.SdkVersion)
        {
            differences.Add($"The SDK differs: '{expected.SdkDirectory}' and '{actual.SdkDirectory}'.");
        }

        if (!PathComparer.Equals(expected.DotnetExecutablePath, actual.DotnetExecutablePath))
        {
            differences.Add($"The dotnet executable differs: '{expected.DotnetExecutablePath}' and '{actual.DotnetExecutablePath}'.");
        }

        foreach (var path in expected.Projects.Keys.Where(path => !actual.Projects.ContainsKey(path)))
        {
            differences.Add($"Only the first graph has the project '{path}'.");
        }

        foreach (var path in actual.Projects.Keys.Where(path => !expected.Projects.ContainsKey(path)))
        {
            differences.Add($"Only the second graph has the project '{path}'.");
        }

        foreach (var (path, left) in expected.Projects)
        {
            if (!actual.Projects.TryGetValue(path, out var right))
            {
                continue;
            }

            AddIfDifferent(differences, path, "references", left.References, right.References, PathComparer);
            AddIfDifferent(differences, path, "imports", left.Imports, right.Imports, PathComparer);
            AddIfDifferent(differences, path, "outputs", left.Outputs, right.Outputs, PathComparer);
            AddIfDifferent(differences, path, "target frameworks", left.TargetFrameworks, right.TargetFrameworks, StringComparer.OrdinalIgnoreCase);
            AddIfDifferent(differences, path, "capabilities", left.Capabilities, right.Capabilities, StringComparer.OrdinalIgnoreCase);
            if (!left.Issues.ToHashSet().SetEquals(right.Issues))
            {
                differences.Add($"The issues of '{path}' differ.");
            }

            if (!left.PassedValueChanges.ToHashSet().SetEquals(right.PassedValueChanges))
            {
                differences.Add($"The passed-value changes of '{path}' differ.");
            }

            foreach (var name in left.Properties.Keys.Union(right.Properties.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!name.Equals("MSBuildStartupDirectory", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(left.Properties.GetValueOrDefault(name), right.Properties.GetValueOrDefault(name), StringComparison.Ordinal))
                {
                    differences.Add($"The property '{name}' of '{path}' differs.");
                }
            }
        }

        return new(differences.Count > MaxReportedDifferences ? [.. differences.Take(MaxReportedDifferences)] : differences);

        static void AddIfDifferent(List<string> differences, string path, string what, IReadOnlyList<string> left, IReadOnlyList<string> right, StringComparer comparer)
        {
            if (!left.ToHashSet(comparer).SetEquals(right))
            {
                differences.Add($"The {what} of '{path}' differ.");
            }
        }
    }

    /// <summary>
    /// Returns why the watcher's build of <paramref name="root"/> can differ from Aspire's ordinary build of it: every
    /// project that it builds must give each passed value no other value during evaluation, and no project may give a
    /// reference other global properties.
    /// </summary>
    /// <param name="graph">A graph evaluated in the <see cref="DotnetWatchEvaluationContext.Watcher"/> context.</param>
    /// <param name="root">A root of <paramref name="graph"/>.</param>
    /// <param name="rootOnlyPropertyNames">Passed properties that only <paramref name="root"/> must keep, such as
    /// <see cref="FileBasedAppAdaptationPropertyNames"/> for a file-based app.</param>
    public static IReadOnlyList<DotnetWatchBuildContextChange> FindBuildContextChanges(
        DotnetWatchProjectGraphResult graph,
        string root,
        IReadOnlyCollection<string> rootOnlyPropertyNames)
    {
        var rootPath = Normalize(root);
        var changes = new List<DotnetWatchBuildContextChange>();
        foreach (var path in GetClosure(graph, rootPath))
        {
            var node = graph.Projects[path];
            var isRoot = PathComparer.Equals(path, rootPath);
            foreach (var change in node.PassedValueChanges)
            {
                if (isRoot || !rootOnlyPropertyNames.Contains(change.Name, StringComparer.OrdinalIgnoreCase))
                {
                    changes.Add(new(DotnetWatchBuildContextChangeKind.PassedValueChanged, path, change.Name, change.File, change.Line, change.Column));
                }
            }

            foreach (var issue in node.Issues.Where(static issue => issue.Kind == DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties))
            {
                changes.Add(new(DotnetWatchBuildContextChangeKind.ReferenceChangesGlobalProperties, path, issue.Name ?? string.Empty, issue.File, issue.Line, issue.Column));
            }
        }

        return changes;
    }

    /// <summary>
    /// Checks the adapter's output against the request and returns it as a graph with normalized paths, imports resolved
    /// from the output's import table, outputs anchored at each project's directory, and reference cycles reported as
    /// issues.
    /// </summary>
    /// <exception cref="DotnetWatchEvaluationException">The output is not a complete graph of the roots.</exception>
    internal static DotnetWatchProjectGraphResult NormalizeGraph(
        DotnetWatchEvaluationOutput output,
        IReadOnlyList<string> roots,
        DotnetWatchSdkSelection sdk)
    {
        if (output.Projects is not { Count: > 0 } nodes || output.Sdk is null)
        {
            throw InvalidResponse("The evaluation adapter returned no projects.");
        }

        if (nodes.Count > DotnetWatchProjectEvaluationProtocol.MaxProjects)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluated graph has more than {DotnetWatchProjectEvaluationProtocol.MaxProjects} projects.");
        }

        // The adapter reports the folder from which MSBuild actually loaded, which must be the queried SDK's.
        if (!PathComparer.Equals(Normalize(output.Sdk.Directory), Normalize(sdk.Directory)))
        {
            throw InvalidResponse($"The evaluation adapter ran on the MSBuild in '{output.Sdk.Directory}' instead of the selected SDK '{sdk.Directory}'.");
        }

        var imports = NormalizeImports(output.Imports ?? []);

        // Projects share references, so each distinct reference or output path is normalized once as well.
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var projects = new Dictionary<string, DotnetWatchProjectNode>(PathComparer);
        foreach (var node in nodes)
        {
            if (string.IsNullOrEmpty(node?.Path) || !Path.IsPathFullyQualified(node.Path))
            {
                throw InvalidResponse("The evaluation adapter returned a project without a full path.");
            }

            var path = Normalize(node.Path);
            var directory = Path.GetDirectoryName(path)!;
            var result = new DotnetWatchProjectNode
            {
                Path = path,
                Properties = new Dictionary<string, string>(node.Properties ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase),
                References = NormalizeAll(node.References, directory),
                Imports = ResolveImports(node.ImportIndices ?? [], imports, path),
                Outputs = NormalizeAll(node.Outputs, directory),
                Capabilities = node.Capabilities ?? [],
                TargetFrameworks = node.TargetFrameworks ?? [],
                Issues = node.Issues ?? [],
                PassedValueChanges = node.PassedValueChanges ?? [],
            };
            if (!projects.TryAdd(path, result))
            {
                throw InvalidResponse($"The evaluation adapter returned the project '{path}' twice.");
            }
        }

        if (roots.FirstOrDefault(root => !projects.ContainsKey(root)) is { } missingRoot)
        {
            throw InvalidResponse($"The evaluation adapter did not return the root '{missingRoot}'.");
        }

        if (projects.Values.SelectMany(static project => project.References).FirstOrDefault(reference => !projects.ContainsKey(reference)) is { } missingReference)
        {
            throw InvalidResponse($"The evaluation adapter did not return the referenced project '{missingReference}'.");
        }

        foreach (var path in FindCycles(projects))
        {
            projects[path] = projects[path] with
            {
                Issues = [.. projects[path].Issues, new(DotnetWatchProjectIssueKind.ReferenceCycle, File: path)],
            };
        }

        return new(Normalize(sdk.Directory), Normalize(sdk.DotnetExecutablePath), sdk.Version, roots, projects);

        IReadOnlyList<string> NormalizeAll(IReadOnlyList<string>? paths, string directory)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            foreach (var path in paths ?? [])
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var key = Path.IsPathFullyQualified(path) ? path : directory + '\0' + path;
                if (!normalized.TryGetValue(key, out var full))
                {
                    try
                    {
                        full = NormalizeRelative(path, directory);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw InvalidResponse($"The evaluation adapter returned an invalid path for '{directory}'.");
                    }

                    normalized[key] = full;
                }

                if (seen.Add(full))
                {
                    result.Add(full);
                }
            }

            return result;
        }
    }

    // Each file of the table is normalized once: the projects of a graph share most imports (the SDK's files).
    private static string[] NormalizeImports(IReadOnlyList<string> imports)
    {
        if (imports.Count > DotnetWatchProjectEvaluationProtocol.MaxImports)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluated graph reads more than {DotnetWatchProjectEvaluationProtocol.MaxImports} files.");
        }

        var normalized = new string[imports.Count];
        for (var index = 0; index < imports.Count; index++)
        {
            if (string.IsNullOrEmpty(imports[index]) || !Path.IsPathFullyQualified(imports[index]))
            {
                throw InvalidResponse("The evaluation adapter returned an import that is not a full path.");
            }

            try
            {
                normalized[index] = Normalize(imports[index]);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw InvalidResponse("The evaluation adapter returned an import that is not a valid path.");
            }
        }

        return normalized;
    }

    // Two entries of the table can normalize to one path (for example through a symbolic link), so each node lists a
    // path once.
    private static List<string> ResolveImports(IReadOnlyList<int> indices, string[] imports, string project)
    {
        var result = new List<string>(indices.Count);
        var seen = new HashSet<string>(PathComparer);
        foreach (var index in indices)
        {
            if ((uint)index >= (uint)imports.Length)
            {
                throw InvalidResponse($"The evaluation adapter returned an import position of '{project}' that is not in its import table.");
            }

            if (seen.Add(imports[index]))
            {
                result.Add(imports[index]);
            }
        }

        return result;
    }

    // Tarjan's strongly connected components: a project is on a cycle when its component has another project, or when it
    // references itself.
    private static List<string> FindCycles(Dictionary<string, DotnetWatchProjectNode> projects)
    {
        var onCycle = new List<string>();
        var index = new Dictionary<string, int>(PathComparer);
        var lowLink = new Dictionary<string, int>(PathComparer);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(PathComparer);
        foreach (var path in projects.Keys)
        {
            if (!index.ContainsKey(path))
            {
                Visit(path);
            }
        }

        return onCycle;

        void Visit(string path)
        {
            index[path] = lowLink[path] = index.Count;
            stack.Push(path);
            onStack.Add(path);
            foreach (var reference in projects[path].References)
            {
                if (!index.TryGetValue(reference, out var referenceIndex))
                {
                    Visit(reference);
                    lowLink[path] = Math.Min(lowLink[path], lowLink[reference]);
                }
                else if (onStack.Contains(reference))
                {
                    lowLink[path] = Math.Min(lowLink[path], referenceIndex);
                }
            }

            if (lowLink[path] != index[path])
            {
                return;
            }

            var component = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            }
            while (!PathComparer.Equals(member, path));

            if (component.Count > 1 || projects[path].References.Contains(path, PathComparer))
            {
                onCycle.AddRange(component);
            }
        }
    }

    private static string ReplaceSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static DotnetWatchEvaluationException InvalidResponse(string message) =>
        new(DotnetWatchEvaluationFailureKind.InvalidResponse, message);
}

/// <summary>
/// What differs between two evaluated graphs, without values; empty when they are equivalent.
/// </summary>
internal sealed record DotnetWatchGraphComparison(IReadOnlyList<string> Differences)
{
    /// <summary>
    /// Gets whether the graphs are equivalent.
    /// </summary>
    public bool IsEquivalent => Differences.Count == 0;
}

/// <summary>
/// Kinds of <see cref="DotnetWatchBuildContextChange"/>.
/// </summary>
internal enum DotnetWatchBuildContextChangeKind
{
    /// <summary>
    /// Evaluation gives a passed property another value than the passed one.
    /// </summary>
    PassedValueChanged,

    /// <summary>
    /// A project gives a reference other global properties or targets.
    /// </summary>
    ReferenceChangesGlobalProperties,
}

/// <summary>
/// A reason why the watcher's build of a project can differ from Aspire's ordinary build of it.
/// </summary>
/// <param name="Kind">The kind of change.</param>
/// <param name="Project">The project in whose evaluation the change happens.</param>
/// <param name="Name">The passed property, or the reference metadata or property that changes global properties.</param>
/// <param name="File">The file of the assignment or reference, when known.</param>
/// <param name="Line">The line in <paramref name="File"/>, when known.</param>
/// <param name="Column">The column in <paramref name="File"/>, when known.</param>
internal sealed record DotnetWatchBuildContextChange(
    DotnetWatchBuildContextChangeKind Kind,
    string Project,
    string Name,
    string? File,
    int? Line,
    int? Column);
