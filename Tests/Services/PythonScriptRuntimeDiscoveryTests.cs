using VibeRails.Services.PythonScripts;
using Xunit;

namespace Tests.Services;

[Collection("ProcessEnvIsolation")]
public sealed class PythonScriptRuntimeDiscoveryTests
{
    [Fact]
    public void ApprovedScriptsIgnoreRepositoryInterpreterOverrides()
    {
        var root = Path.Combine(Path.GetTempPath(), "vibe182-python-" + Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(root, "installed", "scripts");
        var trusted = Path.Combine(scripts, ".venv");
        var repository = Path.Combine(root, "repository", ".venv");
        var originalOverride = Environment.GetEnvironmentVariable("PYBRIDGE_PYTHON");
        var originalVenv = Environment.GetEnvironmentVariable("VIRTUAL_ENV");
        try
        {
            var expected = Prepare(trusted);
            Environment.SetEnvironmentVariable("PYBRIDGE_PYTHON", Prepare(repository));
            Environment.SetEnvironmentVariable("VIRTUAL_ENV", repository);
            var options = PythonScriptService.DiscoverPythonRunnerOptions(scripts);
            Assert.Equal(expected, options.PythonExecutable);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PYBRIDGE_PYTHON", originalOverride);
            Environment.SetEnvironmentVariable("VIRTUAL_ENV", originalVenv);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ApprovedScriptsIgnoreAVenvAboveTheInstallDirectory()
    {
        // The walk used to go up to the drive root, so any local user's C:\venv supplied the
        // interpreter for signed scripts (VIBE-319).
        var root = Path.Combine(Path.GetTempPath(), "vibe319-python-" + Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(root, "home", ".vibe_rails", "scripts");
        Directory.CreateDirectory(scripts);
        try
        {
            var outside = Prepare(Path.Combine(root, "venv"));
            var inInstall = Path.Combine(root, "home", ".vibe_rails");

            var walked = PyBridge.PythonLocator.Discover(scripts);
            var bounded = PyBridge.PythonLocator.Discover(scripts, inInstall);

            Assert.Contains(walked, candidate => candidate.Executable == outside);
            Assert.DoesNotContain(bounded, candidate => candidate.Kind == PyBridge.PythonSourceKind.LocalVirtualEnv);
            Assert.DoesNotContain(PyBridge.PythonLocator.Discover(root, inInstall), candidate => candidate.Kind == PyBridge.PythonSourceKind.LocalVirtualEnv);
            try
            {
                Assert.NotEqual(outside, PythonScriptService.DiscoverPythonRunnerOptions(scripts).PythonExecutable);
            }
            catch (InvalidOperationException)
            {
                // No other Python on this machine: refusing is the right answer too.
            }

            var trusted = Prepare(Path.Combine(inInstall, ".venv"));
            Assert.Equal(trusted, PythonScriptService.DiscoverPythonRunnerOptions(scripts).PythonExecutable);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string Prepare(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "pyvenv.cfg"), "home = fixture");
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "Scripts" : "bin", OperatingSystem.IsWindows() ? "python.exe" : "python");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "fixture, never executed");
        return executable;
    }
}
