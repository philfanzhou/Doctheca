using System.Net;
using System.Net.Sockets;
using Doctheca.Common.ObjectStorage;
using Xunit;

namespace Doctheca.Tests.ObjectStorage;

public sealed class DownloadConcurrencyTests
{
    [Fact]
    public async Task WaitingDownloadCancelsWithoutOpeningASecondConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var storage = new S3ObjectStore(new StoreOptions
        {
            InternalEndpoint = listener.LocalEndpoint.ToString()!,
            AccessKey = Guid.NewGuid().ToString("N"),
            SecretKey = Guid.NewGuid().ToString("N"),
            BucketName = "fixture",
            DownloadConcurrency = 1
        });
        Task ReadAsync(CancellationToken ct) => storage.DownloadAsync("legacy/image.png", ct);

        // Hold the first request at a real loopback socket before S3 responds.
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var first = ReadAsync(writing.Token);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var second = ReadAsync(waiting.Token);
        Assert.False(second.IsCompleted);
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(timeout.Token));
        Assert.False(listener.Pending());
        Assert.False(first.IsCompleted);

        writing.Cancel();
        socket.Dispose();
        await Record.ExceptionAsync(() => first.WaitAsync(timeout.Token));
        timeout.Token.ThrowIfCancellationRequested();

        using var retry = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var third = ReadAsync(retry.Token);
        using var resumed = await listener.AcceptTcpClientAsync(timeout.Token);
        retry.Cancel();
        resumed.Dispose();
        await Record.ExceptionAsync(() => third.WaitAsync(timeout.Token));
        timeout.Token.ThrowIfCancellationRequested();
    }
}
