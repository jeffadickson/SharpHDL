using SharpHDL.Tooling;
using Xunit;

namespace SharpHDL.ExternalHdlTests;

[Trait("Tier", "Docker")]
public sealed class ContainerHdlVerificationTests
{
    [Fact]
    public async Task Docker_daemon_is_discoverable_and_reports_railway_evidence()
    {
        var docker = ToolchainDiscovery.Discover("docker");
        Assert.True(docker.Found, docker.Diagnostic);

        string workDir = Path.Combine(Path.GetTempPath(), $"sharphdl-docker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            // Allow Docker Desktop's WSL bridge to start. This verifies outcomes
            // and retained evidence, independent of the daemon's startup speed.
            var deadline = TimeSpan.FromMinutes(2);
            string infoEv = Path.Combine(workDir, "ev-info");
            var infoRun = await HdlToolRunner.RunAsync(
                docker.ExecutablePath!,
                ["info", "--format", "{{.ServerVersion}}"],
                workDir,
                infoEv,
                deadline);
            Assert.Equal(ToolRunStatus.Success, infoRun.Status);
            string versionOut = (await File.ReadAllTextAsync(Path.Combine(infoEv, "stdout.bin"))).Trim();
            Assert.False(string.IsNullOrWhiteSpace(versionOut));
            Assert.True(File.Exists(Path.Combine(infoEv, "manifest.json")));

            string errEv = Path.Combine(workDir, "ev-missing-image");
            var missingRun = await HdlToolRunner.RunAsync(
                docker.ExecutablePath!,
                ["image", "inspect", "sharphdl-nonexistent-image:never"],
                workDir,
                errEv,
                deadline);
            Assert.Equal(ToolRunStatus.NonzeroExit, missingRun.Status);
            Assert.True(File.Exists(Path.Combine(errEv, "manifest.json")));
            string errText = await File.ReadAllTextAsync(Path.Combine(errEv, "stderr.bin"));
            Assert.False(string.IsNullOrWhiteSpace(errText));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }
}
