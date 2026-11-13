# Legacy checkout inventory

Source inspected at `bd516e937fbde82e9297f1774b797891a9af462a` on 2026-11-13.
Generated from tracked project/package declarations; references do not prove use.
All six projects target .NET Framework v4.7 and share legacy output under `bin/`.
No operator configuration values or local outputs were read into this inventory.

## Source/Anaximander/Anaximander.csproj

Assembly/output: Anaximander / Exe.

Compile (15):

- `Program.cs`
- `Properties\AssemblyInfo.cs`
- `Texture\DirectBitmap.cs`
- `Texture\Texture.cs`
- `FileIO\TileImageWriter.cs`
- `Constants.cs`
- `TileZooming\SuperTileGenerator.cs`
- `TileZooming\TileTreeNode.cs`
- `Renderers\OBBRenderer\OBBRenderer.cs`
- `Renderers\IRegionRenderer.cs`
- `Renderers\TileGenerator.cs`
- `Renderers\FlatRenderer\FlatTileRenderer.cs`
- `Renderers\TerrainUtil.cs`
- `Texture\HSV.cs`
- `MathUtilities.cs`

ProjectReference (3):

- `..\log4net.RollbarNET\log4net.RollbarNET.csproj`
- `..\DataReader\DataReader.csproj`
- `..\RestApi\RestApi.csproj`

Reference (36):

- `System`
- `System.Xml`
- `System.Drawing`
- `System.Core`
- `mscorlib`
- `System.Configuration`
- `System.Runtime.Serialization`
- `System.ServiceModel`
- `Chattel` → `..\packages\Chattel.2.1.0.101\lib\net461\Chattel.dll`
- `Chattel-AssetTools` → `..\packages\Chattel-AssetTools.2.1.0.101\lib\net461\Chattel-AssetTools.dll`
- `CSJ2K` → `..\packages\CSJ2K.2.0.0.1\lib\net40-client\CSJ2K.dll`
- `Flurl.Http` → `..\packages\Flurl.Http.Signed.0.7.0\lib\net45\Flurl.Http.dll`
- `Flurl` → `..\packages\Flurl.Signed.2.3.0\lib\netstandard1.4\Flurl.dll`
- `InWorldz.Whip.Client` → `..\packages\InWorldz.Whip.Client.1.1.0.6\lib\net461\InWorldz.Whip.Client.dll`
- `System.IO` → `..\packages\System.IO.4.3.0\lib\net462\System.IO.dll`
- `System.Runtime` → `..\packages\System.Runtime.4.3.0\lib\net462\System.Runtime.dll`
- `System.ComponentModel.Composition`
- `LibreMetaverse` → `..\packages\LibreMetaverse.1.2.5.188\lib\net461\LibreMetaverse.dll`
- `LibreMetaverse.StructuredData` → `..\packages\LibreMetaverse.StructuredData.1.2.5.188\lib\net461\LibreMetaverse.StructuredData.dll`
- `LibreMetaverse.Types` → `..\packages\LibreMetaverse.Types.1.2.5.188\lib\net461\LibreMetaverse.Types.dll`
- `log4net` → `..\packages\log4net.2.0.8\lib\net45-full\log4net.dll`
- `Marvin.JsonPatch` → `..\packages\Marvin.JsonPatch.Signed.0.7.0\lib\portable-net40+win+wpa81\Marvin.JsonPatch.dll`
- `Nancy` → `..\packages\Nancy.1.4.4\lib\net40\Nancy.dll`
- `Newtonsoft.Json` → `..\packages\Newtonsoft.Json.9.0.1\lib\net45\Newtonsoft.Json.dll`
- `openstacknet` → `..\packages\openstack.net.1.7.7\lib\net45\openstacknet.dll`
- `protobuf-net` → `..\packages\protobuf-net.2.3.7\lib\net40\protobuf-net.dll`
- `System.Linq` → `..\packages\System.Linq.4.3.0\lib\net463\System.Linq.dll`
- `System.Net.Http` → `..\packages\System.Net.Http.4.3.3\lib\net46\System.Net.Http.dll`
- `System.Reflection.TypeExtensions` → `..\packages\System.Reflection.TypeExtensions.4.4.0\lib\net461\System.Reflection.TypeExtensions.dll`
- `System.Security.Cryptography.Encoding` → `..\packages\System.Security.Cryptography.Encoding.4.3.0\lib\net46\System.Security.Cryptography.Encoding.dll`
- `System.Security.Cryptography.Primitives` → `..\packages\System.Security.Cryptography.Primitives.4.3.0\lib\net46\System.Security.Cryptography.Primitives.dll`
- `Nini` → `..\packages\Trove.Nini.1.1.0.0\lib\net20\Nini.dll`
- `XmlRpcCs` → `..\packages\XmlRpcCs.2.1.1.2\lib\net461\XmlRpcCs.dll`
- `zlib.net` → `..\packages\zlib.net-mutliplatform.1.0.4\lib\net47\zlib.net.dll`
- `System.Security.Cryptography.Algorithms` → `..\packages\System.Security.Cryptography.Algorithms.4.3.1\lib\net463\System.Security.Cryptography.Algorithms.dll`
- `System.Security.Cryptography.X509Certificates` → `..\packages\System.Security.Cryptography.X509Certificates.4.3.2\lib\net461\System.Security.Cryptography.X509Certificates.dll`

