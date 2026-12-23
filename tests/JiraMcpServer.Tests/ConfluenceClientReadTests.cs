using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JiraMcpServer.Configuration;
using JiraMcpServer.Jira.Client;

namespace JiraMcpServer.Tests;

/// <summary>
/// Regression tests for the Confluence Cloud v2 page/space endpoints. Atlassian removed the legacy
/// <c>GET /wiki/rest/api/content/{id}</c> and <c>GET /wiki/rest/api/space</c> endpoints (HTTP 410);
/// page/space reads must use <c>/wiki/api/v2</c>, while CQL search stays on the supported v1 search
/// endpoint.
/// </summary>
public class ConfluenceClientReadTests
{
    [Fact]
    public async Task GetPage_UsesV2AndResolvesSpaceKeyFromWebui()
    {
        var (client, handler) = CreateClient(_ => Json("""
            {"id":"123","status":"current","title":"Doc","spaceId":"777","authorId":"creator",
             "createdAt":"2024-01-01T00:00:00Z",
             "version":{"number":3,"authorId":"editor"},
             "body":{"atlas_doc_format":{"representation":"atlas_doc_format",
               "value":"{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"Hello\"}]}]}"}},
             "_links":{"base":"https://example.com/wiki","webui":"/spaces/PE/pages/123/Doc"}}
            """));

        var (page, hasBody) = await client.GetPageAsync("123");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/wiki/api/v2/pages/123?body-format=atlas_doc_format", request.Path);

        Assert.NotNull(page);
        Assert.True(hasBody);
        Assert.Equal("123", page!["id"]!.GetValue<string>());
        Assert.Equal("Doc", page["title"]!.GetValue<string>());
        Assert.Equal("page", page["type"]!.GetValue<string>());
        Assert.Equal("current", page["status"]!.GetValue<string>());
        Assert.Equal("PE", page["spaceKey"]!.GetValue<string>());
        Assert.Equal("editor", page["authorId"]!.GetValue<string>());
        Assert.Equal("2024-01-01T00:00:00Z", page["createdAt"]!.GetValue<string>());
        Assert.Equal(3, page["versionNumber"]!.GetValue<long>());
        Assert.Equal("https://example.com/wiki/spaces/PE/pages/123/Doc", page["url"]!.GetValue<string>());
        Assert.Equal("Hello", page["body_text"]!.GetValue<string>());
        Assert.True(page["has_body"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GetPage_FallsBackToSpaceLookupWhenWebuiIsMissing()
    {
        var (client, handler) = CreateClient(req => (req.Method, req.RequestUri!.AbsolutePath) switch
        {
            (var m, "/wiki/api/v2/pages/123") when m == HttpMethod.Get => Json("""
                {"id":"123","status":"current","title":"Doc","spaceId":"777",
                 "version":{"number":1},
                 "body":{"atlas_doc_format":{"value":"{\"type\":\"doc\",\"content\":[{\"type\":\"text\",\"text\":\"Hi\"}]}"}}}
                """),
            (var m, "/wiki/api/v2/spaces/777") when m == HttpMethod.Get => Json("""
                {"id":"777","key":"PE","name":"PE","type":"global"}
                """),
            _ => NotFound(),
        });

        var (page, hasBody) = await client.GetPageAsync("123");

        Assert.True(hasBody);
        Assert.NotNull(page);
        Assert.Equal("PE", page!["spaceKey"]!.GetValue<string>());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/wiki/api/v2/spaces/777", handler.Requests[1].Path);
    }

    [Fact]
    public async Task GetPage_PreservesLiteralPlaceholdersInPlainTextBody()
    {
        const string text = "Use <bonusId> and <reason> verbatim.";
        var (client, _) = CreateClient(_ => Json(AdfPage("123", text)));

        var (page, _) = await client.GetPageAsync("123");

        Assert.NotNull(page);
        Assert.Equal(text, page!["body_text"]!.GetValue<string>());
        Assert.Equal(text.Length, page["body_text_total_chars"]!.GetValue<int>());
        Assert.False(page["body_text_truncated"]!.GetValue<bool>());
        Assert.Null(page["body_text_next_offset"]);
    }

    [Fact]
    public async Task GetPage_PaginatesBodyTextWithOffsetAndMetadata()
    {
        var (client, _) = CreateClient(_ => Json(AdfPage("123", "0123456789")));

        var (first, _) = await client.GetPageAsync("123", bodyOffset: 3, maxBodyChars: 4);

        Assert.NotNull(first);
        Assert.Equal("3456\n[… truncated at 7 chars; next body_offset=7]", first!["body_text"]!.GetValue<string>());
        Assert.Equal(10, first["body_text_total_chars"]!.GetValue<int>());
        Assert.Equal(3, first["body_text_offset"]!.GetValue<int>());
        Assert.Equal(4, first["body_text_returned_chars"]!.GetValue<int>());
        Assert.True(first["body_text_truncated"]!.GetValue<bool>());
        Assert.Equal(7, first["body_text_next_offset"]!.GetValue<int>());

        var (second, _) = await client.GetPageAsync("123", bodyOffset: 7, maxBodyChars: 4);

        Assert.NotNull(second);
        Assert.Equal("789", second!["body_text"]!.GetValue<string>());
        Assert.Equal(3, second["body_text_returned_chars"]!.GetValue<int>());
        Assert.False(second["body_text_truncated"]!.GetValue<bool>());
        Assert.Null(second["body_text_next_offset"]);
    }

    [Fact]
    public async Task GetPage_DefaultLimitCoversEightyThousandChars()
    {
        var longText = new string('x', 81_000);
        var (client, _) = CreateClient(_ => Json(AdfPage("123", longText)));

        var (page, hasBody) = await client.GetPageAsync("123");

        Assert.True(hasBody);
        Assert.NotNull(page);
        Assert.Equal(81_000, page!["body_text"]!.GetValue<string>().Length);
        Assert.Equal(81_000, page["body_text_total_chars"]!.GetValue<int>());
        Assert.False(page["body_text_truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GetPage_FallsBackToStorageWhenAdfIsEmpty()
    {
        var (client, handler) = CreateClient(req =>
        {
            var query = req.RequestUri!.Query;
            if (query.Contains("body-format=atlas_doc_format", StringComparison.Ordinal))
            {
                return Json("""
                    {"id":"123","status":"current","title":"Empty ADF","spaceId":"777",
                     "version":{"number":1},
                     "body":{"atlas_doc_format":{"value":"{\"type\":\"doc\",\"content\":[]}"}},
                     "_links":{"webui":"/spaces/PE/pages/123/Empty"}}
                    """);
            }

            return Json("""
                {"id":"123","status":"current","title":"Empty ADF","spaceId":"777",
                 "version":{"number":1},
                 "body":{"storage":{"representation":"storage","value":"<p>Fallback</p>"}},
                 "_links":{"webui":"/spaces/PE/pages/123/Empty"}}
                """);
        });

        var (page, hasBody) = await client.GetPageAsync("123");

        Assert.True(hasBody);
        Assert.NotNull(page);
        Assert.Equal("Fallback", page!["body_text"]!.GetValue<string>());
        Assert.Equal("PE", page["spaceKey"]!.GetValue<string>());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("body-format=storage", handler.Requests[1].Path);
    }

    [Fact]
    public async Task GetSpace_UsesV2KeysFilter()
    {
        var (client, handler) = CreateClient(_ => Json("""
            {"results":[{"id":"777","key":"PE","name":"Product Engineering","type":"global"}]}
            """));

        var space = await client.GetSpaceAsync("PE");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/wiki/api/v2/spaces?keys=PE&limit=1", request.Path);
        Assert.Equal("PE", space["key"]!.GetValue<string>());
        Assert.Equal("Product Engineering", space["name"]!.GetValue<string>());
        Assert.Equal("global", space["type"]!.GetValue<string>());
        Assert.Equal("777", space["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListSpaces_FollowsV2Cursor()
    {
        var (client, handler) = CreateClient(req =>
        {
            var query = req.RequestUri!.Query;
            if (query.Contains("cursor=abc", StringComparison.Ordinal))
            {
                return Json("""
                    {"results":[{"id":"2","key":"B","name":"B","type":"global"}]}
                    """);
            }

            return Json("""
                {"results":[{"id":"1","key":"A","name":"A","type":"global"}],
                 "_links":{"next":"https://example.com/wiki/api/v2/spaces?cursor=abc&limit=2"}}
                """);
        });

        var spaces = await client.ListSpacesAsync(limit: 2, start: 0);

        var results = spaces["results"]!.AsArray();
        Assert.Equal(2, results.Count);
        Assert.Equal("A", results[0]!["key"]!.GetValue<string>());
        Assert.Equal("B", results[1]!["key"]!.GetValue<string>());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/wiki/api/v2/spaces?limit=2", handler.Requests[0].Path);
        Assert.Equal("/wiki/api/v2/spaces?limit=2&cursor=abc", handler.Requests[1].Path);
    }

    [Fact]
    public async Task ListSpaces_SkipsStartOffset()
    {
        var (client, handler) = CreateClient(_ => Json("""
            {"results":[{"id":"1","key":"A","name":"A","type":"global"},
                        {"id":"2","key":"B","name":"B","type":"global"}]}
            """));

        var spaces = await client.ListSpacesAsync(limit: 1, start: 1);

        var results = spaces["results"]!.AsArray();
        Assert.Single(results);
        Assert.Equal("B", results[0]!["key"]!.GetValue<string>());
        Assert.Equal("/wiki/api/v2/spaces?limit=250", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task Search_StillUsesV1CqlSearchEndpoint()
    {
        var (client, handler) = CreateClient(_ => Json("""
            {"results":[{"id":"1","type":"page","title":"Doc","space":{"key":"PE"},
                         "_links":{"base":"https://example.com/wiki","webui":"/spaces/PE/pages/1/Doc"}}],
             "size":1}
            """));

        var result = await client.SearchAsync("type = page", limit: 1, start: 0, includeBody: false, includePlainText: false);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/wiki/rest/api/content/search?cql=type%20%3D%20page&limit=1&start=0", request.Path);
        var hits = result["results"]!.AsArray();
        Assert.Single(hits);
        Assert.Equal("1", hits[0]!["id"]!.GetValue<string>());
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string AdfPage(string id, string text)
    {
        var adf = new JsonObject
        {
            ["type"] = "doc",
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "paragraph",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = text }),
                }),
        };

        return new JsonObject
        {
            ["id"] = id,
            ["status"] = "current",
            ["title"] = "Doc",
            ["spaceId"] = "777",
            ["version"] = new JsonObject { ["number"] = 1 },
            ["body"] = new JsonObject
            {
                ["atlas_doc_format"] = new JsonObject
                {
                    ["representation"] = "atlas_doc_format",
                    ["value"] = adf.ToJsonString(),
                },
            },
            ["_links"] = new JsonObject
            {
                ["base"] = "https://example.com/wiki",
                ["webui"] = $"/spaces/PE/pages/{id}/Doc",
            },
        }.ToJsonString();
    }

    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not found"}""", Encoding.UTF8, "application/json") };

    private static (ConfluenceClient Client, ScriptedHandler Handler) CreateClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var settings = new CompiledConfig
        {
            JiraBaseUrl = "https://example.com",
            AuthMethod = "bearer",
            ApiToken = "test-token",
            SearchEngine = "jql",
            RateLimit = 100,
        };
        var handler = new ScriptedHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.com") };
        return (new ConfluenceClient(new JiraClient(settings, http, maxRetries: 0)), handler);
    }

    private sealed record Captured(HttpMethod Method, string Path);

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Captured(request.Method, request.RequestUri!.PathAndQuery));
            return Task.FromResult(respond(request));
        }
    }
}
