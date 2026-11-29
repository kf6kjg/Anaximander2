using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;
using RestApi;

namespace UnitTests;

/// <summary>HTTP contract of ADR 0037: Environment-only notifications are acknowledged as scheduled, everything else is unchanged.</summary>
[TestFixture]
public class EnvironmentNotificationApiTests {
    private const string Key = "synthetic-api-key";
    private static readonly Guid Region = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private sealed class Rig : IAsyncDisposable {
        public readonly ManualClock Clock = new();
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Renders;
        public readonly EnvironmentRenderScheduler Scheduler;
        public readonly RestApi.RestAPI Host;
        public HttpClient Client;
        public Rig(int capacity = 32) {
            Scheduler = new EnvironmentRenderScheduler(TimeSpan.FromSeconds(600), true, id => id == Region,
                async (_, ct) => { Interlocked.Increment(ref Renders); await Release.Task.WaitAsync(ct); }, CancellationToken.None, Clock);
            Host = new RestApi.RestAPI(new HostOptions { Domain = "127.0.0.1", Port = 0, ApiKeys = new[] { Key }, UpdateQueueCapacity = capacity, MaxRequestBodyBytes = 16384 },
                new Handlers { UpdateRegion = (id, changes, ct) => Scheduler.NotifyAsync(id, changes.Changes, ct) });
        }
        public async ValueTask DisposeAsync() {
            Release.TrySetResult(); Client?.Dispose();
            await Host.DisposeAsync(); await Scheduler.DisposeAsync();
        }
    }

    private static async Task<Rig> Start(int capacity = 32) {
        var rig = new Rig(capacity);
        await rig.Host.StartAsync();
        rig.Client = new HttpClient { BaseAddress = rig.Host.BoundUri, Timeout = TimeSpan.FromSeconds(10) };
        return rig;
    }
    private static Task<HttpResponseMessage> Post(HttpClient client, string body, string key = Key, string uuid = null) {
        var request = new HttpRequestMessage(HttpMethod.Post, "updateregion/" + (uuid ?? Region.ToString())) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key != null) request.Headers.TryAddWithoutValidation("Authorization", key);
        return client.SendAsync(request);
    }
    private static async Task Until(Func<bool> condition) {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(5, deadline.Token);
    }

    [Test]
    public async Task EnvironmentOnlyReturns204PromptlyWhileTheRenderIsStillScheduled() {
        await using var rig = await Start();
        using var response = await Post(rig.Client, "{\"changes\":[\"Environment\",\"Environment\"]}").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(rig.Renders, Is.Zero); Assert.That(rig.Scheduler.PendingRegions, Is.EqualTo(1));
        rig.Clock.Advance(TimeSpan.FromSeconds(600));
        await Until(() => rig.Renders == 1);
    }

    [Test]
    public async Task EnvironmentWithAnotherCategoryStillReturns204OnlyAfterTheRender() {
        await using var rig = await Start();
        var request = Post(rig.Client, "{\"changes\":[\"Environment\",\"Prim\"]}");
        await Until(() => rig.Renders == 1);
        await Task.Delay(50); Assert.That(request.IsCompleted, Is.False);
        rig.Release.SetResult();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
    }

    [Test]
    public async Task ValidationAndAuthenticationAreUnchangedForEnvironmentNotifications() {
        await using var rig = await Start();
        foreach (string body in new[] { "{\"changes\":[\"environment\"]}", "{\"changes\":[\"EnvironmentUpdate\"]}", "{\"changes\":[\"Environment\",\"Bogus\"]}", "{\"changes\":[]}", "{\"changes\":[7]}" }) {
            using var invalid = await Post(rig.Client, body);
            Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body);
        }
        using (var wrong = await Post(rig.Client, "{\"changes\":[\"Environment\"]}", key: "wrong")) Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        using (var missing = await Post(rig.Client, "{\"changes\":[\"Environment\"]}", key: null)) Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        using (var badId = await Post(rig.Client, "{\"changes\":[\"Environment\"]}", uuid: "not-a-guid")) Assert.That(badId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(rig.Scheduler.PendingRegions, Is.Zero); Assert.That(rig.Renders, Is.Zero);
    }

    [Test]
    public async Task ScheduledNotificationsStillPassThroughTheBoundedQueue() {
        await using var rig = await Start(capacity: 1);
        var first = Post(rig.Client, "{\"changes\":[\"Prim\"]}"); // active, blocked in its render
        await Until(() => rig.Renders == 1);
        var second = Post(rig.Client, "{\"changes\":[\"Environment\"]}"); // waits its turn in the queue
        await Until(() => rig.Host.PendingUpdates == 1);
        using var overloaded = await Post(rig.Client, "{\"changes\":[\"Environment\"]}");
        Assert.That(overloaded.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(overloaded.Headers.RetryAfter.Delta, Is.EqualTo(TimeSpan.FromSeconds(1)));
        rig.Release.SetResult();
        using var one = await first; using var two = await second;
        Assert.That(one.StatusCode, Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(two.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(rig.Scheduler.PendingRegions, Is.EqualTo(1), "the queued Environment notification scheduled its window");
    }
}