Content (0):


None (4):

- `packages.config`
- `app.config`
- `Anaximander.ini`
- `Anaximander.sample.ini`

Package manifest (includes transitive/possibly unused packages):

- `Chattel` 2.1.0.101
- `Chattel-AssetTools` 2.1.0.101
- `CSJ2K` 2.0.0.1
- `Flurl.Http.Signed` 0.7.0
- `Flurl.Signed` 2.3.0
- `InWorldz.Whip.Client` 1.1.0.6
- `LibreMetaverse` 1.2.5.188
- `LibreMetaverse.StructuredData` 1.2.5.188
- `LibreMetaverse.Types` 1.2.5.188
- `log4net` 2.0.10
- `Marvin.JsonPatch.Signed` 0.7.0
- `Nancy` 1.4.4
- `Newtonsoft.Json` 9.0.1
- `openstack.net` 1.7.7
- `protobuf-net` 2.3.7
- `System.Globalization` 4.3.0
- `System.IO` 4.3.0
- `System.Linq` 4.3.0
- `System.Net.Http` 4.3.4
- `System.Reflection.TypeExtensions` 4.4.0
- `System.Runtime` 4.3.0
- `System.Security.Cryptography.Algorithms` 4.3.1
- `System.Security.Cryptography.Encoding` 4.3.0
- `System.Security.Cryptography.Primitives` 4.3.0
- `System.Security.Cryptography.X509Certificates` 4.3.2
- `Trove.Nini` 1.1.0.0
- `XmlRpcCs` 2.1.1.2
- `zlib.net` 1.0.4.0
- `zlib.net-mutliplatform` 1.0.4

## Source/DataReader/DataReader.csproj

Assembly/output: DataReader / Library.

Compile (7):

- `Properties\AssemblyInfo.cs`
- `Entities\Region.cs`
- `RDBMap.cs`
- `DBHelpers.cs`
- `Entities\Prim.cs`
- `DatabaseException.cs`
- `Entities\Terrain.cs`

ProjectReference (0):


Reference (20):

- `System`
- `Nini` → `..\packages\Trove.Nini.1.1.0.0\lib\net20\Nini.dll`
- `System.Data`
- `log4net` → `..\packages\log4net.2.0.8\lib\net45-full\log4net.dll`
- `Microsoft.CSharp`
- `System.ComponentModel`
- `System.ComponentModel.DataAnnotations`
- `System.Configuration`
- `System.Configuration.Install`
- `System.Drawing`
- `System.Drawing.Design`
- `System.Management`
- `System.Runtime`
- `System.Transactions`
- `System.Xml`
- `MySql.Data` → `..\packages\MySql.Data.6.10.6\lib\net452\MySql.Data.dll`
- `protobuf-net` → `..\packages\protobuf-net.2.3.7\lib\net40\protobuf-net.dll`
- `System.Runtime.Serialization`
- `System.ServiceModel`
- `LibreMetaverse.Types` → `..\packages\LibreMetaverse.Types.1.2.5.188\lib\net461\LibreMetaverse.Types.dll`

