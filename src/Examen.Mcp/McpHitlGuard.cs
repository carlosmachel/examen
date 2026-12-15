using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Infrastructure.Security;
using Examen.Orchestrator.Application;
using ModelContextProtocol;

namespace Examen.Mcp;

internal static class McpHitlGuard
{
    public const string ActorPrefix = "mcp:";

    public static string RequireExplicitHumanApproval(
        bool humanApprovalConfirmed,
        string? actor,
        string toolName)
    {
        if (!humanApprovalConfirmed)
        {
            throw new McpException(
                $"HITL approval gate blocked '{toolName}': explicit human confirmation is required. " +
                "Present the evidence to the human operator, obtain explicit approval, and retry with 'humanApprovalConfirmed: true' and a non-empty 'actor'.");
        }

        return FormatActor(actor, required: true, toolName);
    }

    public static string FormatActor(string? actor, bool required, string toolName)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            if (required)
            {
                throw new McpException(
                    $"HITL audit guard blocked '{toolName}': a non-empty human 'actor' identifier is required.");
            }

            return $"{ActorPrefix}human";
        }

        var trimmed = actor.Trim();
        if (trimmed.StartsWith(ActorPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed[ActorPrefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(suffix))
            {
                throw new McpException(
                    $"HITL audit guard blocked '{toolName}': 'actor' must contain a non-empty name after '{ActorPrefix}'.");
            }

            return $"{ActorPrefix}{suffix}";
        }

        return $"{ActorPrefix}{trimmed}";
    }

    public static async Task<T> ExecuteSafelyAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ControlDataPlaneViolationException
            or WorkspacePathViolationException
            or PathTraversalException
            or WorkspaceIsolationException
            or SmokeTestPolicyViolationException
            or ExamenInputValidationException
            or InvalidStateTransitionException
            or DuplicateWorkItemException
            or WorkItemConcurrencyException
            or LlmConfigurationException
            or ProviderConfigurationException
            or KeyNotFoundException
            or ArgumentException)
        {
            throw new McpException(ex.Message, ex);
        }
    }
}
