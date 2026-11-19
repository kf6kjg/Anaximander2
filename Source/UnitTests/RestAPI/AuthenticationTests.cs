// AuthenticationTests.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using NUnit.Framework;
using RestApi;

namespace UnitTests {
	[TestFixture]
	public class AuthenticationTests {
		private const string Key = "synthetic-api-key";
		private static readonly Guid Region = Guid.Parse("11111111-2222-3333-4444-555555555555");
		private static HostOptions Options(int capacity=32,long bodyLimit=16384) => new() {
			Domain="127.0.0.1",Port=0,ApiKeys=new[] { Key },UpdateQueueCapacity=capacity,MaxRequestBodyBytes=bodyLimit
		};
		private static Handlers DefaultHandlers() => new() {
			UpdateRegion=(_,_,_)=>Task.CompletedTask,
			GetMapRules=(_,_)=>Task.FromResult(new RulesModel { Info=new GeneralRulesModel {
				PushNotifyUri=new Uri("http://localhost:6473/wherever_I_want_it_to__be"), PushNotifyEvents=new[] { PushNotifyOn.AnyDBUpdate }
			}})
		};
		private static async Task<RestApi.RestAPI> Start(Handlers handlers=null,HostOptions options=null) {
			var host=new RestApi.RestAPI(options??Options(),handlers??DefaultHandlers());
			await host.StartAsync(); return host;
		}
		private static HttpClient Client(RestApi.RestAPI host) => new() { BaseAddress=host.BoundUri,Timeout=TimeSpan.FromSeconds(10) };
		private static async Task<HttpResponseMessage> Post(HttpClient client,string body="{\"changes\":[\"TerrainTexture\"]}",
			string key=Key,string uuid=null,CancellationToken cancellationToken=default) {
			using var request=new HttpRequestMessage(HttpMethod.Post,"updateregion/"+(uuid??Region.ToString())) {
				Content=new StringContent(body,Encoding.UTF8,"application/json")
			};
			if (key!=null) request.Headers.TryAddWithoutValidation("Authorization",key);
			return await client.SendAsync(request,cancellationToken);
		}
		private static async Task Until(Func<bool> condition) {
			using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
			while(!condition()) await Task.Delay(5,deadline.Token);
		}

