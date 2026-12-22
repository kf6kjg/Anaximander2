using System;
using System.Collections;
using System.IO;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

/// <summary><c>[MapTileInfo] DetailLimits</c> (ADR 0091): default, binding from every source, the sample, validation and what it switches.</summary>
[TestFixture]
public class DetailLimitsSettingTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-detail-limits-");
    [TearDown] public void Cleanup() => _folder.Delete(true);

    private AppConfiguration Config(string value) {
        var config = new AppConfiguration();
        config.Database.MasterDatabaseConnectionString = "Server=localhost;";
        config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        config.MapTileInfo.DetailLimits = value;
        return config;
    }

    [Test]
    public void DefaultsToStandardAndBindsFromFileEnvironmentAndCommandLine() {
        Assert.That(DetailModes.Of(new AppConfiguration()), Is.EqualTo(DetailMode.Standard));
        string file = Path.Combine(_folder.FullName, "c.toml");
        File.WriteAllText(file, "[MapTileInfo]\nPixelScale = 512\n");
        Assert.That(DetailModes.Of(ConfigurationLoader.Load(["--config", file], new Hashtable())), Is.EqualTo(DetailMode.Standard), "an absent key");
        File.WriteAllText(file, "[MapTileInfo]\nDetailLimits = \"unlimited\"\n");
        Assert.That(DetailModes.Of(ConfigurationLoader.Load(["--config", file], new Hashtable())), Is.EqualTo(DetailMode.Unlimited));
        var env = new Hashtable { ["ANAX__MapTileInfo__DetailLimits"] = "standard" };
        Assert.That(DetailModes.Of(ConfigurationLoader.Load(["--config", file], env)), Is.EqualTo(DetailMode.Standard), "the environment wins over the file");
        Assert.That(DetailModes.Of(ConfigurationLoader.Load(["--config", file, "--MapTileInfo.DetailLimits=Unlimited"], env)), Is.EqualTo(DetailMode.Unlimited),
            "the command line wins over both, in any case");
    }

    [Test]
    public void SampleTomlStatesTheDefault() {
        var sample = ConfigurationLoader.ReadFile(Path.Combine(AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml"));
        Assert.That(sample.MapTileInfo.DetailLimits, Is.EqualTo(new MapTileInfoOptions().DetailLimits));
        Assert.That(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml")), Does.Contain("DetailLimits = \"standard\""));
    }

    [TestCase("standard")] [TestCase("unlimited")] [TestCase("UNLIMITED")] [TestCase(" Standard ")]
    public void KnownValuesPass(string value) => Assert.DoesNotThrow(() => ConfigurationValidation.Validate(Config(value)));

    [TestCase("")] [TestCase("none")] [TestCase("true")] [TestCase("0")] [TestCase(null)]
    public void OtherValuesFailValidationBeforeAnyOutputIsCreated(string value) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config(value)));
        Assert.That(error.Message, Does.Contain("MapTileInfo.DetailLimits").And.Contain("standard or unlimited"));
        Assert.That(Directory.Exists(Path.Combine(_folder.FullName, "maps")), Is.False);
        Assert.Throws<ConfigurationException>(() => DetailModes.Of(Config(value)));
    }

    [Test]
    public void TheStartupLineNamesTheSettingItsValueAndTheCost() {
        Assert.That(DetailModes.Describe(DetailMode.Standard), Does.StartWith("MapTileInfo.DetailLimits is standard"));
        Assert.That(DetailModes.Describe(DetailMode.Unlimited), Does.StartWith("MapTileInfo.DetailLimits is unlimited").And.Contain("RenderTimeoutSeconds").And.Contain("memory"));
    }

    [Test]
    public void TheTileDeadlineAppliesInStandardAndNotInUnlimited() {
        var standard = Config("standard"); var unlimited = Config("unlimited");
        standard.MapTileInfo.RenderTimeoutSeconds = unlimited.MapTileInfo.RenderTimeoutSeconds = 7;
        using var bounded = new TileGenerator(standard, null);
        using var free = new TileGenerator(unlimited, null);
        Assert.That(bounded.RenderTimeout, Is.EqualTo(TimeSpan.FromSeconds(7)));
        Assert.That(free.RenderTimeout, Is.EqualTo(System.Threading.Timeout.InfiniteTimeSpan));
    }
}
