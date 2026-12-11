using System.Text.RegularExpressions;
using Factory.Cli;

namespace Factory.Tests;

/// <summary>
/// Detects C# source that constructs <see cref="FactoryCliApp"/> directly instead of through
/// <see cref="TestCliApp.Create"/>. Pure function over source text, used by the architecture guard in
/// <c>ArchitectureBoundaryTests</c>. Patterns are built from <c>nameof</c> and regex escapes so this file and the
/// guard's own samples never match themselves.
/// </summary>
internal static partial class FactoryCliAppConstructionDetector
{
    private const string TypeName = nameof(FactoryCliApp);
    private const string OptionalQualifier = @"(?:(?:global::)?Factory\.Cli\.)?";

    // Explicit construction, optionally namespace-qualified (Factory.Cli. or global::Factory.Cli.).
    private const string ExplicitNewPattern = @"\bnew\s+" + OptionalQualifier + TypeName + @"\s*\(";

    // Target-typed construction: a local, field or property declared with the type and assigned from new().
    private const string TargetTypedNewPattern = @"\b" + TypeName + @"\??\s+@?\w+\s*=\s*new\s*\(";

    public static bool ConstructsFactoryCliAppDirectly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ExplicitNewRegex().IsMatch(source) || TargetTypedNewRegex().IsMatch(source);
    }

    [GeneratedRegex(ExplicitNewPattern)]
    private static partial Regex ExplicitNewRegex();

    [GeneratedRegex(TargetTypedNewPattern)]
    private static partial Regex TargetTypedNewRegex();
}
