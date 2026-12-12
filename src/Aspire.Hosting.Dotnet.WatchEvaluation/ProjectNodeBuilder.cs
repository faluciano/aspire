// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Accumulates what the evaluations of one physical project report, in the order in which they report it.
/// </summary>
internal sealed class ProjectNodeBuilder(string path)
{
    private readonly UniqueList<string> _references = new(ProjectGraphEvaluator.s_pathComparer);
    private readonly UniqueList<string> _imports = new(ProjectGraphEvaluator.s_pathComparer);
    private readonly UniqueList<string> _outputs = new(StringComparer.Ordinal);
    private readonly UniqueList<string> _capabilities = new(StringComparer.OrdinalIgnoreCase);
    private readonly UniqueList<string> _targetFrameworks = new(StringComparer.OrdinalIgnoreCase);
    private readonly UniqueList<DotnetWatchProjectIssue> _issues = new(EqualityComparer<DotnetWatchProjectIssue>.Default);
    private readonly UniqueList<DotnetWatchPassedValueChange> _passedValueChanges = new(EqualityComparer<DotnetWatchPassedValueChange>.Default);
    private IReadOnlyDictionary<string, string>? _properties;

    public void SetPropertiesIfFirst(IReadOnlyDictionary<string, string> properties) => _properties ??= properties;

    public void AddReference(string reference) => _references.Add(reference);

    public void AddImport(string import)
    {
        if (!string.IsNullOrEmpty(import))
        {
            _imports.Add(import);
        }
    }

    public void AddOutput(string output)
    {
        if (!string.IsNullOrWhiteSpace(output))
        {
            _outputs.Add(output);
        }
    }

    public void AddCapability(string capability)
    {
        if (DotnetWatchProjectEvaluationProtocol.CapabilityNames.FirstOrDefault(name => name.Equals(capability, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            _capabilities.Add(known);
        }
    }

    public void AddTargetFramework(string targetFramework) => _targetFrameworks.Add(targetFramework);

    public void AddIssue(DotnetWatchProjectIssue issue) => _issues.Add(issue);

    public void AddPassedValueChange(DotnetWatchPassedValueChange change) => _passedValueChanges.Add(change);

    /// <summary>
    /// Returns what the evaluations reported, with the imports as positions in <paramref name="imports"/>.
    /// </summary>
    public DotnetWatchEvaluatedProject Build(ImportTable imports)
    {
        // A project that no evaluation could read has no outputs, and the issue that says why is enough.
        if (_outputs.Count == 0 && _properties is not null)
        {
            _issues.Add(new(DotnetWatchProjectIssueKind.NoOutputs, File: path));
        }

        return new()
        {
            Path = path,
            Properties = _properties ?? new Dictionary<string, string>(),
            References = _references.ToList(),
            ImportIndices = [.. _imports.ToList().Select(imports.GetIndex)],
            Outputs = _outputs.ToList(),
            Capabilities = _capabilities.ToList(),
            TargetFrameworks = _targetFrameworks.ToList(),
            Issues = _issues.ToList(),
            PassedValueChanges = _passedValueChanges.ToList(),
        };
    }

    private sealed class UniqueList<T>(IEqualityComparer<T> comparer)
    {
        private readonly List<T> _items = [];
        private readonly HashSet<T> _seen = new(comparer);

        public int Count => _items.Count;

        public void Add(T item)
        {
            if (_seen.Add(item))
            {
                _items.Add(item);
            }
        }

        public List<T> ToList() => [.. _items];
    }
}
