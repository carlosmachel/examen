using System.ComponentModel;
using Examen.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Examen.Mcp.Resources;

[McpServerResourceType]
public static class ExamenMcpResources
{
    public const string UriScheme = "examen";
    public const string GuidesUriPrefix = $"{UriScheme}://guides/";

    public const string GrillSpecTemplateName = "grill-spec-template";
    public const string WorkflowRulesName = "workflow-rules";

    public const string GrillSpecTemplateUri = GuidesUriPrefix + GrillSpecTemplateName;
    public const string WorkflowRulesUri = GuidesUriPrefix + WorkflowRulesName;

    [McpServerResource(
        UriTemplate = GrillSpecTemplateUri,
        Name = "grill_spec_template",
        Title = "Examen Grill Spec & ADR Template",
        MimeType = "text/markdown")]
    [Description("Official Spec and ADR markdown templates and Grill readiness criteria for Examen HITL Checkpoint 1.")]
    public static string GetGrillSpecTemplate() => ExamenGuideTemplates.ReadGrillSpecTemplate();

    [McpServerResource(
        UriTemplate = WorkflowRulesUri,
        Name = "workflow_rules",
        Title = "Examen FSM & HITL Workflow Rules",
        MimeType = "text/markdown")]
    [Description("Deterministic FSM states, HITL checkpoints, MaxAttempts=3 ceiling, worktree isolation, ProtectedPathPolicy, and MCP anti-bypass rules.")]
    public static string GetWorkflowRules() => EmbeddedGuideReader.Read(WorkflowRulesName);
}
