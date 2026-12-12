// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Builds the launch request that <c>proxy</c> sends to the watcher's resource pipe.
/// </summary>
/// <remarks>
/// The request is the watcher's <c>LaunchResourceRequest</c> in JSON
/// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Resource/LaunchResourceRequest.cs"/>),
/// for example:
/// <code>
/// {"EntryPoint":"/src/Api/Api.csproj",
///  "ApplicationArguments":["--project","/src/Api/Api.csproj","-e","SSL_CERT_DIR=/certs","--","--urls","http://localhost:5000"],
///  "EnvironmentVariables":{"SSL_CERT_DIR":"/certs","ConnectionStrings__db":"Host=localhost;Password=secret"},
///  "LaunchProfileName":{"HasValue":false,"Value":null}}
/// </code>
/// </remarks>
internal static class ResourceLaunchRequest
{
    // Public certificate trust paths that OpenSSL reads with libc getenv. On Unix the hot reload agent sets request
    // variables with Environment.SetEnvironmentVariable, which updates only .NET's own copy of the environment
    // (https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Environment.Variables.Unix.cs#L39-L57),
    // not what getenv returns. So these two paths, and nothing secret, are also passed with dotnet run -e, which sets
    // them in the service's process environment but puts them on its command line (https://github.com/dotnet/sdk/issues/57520).
    private static readonly string[] s_startupVariables = ["SSL_CERT_DIR", "SSL_CERT_FILE"];

    /// <summary>
    /// Gets the comparer for environment variable names on this operating system.
    /// </summary>
    internal static StringComparer VariableNameComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Creates the launch request JSON for a service from the proxy's environment, which DCP sets to the service's
    /// environment plus the forwarding and restore lists.
    /// </summary>
    internal static string Create(
        string entryPoint,
        string? workingDirectory,
        IReadOnlyList<string> applicationArguments,
        Func<string, string?> getEnvironmentVariable)
    {
        var forwarded = CollectForwardedEnvironment(getEnvironmentVariable(DotnetWatchHostProtocol.ForwardedEnvironmentNamesVariable), getEnvironmentVariable);
        var runOptions = GetRunOptions(entryPoint, workingDirectory, forwarded);
        var environment = new Dictionary<string, string>(forwarded, StringComparer.Ordinal);
        AddRestoredEnvironment(environment, getEnvironmentVariable(DotnetWatchHostProtocol.RestoreEnvironmentNamesVariable), getEnvironmentVariable, VariableNameComparer);
        return CreateJson(entryPoint, runOptions, applicationArguments, environment);
    }

