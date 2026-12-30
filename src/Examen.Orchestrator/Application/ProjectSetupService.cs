using System.Text;
using Examen.Agents.Providers;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Security;

namespace Examen.Orchestrator.Application;

public sealed class ProjectSetupService
{
    private const string ConfiguredLabel = "configured";
    private const string MissingLabel = "missing";
    private const string BootstrapCommitMessage = "chore: initialize repository for Examen";

    private static readonly string[] LocalSecretIgnoreEntries = [".env", ".env.local", ".examen.local.json"];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly GitRepositoryBootstrapper _gitBootstrapper;
    private readonly string? _defaultStateBaseOverride;

    private sealed record SetupFileChanges(
        List<string> Created,
        List<string> Updated,
        List<string> Skipped,
        List<ProjectSetupIssue> McpIssues);

    private sealed record ExistingMcpConfig(McpConfigPath Candidate, string FullPath);

    private sealed record InspectedMcpConfig(
        McpConfigPath Candidate,
        string FullPath,
        byte[] Original,
        (byte[]? Content, ProjectSetupIssue? Issue) Result);

    public ProjectSetupService(
        Func<string, string?>? getEnvironmentVariable = null,
        GitRepositoryBootstrapper? gitBootstrapper = null,
        string? defaultStateBaseOverride = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _gitBootstrapper = gitBootstrapper ?? new GitRepositoryBootstrapper();
        _defaultStateBaseOverride = defaultStateBaseOverride;
    }

    public async Task<ProjectSetupOutcome> SetupAsync(
        ProjectSetupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspaceRoot = ValidateWorkspaceRoot(request.WorkspacePath);
        var workspaceGuard = new SafePathGuard(workspaceRoot);
        var agentProfiles = ProjectSetupTemplates.ResolveProfiles(request.AgentTargets);
        var detectedStack = ProjectStackDetector.DetectStack(workspaceGuard, request.ExplicitStack);
        var (toolchainAvailable, toolchainBinary) = ProjectStackDetector.CheckToolchainAvailability(
            detectedStack,
            _getEnvironmentVariable);

        var defaultStateDir = WorkspaceDefaultsResolver.ResolveStateDir(
            explicitStateDir: null,
            explicitWorkspace: workspaceRoot,
            workingDirectory: workspaceRoot,
            getEnvironmentVariable: _getEnvironmentVariable,
            defaultStateBaseOverride: _defaultStateBaseOverride);

        var createdFiles = new List<string>();
        var updatedFiles = new List<string>();
        var skippedFiles = new List<string>();
        var mcpIssues = new List<ProjectSetupIssue>();
        var fileChanges = new SetupFileChanges(createdFiles, updatedFiles, skippedFiles, mcpIssues);

        var (mode, gitInitializedBySetup, initialCommitCreatedBySetup) = await PrepareRepositoryAsync(
            workspaceRoot,
            workspaceGuard,
            createdFiles,
            updatedFiles,
            detectedStack,
            cancellationToken).ConfigureAwait(false);

        WritePortableAgentFiles(
            workspaceGuard,
            agentProfiles,
            request,
            fileChanges);

        var preflight = EvaluateLlmPreflight(_getEnvironmentVariable);

        return new ProjectSetupOutcome(
            WorkspaceRoot: workspaceRoot,
            DefaultStateDir: defaultStateDir,
            Mode: mode,
            GitInitializedBySetup: gitInitializedBySetup,
            InitialCommitCreatedBySetup: initialCommitCreatedBySetup,
            DetectedStack: detectedStack,
            StackToolchainAvailable: toolchainAvailable,
            ToolchainBinary: toolchainBinary,
            VerificationNote: ProjectStackDetector.BuildVerificationNote(detectedStack),
            CreatedFiles: createdFiles,
            UpdatedFiles: updatedFiles,
            SkippedFiles: skippedFiles,
            McpIssues: mcpIssues,
            LlmPreflight: preflight);
    }

