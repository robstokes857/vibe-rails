using Xunit;

namespace Tests;

/// <summary>
/// Tests that change process-wide paths or environment variables must not overlap any
/// other collection, including tests that read the default application state path.
/// </summary>
[CollectionDefinition("ProcessEnvIsolation", DisableParallelization = true)]
public sealed class ProcessEnvIsolationCollection;
