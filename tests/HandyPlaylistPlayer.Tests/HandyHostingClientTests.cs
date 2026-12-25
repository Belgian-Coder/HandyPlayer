using System.Net;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Devices.HandyApi;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>The upload of a script and its cache, without internet.</summary>
public sealed class HandyHostingClientTests : IDisposable
{
    private readonly string _script = Path.Combine(Directory.CreateTempSubdirectory("handy-upload-").FullName, "video.funscript");
    private readonly IScriptCacheService _cache = Substitute.For<IScriptCacheService>();
    private readonly FakeHost _host = new();

    public HandyHostingClientTests() => File.WriteAllText(_script, """{"actions":[{"at":0,"pos":0}]}""");

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_script)!, recursive: true);

    private HandyHostingClient Create() => new(_cache, NullLogger<HandyHostingClient>.Instance,
        new HttpClient(_host) { BaseAddress = new Uri("https://hosting.test/v2/") });

    [Fact]
    public async Task ANewScript_IsUploadedAsAFile_AndRemembered()
    {
        var (url, sha256) = await Create().UploadScriptAsync(_script, ct: TestContext.Current.CancellationToken);

        Assert.Equal("https://hosting.test/script", url);
        Assert.Equal("https://hosting.test/v2/upload", Assert.Single(_host.Requests).Address);
        Assert.Contains("video.funscript", _host.Requests[0].Body);
        Assert.Contains("""{"actions":[{"at":0,"pos":0}]}""", _host.Requests[0].Body);
        await _cache.Received(1).UpsertAsync(sha256, url);
    }

    [Fact]
    public async Task ARememberedScript_IsNotUploadedAgain_UnlessAsked()
    {
        _cache.GetUrlBySha256Async(default!).ReturnsForAnyArgs("https://hosting.test/old");

        var cached = await Create().UploadScriptAsync(_script, ct: TestContext.Current.CancellationToken);
        Assert.Equal("https://hosting.test/old", cached.Url);
        Assert.Empty(_host.Requests);

        var fresh = await Create().UploadScriptAsync(_script, fresh: true, TestContext.Current.CancellationToken);
        Assert.Equal("https://hosting.test/script", fresh.Url);
        Assert.Single(_host.Requests);
        await _cache.Received(1).UpsertAsync(fresh.Sha256, fresh.Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task AFailedUpload_Throws_AndIsNotRemembered(HttpStatusCode status, string answer)
    {
        (_host.Status, _host.Answer) = (status, answer);

        await Assert.ThrowsAnyAsync<Exception>(() => Create().UploadScriptAsync(_script, ct: TestContext.Current.CancellationToken));

        await _cache.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default!);
    }

    private sealed class FakeHost : HttpMessageHandler
    {
        public List<(string Address, string Body)> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Answer { get; set; } = """{"url":"https://hosting.test/script"}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