    public static LlmPreflightStatus EvaluateLlmPreflight(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var providerKind = DetectConfiguredProvider(getEnvironmentVariable);
        var hasProvider = providerKind is not null;
        var hasModel = HasConfiguredModel(providerKind, getEnvironmentVariable);
        var hasAuth = HasConfiguredAuth(providerKind, getEnvironmentVariable);

        var providerStatus = hasProvider ? ConfiguredLabel : MissingLabel;
        var modelStatus = hasModel ? ConfiguredLabel : MissingLabel;
        var authStatus = hasAuth ? ConfiguredLabel : MissingLabel;
        var ready = hasProvider && hasModel && hasAuth;

        var summary = ready
            ? "LLM configuration detected (provider, model, and auth/endpoint are configured)."
            : $"LLM configuration incomplete (provider={providerStatus}, model={modelStatus}, auth={authStatus}). Use '--stub' for offline dry-runs.";

        return new LlmPreflightStatus(providerStatus, modelStatus, authStatus, ready, summary);
    }

    private async Task<(string Mode, bool GitInitializedBySetup, bool InitialCommitCreatedBySetup)> PrepareRepositoryAsync(
        string workspaceRoot,
        SafePathGuard workspaceGuard,
        List<string> createdFiles,
        List<string> updatedFiles,
        string detectedStack,
        CancellationToken cancellationToken)
    {
        var gitState = await _gitBootstrapper.InspectAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
        if (gitState.HasGitMarker && gitState.HasHeadCommit)
        {
            return ("brownfield", false, false);
        }

        var gitInitializedBySetup = false;
        if (!gitState.HasGitMarker)
        {
            await _gitBootstrapper.InitializeRepositoryAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            gitInitializedBySetup = true;
        }

        var bootstrapCommitFiles = new List<string>(2);
        EnsureBootstrapGitIgnore(workspaceGuard, createdFiles, updatedFiles, bootstrapCommitFiles, detectedStack);
        EnsureBootstrapReadme(workspaceRoot, workspaceGuard, createdFiles, bootstrapCommitFiles);

        var initialCommitCreatedBySetup = await _gitBootstrapper
            .StageAndCommitBootstrapFilesAsync(workspaceRoot, bootstrapCommitFiles, BootstrapCommitMessage, cancellationToken)
            .ConfigureAwait(false);

        return ("greenfield", gitInitializedBySetup, initialCommitCreatedBySetup);
    }

    private static void EnsureBootstrapGitIgnore(
        SafePathGuard workspaceGuard,
        List<string> createdFiles,
        List<string> updatedFiles,
        List<string> bootstrapCommitFiles,
        string detectedStack)
    {
        var gitIgnorePath = workspaceGuard.ResolvePath(".gitignore");
        var existed = File.Exists(gitIgnorePath);
        var existingContent = existed ? File.ReadAllText(gitIgnorePath, Encoding.UTF8) : string.Empty;
        var existingLines = existingContent
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

        var requiredEntries = LocalSecretIgnoreEntries
            .Concat(GetStackIgnoreEntries(detectedStack))
            .ToArray();
        var missingEntries = requiredEntries
            .Where(entry => !existingLines.Contains(entry))
            .ToArray();

        if (!existed || missingEntries.Length > 0)
        {
            var builder = new StringBuilder(existingContent);
            if (builder.Length > 0 && builder[^1] != '\n')
            {
                builder.Append('\n');
            }

            foreach (var entry in missingEntries)
            {
                builder.Append(entry).Append('\n');
            }

            File.WriteAllText(gitIgnorePath, builder.ToString(), Utf8NoBom);
            if (existed)
            {
                updatedFiles.Add(".gitignore");
            }
            else
            {
                createdFiles.Add(".gitignore");
            }
        }

        bootstrapCommitFiles.Add(".gitignore");
    }

    private static string[] GetStackIgnoreEntries(string detectedStack) =>
        detectedStack switch
        {
            "dotnet" => ["bin/", "obj/"],
            "python" => ["__pycache__/", ".venv/"],
            "node" => ["node_modules/"],
            "rust" => ["target/"],
            _ => []
        };

