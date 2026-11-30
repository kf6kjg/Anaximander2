using System.Collections;
using System.Linq;
using System.IO;
using System.Text.Json;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

/// <summary>[Environment] Enabled is true, false or "auto", and auto is the default (ADR 0048).</summary>
[TestFixture]
public class EnvironmentEnabledSettingTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-env-enabled-");
    [TearDown] public void Cleanup() => _folder.Delete(true);
    private string Write(string name, string text) { string path = Path.Combine(_folder.FullName, name); File.WriteAllText(path, text); return path; }
    private static AutoBool Load(string file, Hashtable env = null, params string[] extra) =>
        ConfigurationLoader.Load(new[] { "--config", file }.Concat(extra).ToArray(), env ?? new Hashtable()).Environment.Enabled;

    [Test]
    public void AnAbsentKeyAndAnAbsentSectionAreAuto() {
        Assert.That(new AppConfiguration().Environment.Enabled, Is.EqualTo(AutoBool.Auto));
        Assert.That(new EnvironmentOptions().Enabled.IsAuto);
        Assert.That(Load(Write("none.toml", "[Startup]\nMaxParallelism = 2\n")).IsAuto);
        Assert.That(Load(Write("empty.toml", "[Environment]\n")).IsAuto);
    }

    [TestCase("true", true)] [TestCase("false", false)]
    public void TomlBooleansAreExplicit(string literal, bool expected) {
        var value = Load(Write("c.toml", $"[Environment]\nEnabled = {literal}\n"));
        Assert.That(value.IsAuto, Is.False);
        Assert.That(value.Explicit, Is.EqualTo(expected));
    }

    [TestCase("auto")] [TestCase("AUTO")] [TestCase("Auto")] [TestCase(" auto ")]
    public void TomlAutoStringIsCaseInsensitive(string text) => Assert.That(Load(Write("c.toml", $"[Environment]\nEnabled = \"{text}\"\n")).IsAuto);

    // Rejected spellings name the setting (and its place) but never echo the value.
    [TestCase("\"maybe\"")] [TestCase("\"\"")] [TestCase("\"true\"")] [TestCase("\"yes\"")] [TestCase("1")] [TestCase("0")] [TestCase("2.5")] [TestCase("[true]")]
    public void OtherTomlValuesAreRejectedWithTheStandardMessage(string literal) {
        string file = Write("bad.toml", $"[Environment]\nEnabled = {literal}\n");
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationLoader.ReadFile(file));
        Assert.That(error.Message, Does.Contain("bad.toml:2:").And.Contain("invalid value for Enabled").And.Contain("true, false or \"auto\""));
        Assert.That(error.Message, Does.Not.Contain("maybe"));
    }

    [TestCase("true", true)] [TestCase("false", false)] [TestCase("TRUE", true)] [TestCase("on", true)] [TestCase("0", false)]
    public void EnvironmentVariableOverridesWithABoolean(string text, bool expected) {
        string file = Write("c.toml", "[Environment]\nEnabled = \"auto\"\n");
        Assert.That(Load(file, new Hashtable { ["ANAX__Environment__Enabled"] = text }).Explicit, Is.EqualTo(expected));
    }

    [TestCase("auto")] [TestCase("Auto")] [TestCase("AUTO")]
    public void EnvironmentVariableOverridesWithAuto(string text) {
        string file = Write("c.toml", "[Environment]\nEnabled = true\n");
        Assert.That(Load(file, new Hashtable { ["ANAX__Environment__Enabled"] = text }).IsAuto);
        Assert.That(Load(file, new Hashtable { ["anax__environment__enabled"] = text }).IsAuto, "names are case-insensitive");
    }

    [TestCase("true", true)] [TestCase("false", false)] [TestCase("yes", true)] [TestCase("off", false)]
    public void CommandLineOverridesWithABoolean(string text, bool expected) {
        string file = Write("c.toml", "[Environment]\nEnabled = \"auto\"\n");
        Assert.That(Load(file, null, "--Environment.Enabled=" + text).Explicit, Is.EqualTo(expected));
        Assert.That(Load(file, null, "--Environment.Enabled", text).Explicit, Is.EqualTo(expected));
    }

    [Test]
    public void CommandLineAutoWinsOverEnvironmentAndFile() {
        string file = Write("c.toml", "[Environment]\nEnabled = false\n");
        var env = new Hashtable { ["ANAX__Environment__Enabled"] = "true" };
        Assert.That(Load(file, env).Explicit, Is.True);
        Assert.That(Load(file, env, "--Environment.Enabled=auto").IsAuto);
        Assert.That(Load(file, env, "--Environment.Enabled=false").Explicit, Is.False);
    }

    [TestCase("maybe")] [TestCase("")] [TestCase("2")] [TestCase("autos")]
    public void OtherOverrideValuesAreRejectedNamingTheSourceAndTheSetting(string text) {
        string file = Write("c.toml", "[Environment]\nEnabled = true\n");
        var env = Assert.Throws<ConfigurationException>(() => Load(file, new Hashtable { ["ANAX__Environment__Enabled"] = text }));
        Assert.That(env.Message, Does.Contain("ANAX__Environment__Enabled").And.Contain("invalid value for Enabled").And.Contain("true, false or \"auto\""));
        var cli = Assert.Throws<ConfigurationException>(() => Load(file, null, "--Environment.Enabled=" + text));
        Assert.That(cli.Message, Does.Contain("command line").And.Contain("invalid value for Enabled"));
    }

    [TestCase("true")] [TestCase("false")] [TestCase("auto")]
    public void EachValueValidates(string value) {
        var config = new AppConfiguration();
        config.Database.MasterDatabaseConnectionString = "Server=localhost;";
        config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        Assert.That(AutoBool.TryParse(value, out var parsed));
        config.Environment.Enabled = parsed;
        Assert.DoesNotThrow(() => ConfigurationValidation.Validate(config));
    }

    [Test]
    public void SampleTomlStatesAutoAsTheDefault() {
        string sample = Path.Combine(System.AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml");
        Assert.That(ConfigurationLoader.ReadFile(sample).Environment.Enabled, Is.EqualTo(new EnvironmentOptions().Enabled));
        Assert.That(File.ReadAllText(sample), Does.Contain("Enabled = \"auto\""));
    }

    // The legacy INI never had an [Environment] section, so an INI without one converts to a TOML that loads as auto. An INI that does name it
    // goes through the same typed setter as every other source and survives conversion in its own spelling.
    [TestCase("", "auto")] [TestCase("[Environment]\nEnabled=true\n", "true")] [TestCase("[Environment]\nEnabled=off\n", "false")] [TestCase("[Environment]\nEnabled=Auto\n", "auto")]
    public void IniConversionKeepsTheSetting(string ini, string expected) {
        string input = Write("old.ini", "[Startup]\nMaxParallelism=2\n" + ini);
        string output = Path.Combine(_folder.FullName, "new.toml");
        ConfigurationLoader.ConvertIni(input, output);
        Assert.That(ConfigurationLoader.ReadFile(output).Environment.Enabled.ToString(), Is.EqualTo(expected));
        Assert.That(ConfigurationLoader.ReadFile(input).Environment.Enabled.ToString(), Is.EqualTo(expected));
        Assert.That(File.ReadAllText(output), Does.Contain(expected == "auto" ? "Enabled = \"auto\"" : $"Enabled = {expected}"));
    }

    [Test]
    public void TheSettingHasAStableJsonForm() {
        Assert.That(JsonSerializer.Serialize(new EnvironmentOptions()), Is.EqualTo("{\"Enabled\":\"auto\"}"));
        Assert.That(JsonSerializer.Serialize(new EnvironmentOptions { Enabled = true }), Is.EqualTo("{\"Enabled\":true}"));
        Assert.That(JsonSerializer.Serialize(new EnvironmentOptions { Enabled = false }), Is.EqualTo("{\"Enabled\":false}"));
    }
}
