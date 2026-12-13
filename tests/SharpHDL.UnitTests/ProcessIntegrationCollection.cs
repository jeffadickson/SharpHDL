using Xunit;

namespace SharpHDL.UnitTests;

/// <summary>Runs process fixtures independently of CPU-heavy compiler properties.</summary>
/// <remarks>Startup deadlines validate process control, rather than measuring
/// cold CLR startup under concurrent elaboration and coverage instrumentation.</remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessIntegrationCollection
{
    /// <summary>Stable collection identifier shared by process-bound fixtures.</summary>
    public const string Name = "Process integration";
}