    private static void EnsureBootstrapReadme(
        string workspaceRoot,
        SafePathGuard workspaceGuard,
        List<string> createdFiles,
        List<string> bootstrapCommitFiles)
    {
        var readmePath = workspaceGuard.ResolvePath("README.md");
        if (File.Exists(readmePath))
        {
            return;
        }

        var repoName = Path.GetFileName(workspaceRoot);
        if (string.IsNullOrWhiteSpace(repoName))
        {
            repoName = "Examen Workspace";
        }

        File.WriteAllText(readmePath, $"# {repoName}\n\nInitialized for Examen.\n", Utf8NoBom);
        createdFiles.Add("README.md");
        bootstrapCommitFiles.Add("README.md");
    }

    private static void WritePortableAgentFiles(
        SafePathGuard workspaceGuard,
        IReadOnlyList<AgentClientProfile> agentProfiles,
        ProjectSetupRequest request,
        SetupFileChanges changes)
    {
        foreach (var file in ProjectSetupTemplates.GetFilesToGenerate(agentProfiles, request.WithMcp))
        {
            WriteSetupFile(
                workspaceGuard,
                file,
                request.Force,
                changes);
        }
    }

    private static void WriteSetupFile(
        SafePathGuard workspaceGuard,
        GeneratedSetupFile file,
        bool force,
        SetupFileChanges changes)
    {
        var fullPath = workspaceGuard.ResolvePath(file.RelativePath);
        var existed = File.Exists(fullPath);
        if (file.McpStrategy is { } strategy)
        {
            if (strategy.CandidatePaths is { Count: > 0 })
            {
                MergeCandidateMcpConfigs(workspaceGuard, file, strategy, force, changes);
            }
            else if (existed)
            {
                MergeExistingMcpConfig(workspaceGuard, file, strategy, fullPath, force, changes);
            }
            else
            {
                WriteGeneratedFile(workspaceGuard, file, fullPath, existed: false, changes);
            }

            return;
        }

        if (existed && !force)
        {
            changes.Skipped.Add(file.RelativePath);
            return;
        }

        WriteGeneratedFile(workspaceGuard, file, fullPath, existed, changes);
    }

    private static void MergeCandidateMcpConfigs(
        SafePathGuard workspaceGuard,
        GeneratedSetupFile file,
        McpConfigMergeStrategy strategy,
        bool force,
        SetupFileChanges changes)
    {
        var existingConfigs = (strategy.CandidatePaths ?? [])
            .Select(candidate => new ExistingMcpConfig(candidate, workspaceGuard.ResolvePath(candidate.Path)))
            .Where(static candidate => File.Exists(candidate.FullPath))
            .ToArray();
        if (existingConfigs.Length == 0)
        {
            WriteGeneratedFile(
                workspaceGuard,
                file,
                workspaceGuard.ResolvePath(strategy.Path),
                existed: false,
                changes);
            return;
        }

        if (TryReportAmbiguousCandidates(existingConfigs, changes))
        {
            return;
        }

        var inspected = InspectCandidateConfigs(workspaceGuard, existingConfigs, strategy);
        ApplyCandidateMcpMerge(inspected, existingConfigs, strategy, force, changes);
    }

    private static bool TryReportAmbiguousCandidates(
        IReadOnlyList<ExistingMcpConfig> existingConfigs,
        SetupFileChanges changes)
    {
        var ambiguousPaths = existingConfigs
            .GroupBy(static candidate => candidate.Candidate.Precedence)
            .Where(static group => group.Count() > 1)
            .SelectMany(static group => group.Select(candidate => candidate.Candidate.Path))
            .ToArray();
        if (ambiguousPaths.Length == 0)
        {
            return false;
        }

        changes.McpIssues.Add(new ProjectSetupIssue(
            string.Join(", ", ambiguousPaths),
            "ambiguousConfig",
            "Multiple OpenCode config files exist at the same precedence. Keep one config per precedence level and rerun setup."));
        changes.Skipped.AddRange(ambiguousPaths);
        return true;
    }

