namespace Factory.Tests;

// Tests that mutate process-global state (Console.SetOut/SetError, environment variables) must never
// overlap with any other test, so this collection runs with parallelization disabled.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessGlobalStateTestGroup
{
    public const string Name = "Process-global state (non-parallel)";

    private ProcessGlobalStateTestGroup()
    {
    }
}