    /// <summary>
    /// Reads the variables named in <paramref name="names"/> (the value of
    /// <see cref="DotnetWatchHostProtocol.ForwardedEnvironmentNamesVariable"/>) with <paramref name="lookup"/>.
    /// </summary>
    /// <remarks>
    /// Names the proxy does not have are skipped: a variable whose value resolves to nothing is not part of the
    /// service's environment. The watch host's private variables are never forwarded.
    /// </remarks>
    internal static Dictionary<string, string> CollectForwardedEnvironment(string? names, Func<string, string?> lookup)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in SplitNames(names))
        {
            if (!DotnetWatchHostProtocol.IsPrivateVariable(name) && lookup(name) is { } value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    /// <summary>
    /// Adds a reset for each variable named in <paramref name="names"/> (the value of
    /// <see cref="DotnetWatchHostProtocol.RestoreEnvironmentNamesVariable"/>) that <paramref name="environment"/> does not
    /// set: the proxy's own value, or an empty string, which makes the hot reload agent remove the variable.
    /// </summary>
    internal static void AddRestoredEnvironment(
        Dictionary<string, string> environment,
        string? names,
        Func<string, string?> lookup,
        StringComparer nameComparer)
    {
        foreach (var name in SplitNames(names))
        {
            if (!DotnetWatchHostProtocol.IsPrivateVariable(name) && !environment.Keys.Contains(name, nameComparer))
            {
                environment[name] = lookup(name) ?? string.Empty;
            }
        }
    }

    /// <summary>
    /// Gets the <c>dotnet run</c> options that precede the application arguments.
    /// </summary>
    /// <remarks>
    /// The watcher runs <c>dotnet run</c> in the entry point's directory without naming the entry point, and adds the
    /// request's <c>ApplicationArguments</c> to that command line
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L299-L348"/>).
    /// That fails when the directory holds more than one project, and never finds a file-based app's <c>.cs</c> file,
    /// so the options name the entry point with <c>--project</c> or <c>--file</c>. The request has no working-directory
    /// field, so a working directory becomes <c>-p:RunWorkingDirectory</c>.
    /// </remarks>
    internal static List<string> GetRunOptions(string entryPoint, string? workingDirectory, IReadOnlyDictionary<string, string> forwardedEnvironment)
    {
        var options = new List<string> { IsProjectFile(entryPoint) ? "--project" : "--file", entryPoint };
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            options.Add($"-p:RunWorkingDirectory={EscapeMSBuildPropertyValue(workingDirectory)}");
        }

        foreach (var name in s_startupVariables)
        {
            if (forwardedEnvironment.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value))
            {
                options.Add("-e");
                options.Add($"{name}={value}");
            }
        }

        return options;
    }

    /// <summary>
    /// Escapes a value for an MSBuild <c>-p:</c> option.
    /// </summary>
    /// <remarks>
    /// MSBuild splits <c>-p:</c> values at <c>;</c> and <c>,</c> and unescapes <c>%XX</c> sequences
    /// (<see href="https://learn.microsoft.com/visualstudio/msbuild/msbuild-special-characters"/>), so <c>%</c> is
    /// escaped first. For example <c>/data/a;b,c%d</c> becomes <c>/data/a%3Bb%2Cc%25d</c>.
    /// </remarks>
    internal static string EscapeMSBuildPropertyValue(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    /// <summary>
    /// Creates the launch request JSON.
    /// </summary>
    internal static string CreateJson(
        string entryPoint,
        IReadOnlyList<string> runOptions,
        IReadOnlyList<string> applicationArguments,
        IReadOnlyDictionary<string, string> environment)
    {
        // JsonArray.Add(JsonNode) rather than the generic, reflection-based JsonArray.Add<T>.
        var arguments = new JsonArray();
        foreach (var option in runOptions)
        {
            arguments.Add((JsonNode)option);
        }

        // The watcher appends ApplicationArguments to the dotnet run command line, so "--" keeps the application's
        // arguments (for example "--configuration") from being read as dotnet run options.
        if (applicationArguments.Count > 0)
        {
            arguments.Add((JsonNode)DotnetWatchHostProtocol.ArgumentSeparator);
            foreach (var argument in applicationArguments)
            {
                arguments.Add((JsonNode)argument);
            }
        }

        var variables = new JsonObject();
        foreach (var (name, value) in environment)
        {
            variables[name] = value;
        }

        var request = new JsonObject
        {
            ["EntryPoint"] = entryPoint,
            ["ApplicationArguments"] = arguments,
            ["EnvironmentVariables"] = variables,
            // The watcher reads LaunchProfileName as an Optional<string?> and fails on JSON null
            // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Resource/LaunchResourceRequest.cs#L13),
            // so the "no value" object form asks it to run without a launch profile: Aspire has already applied the
            // launch profile's settings to the service's environment and arguments.
            ["LaunchProfileName"] = new JsonObject { ["HasValue"] = false, ["Value"] = null },
        };

        return request.ToJsonString();
    }

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path) is var extension
        && (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase));

    // Name lists look like "ASPNETCORE_URLS;ConnectionStrings__db;;OTEL_SERVICE_NAME"; empty entries are ignored.
    private static string[] SplitNames(string? names) =>
        (names ?? string.Empty).Split(DotnetWatchHostProtocol.VariableNameSeparator, StringSplitOptions.RemoveEmptyEntries);
}
