using WaNut.Core.Remote.Files;
using WaNut.Core.Remote.Manage;

namespace WaNut.Core.Tests.Remote.Manage;

public sealed class VpsStatusProbeTests
{
    private const string Output = """
        uptime=93784.52
        load=0.42
        cpus=4
        mem_MemTotal=8000000
        mem_MemAvailable=6000000
        disk=100000 60000 40000
        server=2048 abc
        server=4096 def
        folder=1024 java
        folder=8 trash
        java=512 java-21
        java=512 java-17
        bridge=wanut-bridge-abc.service active
        bridge=wanut-bridge-def.service failed
        bridgeproc=0

        """;

    [Fact]
    public void Parse_FullOutput_ReadsEverything()
    {
        var status = VpsStatusProbe.Parse(Output);

        Assert.Equal(TimeSpan.FromSeconds(93784.52), status.Uptime);
        Assert.Equal(0.42, status.Load);
        Assert.Equal(4, status.Cpus);
        Assert.Equal(8000000L * 1024, status.MemoryTotalBytes);
        Assert.Equal(2000000L * 1024, status.MemoryUsedBytes);
        Assert.Equal(100000L * 1024, status.DiskTotalBytes);
        Assert.Equal(60000L * 1024, status.DiskUsedBytes);
        Assert.Equal(40000L * 1024, status.DiskFreeBytes);
        Assert.Equal([new VpsFolderUsage("def", 4096 * 1024), new VpsFolderUsage("abc", 2048 * 1024)], status.Servers);
        Assert.Equal(["java-17", "java-21"], status.Java.Select(j => j.Name));
        Assert.Equal([new VpsBridgeUnit("wanut-bridge-abc.service", true), new VpsBridgeUnit("wanut-bridge-def.service", false)], status.BridgeUnits);
        Assert.False(status.BridgeProcessRunning);
        Assert.Equal((2048L + 4096 + 1024 + 8) * 1024, status.WaNutBytes);
    }

    [Fact]
    public void Parse_EmptyValuesAndCrLf_KeepsDefaults()
    {
        var status = VpsStatusProbe.Parse("uptime=\r\nload=\r\ncpus=\r\ndisk=\r\nserver= odd name\r\nbridgeproc=2\r\n");

        Assert.Equal(TimeSpan.Zero, status.Uptime);
        Assert.Equal(0, status.Cpus);
        Assert.Equal(0, status.DiskTotalBytes);
        Assert.Equal([new VpsFolderUsage("odd name", 0)], status.Servers);
        Assert.True(status.BridgeProcessRunning);
    }

    [Fact]
    public void ServerEntries_FolderWithoutServer_IsOrphan()
    {
        var status = VpsStatusProbe.Parse(Output);

        var entries = VpsStatusProbe.ServerEntries(status, new Dictionary<string, string> { ["abc"] = "Survival" });

        Assert.Equal([new VpsServerEntry("def", 4096 * 1024, null), new VpsServerEntry("abc", 2048 * 1024, "Survival")], entries);
        Assert.True(entries[0].IsOrphan);
        Assert.False(entries[1].IsOrphan);
    }

    [Fact]
    public void Script_HasNoSingleQuote_SoItFitsInShC()
    {
        Assert.DoesNotContain('\'', VpsStatusProbe.Script);
    }

    [Fact]
    public async Task ReadAsync_RunsProbeAfterTwoPings_AndMeasuresLatency()
    {
        var runner = new RecordingRunner(Output);

        var status = await VpsStatusProbe.ReadAsync(runner);

        Assert.Equal(["true", "true", VpsStatusProbe.Command], runner.Commands);
        Assert.NotNull(status.Latency);
        Assert.Equal(4, status.Cpus);
    }

    private sealed class RecordingRunner(string output) : IRemoteCommandRunner
    {
        public List<string> Commands { get; } = [];

        public Task<RemoteCommandResult> RunAsync(string command, string? input = null, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult(0, command == "true" ? string.Empty : output, string.Empty));
        }
    }
}
