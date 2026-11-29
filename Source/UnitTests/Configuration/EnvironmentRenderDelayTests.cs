using System.Collections;
using System.IO;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

[TestFixture]
public class EnvironmentRenderDelayTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-env-delay-");
    [TearDown] public void Cleanup() => _folder.Delete(true);

    private AppConfiguration Config(int seconds) {
        var config = new AppConfiguration();
        config.Database.MasterDatabaseConnectionString = "Server=localhost;";
        config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        config.Server.EnvironmentRenderDelaySeconds = seconds;
        return config;
    }

    [Test]
    public void DefaultsToTenMinutesAndBindsFromFileEnvironmentAndCommandLine() {
        Assert.That(new AppConfiguration().Server.EnvironmentRenderDelaySeconds, Is.EqualTo(600));
        string file = Path.Combine(_folder.FullName, "c.toml");
        File.WriteAllText(file, "[Server]\nEnvironmentRenderDelaySeconds = 30\n");
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file }, new Hashtable()).Server.EnvironmentRenderDelaySeconds, Is.EqualTo(30));
        var env = new Hashtable { ["ANAX__Server__EnvironmentRenderDelaySeconds"] = "5" };
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file }, env).Server.EnvironmentRenderDelaySeconds, Is.EqualTo(5));
        Assert.That(ConfigurationLoader.Load(new[] { "--config", file, "--Server.EnvironmentRenderDelaySeconds=0" }, env).Server.EnvironmentRenderDelaySeconds, Is.Zero);
    }

    [Test]
    public void SampleTomlStatesTheDefault() {
        var sample = ConfigurationLoader.ReadFile(Path.Combine(System.AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml"));
        Assert.That(sample.Server.EnvironmentRenderDelaySeconds, Is.EqualTo(new ServerOptions().EnvironmentRenderDelaySeconds));
    }

    [TestCase(0)] [TestCase(1)] [TestCase(600)] [TestCase(86400)]
    public void ValidDelaysPass(int seconds) => Assert.DoesNotThrow(() => ConfigurationValidation.Validate(Config(seconds)));

    [TestCase(-1)] [TestCase(86401)] [TestCase(int.MaxValue)] [TestCase(int.MinValue)]
    public void OutOfRangeDelaysFailValidationBeforeAnyOutputIsCreated(int seconds) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config(seconds)));
        Assert.That(error.Message, Does.Contain("Server.EnvironmentRenderDelaySeconds").And.Contain("0..86400"));
        Assert.That(Directory.Exists(Path.Combine(_folder.FullName, "maps")), Is.False);
    }
}
