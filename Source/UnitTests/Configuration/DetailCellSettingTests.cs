using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

/// <summary><c>[MapTileInfo] DetailCellSize</c> (ADR 0093): default, binding from every source, the sample, validation and what it switches.</summary>
[TestFixture]
public class DetailCellSettingTests {
    private static readonly string[] Sizes = ["0.25", "0.5", "1", "2", "4", "8"];
    private DirectoryInfo _folder;
    [SetUp] public void Setup() => _folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
    [TearDown] public void Cleanup() => _folder.Delete(true);

    private AppConfiguration Config(string value) {
        var config = new AppConfiguration();
        config.Database.MasterDatabaseConnectionString = "Server=localhost;";
        config.Folders.MapTilePath = Path.Combine(_folder.FullName, "maps");
        config.MapTileInfo.DetailCellSize = value;
        return config;
    }

    private DetailCell Load(string toml, Hashtable environment = null, params string[] args) {
        string file = Path.Combine(_folder.FullName, "c.toml");
        File.WriteAllText(file, "[MapTileInfo]\n" + toml + "\n");
        return DetailCell.Of(ConfigurationLoader.Load(["--config", file, .. args], environment ?? new Hashtable()));
    }

    [Test]
    public void DefaultsToAutoAndTheNearestSourceWins() {
        Assert.That(DetailCell.Of(new AppConfiguration()), Is.EqualTo(DetailCell.Auto));
        Assert.That(Load("PixelScale = 512").IsAuto, Is.True, "an absent key");
        var environment = new Hashtable { ["ANAX__MapTileInfo__DetailCellSize"] = "2" };
        Assert.That(Load("DetailCellSize = 0.5", environment).Name, Is.EqualTo("2"), "the environment wins over the file");
        Assert.That(Load("DetailCellSize = 0.5", environment, "--MapTileInfo.DetailCellSize=AUTO").IsAuto, Is.True, "the command line wins over both");
    }

    [Test]
    public void EverySizeBindsFromANumberTextTheEnvironmentAndTheCommandLineInAnyCulture([ValueSource(nameof(Sizes))] string size, [Values("", "de-DE")] string culture) {
        var before = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            if (culture != "") Assert.That(0.5.ToString(), Is.EqualTo("0,5"), "a culture with a decimal comma");
            double metres = double.Parse(size, CultureInfo.InvariantCulture);
            foreach (var cell in new[] {
                Load($"DetailCellSize = {size}"), Load($"DetailCellSize = {metres.ToString("0.0##", CultureInfo.InvariantCulture)}"), Load($"DetailCellSize = \"{size}\""),
                Load("DetailCellSize = \"auto\"", new Hashtable { ["ANAX__MapTileInfo__DetailCellSize"] = size }),
                Load("", null, "--MapTileInfo.DetailCellSize=" + size), Load("", null, "--MapTileInfo.DetailCellSize", size),
            }) {
                Assert.That((cell.IsExact, cell.Metres, cell.Name), Is.EqualTo((true, metres, size)));
                Assert.That(0.25 * (1 << cell.Level), Is.EqualTo(metres));
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [TestCase("auto")] [TestCase("Auto")] [TestCase(" AUTO ")] [TestCase("0.25")] [TestCase("8")] [TestCase(" 1.0 ")]
    public void KnownValuesPass(string value) => Assert.DoesNotThrow(() => ConfigurationValidation.Validate(Config(value)));

    [TestCase("")] [TestCase(null)] [TestCase("unlimited")] [TestCase("0")] [TestCase("0.1")] [TestCase("0,25")] [TestCase("0.3")] [TestCase("16")] [TestCase("-1")]
    [TestCase("1e0")] [TestCase("1 m")] [TestCase("NaN")] [TestCase("true")]
    public void OtherValuesFailValidationBeforeAnyOutputIsCreated(string value) {
        var error = Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(Config(value)));
        Assert.That(error.Message, Is.EqualTo("MapTileInfo.DetailCellSize must be auto or a size in metres out of 0.25, 0.5, 1, 2, 4, 8."));
        Assert.That(Directory.Exists(Path.Combine(_folder.FullName, "maps")), Is.False);
        Assert.Throws<ConfigurationException>(() => DetailCell.Of(Config(value)));
    }

    [Test]
    public void OtherKindsOfTomlValuesAreRefusedAndOtherTextSettingsTakeNoNumber() {
        Assert.That(Assert.Throws<ConfigurationException>(() => Load("DetailCellSize = true")).Message, Does.Contain("DetailCellSize"));
        Assert.Throws<ConfigurationException>(() => Load("DetailCellSize = [1]"));
        Assert.Throws<ConfigurationException>(() => Load("DetailCellSize = inf"), "a number, but no size");
        Assert.Throws<ConfigurationException>(() => Load("ImageFormat = 1"));
    }

    [Test]
    public void TheSettingItReplacesIsAnUnknownKey() =>
        Assert.That(Assert.Throws<ConfigurationException>(() => Load("DetailLimits = \"unlimited\"")).Message,
            Is.EqualTo(Assert.Throws<ConfigurationException>(() => Load("NoSuchKey = \"unlimited\"")).Message).And.Contain("unknown configuration setting"));

    [Test]
    public void SampleTomlStatesTheDefault() {
        string path = Path.Combine(AppContext.BaseDirectory, "config-fixtures", "Anaximander.sample.toml");
        Assert.That(ConfigurationLoader.ReadFile(path).MapTileInfo.DetailCellSize, Is.EqualTo(new MapTileInfoOptions().DetailCellSize));
        Assert.That(File.ReadAllText(path), Does.Contain("DetailCellSize = \"auto\""));
    }

    [Test]
    public void TheStartupLineNamesTheSettingItsValueAndTheCost() {
        Assert.That(DetailCell.Auto.Describe(), Does.StartWith("MapTileInfo.DetailCellSize is auto"));
        Assert.That(DetailCell.Of(Config("0.25")).Describe(), Does.StartWith("MapTileInfo.DetailCellSize is 0.25:").And.Contain("exactly 0.25 m").And.Contain("RenderTimeoutSeconds").And.Contain("memory"));
        Assert.That(DetailCell.Of(Config("4")).Describe(), Does.Contain("exactly 4 m"));
    }

    [Test]
    public void TheTileDeadlineAppliesInAutoAndNotAtASize() {
        var auto = Config("auto"); var sized = Config("2");
        auto.MapTileInfo.RenderTimeoutSeconds = sized.MapTileInfo.RenderTimeoutSeconds = 7;
        using var bounded = new TileGenerator(auto, null);
        using var free = new TileGenerator(sized, null);
        Assert.That(bounded.RenderTimeout, Is.EqualTo(TimeSpan.FromSeconds(7)));
        Assert.That(free.RenderTimeout, Is.EqualTo(System.Threading.Timeout.InfiniteTimeSpan));
    }
}
