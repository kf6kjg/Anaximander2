using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.Json;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

[TestFixture]
public class ConfigurationTests {
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-config-");
    [TearDown] public void Cleanup() => _folder.Delete(true);
    private string Write(string name, string text) { string path = Path.Combine(_folder.FullName, name); File.WriteAllText(path, text); return path; }

    [Test]
    public void SamplesAndConversionPreserveEffectiveValuesAndComments() {
        string samples = Path.Combine(AppContext.BaseDirectory, "config-fixtures");
        var ini = ConfigurationLoader.ReadFile(Path.Combine(samples, "Anaximander.sample.ini"));
        var toml = ConfigurationLoader.ReadFile(Path.Combine(samples, "Anaximander.sample.toml"));
        Assert.That(JsonSerializer.Serialize(toml), Is.EqualTo(JsonSerializer.Serialize(ini)));
        string input = Write("operator.ini", """
            ; Operator's meaningful comment
            [Startup]
            ServerMode=on
            MaxParallelism=-1
            [AssetsRead]
            DatabaseFolderPath="C:\cache path\assets"
            Servers="first, second & third.example, & "
            [Database]
            MasterDatabaseConnectionString="Server=localhost;Password=a&b,c;Database=map;"
            [first]
            Type=WHIP
            Host="a host"
            Port=32701
            Password="two words & a comma,"
            [second]
            Type=WHIP
            [third.example]
            Type=WHIP
            """);
        string output = Path.Combine(_folder.FullName, "converted.toml");
        ConfigurationLoader.ConvertIni(input, output);
        Assert.That(JsonSerializer.Serialize(ConfigurationLoader.ReadFile(output)), Is.EqualTo(JsonSerializer.Serialize(ConfigurationLoader.ReadFile(input))));
        Assert.That(File.ReadAllText(output), Does.Contain("# Operator's meaningful comment"));
        Assert.That(ConfigurationLoader.ReadFile(output).AssetsRead.GetServerGroups().Select(g => string.Join("&", g)), Is.EqualTo(new[] { "first", "second&third.example" }));
        Assert.Throws<IOException>(() => ConfigurationLoader.ConvertIni(input, output));
        Assert.Throws<IOException>(() => ConfigurationLoader.ConvertIni(input, input));
    }

    [Test]
    public void DefaultsFileEnvironmentAndCliHaveExplicitPrecedenceAndPathsRemainRelativeToCwd() {
        string file = Write("config.toml", "[Startup]\nMaxParallelism=2\nServerMode=true\n[Folders]\nMapTilePath='relative/maps'\n");
        var env = new Hashtable { ["ANAX__Startup__MaxParallelism"] = "3", ["ANAX__Startup__ServerMode"] = "off" };
        var config = ConfigurationLoader.Load(new[] { "--config", file }, env);
        Assert.That(config.Startup.MaxParallelism, Is.EqualTo(3)); Assert.That(config.Startup.ServerMode, Is.False);
        config = ConfigurationLoader.Load(new[] { "--inifile=" + file, "-p=4", "--ServerMode=yes", "--logconfig=custom.xml" }, env);
        Assert.That(config.Startup.MaxParallelism, Is.EqualTo(4)); Assert.That(config.Startup.ServerMode, Is.True);
        Assert.That(config.Startup.LogConfig, Is.EqualTo("custom.xml"));
        Assert.That(config.Folders.MapTilePath, Is.EqualTo("relative/maps"));
        Assert.That(config.MapTileInfo.PixelScale, Is.EqualTo(256));
        config = ConfigurationLoader.Load(new[] { "--config", file, "--parallelism", "-1", "--server-mode=false", "--MapTileInfo.PixelScale=512" }, env);
        Assert.That(config.Startup.MaxParallelism, Is.EqualTo(-1)); Assert.That(config.Startup.ServerMode, Is.False); Assert.That(config.MapTileInfo.PixelScale, Is.EqualTo(512));
    }