        [Test]
        public async Task ContainerProbeReturnsExitCodesForReadinessAndConnectionFailure() {
            await using var host = new RestApi.RestAPI(Options(), DefaultHandlers());
            await host.StartAsync(ready: false);
            string target = new Uri(host.BoundUri, "health/ready").ToString();
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync(target), Is.EqualTo(1));
            host.MarkReady();
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync(target), Is.Zero);
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync(new Uri(host.BoundUri, "missing").ToString()), Is.EqualTo(1));
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync("file:///tmp/ignored"), Is.EqualTo(1));
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync("http://secret@localhost/"), Is.EqualTo(1));
            await host.DisposeAsync();
            Assert.That(await Anaximander.ContainerHealthCheck.RunAsync(target), Is.EqualTo(1));
        }

        [Test]
        public async Task HealthDistinguishesInitializationAndDrainWithoutBlockingOnUpdates() {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new RestApi.RestAPI(Options(), new Handlers {
                UpdateRegion = async (_,_,ct) => { entered.SetResult(); await release.Task; }
            });
            await host.StartAsync(ready: false);
            using var client = Client(host);
            async Task Check(string path, HttpStatusCode status) {
                using var response = await client.GetAsync(path);
                Assert.That(response.StatusCode, Is.EqualTo(status));
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.That(json.RootElement.GetProperty("status").GetString(), Is.EqualTo(status == HttpStatusCode.OK ? "Healthy" : "Unhealthy"));
            }
            await Check("health/live", HttpStatusCode.OK);
            await Check("health/ready", HttpStatusCode.ServiceUnavailable);
            await Check("health/startup", HttpStatusCode.ServiceUnavailable);
            using (var denied = await Post(client)) Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            host.MarkReady();
            await Check("health/startup", HttpStatusCode.OK);
            var pending = Post(client);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try {
                await Check("health/ready", HttpStatusCode.OK);
                var draining = host.DisposeAsync().AsTask();
                await Check("health/ready", HttpStatusCode.ServiceUnavailable);
                await Check("health/live", HttpStatusCode.OK);
                await Check("health/startup", HttpStatusCode.OK);
                release.SetResult();
                await draining;
                using var response = await pending;
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            } finally { release.TrySetResult(); }
        }

		[Test]
		public async Task CheckActive() {
			await using var host=await Start(); using var client=Client(host);
			using var response=await client.GetAsync("test");
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));
			Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("OK"));
		}

		[Test]
		public async Task TestGetMapRulesGlobal() {
			Guid? seen=null;
			await using var host=await Start(new Handlers { GetMapRules=(id,ct)=> { seen=id; return DefaultHandlers().GetMapRules(id,ct); } });
			using var client=Client(host); using var response=await client.GetAsync("maprules");
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK)); Assert.That(seen,Is.EqualTo(Guid.Empty));
			using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
			Assert.That(json.RootElement.GetProperty("offRegionPrims").GetString(),Is.EqualTo("All"));
			Assert.That(json.RootElement.GetProperty("objectFlagMask").ValueKind,Is.EqualTo(JsonValueKind.Null));
		}

		[Test]
		public async Task TestGetMapRulesRegionSpecific() {
			Guid? seen=null;
			await using var host=await Start(new Handlers { GetMapRules=(id,ct)=> { seen=id; return DefaultHandlers().GetMapRules(id,ct); } });
			using var client=Client(host); using var response=await client.GetAsync("maprules/"+Region);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK)); Assert.That(seen,Is.EqualTo(Region));
			using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
			var info=json.RootElement.GetProperty("info");
			Assert.That(info.GetProperty("pushNotifyUri").GetString(),Is.EqualTo("http://localhost:6473/wherever_I_want_it_to__be"));
			Assert.That(info.GetProperty("pushNotifyEvents").EnumerateArray().Select(e=>e.GetString()),Is.EqualTo(new[] { "AnyDBUpdate" }));
		}

		[Test]
		public async Task TestUpdateRegionGoodKey() {
			Guid? seen=null; ChangeInfo changes=null;
			await using var host=await Start(new Handlers { UpdateRegion=(id,body,ct)=> { seen=id; changes=body; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(seen,Is.EqualTo(Region));
			Assert.That(changes.Changes,Is.EqualTo(new[] { ChangeCategory.TerrainTexture }));
			Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
		}

		[TestCase("greensleeves")]
		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		[TestCase("Bearer synthetic-api-key")]
		public async Task TestUpdateRegionBadKey(string key) {
			int updates=0;
			await using var host=await Start(new Handlers { UpdateRegion=(_,_,_)=> { ++updates; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client,key:key);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Forbidden)); Assert.That(updates,Is.Zero);
		}

		[Test]
		public void EmptyKeyConfigurationAndUnprovisionedTlsAreRejected() {
			Assert.Throws<ArgumentException>(()=>new RestApi.RestAPI(new HostOptions(),DefaultHandlers()));
			Assert.Throws<ArgumentException>(()=>new RestApi.RestAPI(new HostOptions { ApiKeys=new[] { " " } },DefaultHandlers()));
			Assert.Throws<ArgumentException>(()=>new RestApi.RestAPI(new HostOptions { ApiKeys=new[] {Key},UseSsl=true },DefaultHandlers()));
		}

		[TestCase("not-a-uuid","{\"changes\":[\"Prim\"]}")]
		[TestCase("00000000-0000-0000-0000-000000000000","{\"changes\":[\"Prim\"]}")]
		[TestCase("11111111-2222-3333-4444-555555555555","")]
		[TestCase("11111111-2222-3333-4444-555555555555","{}")]
		[TestCase("11111111-2222-3333-4444-555555555555","null")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":null}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[]}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[\"Unknown\"]}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[1]}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[\"1\"]}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[\"Prim\"],\"extra\":true}")]
		[TestCase("11111111-2222-3333-4444-555555555555","{\"changes\":[\"Prim\"],\"Changes\":[\"1\"]}")]
		public async Task InvalidRequestsNeverScheduleUpdates(string uuid,string body) {
			int updates=0;
			await using var host=await Start(new Handlers { UpdateRegion=(_,_,_)=> { ++updates; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client,body,uuid:uuid);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest)); Assert.That(updates,Is.Zero);
			using var malformed=await client.GetAsync("maprules/not-a-uuid"); Assert.That(malformed.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));
		}

		[Test]
		public async Task OversizedRequestsAreRejected() {
			await using var host=await Start(options:Options(bodyLimit:128)); using var client=Client(host);
			using var response=await Post(client,"{\"changes\":[\"Prim\"],\"padding\":\""+new string('x',1024)+"\"}");
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
		}

		[Test]
		public async Task AllEnumNamesRoundTripWithCamelCaseRules() {
			var seen=new ConcurrentBag<ChangeCategory>();
			var offRegion=OffRegionPrimHandling.OBBCornerInRegion;
			var altitude=AltitudeReference.Water;
			await using var host=await Start(new Handlers {
				UpdateRegion=(_,body,_)=> { foreach(var change in body.Changes) seen.Add(change); return Task.CompletedTask; },
				GetMapRules=(_,_)=>Task.FromResult(new RulesModel {
					Info=new GeneralRulesModel { PushNotifyEvents=Enum.GetValues<PushNotifyOn>(),PushNotifyUri=new Uri("http://localhost/") },
					OffRegionPrims=offRegion,PartAltitudeReference=altitude,PCodesToIgnore=new uint[] {95}
				})
			});
			using var client=Client(host);
			foreach(string change in Enum.GetNames<ChangeCategory>()) {
				using var response=await Post(client,"{\"changes\":[\""+change+"\"]}"); Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent));
			}
			Assert.That(seen.OrderBy(c=>c),Is.EqualTo(Enum.GetValues<ChangeCategory>()));
			foreach(var off in Enum.GetValues<OffRegionPrimHandling>())
			foreach(var reference in Enum.GetValues<AltitudeReference>()) {
				offRegion=off; altitude=reference;
				using var response=await client.GetAsync("maprules");
				using var body=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
				Assert.That(body.RootElement.GetProperty("offRegionPrims").GetString(),Is.EqualTo(off.ToString()));
				Assert.That(body.RootElement.GetProperty("partAltitudeReference").GetString(),Is.EqualTo(reference.ToString()));
			}
			offRegion=OffRegionPrimHandling.OBBCornerInRegion; altitude=AltitudeReference.Water;
			using var rules=await client.GetAsync("maprules"); using var json=JsonDocument.Parse(await rules.Content.ReadAsStringAsync());
			Assert.That(json.RootElement.GetProperty("offRegionPrims").GetString(),Is.EqualTo("OBBCornerInRegion"));
			Assert.That(json.RootElement.GetProperty("partAltitudeReference").GetString(),Is.EqualTo("Water"));
			Assert.That(json.RootElement.GetProperty("pCodesToIgnore")[0].GetUInt32(),Is.EqualTo(95));
			Assert.That(json.RootElement.GetProperty("info").GetProperty("pushNotifyEvents").EnumerateArray().Select(x=>x.GetString()),Is.EqualTo(Enum.GetNames<PushNotifyOn>()));
		}

		[Test]
		public async Task ExplicitTlsCertificateWorksWithoutGlobalCertificateBypass() {
			var folder=Directory.CreateTempSubdirectory("anax-tls-");
			try {
				using var rsa=RSA.Create(2048);
				var request=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
				using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
				string path=Path.Combine(folder.FullName,"server.pfx"); File.WriteAllBytes(path,certificate.Export(X509ContentType.Pfx,"fixture-only"));
				await using var host=await Start(options:new HostOptions { Domain="localhost",ListenAddress="127.0.0.1",Port=0,UseSsl=true,
					ApiKeys=new[] {Key},CertificatePath=path,CertificatePassword="fixture-only" });
				using var handler=new HttpClientHandler { ServerCertificateCustomValidationCallback=(_,received,_,_)=>received?.Thumbprint==certificate.Thumbprint };
				using var client=new HttpClient(handler) { BaseAddress=host.BoundUri };
				using var response=await client.GetAsync("test"); Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));
				Assert.That(host.AdvertisedUri.Scheme,Is.EqualTo("https"));
			}
			finally { folder.Delete(true); }
		}

		[Test]
		public async Task ShutdownDrainsEvenAClientDisconnectedCallbackBeforeReleasingOwnership() {
			var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int writes=0;
			var host=await Start(new Handlers { UpdateRegion=async (_,_,_)=> { entered.SetResult(); await release.Task; ++writes; } });
			using var client=Client(host); using var cancellation=new CancellationTokenSource();
			try {
				var request=Post(client,cancellationToken:cancellation.Token); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
				cancellation.Cancel(); await Assert.CatchAsync<OperationCanceledException>(async()=>await request);
				var stopping=host.DisposeAsync().AsTask();
				await Task.Delay(50); Assert.That(stopping.IsCompleted,Is.False); Assert.That(writes,Is.Zero);
				release.SetResult(); await stopping.WaitAsync(TimeSpan.FromSeconds(5)); Assert.That(writes,Is.EqualTo(1));
			}
			finally { release.TrySetResult(); await host.DisposeAsync(); }
		}

		[Test]
		public async Task CallbackExceptionsAreSanitizedAndMissingHandlersReturn502() {
			const string secret="exception detail must not escape";
			await using(var host=await Start(new Handlers {
				UpdateRegion=(_,_,_)=>Task.FromException(new InvalidOperationException(secret)),
				GetMapRules=(_,_)=>Task.FromException<RulesModel>(new InvalidOperationException(secret))
			})) {
				using var client=Client(host); using var update=await Post(client); using var rules=await client.GetAsync("maprules");
				Assert.That(update.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError)); Assert.That(rules.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));
				Assert.That(await update.Content.ReadAsStringAsync(),Does.Not.Contain(secret));
				Assert.That(await rules.Content.ReadAsStringAsync(),Does.Not.Contain(secret));
			}
			await using(var host=await Start(new Handlers())) {
				using var client=Client(host); using var update=await Post(client); using var rules=await client.GetAsync("maprules");
				Assert.That(update.StatusCode,Is.EqualTo(HttpStatusCode.BadGateway)); Assert.That(rules.StatusCode,Is.EqualTo(HttpStatusCode.BadGateway));
			}
		}

		[Test]
		public async Task QueueOverloadReturns429AndSuccessfulRequestsAwaitCompletion() {
			var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int completed=0;
			await using var host=await Start(new Handlers { UpdateRegion=async (_,_,ct)=> { entered.TrySetResult(); await release.Task.WaitAsync(ct); Interlocked.Increment(ref completed); } },Options(capacity:1));
			using var client=Client(host);
			var first=Post(client); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var second=Post(client); await Until(()=>host.PendingUpdates==1);
			using var overloaded=await Post(client);
			Assert.That(overloaded.StatusCode,Is.EqualTo(HttpStatusCode.TooManyRequests)); Assert.That(overloaded.Headers.RetryAfter.Delta,Is.EqualTo(TimeSpan.FromSeconds(1)));
			Assert.That(first.IsCompleted,Is.False); Assert.That(second.IsCompleted,Is.False); Assert.That(completed,Is.Zero);
			release.SetResult();
			using var one=await first; using var two=await second;
			Assert.That(one.StatusCode,Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(two.StatusCode,Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(completed,Is.EqualTo(2));
		}

		[Test]
		public async Task SimultaneousUpdatesNeverOverlapAndEveryAcceptedChangeCompletes() {
			int active=0,maximum=0,completed=0;
			await using var host=await Start(new Handlers { UpdateRegion=async (_,_,ct)=> {
				int count=Interlocked.Increment(ref active); maximum=Math.Max(maximum,count);
				try { await Task.Delay(10,ct); Interlocked.Increment(ref completed); }
				finally { Interlocked.Decrement(ref active); }
			} });
			using var client=Client(host);
			var results=await Task.WhenAll(Enumerable.Range(0,20).Select(_=>Post(client)));
			try { Assert.That(results.All(r=>r.StatusCode==HttpStatusCode.NoContent),Is.True); }
			finally { foreach(var result in results) result.Dispose(); }
			Assert.That(maximum,Is.EqualTo(1)); Assert.That(completed,Is.EqualTo(20));
		}

		[Test]
		public async Task EnvironmentChangeIsAcceptedAndDeliveredToTheUpdateCallback() {
			Guid? seen=null; ChangeInfo changes=null;
			await using var host=await Start(new Handlers { UpdateRegion=(id,body,_)=> { seen=id; changes=body; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client,"{\"changes\":[\"Environment\"]}");
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(seen,Is.EqualTo(Region));
			Assert.That(changes.Changes,Is.EqualTo(new[] { ChangeCategory.Environment }));
			Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
		}

		[TestCase("greensleeves")]
		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		[TestCase("Bearer synthetic-api-key")]
		public async Task EnvironmentChangeRequiresTheApiKey(string key) {
			int updates=0;
			await using var host=await Start(new Handlers { UpdateRegion=(_,_,_)=> { ++updates; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client,"{\"changes\":[\"Environment\"]}",key:key);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Forbidden)); Assert.That(updates,Is.Zero);
		}

		[TestCase("{\"changes\":[\"environment\"]}")]
		[TestCase("{\"changes\":[\"ENVIRONMENT\"]}")]
		[TestCase("{\"changes\":[\" Environment\"]}")]
		[TestCase("{\"changes\":[\"Environment \"]}")]
		[TestCase("{\"changes\":[\"Environments\"]}")]
		[TestCase("{\"changes\":[\"EnvironmentUpdate\"]}")]
		[TestCase("{\"changes\":[\"Environment\",\"Weather\"]}")]
		[TestCase("{\"changes\":[5]}")]
		[TestCase("{\"changes\":[6]}")]
		[TestCase("{\"changes\":[\"6\"]}")]
		public async Task UnknownOrMisspelledEnvironmentNamesReturn400WithoutScheduling(string body) {
			int updates=0;
			await using var host=await Start(new Handlers { UpdateRegion=(_,_,_)=> { ++updates; return Task.CompletedTask; } });
			using var client=Client(host); using var response=await Post(client,body);
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest)); Assert.That(updates,Is.Zero);
		}

		[Test]
		public async Task PublishedRulesAdvertiseEnvironmentUpdateOnGlobalAndRegionRoutes() {
			Guid? seen=null;
			await using var host=await Start(new Handlers { GetMapRules=(id,_)=> { seen=id; return Task.FromResult(Anaximander.Application.BuildMapRules(new Uri("http://localhost:6473/"))); } });
			using var client=Client(host);
			foreach(string route in new[] { "maprules","maprules/"+Region }) {
				using var response=await client.GetAsync(route); Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));
				using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
				var events=json.RootElement.GetProperty("info").GetProperty("pushNotifyEvents").EnumerateArray().Select(e=>e.GetString()).ToArray();
				Assert.That(events,Does.Contain("EnvironmentUpdate"));
				Assert.That(events,Does.Contain("ValidatedPrimDBUpdate")); Assert.That(events,Does.Contain("TerrainUpdate"));
				Assert.That(events,Is.Unique);
				Assert.That(events.All(e=>Enum.TryParse<PushNotifyOn>(e,out _)),Is.True);
			}
			Assert.That(seen,Is.EqualTo(Region));
		}

		[Test]
		public async Task EnvironmentChangesAreFilteredToDistinctCategoriesInRequestOrder() {
			ChangeInfo changes=null;
			await using var host=await Start(new Handlers { UpdateRegion=(_,body,_)=> { changes=body; return Task.CompletedTask; } });
			using var client=Client(host);
			using var response=await Post(client,"{\"changes\":[\"Environment\",\"Prim\",\"Environment\",\"TerrainTexture\",\"Prim\"]}");
			Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent));
			Assert.That(changes.Changes,Is.EqualTo(new[] { ChangeCategory.Environment,ChangeCategory.Prim,ChangeCategory.TerrainTexture }));
			using var many=await Post(client,"{\"changes\":["+string.Join(",",Enumerable.Repeat("\"Environment\"",64))+"]}");
			Assert.That(many.StatusCode,Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(changes.Changes,Is.EqualTo(new[] { ChangeCategory.Environment }));
			using var tooMany=await Post(client,"{\"changes\":["+string.Join(",",Enumerable.Repeat("\"Environment\"",65))+"]}");
			Assert.That(tooMany.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));
		}

		[Test]
		public async Task EnvironmentUpdatesShareTheSerialBoundedQueueWithOtherCategories() {
			int active=0,maximum=0; var order=new System.Collections.Generic.List<ChangeCategory>();
			var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			await using var host=await Start(new Handlers { UpdateRegion=async (_,body,ct)=> {
				int count=Interlocked.Increment(ref active); maximum=Math.Max(maximum,count);
				try { lock(order) order.Add(body.Changes[0]); entered.TrySetResult(); await release.Task.WaitAsync(ct); }
				finally { Interlocked.Decrement(ref active); }
			} },Options(capacity:2));
			using var client=Client(host);
			var first=Post(client,"{\"changes\":[\"Environment\"]}"); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var second=Post(client,"{\"changes\":[\"Prim\"]}"); await Until(()=>host.PendingUpdates==1);
			var third=Post(client,"{\"changes\":[\"Environment\"]}"); await Until(()=>host.PendingUpdates==2);
			using var overloaded=await Post(client,"{\"changes\":[\"Environment\"]}");
			Assert.That(overloaded.StatusCode,Is.EqualTo(HttpStatusCode.TooManyRequests)); Assert.That(overloaded.Headers.RetryAfter.Delta,Is.EqualTo(TimeSpan.FromSeconds(1)));
			Assert.That(first.IsCompleted,Is.False); Assert.That(order,Is.EqualTo(new[] { ChangeCategory.Environment }));
			release.SetResult();
			using var one=await first; using var two=await second; using var three=await third;
			Assert.That(new[] { one.StatusCode,two.StatusCode,three.StatusCode },Is.All.EqualTo(HttpStatusCode.NoContent));
			Assert.That(maximum,Is.EqualTo(1));
			Assert.That(order,Is.EqualTo(new[] { ChangeCategory.Environment,ChangeCategory.Prim,ChangeCategory.Environment }));
		}

		[Test]
		public async Task ClientCancellationCancelsActiveWorkWithoutPoisoningNextRequest() {
			var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var cancelled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int count=0;
			await using var host=await Start(new Handlers { UpdateRegion=async (_,_,ct)=> {
				if(Interlocked.Increment(ref count)==1) { entered.SetResult(); try { await Task.Delay(Timeout.Infinite,ct); } finally { cancelled.SetResult(); } }
			} });
			using var client=Client(host); using var cancellation=new CancellationTokenSource();
			var request=Post(client,cancellationToken:cancellation.Token); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
			await Assert.CatchAsync<OperationCanceledException>(async()=>await request); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
			using var next=await Post(client); Assert.That(next.StatusCode,Is.EqualTo(HttpStatusCode.NoContent));
		}

		[Test]
		public async Task ShutdownCancelsQueuedAndActiveUpdatesAndReleasesListener() {
			var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int active=0;
			var host=await Start(new Handlers { UpdateRegion=async (_,_,ct)=> {
				Interlocked.Increment(ref active); entered.TrySetResult();
				try { await Task.Delay(Timeout.Infinite,ct); } finally { Interlocked.Decrement(ref active); }
			} },Options(capacity:2));
			using var client=Client(host);
			try {
				var first=Post(client); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
				var second=Post(client); await Until(()=>host.PendingUpdates==1);
				await host.DisposeAsync();
				using var one=await first; using var two=await second;
				Assert.That(one.StatusCode,Is.EqualTo(HttpStatusCode.ServiceUnavailable)); Assert.That(two.StatusCode,Is.EqualTo(HttpStatusCode.ServiceUnavailable));
				Assert.That(active,Is.Zero); Assert.That(host.PendingUpdates,Is.Zero);
				await Assert.ThrowsAsync<HttpRequestException>(async()=>await client.GetAsync("test"));
			}
			finally { await host.DisposeAsync(); }
		}

		[Test]
		public async Task BindingAdvertisedUriAndRepeatedHostsAreIsolated() {
			for(int i=0;i<3;++i) {
				await using var first=await Start(options:new HostOptions { Domain="maps.example.invalid",ListenAddress="127.0.0.1",Port=0,ApiKeys=new[] {Key},AdvertisedBaseUri=new Uri("https://maps.example.invalid/notifications/") });
				await using var second=await Start(); using var client=Client(first); using var other=Client(second);
				Assert.That(first.BoundUri.Port,Is.GreaterThan(0)); Assert.That(first.BoundUri.Port,Is.Not.EqualTo(second.BoundUri.Port));
				Assert.That(first.AdvertisedUri.AbsoluteUri,Is.EqualTo("https://maps.example.invalid/notifications/"));
				await first.DisposeAsync(); using var response=await other.GetAsync("test"); Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));
			}
			var config=new AppConfiguration(); var server=config.Server;
			server.Domain="127.0.0.1";server.Port=12345;server.UseSSL=false;server.APIKeys=Key;
			var options=Anaximander.Application.ReadServerOptions(config);
			Assert.That(options.Domain,Is.EqualTo("127.0.0.1"));Assert.That(options.Port,Is.EqualTo(12345));Assert.That(options.UseSsl,Is.False);
		}

		[Test]
		public void OutputDirectoryLeaseIsExclusiveAndRetainedForSafeReacquisition() {
			var folder=Directory.CreateTempSubdirectory("anax-instance-");
			try {
				var config=Rendering.Fixtures.Config(folder.FullName);
				using(var first=Anaximander.Application.AcquireOutputLease(config)) {
					Assert.Throws<IOException>(()=>Anaximander.Application.AcquireOutputLease(config));
                    using var independent = Anaximander.Application.AcquireOutputLease(Rendering.Fixtures.Config(Path.Combine(folder.FullName, "independent")));
				}
				using var second=Anaximander.Application.AcquireOutputLease(config);
				Assert.That(File.Exists(Path.Combine(folder.FullName,".anaximander.server.lock")),Is.True);
			}
			finally { folder.Delete(true); }
		}
	}
}
