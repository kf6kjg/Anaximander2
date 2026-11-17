using System;
using System.IO;
using Anaximander;
using Anaximander.Configuration;
using NUnit.Framework;

namespace UnitTests.Configuration;

[TestFixture]
public class ProcessedPathTests {
    [Test]
    public void PrivateStoreRejectsPublicAncestorsDescendantsAndRawStorageBeforeOutputCreation() {
        var folder = Directory.CreateTempSubdirectory("anax-private-path-");
        try {
            var config = new AppConfiguration();
            config.Database.MasterDatabaseConnectionString = "Server=localhost;";
            config.Folders.MapTilePath = Path.Combine(folder.FullName, "public", "maps");
            foreach (string path in new[] { config.Folders.MapTilePath, Path.Combine(config.Folders.MapTilePath, "derived"), Path.Combine(folder.FullName, "public") }) {
                config.Folders.ProcessedDataPath = path;
                Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(config));
                Assert.That(Directory.Exists(config.Folders.MapTilePath), Is.False);
            }
            config.AssetsRead.DatabaseFolderPath = Directory.CreateDirectory(Path.Combine(folder.FullName, "assets")).FullName;
            config.Folders.ProcessedDataPath = Path.Combine(config.AssetsRead.DatabaseFolderPath, "processed");
            Assert.Throws<ConfigurationException>(() => ConfigurationValidation.Validate(config));
            config.Folders.ProcessedDataPath = Path.Combine(folder.FullName, "public", "maps-private");
            ConfigurationValidation.Validate(config);
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void ExistingSymlinkParentCannotHidePrivateStoreUnderPublicRoot() {
        var folder = Directory.CreateTempSubdirectory("anax-private-link-");
        try {
            string maps = Directory.CreateDirectory(Path.Combine(folder.FullName, "maps")).FullName;
            string alias = Path.Combine(folder.FullName, "alias");
            Directory.CreateSymbolicLink(alias, maps);
            Assert.That(ConfigurationValidation.PathsOverlap(maps, Path.Combine(alias, "missing", "processed")), Is.True);
            Assert.That(ConfigurationValidation.PathsOverlap(Path.Combine(folder.FullName, "maps-private"), maps), Is.False);
            string other = Path.Combine(folder.FullName, "other");
            Directory.CreateSymbolicLink(other, Path.Combine(alias, "child"));
            Assert.That(ConfigurationValidation.PathsOverlap(maps, Path.Combine(other, "processed")), Is.True);
        }
        finally { folder.Delete(true); }
    }
}
