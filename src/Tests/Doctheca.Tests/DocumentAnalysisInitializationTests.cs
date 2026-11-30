using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Doctheca.Ai;
using Doctheca.Domain.Models;
using Doctheca.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Doctheca.Tests;

public class DocumentAnalysisInitializationTests
{
    [Fact]
    public async Task ModelLookupHonorsTheConfiguredTimeoutDuringStartup()
    {
        var handler = new WaitingForModel();
        using var http = new HttpClient(handler);
        var options = new DocumentAnalysisOptions
        {
            BaseUrl = "https://model.example/v1",
            Model = "test-model",
            TimeoutSeconds = 1
        };
        var client = new OpenAiCompatibleClient(http, options, NullLogger.Instance, options.StreamIdleTimeoutSeconds);
        var service = new DocumentAnalysisService(client, Options.Create(options), NullLogger<DocumentAnalysisService>.Instance);

        await service.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(handler.LookupToken.IsCancellationRequested);
    }

    private sealed class WaitingForModel : HttpMessageHandler
    {
        public CancellationToken LookupToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LookupToken = cancellationToken;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage();
        }
    }
}
