using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Infrastructure.Verification;

public sealed class ProtectedPathsBuildVerifier : IBuildVerifier
{
    private readonly IBuildVerifier _innerVerifier;
    private readonly IWorkspaceIsolationManager _isolationManager;
    private readonly string _executionWorkspaceRoot;
    private readonly ProtectedPathPolicy _policy;

    public ProtectedPathsBuildVerifier(
        IBuildVerifier innerVerifier,
        IWorkspaceIsolationManager isolationManager,
        string executionWorkspaceRoot,
        ProtectedPathPolicy policy)
    {
        _innerVerifier = innerVerifier ?? throw new ArgumentNullException(nameof(innerVerifier));
        _isolationManager = isolationManager ?? throw new ArgumentNullException(nameof(isolationManager));
        ArgumentException.ThrowIfNullOrWhiteSpace(executionWorkspaceRoot);
        _executionWorkspaceRoot = executionWorkspaceRoot;
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public async Task<VerificationResult> VerifyAsync(
        WorkItemContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_policy.IsDisabled)
        {
            var violatedPaths = await _isolationManager
                .FindModifiedProtectedPathsAsync(_executionWorkspaceRoot, _policy, cancellationToken)
                .ConfigureAwait(false);

            if (violatedPaths.Count > 0)
            {
                return VerificationResult.Failure(
                    $"Protected paths policy violation: modifying, adding, deleting, or renaming protected files is forbidden during autonomous execution ({string.Join(", ", violatedPaths)}). " +
                    "Revert changes to protected files (or re-run with '--allow-protected-paths' if explicitly authorized).");
            }
        }

        return await _innerVerifier.VerifyAsync(context, cancellationToken).ConfigureAwait(false);
    }
}
