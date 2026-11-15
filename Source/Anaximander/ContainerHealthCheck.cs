using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Anaximander;

internal static class ContainerHealthCheck {
    internal static async Task<int> RunAsync(string target) {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || !string.IsNullOrEmpty(uri.UserInfo)) return 1;
        try {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        } catch (HttpRequestException) { return 1; }
        catch (OperationCanceledException) { return 1; }
    }
}
