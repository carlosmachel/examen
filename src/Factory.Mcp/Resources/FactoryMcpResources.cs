using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Factory.Mcp.Resources;

// Guide bodies live as versioned markdown files embedded in this assembly (Guides/<name>.md);
// each resource URI is derived from the same guide name so URI and content cannot drift apart.
[McpServerResourceType]
public static class FactoryMcpResources
{
    public const string UriScheme = "factory";
    public const string GuidesUriPrefix = $"{UriScheme}://guides/";

    public const string GrillSpecTemplateName = "grill-spec-template";
    public const string WorkflowRulesName = "workflow-rules";

    public const string GrillSpecTemplateUri = GuidesUriPrefix + GrillSpecTemplateName;
    public const string WorkflowRulesUri = GuidesUriPrefix + WorkflowRulesName;

    [McpServerResource(
        UriTemplate = GrillSpecTemplateUri,
        Name = "grill_spec_template",
        Title = "SoftwareFactory Grill Spec & ADR Template",
        MimeType = "text/markdown")]
    [Description("Official Spec and ADR markdown templates and Grill readiness criteria for SoftwareFactory HITL Checkpoint 1.")]
    public static string GetGrillSpecTemplate() => EmbeddedGuideReader.Read(GrillSpecTemplateName);

    [McpServerResource(
        UriTemplate = WorkflowRulesUri,
        Name = "workflow_rules",
        Title = "SoftwareFactory FSM & HITL Workflow Rules",
        MimeType = "text/markdown")]
    [Description("Deterministic FSM states, HITL checkpoints, MaxAttempts=3 ceiling, worktree isolation, ProtectedPathPolicy, and MCP anti-bypass rules.")]
    public static string GetWorkflowRules() => EmbeddedGuideReader.Read(WorkflowRulesName);
}
