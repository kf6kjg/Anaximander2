using System.Collections;
using System.IO;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

/// <summary><c>[Tiles3D] RetainHours</c> (ADR 0058): default, binding, the sample's statement and validation.</summary>
[TestFixture]
public class Tiles3DRetentionTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-tiles3d-retain-");
    [TearDown] public void Cleanup() => _folder.Delete(true);

    private AppConfiguration Config(int hours) {
        var config = new AppConfiguration();
        config.Database.MasterDatabaseConnectionString = "Server=localhost;";
        config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        config.Tiles3D.RetainHours = hours;
        return config;
    }

    [Test]
    public void DefaultsToADayAndBindsFromFileEnvironmentAndCommandLine() {
        Assert.That(new AppConfiguration().Tiles3D.RetainHours, Is.EqualTo(24));
        string file = Path.Combine(_folder.FullName, "c.toml");
        File.WriteAllText(file, "[Tiles3D]\nRetainHours = 48\n");
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file }, new Hashtable()).Tiles3D.RetainHours, Is.EqualTo(48));
        var env = new Hashtable { ["ANAX__Tiles3D__RetainHours"] = "6" };
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file }, env).Tiles3D.RetainHours, Is.EqualTo(6));
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file, "--Tiles3D.RetainHours=1" }, env).Tiles3D.RetainHours, Is.EqualTo(1));
    }

    [Test]
    public void SampleTomlStatesTheDefault() {
        var sample = ConfigurationLoader.ReadFile(Path.Combine(System.AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml"));
        Assert.That(sample.Tiles3D.RetainHours, Is.EqualTo(new Tiles3DOptions().RetainHours));
    }

    [TestCase(1)] [TestCase(24)] [TestCase(720)]
    public void ValidPeriodsPass(int hours) => Assert.DoesNotThrow(() => ConfigurationValidation.Validate(Config(hours)));

    [TestCase(0)] [TestCase(-1)] [TestCase(721)] [TestCase(int.MaxValue)] [TestCase(int.MinValue)]
    public void OutOfRangePeriodsFailValidationBeforeAnyOutputIsCreated(int hours) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config(hours)));
        Assert.That(error.Message, Does.Contain("Tiles3D.RetainHours").And.Contain("1..720"));
        Assert.That(Directory.Exists(Path.Combine(_folder.FullName, "maps")), Is.False);
    }
}
