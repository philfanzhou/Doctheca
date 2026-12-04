using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Doctheca.Common.ObjectStorage;
using Doctheca.Domain.Models;
using Doctheca.Domain.Services;
using Doctheca.Service.StructaDoc;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Doctheca.Tests.Authentication;

public partial class AuthorizationBoundaryTests
{
    [Fact]
    public async Task OriginalDownload_RoundTripsUploadedBytesBeforeAnyParse()
    {
        byte[] pdf = [.. "%PDF-1.7\n"u8, 0, 197, 241, .. "\n%%EOF"u8];
        await AssertOriginalRoundTripAsync(pdf);
    }

    private static async Task AssertOriginalRoundTripAsync(byte[] pdf)
    {
        await using var app = await CreateAppAsync();
        var files = Mock.Get(app.Services.GetRequiredService<IDocumentFileService>());
        var upstream = Mock.Get(app.Services.GetRequiredService<IStructaDocClient>());
        var upstreamId = Guid.NewGuid();
        using var stored = new MemoryStream();
        upstream.Setup(u => u.UploadDocumentAsync(It.IsAny<string>(), "application/pdf", It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, string media, Stream body, CancellationToken ct) =>
            {
                await body.CopyToAsync(stored, ct);
                return new DocumentResponse { Id = upstreamId, MediaType = media };
            });
        upstream.Setup(u => u.GetDocumentContentAsync(upstreamId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(stored.ToArray()));
        files.Setup(f => f.CreateAsync(It.IsAny<DocumentFile>())).ReturnsAsync((DocumentFile file) =>
        {
            files.Setup(f => f.GetByIdAsync(file.Id)).ReturnsAsync(file);
            return file;
        });
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin"));
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(pdf);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(part, "file", "试卷.pdf");
        using var upload = await client.PostAsync("/admin/document-files/upload", form);
        upload.EnsureSuccessStatusCode();
        var result = await upload.Content.ReadFromJsonAsync<JsonNode>();
        var id = result!["data"]!["id"]!.GetValue<string>();
        using var download = await client.GetAsync($"/admin/document-files/{id}/source");
        download.EnsureSuccessStatusCode();
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        download.Content.Headers.ContentDisposition!.FileNameStar.Should().Be("试卷.pdf");
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(pdf);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("user", HttpStatusCode.Forbidden)]
    public async Task OriginalDownload_RequiresAdmin(string? role, HttpStatusCode expected)
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        if (role != null) client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(role));
        using var response = await client.GetAsync($"/admin/document-files/{Guid.NewGuid()}/source");
        response.StatusCode.Should().Be(expected);
        Mock.Get(app.Services.GetRequiredService<IDocumentFileService>()).VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OriginalDownload_ReadsLegacySourceAndHandlesStructureOnlyDocuments()
    {
        await using var app = await CreateAppAsync();
        var files = Mock.Get(app.Services.GetRequiredService<IDocumentFileService>());
        var file = new DocumentFile { FileName = "sample.pdf", FilePath = "documents/legacy.pdf", ContentType = "application/pdf" };
        files.Setup(f => f.GetByIdAsync(file.Id)).ReturnsAsync(file);
        byte[] bytes = [1, 0, 255];
        Mock.Get(app.Services.GetRequiredService<IObjectStore>())
            .Setup(s => s.CopyToAsync(file.FilePath, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns((string path, Stream target, CancellationToken ct) => target.WriteAsync(bytes.AsMemory(), ct).AsTask());
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin"));
        var path = $"/admin/document-files/{file.Id}/source";
        (await client.GetByteArrayAsync(path)).Should().Equal(bytes);
        file.FilePath = null;
        using var missing = await client.GetAsync(path);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(404, HttpStatusCode.NotFound)]
    [InlineData(403, HttpStatusCode.BadGateway)]
    public async Task OriginalDownload_MapsUpstreamErrorsWithoutLeakingDetails(int status, HttpStatusCode expected)
    {
        await using var app = await CreateAppAsync();
        var file = new DocumentFile { FileName = "paper.pdf", StructaDocDocumentId = Guid.NewGuid() };
        Mock.Get(app.Services.GetRequiredService<IDocumentFileService>()).Setup(f => f.GetByIdAsync(file.Id)).ReturnsAsync(file);
        Mock.Get(app.Services.GetRequiredService<IStructaDocClient>())
            .Setup(u => u.GetDocumentContentAsync(file.StructaDocDocumentId.Value, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StructaDocException("upstream-private", status, false));
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin"));
        using var response = await client.GetAsync($"/admin/document-files/{file.Id}/source");
        response.StatusCode.Should().Be(expected);
        response.Content.Headers.ContentDisposition.Should().BeNull();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("upstream-private");
    }

    [Fact]
    public async Task OriginalDownload_StreamsALegacyLocalFile()
    {
        var directory = Directory.CreateTempSubdirectory("doctheca-local-source-");
        try
        {
            var file = new DocumentFile { FileName = "local.pdf", FilePath = "original.pdf", ContentType = "application/pdf" };
            byte[] bytes = [0, 128, 255];
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, file.FilePath), bytes);
            await using var app = await CreateAppAsync(new LocalFileStore(directory.FullName));
            Mock.Get(app.Services.GetRequiredService<IDocumentFileService>()).Setup(f => f.GetByIdAsync(file.Id)).ReturnsAsync(file);
            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken("admin"));
            (await client.GetByteArrayAsync($"/admin/document-files/{file.Id}/source")).Should().Equal(bytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