Content (0):


None (13):

- `app.config`
- `packages.config`
- `docs\MySqlTransaction.xml`
- `docs\MySqlParameterCollection.xml`
- `docs\MySqlParameter.xml`
- `docs\MySqlHelper.xml`
- `docs\MySqlException.xml`
- `docs\MySqlDataReader.xml`
- `docs\MySqlDataAdapter.xml`
- `docs\MySqlConnectionStringBuilder.xml`
- `docs\MySqlConnection.xml`
- `docs\MySqlCommandBuilder.xml`
- `docs\MySqlCommand.xml`

Package manifest (includes transitive/possibly unused packages):

- `LibreMetaverse.Types` 1.2.5.188
- `log4net` 2.0.10
- `MySql.Data` 6.10.6
- `protobuf-net` 2.3.7
- `Trove.Nini` 1.1.0.0

## Source/RestApi/RestApi.csproj

Assembly/output: RestApi / Library.

Compile (6):

- `Properties\AssemblyInfo.cs`
- `RestAPI.cs`
- `DataModels\ChangeInfo.cs`
- `DataModels\RulesModel.cs`
- `JsonConvertEnum.cs`
- `RestAPIBootstrapper.cs`

ProjectReference (0):


Reference (6):

- `System`
- `Nini` → `..\packages\Trove.Nini.1.1.0.0\lib\net20\Nini.dll`
- `Nancy.Hosting.Self` → `..\packages\Nancy.Hosting.Self.1.4.1\lib\net40\Nancy.Hosting.Self.dll`
- `Microsoft.CSharp`
- `log4net` → `..\packages\log4net.2.0.8\lib\net45-full\log4net.dll`
- `Nancy` → `..\packages\Nancy.1.4.4\lib\net40\Nancy.dll`

Content (0):


None (1):

- `packages.config`

Package manifest (includes transitive/possibly unused packages):

- `log4net` 2.0.10
- `Nancy` 1.4.4
- `Nancy.Hosting.Self` 1.4.1
- `Trove.Nini` 1.1.0.0

## Source/RollbarCrashReporter/RollbarCrashReporter.csproj

Assembly/output: RollbarCrashReporter / Exe.

Compile (2):

- `Properties\AssemblyInfo.cs`
- `CrashReporter.cs`

ProjectReference (1):

- `..\log4net.RollbarNET\log4net.RollbarNET.csproj`

Reference (2):

- `System`
- `log4net` → `..\packages\log4net.2.0.8\lib\net45-full\log4net.dll`

Content (0):


None (2):

- `app.config`
- `packages.config`

Package manifest (includes transitive/possibly unused packages):

- `log4net` 2.0.10

## Source/UnitTests/IntegrationTests.csproj

Assembly/output: IntegrationTests / Library.

Compile (1):

- `RestAPI\AuthenticationTests.cs`

ProjectReference (2):

- `..\Anaximander\Anaximander.csproj`
- `..\RestApi\RestApi.csproj`

Reference (7):

- `System`
- `System.Web`
- `mscorlib`
- `Nancy` → `..\packages\Nancy.1.4.4\lib\net40\Nancy.dll`
- `nunit.framework` → `..\packages\NUnit.3.9.0\lib\net45\nunit.framework.dll`
- `RestSharp` → `..\packages\RestSharp.106.2.1\lib\net452\RestSharp.dll`
- `System.ValueTuple` → `..\packages\System.ValueTuple.4.4.0\lib\net47\System.ValueTuple.dll`

Content (0):


None (2):

- `app.config`
- `packages.config`

Package manifest (includes transitive/possibly unused packages):

