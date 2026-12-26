using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class HttpApiDictationStopTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public Task StopsWaitingForTheirText_DoNotBlockTheNextStop()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var text = new TaskCompletionSource<PluginTranscriptionResult>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var api = fixture.Provider.GetRequiredService<HttpApiService>();
            fixture.Settings.Save(fixture.Settings.Current with
            {
                ApiServerEnabled = true,
                ApiServerBearerToken = "integration-token",
                ApiServerPort = GetFreeTcpPort(),
            });
            await BoundedTest.WaitAsync(Task.Run(api.ApplySettings));
            Assert.True(api.IsRunning, api.StatusText);
            using var client = new HttpClient();
            client.BaseAddress = new Uri($"http://127.0.0.1:{fixture.Settings.Current.ApiServerPort}");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "integration-token");

            var stops = new List<Task<HttpResponseMessage>>();
            try
            {
                // More than the 16 stop places, so each stop has to give its place back early.
                for (var i = 0; i < 18; i++)
                {
                    fixture.Plugin.EnqueueResult(_ => text.Task);
                    Assert.Equal(HttpStatusCode.OK, await StartAsync(client));
                    fixture.FeedNonSilentAudio();
                    var stop = client.PostAsync("/v1/dictation/stop", null);
                    stops.Add(stop);
                    while (fixture.Orchestrator.IsRecording)
                    {
                        Assert.False(stop.IsCompleted, "The stop was refused while the recording continues.");
                        await Task.Delay(5);
                    }
                }

                Assert.All(stops, stop => Assert.False(stop.IsCompleted));
            }
            finally
            {
                text.TrySetResult(new PluginTranscriptionResult("hello", "en", 1));
            }

            foreach (var stop in stops)
            {
                using var response = await BoundedTest.WaitAsync(stop);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        });
    }

    // A start gets 409 for the moment the previous stop is still finishing its recording.
    private static async Task<HttpStatusCode> StartAsync(HttpClient client)
    {
        while (true)
        {
            using var response = await BoundedTest.WaitAsync(client.PostAsync("/v1/dictation/start", null));
            if (response.StatusCode != HttpStatusCode.Conflict)
            {
                return response.StatusCode;
            }

            await Task.Delay(5);
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