    private static InspectedMcpConfig[] InspectCandidateConfigs(
        SafePathGuard workspaceGuard,
        IReadOnlyList<ExistingMcpConfig> candidates,
        McpConfigMergeStrategy strategy)
    {
        return candidates.Select(candidate =>
        {
            _ = workspaceGuard.ResolveWithinRoot(workspaceGuard.RootDirectory, candidate.Candidate.Path);
            var original = File.ReadAllBytes(candidate.FullPath);
            var result = McpConfigMerger.Merge(
                original,
                strategy with { Path = candidate.Candidate.Path },
                force: false);
            return new InspectedMcpConfig(candidate.Candidate, candidate.FullPath, original, result);
        }).ToArray();
    }

    private static void ApplyCandidateMcpMerge(
        IReadOnlyList<InspectedMcpConfig> inspected,
        IReadOnlyList<ExistingMcpConfig> existingConfigs,
        McpConfigMergeStrategy strategy,
        bool force,
        SetupFileChanges changes)
    {
        var issues = inspected
            .Select(static candidate => candidate.Result.Issue)
            .OfType<ProjectSetupIssue>()
            .ToArray();
        if (HasBlockingCandidateIssues(issues, force))
        {
            changes.McpIssues.AddRange(issues);
            changes.Skipped.AddRange(issues.Select(static issue => issue.Path));
            return;
        }

        var effectiveConfig = existingConfigs.MaxBy(static candidate => candidate.Candidate.Precedence)
            ?? throw new InvalidOperationException("An effective OpenCode config must exist before MCP merging.");
        var effectivePath = effectiveConfig.Candidate.Path;
        WriteCandidateMcpResults(inspected, effectivePath, strategy, changes);
    }

    private static bool HasBlockingCandidateIssues(IReadOnlyList<ProjectSetupIssue> issues, bool force) =>
        issues.Any(static issue => issue.Code == "invalidConfig")
        || (!force && issues.Any(static issue => issue.Code == "conflict"));

    private static void WriteCandidateMcpResults(
        IReadOnlyList<InspectedMcpConfig> inspected,
        string effectivePath,
        McpConfigMergeStrategy strategy,
        SetupFileChanges changes)
    {
        foreach (var candidate in inspected)
        {
            var isConflict = candidate.Result.Issue?.Code == "conflict";
            var isEffectiveAndMissing = candidate.Candidate.Path == effectivePath
                && candidate.Result.Issue is null
                && candidate.Result.Content is not null;
            if (!isConflict && !isEffectiveAndMissing)
            {
                if (candidate.Candidate.Path == effectivePath)
                {
                    changes.Skipped.Add(candidate.Candidate.Path);
                }

                continue;
            }

            WriteMergedCandidate(candidate, strategy, changes);
        }
    }

    private static void WriteMergedCandidate(
        InspectedMcpConfig candidate,
        McpConfigMergeStrategy strategy,
        SetupFileChanges changes)
    {
        var result = candidate.Result.Issue?.Code == "conflict"
            ? McpConfigMerger.Merge(candidate.Original, strategy with { Path = candidate.Candidate.Path }, force: true)
            : candidate.Result;
        if (result.Content is null)
        {
            changes.Skipped.Add(candidate.Candidate.Path);
            return;
        }

        File.WriteAllBytes(candidate.FullPath, result.Content);
        changes.Updated.Add(candidate.Candidate.Path);
    }

    private static void MergeExistingMcpConfig(
        SafePathGuard workspaceGuard,
        GeneratedSetupFile file,
        McpConfigMergeStrategy strategy,
        string fullPath,
        bool force,
        SetupFileChanges changes)
    {
        _ = workspaceGuard.ResolveWithinRoot(workspaceGuard.RootDirectory, file.RelativePath);
        var result = McpConfigMerger.Merge(File.ReadAllBytes(fullPath), strategy, force);
        if (result.Issue is not null)
        {
            changes.McpIssues.Add(result.Issue);
            changes.Skipped.Add(file.RelativePath);
        }
        else if (result.Content is null)
        {
            changes.Skipped.Add(file.RelativePath);
        }
        else
        {
            File.WriteAllBytes(fullPath, result.Content);
            changes.Updated.Add(file.RelativePath);
        }
    }

