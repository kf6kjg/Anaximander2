using System.Collections;
using System.IO;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

/// <summary>ADR 0100: <c>[Startup] Update</c> and <c>ScriptedRedrawThreshold</c>.</summary>
[TestFixture]
public class PartialUpdateSettingTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-partial-settings-");
    [TearDown] public void Cleanup() => _folder.Delete(true);

    private AppConfiguration Load(string text, Hashtable environment = null, params string[] arguments) {
        string file = Path.Combine(_folder.FullName, "c.toml");
        File.WriteAllText(file, "[Startup]\n" + text);
        return ConfigurationLoader.Load(["--config", file, .. arguments], environment ?? new Hashtable());
    }

    [Test]
    public void BothBindFromEveryLayer() {
        static (string, double) Of(AppConfiguration config) => (config.Startup.Update, config.Startup.ScriptedRedrawThreshold);
        Assert.That(Of(Load("")), Is.EqualTo(("partial", 0.1)));
        Assert.That(Of(Load("Update = \"full\"\nScriptedRedrawThreshold = 0.25")), Is.EqualTo(("full", 0.25)));
        Assert.That(Load("ScriptedRedrawThreshold = 2").Startup.ScriptedRedrawThreshold, Is.EqualTo(2), "a whole number is a number");
        var environment = new Hashtable { ["ANAX__Startup__Update"] = "full", ["ANAX__Startup__ScriptedRedrawThreshold"] = "1.5" };
        Assert.That(Of(Load("", environment)), Is.EqualTo(("full", 1.5)));
        Assert.That(Of(Load("", environment, "--Startup.Update=partial", "--Startup.ScriptedRedrawThreshold=0")), Is.EqualTo(("partial", 0d)));
        foreach (string bad in new[] { "ScriptedRedrawThreshold = \"0.1\"", "ScriptedRedrawThreshold = true" })
            Assert.That(Assert.Throws<ConfigurationException>(() => Load(bad)).Message, Does.Contain("expected a number"));
    }

    [Test]
    public void TheyAreValidated() {
        AppConfiguration Config(string update, double threshold) {
            var config = new AppConfiguration();
            config.Database.MasterDatabaseConnectionString = "Server=localhost;";
            config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
            (config.Startup.Update, config.Startup.ScriptedRedrawThreshold) = (update, threshold);
            return config;
        }
        foreach (var (update, threshold) in new[] { ("partial", 0d), ("Full", 100d) }) Assert.DoesNotThrow(() => ConfigurationValidation.Validate(Config(update, threshold)));
        foreach (string update in new[] { "", "incremental", null }) Assert.That(Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config(update, 0.1))).Message, Does.Contain("Startup.Update"));
        foreach (double threshold in new[] { -0.1, 100.1, double.NaN, double.PositiveInfinity })
            Assert.That(Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config("partial", threshold))).Message, Does.Contain("ScriptedRedrawThreshold"));
    }

    [Test]
    public void TheSamplesStateTheDefaults() {
        foreach (string sample in new[] { "Anaximander.sample.toml", "Anaximander.sample.ini" }) {
            string path = Path.Combine(System.AppContext.BaseDirectory, "config-fixtures", sample);
            var config = ConfigurationLoader.ReadFile(path);
            Assert.That((config.Startup.Update, config.Startup.ScriptedRedrawThreshold), Is.EqualTo(("partial", 0.1)));
            Assert.That(File.ReadAllText(path), Does.Contain("ScriptedRedrawThreshold"));
        }
    }
}
