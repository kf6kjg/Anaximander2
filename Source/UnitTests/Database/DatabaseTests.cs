using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using MySqlConnector;
using Anaximander.Configuration;
using NUnit.Framework;
using Testcontainers.MySql;

namespace UnitTests.Database {
    [TestFixture, Category("Integration"), NonParallelizable]
    public partial class DatabaseTests {
        private const string Image = "mysql@sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902";
        private MySqlContainer _coreContainer, _remoteContainer;
        private string _core, _local, _remote;
        private DirectoryInfo _output;
        private AppConfiguration _config;
        private readonly Guid _localId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private readonly Guid _remoteId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private readonly Guid _offlineId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        private string Fixture(string file) => Path.Combine(AppContext.BaseDirectory, "database-fixtures", file);

        [OneTimeSetUp]
        public async Task StartDatabases() {
            _coreContainer = new MySqlBuilder(Image).WithDatabase("core_data").WithUsername("root").WithPassword("anax-fixture-only")
                .WithPortBinding(WhipService.AvailablePort(), 3306)
                .WithCommand("--sql-mode=").Build();
            _remoteContainer = new MySqlBuilder(Image).WithDatabase("region_data").WithUsername("root").WithPassword("anax-fixture-only")
                .WithPortBinding(WhipService.AvailablePort(), 3306)
                .WithCommand("--sql-mode=").Build();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await Task.WhenAll(_coreContainer.StartAsync(deadline.Token), _remoteContainer.StartAsync(deadline.Token));
            _core = new MySqlConnectionStringBuilder(_coreContainer.GetConnectionString()) { Pooling = false }.ConnectionString;
            await Execute(_core, "CREATE DATABASE region_data");
            _local = new MySqlConnectionStringBuilder(_core) { Database = "region_data" }.ConnectionString;
            _remote = new MySqlConnectionStringBuilder(_remoteContainer.GetConnectionString()) { Pooling = false }.ConnectionString;
            await Execute(_core, File.ReadAllText(Fixture("core.sql")));
            await Execute(_local, File.ReadAllText(Fixture("region.sql")));
            await Execute(_remote, File.ReadAllText(Fixture("region.sql")));
        }

        [OneTimeTearDown]
        public async Task StopDatabases() {
            if (_remoteContainer != null) await _remoteContainer.DisposeAsync();
            if (_coreContainer != null) await _coreContainer.DisposeAsync();
        }

        [SetUp]
        public async Task Seed() {
            _output = null;
            foreach (string table in new[] { "RegionRdbMapping", "RdbHosts", "estate_map", "regions" }) await Execute(_core, "DELETE FROM " + table);
            foreach (string route in new[] { _local, _remote })
            foreach (string table in new[] { "prims", "primshapes", "terrain", "regionsettings" }) await Execute(route, "DELETE FROM " + table);
            _output = Directory.CreateTempSubdirectory("anax-db-test-");
            _config = UnitTests.Rendering.Fixtures.Config(_output.FullName);
            var database = _config.Database;
            database.MasterDatabaseConnectionString = _core;
            database.RDBConnectionStringPartial = "Database=region_data;User ID=root;Password=anax-fixture-only;Pooling=false;";
            database.CommandTimeoutSeconds = 5;
            await AddMembership(_localId, 1000, 1000);
            await AddMembership(_remoteId, 1001, 1000);
            await Execute(_core, "INSERT INTO RdbHosts(id,host_name) VALUES(1,@host); INSERT INTO RegionRdbMapping VALUES(@id,1)",
                ("host", $"{_remoteContainer.Hostname}:{_remoteContainer.GetMappedPublicPort(3306)}"), ("id", _remoteId.ToString()));
            await Execute(_core, "INSERT INTO estate_map VALUES(@id,1)", ("id", _offlineId.ToString()));
            Directory.CreateDirectory(Path.Combine(_output.FullName, "by_uuid"));
            File.WriteAllText(Path.Combine(_output.FullName, "by_uuid", _offlineId.ToString()), "1000,1001");
        }
        [TearDown] public void CleanupFiles() { if (_output?.Exists == true) _output.Delete(true); }