    private static void WriteGeneratedFile(
        SafePathGuard workspaceGuard,
        GeneratedSetupFile file,
        string fullPath,
        bool existed,
        SetupFileChanges changes)
    {
        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            _ = workspaceGuard.ResolveDirectory(parentDir);
            Directory.CreateDirectory(parentDir);
        }

        var normalizedContent = file.Content.EndsWith('\n') ? file.Content : file.Content + "\n";
        File.WriteAllText(fullPath, normalizedContent, Utf8NoBom);
        (existed ? changes.Updated : changes.Created).Add(file.RelativePath);
    }

    private static string ValidateWorkspaceRoot(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            throw new ExamenInputValidationException("'--workspace' must not be empty.");
        }

        var normalized = Path.GetFullPath(workspacePath.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(normalized))
        {
            normalized = Path.GetPathRoot(workspacePath) ?? workspacePath;
        }

        if (!Directory.Exists(normalized))
        {
            throw new ExamenInputValidationException($"Workspace directory does not exist: '{normalized}'.");
        }

        return normalized;
    }

    private static string? DetectConfiguredProvider(Func<string, string?> reader)
    {
        var explicitProvider = ReadTrimmed(reader, LlmProviderOptions.ProviderEnvVar);
        if (explicitProvider is not null)
        {
            return LlmProviderOptions.NormalizeProviderId(explicitProvider);
        }

        if (ReadTrimmed(reader, AzureOpenAiOptions.EndpointEnvVar) is not null
            || ReadTrimmed(reader, AzureOpenAiOptions.DeploymentNameEnvVar) is not null)
        {
            return AzureOpenAiChatClientProvider.DefaultProviderId;
        }

        if (ReadTrimmed(reader, LlmProviderOptions.OpenAiApiKeyEnvVar) is not null)
        {
            return OpenAiChatClientProvider.DefaultProviderId;
        }

        return null;
    }

    private static bool HasConfiguredModel(string? providerKind, Func<string, string?> reader)
    {
        if (ReadTrimmed(reader, LlmProviderOptions.ModelEnvVar) is not null)
        {
            return true;
        }

        return providerKind switch
        {
            AzureOpenAiChatClientProvider.DefaultProviderId =>
                ReadTrimmed(reader, AzureOpenAiOptions.DeploymentNameEnvVar) is not null,
            OpenAiChatClientProvider.DefaultProviderId =>
                ReadTrimmed(reader, LlmProviderOptions.OpenAiModelEnvVar) is not null,
            _ => false
        };
    }

    private static bool HasConfiguredAuth(string? providerKind, Func<string, string?> reader)
    {
        if (ReadTrimmed(reader, LlmProviderOptions.ApiKeyEnvVar) is not null)
        {
            return true;
        }

        return providerKind switch
        {
            // Azure OpenAI supports DefaultAzureCredential when an endpoint is configured; openai-compatible
            // supports local Ollama/LM Studio endpoints without an API key.
            AzureOpenAiChatClientProvider.DefaultProviderId =>
                ReadTrimmed(reader, AzureOpenAiOptions.ApiKeyEnvVar) is not null
                || ReadTrimmed(reader, LlmProviderOptions.EndpointEnvVar) is not null
                || ReadTrimmed(reader, AzureOpenAiOptions.EndpointEnvVar) is not null,
            OpenAiChatClientProvider.DefaultProviderId =>
                ReadTrimmed(reader, LlmProviderOptions.OpenAiApiKeyEnvVar) is not null,
            OpenAiCompatibleChatClientProvider.DefaultProviderId =>
                ReadTrimmed(reader, LlmProviderOptions.EndpointEnvVar) is not null,
            _ => false
        };
    }

    private static string? ReadTrimmed(Func<string, string?> reader, string envVarName)
    {
        var raw = reader(envVarName)?.Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }
}
