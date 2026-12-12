// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Evaluates the graph of a request's roots: every project they reference, in the build context that the reference
/// protocol of MSBuild's common targets gives each one, without restoring, building, or running a target.
/// </summary>
/// <remarks>
/// Project files are evaluated with <see cref="Project"/>, whose property history shows every assignment that evaluation
/// makes; file-based apps are evaluated by the .NET CLI (<see cref="FileBasedAppEvaluator"/>).
/// </remarks>
internal sealed class ProjectGraphEvaluator
{
    internal static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // The common targets ask a reference for its frameworks without these global properties of the project that
    // references it, and then build it without TargetFramework (or with the framework that SetTargetFramework selects)
    // and, when that first evaluation says the reference is RID-agnostic, without RuntimeIdentifier and SelfContained
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1861-L1871,
    // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1966-L1983).
    private static readonly string[] s_nonInheritedGlobalProperties = ["TargetFramework", "RuntimeIdentifier", "SelfContained"];
    private static readonly string[] s_runtimeGlobalPropertyNames = ["RuntimeIdentifier", "SelfContained"];

    private readonly DotnetWatchEvaluationInput _input;
    private readonly DotnetWatchEvaluationRequest _request;
    private readonly Dictionary<string, string> _rootGlobalProperties;
    private readonly Dictionary<string, string> _referenceGlobalProperties;
    private readonly Dictionary<string, string> _runtimeGlobalProperties;
    private readonly IReadOnlyDictionary<string, string> _passedValues;
    private readonly Dictionary<string, ProjectNodeBuilder> _nodes = new(s_pathComparer);
    private readonly HashSet<(string Path, string TargetFramework, bool InheritsRuntimeGlobalProperties)> _evaluations = [];
    private readonly Queue<WorkItem> _pending = new();
    private FileBasedAppEvaluator? _fileBasedApps;

    public ProjectGraphEvaluator(DotnetWatchEvaluationInput input)
    {
        _input = input;
        _request = input.Request;

        // Aspire's ordinary builds pass the configuration and the properties as global properties, which project files
        // cannot change, and the properties also as environment variables; the watcher gets both through its environment
        // only. The client starts this process with the properties (and, for the watcher, the configuration) in its
        // environment, so only the global properties differ: in the watcher's context, projects evaluate with none but a
        // selected target framework.
        _rootGlobalProperties = new(StringComparer.OrdinalIgnoreCase);
        if (_request.Context == DotnetWatchEvaluationContext.Ordinary)
        {
            if (_request.Configuration is { } configuration)
            {
                _rootGlobalProperties["Configuration"] = ProjectCollection.Escape(configuration);
            }

            foreach (var (name, value) in _request.Properties)
            {
                // Global property values are escaped: MSBuild unescapes them once, so a value such as "one;two%3B$(Other)"
                // stays literal instead of becoming a list or a property expansion.
                _rootGlobalProperties[name] = ProjectCollection.Escape(value);
            }
        }

        _referenceGlobalProperties = new(_rootGlobalProperties, StringComparer.OrdinalIgnoreCase);
        foreach (var name in s_nonInheritedGlobalProperties)
        {
            _referenceGlobalProperties.Remove(name);
        }

        _runtimeGlobalProperties = new(StringComparer.OrdinalIgnoreCase);
        foreach (var name in s_runtimeGlobalPropertyNames)
        {
            if (_rootGlobalProperties.TryGetValue(name, out var value))
            {
                _runtimeGlobalProperties[name] = value;
            }
        }

        _passedValues = GetPassedValues(_request);
    }

    /// <summary>
    /// Gets the values whose assignments the evaluation reports: in the watcher's context, the configuration and the
    /// properties that the watcher gets through its environment.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> GetPassedValues(DotnetWatchEvaluationRequest request)
    {
        var passedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Context == DotnetWatchEvaluationContext.Watcher)
        {
            foreach (var (name, value) in request.Properties)
            {
                passedValues[name] = value;
            }

            if (request.Configuration is { } configuration)
            {
                passedValues["Configuration"] = configuration;
            }
        }