- `Nancy` 1.4.4
- `NUnit` 3.9.0
- `RestSharp` 106.12.0
- `System.ValueTuple` 4.4.0

## Source/log4net.RollbarNET/log4net.RollbarNET.csproj

Assembly/output: log4net.RollbarNET / Library.

Compile (29):

- `Properties\AssemblyInfo.cs`
- `RollbarAppender.cs`
- `RollbarAppenderConfigurator.cs`
- `RollbarNET\Serialization\BodyModel.cs`
- `RollbarNET\Serialization\DataModel.cs`
- `RollbarNET\Serialization\NotifierModel.cs`
- `RollbarNET\Serialization\PayloadModel.cs`
- `RollbarNET\Serialization\PersonModel.cs`
- `RollbarNET\Serialization\RequestModel.cs`
- `RollbarNET\Serialization\ServerModel.cs`
- `RollbarNET\Builders\DataModelBuilder.cs`
- `RollbarNET\Configuration.cs`
- `RollbarNET\Builders\BodyModelBuilder.cs`
- `RollbarNET\Serialization\ExceptionBodyModel.cs`
- `RollbarNET\Serialization\MessageBodyModel.cs`
- `RollbarNET\Serialization\TraceModel.cs`
- `RollbarNET\Serialization\ExceptionModel.cs`
- `RollbarNET\Serialization\FrameModel.cs`
- `RollbarNET\Builders\TraceChainModelBuilder.cs`
- `RollbarNET\Builders\FrameModelBuilder.cs`
- `RollbarNET\Builders\ExceptionModelBuilder.cs`
- `RollbarNET\Result.cs`
- `RollbarNET\RequestCompletedEventArgs.cs`
- `RollbarNET\RequestStartingEventArgs.cs`
- `RollbarNET\Builders\NotifierModelBuilder.cs`
- `RollbarNET\Builders\PersonModelBuilder.cs`
- `RollbarNET\Builders\RequestModelBuilder.cs`
- `RollbarNET\RollbarClient.cs`
- `RollbarNET\IRollbarClient.cs`

ProjectReference (0):


Reference (4):

- `System`
- `System.Configuration`
- `log4net` → `..\packages\log4net.2.0.8\lib\net45-full\log4net.dll`
- `Newtonsoft.Json` → `..\packages\Newtonsoft.Json.9.0.1\lib\net45\Newtonsoft.Json.dll`

Content (0):


None (2):

- `README.md`
- `packages.config`

Package manifest (includes transitive/possibly unused packages):

- `log4net` 2.0.10
- `Newtonsoft.Json` 9.0.1

## Source usage assessment

Anaximander uses Nini CLI/INI, log4net, Chattel/AssetTools and WHIP/Cloud Files;
CSJ2K supplies JPEG 2000, System.Drawing supplies rendering, LibreMetaverse supplies
geometry/texture entries, and RestApi/DataReader supply hosting/persistence.
DataReader uses MySql.Data, Nini, log4net and LibreMetaverse.Types. No terrain
protobuf decode is present: Heightfield is doubles. RestApi uses Nancy self-host,
model binding and primitive enum conversion. Rollbar projects use log4net,
Newtonsoft.Json and a bundled Rollbar client. IntegrationTests uses NUnit and
RestSharp against a fixed-port listener. Manifest-only references are retained
for later dependency pruning; no restored closure is certified here.

## Other tracked content

- `.appveyor.yml`
- `.gitignore`
- `AGENTS.md`
- `LICENSE`
- `README.md`
- `Source/Anaximander.sln`
- `Source/Anaximander/Anaximander.sample.ini`
- `Source/Anaximander/app.config`
- `Source/Anaximander/packages.config`
- `Source/DataReader/app.config`
- `Source/DataReader/packages.config`
- `Source/RestApi/packages.config`
- `Source/RollbarCrashReporter/app.config`
- `Source/RollbarCrashReporter/packages.config`
- `Source/UnitTests/app.config`
- `Source/UnitTests/packages.config`
- `Source/log4net.RollbarNET/README.md`
- `Source/log4net.RollbarNET/packages.config`