        private async Task AddMembership(Guid id, int x, int y) {
            await Execute(_core, "INSERT INTO estate_map VALUES(@id,1); INSERT INTO regions(uuid,regionHandle,regionName,locX,locY,serverIP,serverPort) VALUES(@id,0,'Synthetic',@x,@y,'127.0.0.1',9000)",
                ("id", id.ToString()), ("x", x), ("y", y));
        }
        private static async Task Execute(string route, string sql, params (string Name, object Value)[] values) {
            await using var connection = new MySqlConnection(route); await connection.OpenAsync();
            await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 10 };
            foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
            await command.ExecuteNonQueryAsync();
        }

        [Test]
        public void DiscoveryUsesSeparateLocalRemoteSchemasAndPreservesOfflineEstate() {
            var map = new RDBMap(_config);
            Assert.That(map.GetRegionCount(), Is.EqualTo(3));
            var local = new MySqlConnectionStringBuilder(map.GetRegionByUUID(_localId).ConnectionString);
            var remote = new MySqlConnectionStringBuilder(map.GetRegionByUUID(_remoteId).ConnectionString);
            Assert.That(local.Database, Is.EqualTo("region_data")); Assert.That(local.Port, Is.EqualTo(_coreContainer.GetMappedPublicPort(3306)));
            Assert.That(remote.Port, Is.EqualTo(_remoteContainer.GetMappedPublicPort(3306)));
            Assert.That(map.GetRegionByUUID(_offlineId).IsListedAsOnline(), Is.False);
            Assert.That(map.GetRegionByUUID(_offlineId).Location, Is.EqualTo(new Vector2(1000,1001)));
            Assert.That(map.CanAuthorizeCleanup, Is.True);
        }

