namespace Examen.Orchestrator.Application;

public static class ExamenGuideTemplates
{
    private const string GrillSpecResource = "Examen.Orchestrator.Application.Guides.grill-spec-template.md";

    public static string ReadGrillSpecTemplate()
    {
        using var stream = typeof(ExamenGuideTemplates).Assembly.GetManifestResourceStream(GrillSpecResource)
            ?? throw new InvalidOperationException($"Embedded guide '{GrillSpecResource}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