    [TestCase("bad.ini", "[Database]\nMasterDatabaseConnectionString=\"never-log-this-secret", ":2")]
    [TestCase("bad.toml", "[Server]\nCertificatePassword=\"never-log-this-secret", "line 2")]
    [TestCase("bad.ini", "[Startup]\nServerMode=never-log-this-secret", ":2")]
    [TestCase("bad.toml", "[Startup]\nMaxParallelism='never-log-this-secret'", ":2:")]
    public void ErrorsHaveLocationsOrSettingNamesAndNeverEchoSecrets(string name, string contents, string diagnostic) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationLoader.ReadFile(Write(name, contents)));
        Assert.That(error.ToString(), Does.Contain(diagnostic).And.Not.Contain("never-log-this-secret"));
    }

    [TestCase("old.ini", "[MapTileInfo]\n\tRenderTechnique = \"OBBRenderer\"", ":2")]
    [TestCase("old.toml", "[MapTileInfo]\nRenderTechnique = \"Software3dRenderer\"", ":2")]
    public void RemovedSettingsFailWithTheirReplacementAdvice(string name, string contents, string location) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationLoader.ReadFile(Write(name, contents)));
        Assert.That(error.Message, Does.Contain("MapTileInfo.RenderTechnique was removed").And.Contain("delete this setting"));
        Assert.That(error.Message, Does.Not.Contain("unknown configuration setting"));
    }

    [Test]
    public void ConvertingAnIniDropsRemovedSettingsNotesThemAndKeepsEverythingElse() {
        string input = Write("convert-old.ini", "[Startup]\n;ServerMode = false\n[MapTileInfo]\n\tPixelScale = 512\n\tRenderTechnique = \"OBBRenderer\"");
        string output = Path.Combine(Path.GetDirectoryName(input)!, "convert-old.toml");
        var notes = new System.Collections.Generic.List<string>();
        ConfigurationLoader.ConvertIni(input, output, notes.Add);
        Assert.That(notes, Has.Count.EqualTo(1));
        Assert.That(notes[0], Does.Contain(":5").And.Contain("dropped MapTileInfo.RenderTechnique").And.Contain("delete this setting"));
        string toml = File.ReadAllText(output);
        Assert.That(toml, Does.Contain("# " + notes[0]), "the note is recorded in the TOML header");
        Assert.That(toml, Does.Contain("PixelScale = 512").And.Not.Contain("RenderTechnique ="));
        var converted = ConfigurationLoader.ReadFile(output);
        Assert.That(converted.MapTileInfo.PixelScale, Is.EqualTo(512));
    }

    [Test]
    public void ConvertedTomlIsLaidOutForPeopleAndMeansTheSameThing() {
        string input = Write("pretty.ini", "[Startup]\nMaxParallelism = 3\n[MapTileInfo]\n\tPixelScale = 512\n[Upstreams]\n[WHIP]\nHost = \"127.0.0.1\"\nPort = 32700");
        string output = Path.Combine(Path.GetDirectoryName(input)!, "pretty.toml");
        ConfigurationLoader.ConvertIni(input, output);
        string toml = File.ReadAllText(output);
        // Layout: header comment, a blank line, then each table preceded by a blank line with its keys indented.
        Assert.That(toml, Does.StartWith("# Converted from legacy INI; relative paths remain relative to the working directory.\n\n[Startup]\n  ServerMode"));
        Assert.That(toml, Does.Contain("\n\n[MapTileInfo]\n  PixelScale = 512\n"));
        Assert.That(toml, Does.Contain("\n\n[Upstreams]\n\n  [Upstreams.WHIP]\n    Type = ").And.Contain("\n    Host = \"127.0.0.1\"\n"), "an upstream is a nested table");
        Assert.That(toml, Does.Not.Contain("\n\n\n"));
        Assert.That(toml.EndsWith("\n") && !toml.EndsWith("\n\n"), Is.True);
        foreach (string line in toml.Split('\n')) Assert.That(line, Is.EqualTo(line.TrimEnd()), "no trailing whitespace");
        // Same meaning: the pretty file loads to exactly what the INI loaded to.
        Assert.That(Tomlyn.TomlSerializer.Serialize(ConfigurationLoader.ReadFile(output)),
            Is.EqualTo(Tomlyn.TomlSerializer.Serialize(ConfigurationLoader.ReadFile(input))));
    }

    [Test]
    public void PrettyPrintingIsIdempotentAndLeavesMultiLineStringsAlone() {
        string raw = "[A]\nx = 1\n[B]\ny = \"two\"\n";
        string once = ConfigurationLoader.PrettyPrint(raw);
        Assert.That(once, Is.EqualTo("[A]\n  x = 1\n\n[B]\n  y = \"two\"\n"));
        Assert.That(ConfigurationLoader.PrettyPrint(once), Is.EqualTo(once));
        // Nested tables sit one level in per path segment; a dot inside a quoted key is not a level.
        string nested = "[U]\n[U.\"a.b\"]\nHost = \"x\"\n[U.c.d]\nk = 1\n[[Arr.item]]\nn = 2\n";
        Assert.That(ConfigurationLoader.PrettyPrint(nested), Is.EqualTo(
            "[U]\n\n  [U.\"a.b\"]\n    Host = \"x\"\n\n    [U.c.d]\n      k = 1\n\n  [[Arr.item]]\n    n = 2\n"));
        string tricky = "[A.'b.c'.\"d\\\".e\"]\nk = 1\n";
        Assert.That(ConfigurationLoader.PrettyPrint(tricky), Is.EqualTo("    [A.'b.c'.\"d\\\".e\"]\n      k = 1\n"));
        Assert.That(ConfigurationLoader.PrettyPrint(ConfigurationLoader.PrettyPrint(nested)), Is.EqualTo(ConfigurationLoader.PrettyPrint(nested)));
        string multi = "[A]\ntext = \"\"\"\nline\n\n[not a table]\n  kept\n\"\"\"\n";
        Assert.That(ConfigurationLoader.PrettyPrint(multi), Is.EqualTo(multi), "whitespace inside a multi-line string is content");
    }

    [Test]
    public void ConvertingStillFailsForUnknownSettingsThatWereNeverKnown() {
        string input = Write("convert-bad.ini", "[MapTileInfo]\n\tNeverExisted = 1");
        string output = Path.Combine(Path.GetDirectoryName(input)!, "convert-bad.toml");
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationLoader.ConvertIni(input, output, _ => { }));
        Assert.That(error.Message, Does.Contain(":2").And.Contain("unknown configuration setting"));
        Assert.That(File.Exists(output), Is.False, "nothing is written for a rejected input");
    }

    [Test]
    public void LoadingAnIniWithARemovedSettingStillFailsWithAdvice() {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationLoader.ReadFile(Write("load-old.ini", "[MapTileInfo]\n\tRenderTechnique = \"OBBRenderer\"")));
        Assert.That(error.Message, Does.Contain("was removed").And.Contain("delete this setting"));
    }

    [TestCase("on", true)] [TestCase("yes", true)] [TestCase("TRUE", true)] [TestCase("1", true)]
    [TestCase("off", false)] [TestCase("no", false)] [TestCase("False", false)] [TestCase("0", false)]
    public void LegacyBooleanAliasesAreExplicit(string value, bool expected) {
        var config = ConfigurationLoader.ReadFile(Write("alias.ini", "[Startup]\nServerMode=" + value));
        Assert.That(config.Startup.ServerMode, Is.EqualTo(expected));
    }

    [Test]
    public void ValidationRejectsDangerousSettingsBeforeCreatingOutputAndBlankStorageIsAllowed() {
        var c = new AppConfiguration(); c.Database.MasterDatabaseConnectionString = "Server=localhost;";
        c.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        foreach (int parallelism in new[] { 0, -2 }) { c.Startup.MaxParallelism = parallelism; Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(c)); }
        c.Startup.MaxParallelism = -1; c.TileZooming.HighestZoomLevel = 32;
        Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(c)); c.TileZooming.HighestZoomLevel = 8;
        c.MapTileInfo.ImageFormat = "TIFF"; Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(c)); c.MapTileInfo.ImageFormat = "PNG";
        c.MapTileInfo.TileNameFormat = "../{X}-{Y}-{Z}"; Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(c)); c.MapTileInfo.TileNameFormat = "map.{Z}+{X}({Y})";
        c.AssetsRead.DatabaseFolderPath = Path.Combine(_folder.FullName, "missing-cache");
        Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(c));
        Assert.That(Directory.Exists(c.Folders.MapTilePath), Is.False);
        c.AssetsRead.DatabaseFolderPath = ""; ConfigurationValidation.Validate(c);
        Assert.That(Directory.Exists(c.Folders.MapTilePath), Is.True);
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "cache")); c.AssetsRead.DatabaseFolderPath = Path.Combine(_folder.FullName, "cache");
        ConfigurationValidation.Validate(c);
    }
}
