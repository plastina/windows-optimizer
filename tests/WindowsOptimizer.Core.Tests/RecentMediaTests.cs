using WindowsOptimizer.Core;

namespace WindowsOptimizer.Core.Tests;

public sealed class RecentMediaTests : IDisposable
{
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public void Recent_tracking_writes_each_value_where_explorer_reads_it()
    {
        Assert.True(TweakCatalog.Create(_env.Context).Single(t => t.Id == "recent-tracking-off").Apply().Success);

        RegValue? Read(string key, string name) => _env.Registry.GetValue(RegHive.CurrentUser, key, name);
        Assert.Equal(RegValue.DWord(0), Read(Explorer + @"\Advanced", "Start_TrackDocs"));
        Assert.Equal(RegValue.DWord(0), Read(Explorer, "ShowRecent"));
        Assert.Equal(RegValue.DWord(0), Read(Explorer, "ShowFrequent"));
        Assert.Null(Read(Explorer + @"\Advanced", "ShowRecent"));
    }

    [Fact]
    public void Reapplying_after_an_update_backs_up_values_the_old_version_did_not_write()
    {
        _env.Registry.SetValue(RegHive.CurrentUser, "New", "B", RegValue.DWord(7));
        RegistryTweak Create(params RegistryEdit[] edits) =>
            new(_env.Context, "test-tweak", "Test", "Test", TweakCategory.Privacy, RiskLevel.Low, edits);

        Create(Reg.CuDword("Old", "A", 0)).Apply();
        var updated = Create(Reg.CuDword("New", "B", 0));
        updated.Apply();
        updated.Apply();

        Assert.True(updated.Undo().Success);
        Assert.Equal(RegValue.DWord(7), _env.Registry.GetValue(RegHive.CurrentUser, "New", "B"));
        Assert.Null(_env.Registry.GetValue(RegHive.CurrentUser, "Old", "A"));
    }

    [Theory]
    [InlineData("CHANGED\r\n", 0, true, "turned off")]
    [InlineData("ALREADY\r\n", 0, true, "already off")]
    [InlineData("CHANGED\r\nLEFTOVER\r\n", 0, true, "nothing was removed")]
    [InlineData("MISSING\r\n", 0, false, "Microsoft Store")]
    [InlineData("", 1, false, "Settings > Privacy")]
    [InlineData("", 0, false, "Settings > Privacy")]
    public void Media_player_outcomes_are_explained(string output, int exitCode, bool success, string expected)
    {
        var ctx = _env.Context with { Runner = new ScriptedRunner(new CommandResult(exitCode, output, "")) };

        var result = MediaPlayerTweaks.RecentMediaOff(ctx).Apply();

        Assert.Equal(success, result.Success);
        Assert.Contains(expected, result.Message);
    }

    private sealed class ScriptedRunner(CommandResult result) : ICommandRunner
    {
        public CommandResult Run(string fileName, string arguments, int timeoutMs = 120_000) => result;
        public CommandResult RunPowerShell(string script, int timeoutMs = 300_000) => result;
    }
}
