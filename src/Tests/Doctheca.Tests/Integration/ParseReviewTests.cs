using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace Doctheca.Tests.Integration;

public sealed partial class DocumentStructureEndpointTests
{
    [Fact]
    public async Task ReviewedBlocksRoundTrip_WithoutChangingMachineBlocks()
    {
        using var factory = Factory();
        using var client = Admin(factory);
        var (_, id) = await ParsedDocumentFixture.SeedAsync(factory, 3);
        var (_, otherId) = await ParsedDocumentFixture.SeedAsync(factory, 1);
        var root = $"/admin/document-parses/{id}";
        async Task<JsonNode> Read(string query = "") =>
            (await client.GetFromJsonAsync<JsonNode>(root + "/blocks" + query))!;

        var machine = await Read();
        machine["view"]!.GetValue<string>().Should().Be("machine");
        var items = machine["data"]!["items"]!.AsArray();
        var photoId = Guid.NewGuid();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        var corrected = new object[] {
            new { id = items[2]!["id"]!.GetValue<string>(), pageNumber = 1, blockType = "formula", content = @"\frac{DP}{DQ}", contentFormat = "latex" },
            new { id = Guid.NewGuid(), pageNumber = 1, blockType = "image", imageId = photoId },
            new { id = Guid.NewGuid(), pageNumber = 1, blockType = "text", content = "求线段 NP 和灯杆 MN 的高度。" }
        };
        var body = new { baseRevision = 0, items = corrected, newImages = new[] { new { id = photoId, contentType = "image/png", content = png } } };
        var responses = await Task.WhenAll(client.PutAsJsonAsync(root + "/review", body), client.PutAsJsonAsync(root + "/review", body));
        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);

        var page1 = await Read("?limit=2");
        page1["revision"]!.GetValue<long>().Should().Be(1);
        page1["view"]!.GetValue<string>().Should().Be("reviewed");
        page1["data"]!["items"]![0]!["content"]!.GetValue<string>().Should().Be(@"\frac{DP}{DQ}");
        page1["data"]!["nextAfterSequence"]!.GetValue<int>().Should().Be(1);
        var photoUrl = page1["data"]!["items"]![1]!["imageUrl"]!.GetValue<string>();
        (await client.GetByteArrayAsync(photoUrl)).Should().Equal(png);
        (await client.GetAsync(photoUrl.Replace(id, otherId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var page2 = await Read("?limit=2&afterSequence=1&revision=1");
        page2["data"]!["items"]![0]!["content"]!.GetValue<string>().Should().Contain("灯杆");
        page2["data"]!["hasMore"]!.GetValue<bool>().Should().BeFalse();
        foreach (var cursor in new[] { 2, int.MaxValue })
        {
            var end = await Read($"?afterSequence={cursor}&revision=1");
            end["data"]!["items"]!.AsArray().Should().BeEmpty();
            end["data"]!["hasMore"]!.GetValue<bool>().Should().BeFalse();
            end["data"]!["nextAfterSequence"].Should().BeNull();
        }
        JsonNode.DeepEquals((await Read("?view=machine"))["data"], machine["data"]).Should().BeTrue();

        var foreign = await client.PutAsJsonAsync($"/admin/document-parses/{otherId}/review", new { baseRevision = 0, items = corrected });
        foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var replacement = await client.PutAsJsonAsync(root + "/review", new { baseRevision = 1, items = corrected.Take(1) });
        replacement.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(root + "/blocks?revision=1")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetAsync(photoUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Read())["data"]!["items"]!.AsArray().Count.Should().Be(1);
        (await Read("?view=machine"))["data"]!["items"]!.AsArray().Count.Should().Be(3);
    }
}
