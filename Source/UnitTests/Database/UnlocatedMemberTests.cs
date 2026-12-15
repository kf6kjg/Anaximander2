using System;
using System.Linq;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Database;

// ADR 0061: the container-free part of "a member with an unknown position does not stop rendering". The flows that need a database
// (startup, refresh, a region coming online, every member unknown) are DatabaseTests' unlocated-member tests.
[TestFixture]
public class UnlocatedMemberTests {
    private static Region Member(Guid id, Vector2? location) => new(null) { Id = id, Location = location, Size = new Vector2(256, 256) };

    [Test]
    public void MembersWithoutAPositionAreListedInIdOrderAndLocatedOnesAreNot() {
        var a = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000"); var b = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000000");
        var c = Guid.Parse("cccccccc-0000-0000-0000-000000000000");
        var map = new RDBMap(new[] { Member(c, null), Member(a, new Vector2(5, 5)), Member(b, null) });
        Assert.That(map.GetUnlocatedRegionIds(), Is.EqualTo(new[] { b, c }));
        Assert.That(map.GetRegionCount(), Is.EqualTo(3), "membership is kept");
        Assert.That(new RDBMap(new[] { Member(a, new Vector2(5, 5)) }).GetUnlocatedRegionIds(), Is.Empty);
        Assert.That(new RDBMap(Array.Empty<Region>()).GetUnlocatedRegionIds(), Is.Empty);
    }

    [Test]
    public void TheWarningNamesEveryIdAndSaysWhenEachIsDrawnAndThatCleanupWaits() {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        string some = MapUpdateCoordinator.UnlocatedWarning(new[] { a, b }, 5);
        Assert.That(some, Does.Contain(a.ToString("D")).And.Contain(b.ToString("D")));
        Assert.That(some, Does.Contain("2 of 5").And.Contain("skipped").And.Contain("comes online").And.Contain("by_uuid file is restored").And.Contain("cleanup is withheld"));
        string all = MapUpdateCoordinator.UnlocatedWarning(new[] { a, b }, 2);
        Assert.That(all, Does.Contain("Every one of the 2").And.Contain("no region is drawn").And.Contain("nothing is removed"));
        Assert.That(all, Does.Contain(a.ToString("D")).And.Contain(b.ToString("D")));
        Assert.That(some.Split('\n'), Has.Length.EqualTo(1), "one warning, one log entry");
    }
}