        return passedValues;
    }

    public DotnetWatchEvaluationOutput Evaluate()
    {
        foreach (var root in _request.Roots)
        {
            _pending.Enqueue(new(NormalizePath(root), _request.TargetFramework, IsRoot: true, InheritsRuntimeGlobalProperties: false));
        }

        using var collection = new ProjectCollection();
        while (_pending.TryDequeue(out var item))
        {
            if (!_evaluations.Add((item.Path, item.TargetFramework ?? string.Empty, item.InheritsRuntimeGlobalProperties)))
            {
                continue;
            }

            var node = GetNode(item.Path);
            if (!File.Exists(item.Path))
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ProjectNotFound, File: item.Path));
                continue;
            }

            if (item.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                _fileBasedApps ??= new(_input, _passedValues);
                foreach (var reference in _fileBasedApps.Evaluate(node, item.Path, item.TargetFramework))
                {
                    _pending.Enqueue(reference);
                }
            }
            else
            {
                EvaluateProjectFile(collection, node, item);
            }
        }

        var sdk = Path.GetDirectoryName(typeof(Project).Assembly.Location)!;
        var imports = new ImportTable();
        List<DotnetWatchEvaluatedProject> projects = [.. _nodes.Values.Select(node => node.Build(imports))];
        return new(
            DotnetWatchProjectEvaluationProtocol.Version,
            new(sdk, _input.Sdk.DotnetExecutablePath, _input.Sdk.Version),
            [.. imports.Paths],
            projects,
            Error: null);
    }

    internal static string NormalizePath(string path) =>
        PathNormalizer.ResolveToFilesystemPath(Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));

    // A ProjectReference's SetTargetFramework metadata has the shape "TargetFramework=net8.0", possibly with other
    // assignments or surrounding separators ("TargetFramework=net8.0;"), as the common targets write it.
    internal static string? ParseTargetFramework(string setTargetFramework)
    {
        const string prefix = "TargetFramework=";
        foreach (var assignment in setTargetFramework.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (assignment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && assignment.Length > prefix.Length)
            {
                return assignment[prefix.Length..].Trim();
            }
        }

        return null;
    }

    // The Web SDK gives every project reference GlobalPropertiesToRemove=";WebPublishProfileFile", so that a publish
    // profile of the web project does not flow into its references. Without a selected profile, removing it changes
    // nothing; any other removal does.
    internal static bool IsOnlyUnsetPublishProfileRemoval(string globalPropertiesToRemove, string webPublishProfileFile) =>
        string.IsNullOrEmpty(webPublishProfileFile) &&
        globalPropertiesToRemove.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(static name => name.Equals("WebPublishProfileFile", StringComparison.OrdinalIgnoreCase));

    private ProjectNodeBuilder GetNode(string path)
    {
        if (!_nodes.TryGetValue(path, out var node))
        {
            if (_nodes.Count >= DotnetWatchProjectEvaluationProtocol.MaxProjects)
            {
                throw new ProtocolLimitException(DotnetWatchEvaluationOutputErrorKind.TooManyProjects);
            }

            node = new(path);
            _nodes.Add(path, node);
        }

        return node;
    }

    private void EvaluateProjectFile(ProjectCollection collection, ProjectNodeBuilder node, WorkItem item)
    {
        var globalProperties = new Dictionary<string, string>(item.IsRoot ? _rootGlobalProperties : _referenceGlobalProperties, StringComparer.OrdinalIgnoreCase);
        if (item.TargetFramework is { } targetFramework)
        {
            globalProperties["TargetFramework"] = ProjectCollection.Escape(targetFramework);
        }

        if (Load(collection, node, item.Path, globalProperties) is not { } project)
        {
            return;
        }

        var hasRuntimeGlobalProperties = item.IsRoot && _runtimeGlobalProperties.Count > 0;

        // A reference of a project that has RuntimeIdentifier or SelfContained as global properties gets them too unless
        // the evaluation without them says it is RID-agnostic. An outer build is never built as a reference (each of its
        // frameworks is), so only inner and single-framework evaluations are decided.
        if (item.InheritsRuntimeGlobalProperties && !IsOuterBuild(project) && !IsRidAgnostic(project))
        {
            collection.UnloadProject(project);
            foreach (var (name, value) in _runtimeGlobalProperties)
            {
                globalProperties[name] = value;
            }

            if (Load(collection, node, item.Path, globalProperties) is not { } withRuntimeGlobalProperties)
            {
                return;
            }

            project = withRuntimeGlobalProperties;
            hasRuntimeGlobalProperties = true;
        }

        try
        {
            ReadProject(project, node, item, hasRuntimeGlobalProperties);
        }
        finally
        {
            // A Project keeps its XML and property history; unloading it keeps large graphs from holding every evaluation.
            collection.UnloadProject(project);
        }
    }

    private static Project? Load(ProjectCollection collection, ProjectNodeBuilder node, string path, Dictionary<string, string> globalProperties)
    {
        try
        {
            return new Project(path, globalProperties, toolsVersion: null, collection);
        }
        catch (InvalidProjectFileException ex)
        {
            node.AddIssue(new(
                DotnetWatchProjectIssueKind.EvaluationFailed,
                File: ex.ProjectFile,
                Line: ex.LineNumber > 0 ? ex.LineNumber : null,
                Column: ex.ColumnNumber > 0 ? ex.ColumnNumber : null,
                Code: ex.ErrorCode));
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.EvaluationFailed, File: path, Code: ex.GetType().FullName));
            return null;
        }
    }

    private static bool IsOuterBuild(Project project) =>
        project.GetPropertyValue("TargetFramework").Length == 0 && project.GetPropertyValue("TargetFrameworks").Length > 0;

    // The .NET SDK sets IsRidAgnostic: false for executables and for projects with runtime identifiers (which the
    // environment can provide), true otherwise. Without it, the common targets treat a project without runtime
    // identifiers as RID-agnostic, and they keep the global properties only for a value of 'false'
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L2060-L2068,
    // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets#L122-L131).
    private static bool IsRidAgnostic(Project project) =>
        project.GetPropertyValue("IsRidAgnostic") is { Length: > 0 } value
            ? !value.Equals("false", StringComparison.OrdinalIgnoreCase)
            : project.GetPropertyValue("RuntimeIdentifier").Length == 0 && project.GetPropertyValue("RuntimeIdentifiers").Length == 0;

    private void ReadProject(Project project, ProjectNodeBuilder node, WorkItem item, bool hasRuntimeGlobalProperties)
    {
        node.SetPropertiesIfFirst(DotnetWatchProjectEvaluationProtocol.PropertyNames.ToDictionary(
            static name => name,
            project.GetPropertyValue,
            StringComparer.OrdinalIgnoreCase));

        var targetFramework = project.GetPropertyValue("TargetFramework");
        if (targetFramework.Length > 0)
        {
            node.AddTargetFramework(targetFramework);
        }

        node.AddImport(project.FullPath);
        foreach (var import in project.Imports)
        {
            node.AddImport(import.ImportedProject.FullPath);
        }

        foreach (var name in DotnetWatchProjectEvaluationProtocol.OutputPropertyNames)
        {
            node.AddOutput(project.GetPropertyValue(name));
        }

        foreach (var capability in project.GetItems("ProjectCapability"))
        {
            node.AddCapability(capability.EvaluatedInclude);
        }

        ReadRunTargets(project, node);
        ReadPassedValueChanges(project, node);
        ReadReferences(project, node, hasRuntimeGlobalProperties);

        // An outer build: MSBuild builds the project once per framework (each with TargetFramework as a global property),
        // and a reference builds the framework that is nearest to the referencing project's. Every framework is evaluated,
        // so the node unites the outputs of all of them instead of computing the nearest one.
        var targetFrameworks = project.GetPropertyValue("TargetFrameworks");
        if (targetFramework.Length == 0 && targetFrameworks.Length > 0)
        {
            if (item.IsRoot)
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.MultiTargetedRoot, File: project.FullPath));
            }

            foreach (var framework in targetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _pending.Enqueue(item with { TargetFramework = framework });
            }
        }
    }

    // `dotnet run --no-build` runs ComputeRunArguments, which the SDK defines empty as an extension point
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets#L1466-L1482),
    // while evaluation reads RunCommand, RunArguments, and RunWorkingDirectory without running targets. A project that
    // gives it a body or dependencies, or attaches a target to it, can change those values when it runs. The SDK's own
    // _CheckRunCommandSupported (SDK 11 and later) runs after it and only validates, so its definition in the SDK is
    // exempt; a project target with that name is not.
    private static void ReadRunTargets(Project project, ProjectNodeBuilder node)
    {
        const string computeRunArguments = "ComputeRunArguments";
        foreach (var (name, target) in project.Targets)
        {
            var customized = name.Equals(computeRunArguments, StringComparison.OrdinalIgnoreCase) &&
                (target.Children.Count > 0 || !string.IsNullOrWhiteSpace(target.DependsOnTargets));
            if (!customized && !IsSdkRunCommandCheck(name, target.FullPath, project))
            {
                customized = new[] { target.BeforeTargets, target.AfterTargets }.Any(hooks =>
                    project.ExpandString(hooks).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Contains(computeRunArguments, StringComparer.OrdinalIgnoreCase));
            }

            if (customized)
            {
                node.AddIssue(new(
                    DotnetWatchProjectIssueKind.CustomRunTarget,
                    Name: name,
                    File: target.FullPath,
                    Line: target.Location.Line > 0 ? target.Location.Line : null,
                    Column: target.Location.Column > 0 ? target.Location.Column : null));
            }
        }
    }

    private static bool IsSdkRunCommandCheck(string name, string file, Project project)
    {
        if (!name.Equals("_CheckRunCommandSupported", StringComparison.Ordinal) || string.IsNullOrEmpty(file))
        {
            return false;
        }

        var sdkDirectory = Path.TrimEndingDirectorySeparator(project.GetPropertyValue("MSBuildToolsPath")) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(file).StartsWith(sdkDirectory, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    // In the watcher's context each passed value is an environment variable, which every assignment in a project file or
    // import can change, while in an ordinary build it is a global property, which no assignment changes. The builds agree
    // as long as every value that the property has during evaluation equals the passed value: an assignment of the same
    // value changes nothing, but any other value, even one that a later assignment restores, can change what is derived
    // from the property while it is in effect.
    //
    // Project keeps that history: each property links the value it replaced (Predecessor), back to the value that came
    // from the environment, and an XML-backed one has the file and line of its assignment. A property that came from the
    // environment holds the passed value as MSBuild read it; MSBuild unescapes %XX sequences in environment values, so
    // such a passed value already differs there. A passed property that is missing entirely was not read from the
    // environment, for example because its name is reserved.
    private void ReadPassedValueChanges(Project project, ProjectNodeBuilder node)
    {
        foreach (var (name, value) in _passedValues)
        {
            var property = project.GetProperty(name);
            if (property is null)
            {
                if (value.Length > 0)
                {
                    node.AddPassedValueChange(new(name));
                }

                continue;
            }

            for (var current = property; current is not null; current = current.Predecessor)
            {
                if (string.Equals(current.EvaluatedValue, value, StringComparison.Ordinal))
                {
                    continue;
                }

                var location = current.Xml?.Location;
                node.AddPassedValueChange(location is null
                    ? new(name)
                    : new(name, location.File, location.Line > 0 ? location.Line : null, location.Column > 0 ? location.Column : null));
            }
        }
    }

    private void ReadReferences(Project project, ProjectNodeBuilder node, bool hasRuntimeGlobalProperties)
    {
        var references = project.GetItems("ProjectReference");
        if (references.Count == 0)
        {
            return;
        }

        // Properties of the referencing project through which the common targets remove global properties from every
        // reference: _GlobalPropertiesToRemoveFromProjectReferences, which a target extends with OutputPath when
        // PassOutputPathToReferencedProjects is false, and ShouldUnsetParentConfigurationAndPlatform, which keeps the
        // configuration and platform away from references
        // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L832-L836,
        // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1599-L1600).
        if (project.GetPropertyValue("_GlobalPropertiesToRemoveFromProjectReferences").Trim(';', ' ').Length > 0)
        {
            AddPropertyIssue(project, node, "_GlobalPropertiesToRemoveFromProjectReferences");
        }

        if (project.GetPropertyValue("PassOutputPathToReferencedProjects").Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            AddPropertyIssue(project, node, "PassOutputPathToReferencedProjects");
        }

        if (project.GetPropertyValue("ShouldUnsetParentConfigurationAndPlatform").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            AddPropertyIssue(project, node, "ShouldUnsetParentConfigurationAndPlatform");
        }

        var publishProfile = project.GetPropertyValue("WebPublishProfileFile");
        foreach (var reference in references)
        {
            var location = reference.Xml.Location;
            int? line = location.Line > 0 ? location.Line : null;
            int? column = location.Column > 0 ? location.Column : null;
            foreach (var metadataName in DotnetWatchProjectEvaluationProtocol.ReferenceGlobalPropertyMetadataNames)
            {
                var value = reference.GetMetadataValue(metadataName);
                if (value.Length == 0 ||
                    (metadataName == "GlobalPropertiesToRemove" && IsOnlyUnsetPublishProfileRemoval(value, publishProfile)))
                {
                    continue;
                }

                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, metadataName, location.File, line, column));
            }

            var fullPath = reference.GetMetadataValue("FullPath");
            if (fullPath.Length == 0 || !File.Exists(fullPath))
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceNotFound, fullPath.Length > 0 ? fullPath : reference.EvaluatedInclude, location.File, line, column));
                continue;
            }

            var referencePath = NormalizePath(fullPath);
            node.AddReference(referencePath);
            _pending.Enqueue(new(referencePath, ParseTargetFramework(reference.GetMetadataValue("SetTargetFramework")), IsRoot: false, hasRuntimeGlobalProperties));
        }
    }

    private static void AddPropertyIssue(Project project, ProjectNodeBuilder node, string name)
    {
        var location = project.GetProperty(name)?.Xml?.Location;
        node.AddIssue(new(
            DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties,
            name,
            location?.File ?? project.FullPath,
            location?.Line > 0 ? location.Line : null,
            location?.Column > 0 ? location.Column : null));
    }
}

/// <summary>
/// A project to evaluate: its full path, the target framework that is selected for it (as a global property), whether
/// it is a root of the request, and whether the project that references it has the request's RuntimeIdentifier or
/// SelfContained as global properties.
/// </summary>
internal sealed record WorkItem(string Path, string? TargetFramework, bool IsRoot, bool InheritsRuntimeGlobalProperties);
