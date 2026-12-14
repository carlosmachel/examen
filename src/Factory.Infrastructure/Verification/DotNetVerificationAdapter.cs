using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Infrastructure.Verification;

public sealed class DotNetVerificationAdapter : IStackVerificationAdapter
{
    public const string StackId = "dotnet";

    private readonly IVerificationStepRunner _stepRunner;

    public DotNetVerificationAdapter(IVerificationStepRunner stepRunner)
    {
        _stepRunner = stepRunner ?? throw new ArgumentNullException(nameof(stepRunner));
    }

    public string StackName => StackId;

    public IReadOnlyList<VerificationStep> BuildSteps(VerificationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (target.Steps is { Count: > 0 })
        {
            return target.Steps;
        }

        var hasTargetPath = !string.IsNullOrWhiteSpace(target.TargetPath);
        var trimmedTargetPath = hasTargetPath ? target.TargetPath!.Trim() : null;

        IReadOnlyList<string> buildArgs = trimmedTargetPath is not null
            ? ["build", trimmedTargetPath, "--nologo", "--disable-build-servers"]
            : ["build", "--nologo", "--disable-build-servers"];

        IReadOnlyList<string> testArgs = trimmedTargetPath is not null
            ? ["test", trimmedTargetPath, "--no-build", "--nologo"]
            : ["test", "--no-build", "--nologo"];

        return
        [
            new VerificationStep(Name: "build", Executable: "dotnet", Arguments: buildArgs),
            new VerificationStep(Name: "test", Executable: "dotnet", Arguments: testArgs)
        ];
    }

    public async Task<VerificationResult> VerifyTargetAsync(
        string workItemId,
        VerificationTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workItemId);
        ArgumentNullException.ThrowIfNull(target);

        var steps = BuildSteps(target);
        if (steps.Count == 0)
        {
            return VerificationResult.Failure($"No verification steps configured for target '{target.DisplayLabel}'.");
        }

        var stepResults = new List<VerificationStepResult>(steps.Count);

        foreach (var step in steps)
        {
            var request = new VerificationStepRequest(
                WorkItemId: workItemId,
                Target: target,
                Step: step,
                Timeout: step.Timeout);

            var result = await _stepRunner.RunStepAsync(request, cancellationToken).ConfigureAwait(false);
            stepResults.Add(result);

            if (!result.Succeeded)
            {
                return VerificationResult.Failure(result.Summary, stepResults);
            }
        }

        var conciseOutput = string.Join(Environment.NewLine, stepResults.Select(step => step.Summary));
        var evidence = new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: $"Deterministic verification succeeded for target '{target.DisplayLabel}' ({stepResults.Count} step(s)).",
            ExecutionOutput: conciseOutput,
            CollectedAtUtc: DateTimeOffset.UtcNow,
            VerificationSteps: stepResults,
            VerifiedTargets: [target.DisplayLabel]);

        return VerificationResult.Success(evidence, stepResults);
    }
}