        [Test]
        public async Task RemovalUsesEstateRegionIdAndDistinguishesOfflineFromDeletedAndEmpty() {
            var map = new RDBMap(_config);
            await Execute(_core, "DELETE FROM regions WHERE uuid=@id", ("id", _localId.ToString()));
            await map.UpdateMapAsync();
            Assert.That(map.GetRegionByUUID(_localId).IsListedAsOnline(), Is.False);
            Assert.That(map.GetRegionByUUID(_localId).Location, Is.EqualTo(new Vector2(1000,1000)));
            await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _remoteId.ToString()));
            map.DeleteOldMapEntries();
            Assert.That(map.GetRegionByUUID(_remoteId), Is.Null);
            Assert.That(map.GetRegionCount(), Is.EqualTo(2));
            await Execute(_core, "DELETE FROM estate_map"); await map.UpdateMapAsync();
            Assert.That(map.GetRegionCount(), Is.Zero); Assert.That(map.CanAuthorizeCleanup, Is.True);
            string tile = Path.Combine(_output.FullName, "map-1-1000-1000-objects.png"); File.WriteAllText(tile,"old synthetic tile");
            Assert.Throws<OperationCanceledException>(() => new TileImageWriter(_config).RemoveDeadTiles(map, Array.Empty<string>(), new CancellationToken(true)));
            Assert.That(File.ReadAllText(tile), Is.EqualTo("old synthetic tile"));
            new TileImageWriter(_config).RemoveDeadTiles(map, Array.Empty<string>());
            Assert.That(File.Exists(tile), Is.False); // Explicit successful empty membership authorizes removal.
        }

        [Test]
        public async Task MovedCoordinatesReplaceBothIndexesAndDuplicateLocationsRetainOldSnapshot() {
            var map=new RDBMap(_config); var previous=map.GetRegionByUUID(_localId);
            await Execute(_core,"UPDATE regions SET locX=1002 WHERE uuid=@id",("id",_localId.ToString()));
            await map.UpdateMapAsync();
            Assert.That(map.GetRegionByLocation(1000,1000),Is.Null);
            Assert.That(map.GetRegionByLocation(1002,1000).Id,Is.EqualTo(_localId));
            Assert.That(previous.Location,Is.EqualTo(new Vector2(1000,1000)));
            var accepted=map.GetRegionByUUID(_localId);
            await Execute(_core,"UPDATE regions SET locX=1001 WHERE uuid=@id",("id",_localId.ToString()));
            await Assert.ThrowsAsync<DatabaseException>(async()=>await map.UpdateMapAsync());
            Assert.That(map.GetRegionByUUID(_localId),Is.SameAs(accepted));
            Assert.That(map.CanAuthorizeCleanup,Is.False);
        }

        [Test]
        public async Task CoreFailurePreservesSnapshotAndCannotDeleteLastGoodTiles() {
            var map = new RDBMap(_config); var previous = map.GetRegionByUUID(_localId);
            string tile = Path.Combine(_output.FullName,"map-1-1000-1000-objects.png"); File.WriteAllText(tile,"last good");
            await Execute(_core,"RENAME TABLE estate_map TO unavailable_estates");
            try {
                await Assert.ThrowsAsync<DatabaseException>(async () => await map.UpdateMapAsync());
                Assert.That(map.GetRegionByUUID(_localId), Is.SameAs(previous));
                Assert.That(map.CanAuthorizeCleanup, Is.False);
                Assert.Throws<DatabaseException>(() => new TileImageWriter(_config).RemoveDeadTiles(map,Array.Empty<string>()));
                Assert.That(File.ReadAllText(tile), Is.EqualTo("last good"));
            }
            finally { await Execute(_core,"RENAME TABLE unavailable_estates TO estate_map"); }
            await map.UpdateMapAsync(); Assert.That(map.CanAuthorizeCleanup, Is.True);
        }

        [Test]
        public async Task RemoteOutageAndReconnectPreservePublishedState() {
            var map = new RDBMap(_config); var previous = map.GetRegionByUUID(_remoteId);
            await _remoteContainer.StopAsync();
            try {
                await Assert.CatchAsync<Exception>(async () => await map.UpdateMapAsync());
                Assert.That(map.GetRegionByUUID(_remoteId), Is.SameAs(previous));
                Assert.That(map.CanAuthorizeCleanup, Is.False);
            }
            finally {
                await _remoteContainer.StartAsync();
                _remote = new MySqlConnectionStringBuilder(_remoteContainer.GetConnectionString()) { Pooling = false }.ConnectionString;
                using var restartDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (true) {
                    try { await Execute(_remote, "SELECT 1"); break; }
                    catch (MySqlException) { await Task.Delay(100, restartDeadline.Token); }
                }
                await Execute(_core, "UPDATE RdbHosts SET host_name=@host WHERE id=1",
                    ("host", $"{_remoteContainer.Hostname}:{_remoteContainer.GetMappedPublicPort(3306)}"));
            }
            await map.UpdateMapAsync(); Assert.That(map.CanAuthorizeCleanup, Is.True);
        }

        [Test]
        public async Task MalformedRoutingCoordinatesAndUnknownOfflineLocationsNeverPublishPartialMap() {
            var map = new RDBMap(_config); var previous = map.GetRegionByUUID(_localId);
            await Execute(_core,"UPDATE RegionRdbMapping SET rdb_host_id=999 WHERE region_id=@id",("id",_remoteId.ToString()));
            await Assert.ThrowsAsync<DatabaseException>(async () => await map.UpdateMapAsync());
            Assert.That(map.GetRegionByUUID(_localId), Is.SameAs(previous));
            await Execute(_core,"UPDATE RegionRdbMapping SET rdb_host_id=1 WHERE region_id=@id; UPDATE regions SET locY=NULL WHERE uuid=@id",("id",_remoteId.ToString()));
            await Assert.ThrowsAsync<DatabaseException>(async () => await map.UpdateMapAsync());
            Assert.That(map.GetRegionCount(), Is.EqualTo(3));
            File.Delete(Path.Combine(_output.FullName,"by_uuid",_offlineId.ToString()));
            await Execute(_core,"UPDATE regions SET locY=1000 WHERE uuid=@id",("id",_remoteId.ToString()));
            var coldMap = new RDBMap(_config); Assert.That(coldMap.GetRegionCount(), Is.EqualTo(3));
            Assert.That(coldMap.GetRegionByUUID(_offlineId).Location, Is.Null);
            Assert.That(coldMap.CanAuthorizeCleanup, Is.False);
        }

        private async Task SeedTerrain(string route, Guid id, byte[] bytes) {
            await Execute(route,@"INSERT INTO regionsettings(regionUUID,terrain_texture_1,terrain_texture_2,terrain_texture_3,terrain_texture_4,
                elevation_1_nw,elevation_2_nw,elevation_1_ne,elevation_2_ne,elevation_1_sw,elevation_2_sw,elevation_1_se,elevation_2_se,water_height)
                VALUES(@id,@texture,@texture,@texture,@texture,20,80,30,90,10,70,40,100,5);
                INSERT INTO terrain(RegionUUID,Revision,Heightfield) VALUES(@id,1,@bytes)",
                ("id",id.ToString()),("texture",Guid.Empty.ToString()),("bytes",bytes));
        }

        [Test]
        public async Task TerrainReadsAsymmetricLegacyHeightfieldFromBothRoutesAndRejectsTruncation() {
            byte[] bytes = File.ReadAllBytes(UnitTests.Rendering.Fixtures.Input("terrain.f64le"));
            await SeedTerrain(_local,_localId,bytes); await SeedTerrain(_remote,_remoteId,bytes);
            var map = new RDBMap(_config);
            foreach (Guid id in new[] { _localId,_remoteId }) {
                var terrain = await map.GetRegionByUUID(id).GetTerrainAsync();
                Assert.That(terrain.GetBlendedHeight(0,0), Is.EqualTo(10));
                Assert.That(terrain.GetBlendedHeight(255,255), Is.EqualTo(169.375));
                Assert.That(terrain.GetBlendedHeight(31.25,73.5), Is.EqualTo(34.8125));
                Assert.That(terrain.GetBlendedHeight(255,73.5), Is.EqualTo(146.6875));
                Assert.That(terrain.GetBlendedHeight(31.25,255), Is.EqualTo(57.5));
                Assert.That(terrain.ElevationNELow, Is.EqualTo(30)); Assert.That(terrain.WaterHeight, Is.EqualTo(5));
            }
            await Execute(_local,"UPDATE terrain SET Heightfield=@bytes",("bytes",bytes[..^1]));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await map.GetRegionByUUID(_localId).GetTerrainAsync());
            Assert.That(map.CanAuthorizeCleanup, Is.False);
        }

        private async Task AddPrim(Guid id, Guid group, int link, double scale, int flags=0,int pcode=9,double altitude=30, bool child=false, byte[] texture=null) {
            await Execute(_local,@"INSERT INTO prims(UUID,SceneGroupID,RegionUUID,Name,LinkNumber,ObjectFlags,PositionX,PositionY,PositionZ,
                GroupPositionX,GroupPositionY,GroupPositionZ,RotationX,RotationY,RotationZ,RotationW)
                VALUES(@id,@group,@region,'synthetic',@link,@flags,@x,@y,@z,100,120,@altitude,0,0,@rz,@rw);
                INSERT INTO primshapes(UUID,ScaleX,ScaleY,ScaleZ,PCode,State,Texture,
                PathCurve,PathBegin,PathEnd,PathScaleX,PathScaleY,PathShearX,PathShearY,PathSkew,PathRadiusOffset,
                PathRevolutions,PathTaperX,PathTaperY,PathTwist,PathTwistBegin,ProfileCurve,ProfileBegin,ProfileEnd,ProfileHollow)
                VALUES(@id,@scale,@scale,@scale,@pcode,0,@texture,16,0,0,100,100,0,0,0,0,0,0,0,0,0,1,0,0,0)",
                ("id",id.ToString()),("group",group.ToString()),("region",_localId.ToString()),("link",link),("flags",flags),
                ("x",child?8:0),("y",child?2:0),("z",child?4:0),("altitude",altitude),("scale",scale),("pcode",pcode),
                ("rz",Math.Sin(child?Math.PI/8:Math.PI/4)),("rw",Math.Cos(child?Math.PI/8:Math.PI/4)),
                ("texture",texture ?? File.ReadAllBytes(Fixture("texture-entry-v1.bin"))));
        }

        [Test]
        public async Task MovingPrimsAreExcludedByTheirRealFlagsAndPermissionFlagsAreNot() {
            // ADR 0038: Physics, Temporary and TemporaryOnRez keep a prim (or a child of such a root) off the map; ObjectGroupOwned (0x40000) and
            // ObjectTransfer (0x20000), which the query used to test by mistake, do not.
            Assert.That(Prim.Query, Does.Contain(Prim.MovingPrimFlags.ToString()));
            Assert.That(Prim.MovingPrimFlags, Is.EqualTo(0x1 | 0x20000000 | 0x40000000));
            Guid owned = Guid.NewGuid(), transfer = Guid.NewGuid(), plain = Guid.NewGuid(), physical = Guid.NewGuid(), physicalChild = Guid.NewGuid(), temporary = Guid.NewGuid();
            await AddPrim(owned, owned, 1, 2, 0x40000); await AddPrim(transfer, transfer, 1, 2, 0x20000); await AddPrim(plain, plain, 1, 2, 0x400 | 0x40);
            await AddPrim(physical, physical, 1, 2, 0x1); await AddPrim(physicalChild, physical, 2, 2, 0, child: true);
            await AddPrim(temporary, temporary, 1, 2, 0x20000000 | 0x4);
            var prims = await new RDBMap(_config).GetRegionByUUID(_localId).GetPrimsAsync();
            Assert.That(prims.Select(p => p.Id), Is.EquivalentTo(new[] { owned, transfer, plain }));
        }

        [Test]
        public async Task PrimsAreKeptWhenTheirLargestAxisExceedsOneMetreSoPlatesAndPolesShow() {
            // ADR 0044: the geometry query keeps GREATEST(ScaleX, ScaleY, ScaleZ) > 1.0, no longer requiring every axis above 1. Large flat
            // plates and tall thin poles are drawn; only a prim no larger than 1 m on every axis, or one without a texture entry, is dropped.
            var cases = new (string Name, string Axes, bool Kept)[] {
                ("plate 10 x 10 x 0.1", "ScaleX=10,ScaleY=10,ScaleZ=0.1", true),
                ("pole 0.1 x 0.1 x 5", "ScaleX=0.1,ScaleY=0.1,ScaleZ=5", true),
                ("wall 0.1 x 8 x 3", "ScaleX=0.1,ScaleY=8,ScaleZ=3", true),
                ("plank 1 x 1 x 1.01", "ScaleX=1,ScaleY=1,ScaleZ=1.01", true),
                ("cube 2 x 2 x 2", "ScaleX=2,ScaleY=2,ScaleZ=2", true),
                ("cube 1 x 1 x 1", "ScaleX=1,ScaleY=1,ScaleZ=1", false),
                ("pebble 0.5 x 1 x 0.3", "ScaleX=0.5,ScaleY=1,ScaleZ=0.3", false),
                ("zero thickness 0 x 0 x 0", "ScaleX=0,ScaleY=0,ScaleZ=0", false),
            };
            var ids = new Dictionary<Guid, (string Name, bool Kept)>();
            foreach (var (name, axes, kept) in cases) {
                Guid id = Guid.NewGuid(); ids[id] = (name, kept);
                await AddPrim(id, id, 1, 2);
                await Execute(_local, "UPDATE primshapes SET " + axes + " WHERE UUID=@id", ("id", id.ToString()));
            }
            Guid noTexture = Guid.NewGuid(); await AddPrim(noTexture, noTexture, 1, 10, texture: Array.Empty<byte>());
            var read = (await new RDBMap(_config).GetRegionByUUID(_localId).GetPrimsAsync()).Select(p => p.Id).ToHashSet();
            foreach (var (id, (name, kept)) in ids) Assert.That(read.Contains(id), Is.EqualTo(kept), name);
            Assert.That(read, Does.Not.Contain(noTexture), "the nonempty-texture test is unchanged");
            Assert.That(Prim.Query, Does.Contain("GREATEST(ps.ScaleX,ps.ScaleY,ps.ScaleZ) > 1.0").And.Not.Contain("ps.ScaleX > 1.0"));
        }

        [Test]
        public async Task PrimFiltersPreserveChildOfFilteredRootAndLegacyTextureOverrides() {
            Guid root=Guid.NewGuid(), child=Guid.NewGuid();
            await AddPrim(root,root,1,0.5); await AddPrim(child,root,2,4,child:true);
            foreach (var filter in new[] { (0x1,9,2d,30d),(0x20000000,9,2d,30d),(0x40000000,9,2d,30d),(0x60000001,9,2d,30d),(0,9,1d,30d),(0,9,2d,766d) }) {
                Guid id=Guid.NewGuid(); await AddPrim(id,id,1,filter.Item3,filter.Item1,filter.Item2,filter.Item4);
            }
            // ADR 0044: one axis at 1 m no longer drops a prim whose largest axis is bigger; the next test covers it. A prim that is 1 m or less on
            // every axis is still dropped, whichever axis is the largest.
            foreach (string axes in new[] { "ScaleX=1,ScaleY=1,ScaleZ=1", "ScaleX=1,ScaleY=0.2,ScaleZ=0.05", "ScaleX=0.05,ScaleY=0.05,ScaleZ=1" }) {
                Guid small=Guid.NewGuid(); await AddPrim(small,small,1,2);
                await Execute(_local,"UPDATE primshapes SET " + axes + " WHERE UUID=@id",("id",small.ToString()));
            }
            Guid empty=Guid.NewGuid(); await AddPrim(empty,empty,1,2,texture:Array.Empty<byte>());
            var map=new RDBMap(_config); var prims=await map.GetRegionByUUID(_localId).GetPrimsAsync();
            Assert.That(prims.Count,Is.EqualTo(1)); var prim=prims[0]; Assert.That(prim.Id,Is.EqualTo(child));
            var position=prim.ComputeWorldPosition().Value; var rotation=prim.ComputeWorldRotation().Value;
            Assert.That(position.X,Is.EqualTo(98).Within(0.0001)); Assert.That(position.Y,Is.EqualTo(128).Within(0.0001));
            Assert.That(position.Z,Is.EqualTo(34).Within(0.0001)); Assert.That(rotation.Z,Is.EqualTo(0.9238795325).Within(0.0001));
            var entry=new Primitive.TextureEntry(prim.Texture,0,prim.Texture.Length);
            Assert.That(entry.DefaultTexture.TextureID.Guid,Is.EqualTo(Guid.Parse("11111111-2222-3333-4444-555555555555")));
            Assert.That(entry.GetFace(2).TextureID.Guid,Is.EqualTo(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")));
            Assert.That(entry.DefaultTexture.RGBA.G,Is.EqualTo(0.5f).Within(1f/255));
            Assert.That(entry.GetFace(2).RGBA.A,Is.EqualTo(0.5f).Within(1f/255));
        }

        [Test]
        public async Task DatabaseBackedTerrainAndRotatedChildRenderAndRetainLastGoodOnBadData() {
            await SeedTerrain(_local,_localId,File.ReadAllBytes(UnitTests.Rendering.Fixtures.Input("terrain.f64le")));
            Guid root=Guid.NewGuid(); await AddPrim(root,root,1,0.5); await AddPrim(Guid.NewGuid(),root,2,4,child:true);
            var map=new RDBMap(_config); var region=map.GetRegionByUUID(_localId);
            await using var cache=new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
            var renderer=new OBBRenderer(_config,cache);
            using var bitmap=new DirectBitmap(256,256);
            await renderer.RenderTileFromAsync(region,bitmap);
            using var terrainOnly=new DirectBitmap(256,256);
            await renderer.RenderAsync(await region.GetTerrainAsync(),region.Location.Value,Array.Empty<Prim>(),terrainOnly);
            Assert.That(bitmap.Bitmap.GetPixel(98,128),Is.EqualTo(terrainOnly.Bitmap.GetPixel(98,128)), "Unknown texture visibility cannot authorize an opaque prim.");
            var writer=new TileImageWriter(_config); writer.WriteTile(1000,1000,1,_localId,bitmap.Bitmap);
            string output=Path.Combine(_output.FullName,"map-1-1000-1000-objects.png"); byte[] previous=File.ReadAllBytes(output);
            await Execute(_local,"UPDATE terrain SET Heightfield=@bad",("bad",new byte[] {1,2,3}));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await renderer.RenderTileFromAsync(region,bitmap));
            Assert.That(File.ReadAllBytes(output),Is.EqualTo(previous));
            Assert.That(map.CanAuthorizeCleanup,Is.False);
        }

        [Test]
        public async Task MissingSettingsRootOrNullPrimDataFailsWithoutAuthorizingCleanup() {
            var map=new RDBMap(_config);
            await Assert.ThrowsAsync<DatabaseException>(async()=>await map.GetRegionByUUID(_localId).GetTerrainAsync());
            Assert.That(map.CanAuthorizeCleanup,Is.False);
            Guid child=Guid.NewGuid(); await AddPrim(child,Guid.NewGuid(),2,4,child:true);
            await Assert.ThrowsAsync<DatabaseException>(async()=>await map.GetRegionByUUID(_localId).GetPrimsAsync());
        }

        [Test]
        public async Task QueryCancellationReconnectAndErrorMessagesAreSafe() {
            await using(var connection=await DBHelpers.OpenAsync(_core,CancellationToken.None)) {
                await using var command=DBHelpers.Command(connection,"SELECT SLEEP(10),1",15);
                using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await Assert.CatchAsync<OperationCanceledException>(async()=>await DBHelpers.ScalarAsync(command,cancel.Token));
            }
            var bad=new MySqlConnectionStringBuilder(_core) { Password="secret-should-not-appear" };
            var error=await Assert.ThrowsAsync<DatabaseException>(async()=>await DBHelpers.OpenAsync(bad.ConnectionString,CancellationToken.None));
            Assert.That(error.ToString(),Does.Not.Contain("secret-should-not-appear").And.Not.Contain("Password="));
            var map=new RDBMap(_config); Assert.That(map.GetRegionCount(),Is.EqualTo(3));
        }
    }

    [TestFixture]
    public class TerrainBoundaryTests {
        [Test]
        public void MalformedAndNonfiniteHeightfieldsNeverReplaceExistingPixels() {
            var terrain=UnitTests.Rendering.Fixtures.Terrain();
            byte[] bytes=File.ReadAllBytes(UnitTests.Rendering.Fixtures.Input("terrain.f64le"));
            terrain.ReadHeightfield(bytes);
            Assert.Throws<InvalidDataException>(()=>terrain.ReadHeightfield(bytes[..^1]));
            Assert.That(terrain.GetBlendedHeight(10,20),Is.EqualTo(17.5));
            BitConverter.GetBytes(double.NaN).CopyTo(bytes,0);
            Assert.Throws<InvalidDataException>(()=>terrain.ReadHeightfield(bytes));
            Assert.That(terrain.GetBlendedHeight(10,20),Is.EqualTo(17.5));
            Assert.Throws<ArgumentOutOfRangeException>(()=>terrain.GetBlendedHeight(255.1,0));
            Assert.Throws<ArgumentOutOfRangeException>(()=>terrain.GetBlendedHeight(-0.1,0));
            Assert.Throws<ArgumentOutOfRangeException>(()=>terrain.GetBlendedHeight(double.NaN,0));
        }
    }
}
