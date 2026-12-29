using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Cooldown.Blocker.Core;
using Xunit;

namespace Cooldown.Blocker.Core.Tests;

public class BlockingRulesTests
{
    [Theory]
    [InlineData("League of Legends", "League of Legends")]
    [InlineData("League of Legends", "RiotClientServices")]
    [InlineData("VALORANT", "VALORANT-Win64-Shipping")]
    public void GameSelection_IncludesTheGameProcessAndLauncher(string app, string process)
    {
        var config = new BlockerConfig { Apps = { new BlockableApp(app) } };
        Assert.Contains(process, config.EffectiveProcessNames);
    }

    [Fact]
    public void SavedDefinitions_DoNotHideNewBuiltInProcessNames()
    {
        var config = new BlockerConfig
        {
            Apps = { new BlockableApp("League of Legends") },
            AppDefinitions = { new AppDefinition { Key = "League of Legends", ProcessNames = new List<string> { "LeagueClientUx", "Custom" } } }
        };

        Assert.Contains("League of Legends", config.EffectiveProcessNames);
        Assert.Contains("Custom", config.EffectiveProcessNames);
    }

    [Theory]
    [InlineData("csrss")]
    [InlineData("LSASS.exe")]
    [InlineData("explorer")]
    [InlineData("Cooldown.Service")]
    public void SystemProcesses_AreProtected(string name) => Assert.True(ProtectedProcesses.Contains(name));

    [Fact]
    public void Games_AreNotProtected() => Assert.False(ProtectedProcesses.Contains("cs2"));
}
