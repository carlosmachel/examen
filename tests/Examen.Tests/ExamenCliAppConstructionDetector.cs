using System.Text.RegularExpressions;
using Examen.Cli;

namespace Examen.Tests;

/// <summary>
/// Detects C# source that constructs <see cref="ExamenCliApp"/> directly instead of through
/// <see cref="TestCliApp.Create"/>. Pure function over source text, used by the architecture guard in
/// <c>ArchitectureBoundaryTests</c>. Patterns are built from <c>nameof</c> and regex escapes so this file and the
/// guard's own samples never match themselves.
/// </summary>
internal static partial class ExamenCliAppConstructionDetector
{
    private const string TypeName = nameof(ExamenCliApp);
    private const string OptionalQualifier = @"(?:(?:global::)?Examen\.Cli\.)?";

    // Explicit construction, optionally namespace-qualified (Examen.Cli. or global::Examen.Cli.).
    private const string ExplicitNewPattern = @"\bnew\s+" + OptionalQualifier + TypeName + @"\s*\(";

    // Target-typed construction: a local, field or property declared with the type and assigned from new().
    private const string TargetTypedNewPattern = @"\b" + TypeName + @"\??\s+@?\w+\s*=\s*new\s*\(";

    public static bool ConstructsExamenCliAppDirectly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ExplicitNewRegex().IsMatch(source) || TargetTypedNewRegex().IsMatch(source);
    }

    [GeneratedRegex(ExplicitNewPattern)]
    private static partial Regex ExplicitNewRegex();

    [GeneratedRegex(TargetTypedNewPattern)]
    private static partial Regex TargetTypedNewRegex();
}
