using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JiraMcpServer.Configuration;
using JiraMcpServer.Jira.Client;

namespace JiraMcpServer.Tests;

/// <summary>Drives <see cref="ConfluenceClient"/> v2 writes with a scripted handler and asserts the requests sent.</summary>
public class ConfluenceClientWriteTests
{
    [Fact]
    public async Task CreatePage_PostsStorageBodyWithSpaceAndParent()
    {
        var (client, handler) = CreateClient(req => (req.Method, req.RequestUri!.AbsolutePath) switch
        {
            (var m, "/wiki/api/v2/spaces") when m == HttpMethod.Get => Json("""
                {"results":[{"id":"777","key":"PE","name":"PE","type":"global"}]}
                """),
            (var m, "/wiki/api/v2/pages") when m == HttpMethod.Post => Json("""
                {"id":"123","title":"T","spaceId":"777","version":{"number":1},
                 "_links":{"base":"https://example.com/wiki","webui":"/spaces/PE/pages/123/T"}}
                """),
            _ => NotFound(),
        });

        var result = await client.CreatePageAsync("PE", "T", "<p>hi</p>", parentId: "99");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/wiki/api/v2/spaces?keys=PE&limit=1", handler.Requests[0].Path);

        var req = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/wiki/api/v2/pages", req.Path);
        var body = JsonNode.Parse(req.Body!)!.AsObject();
        Assert.Equal("777", body["spaceId"]!.GetValue<string>());
        Assert.Equal("current", body["status"]!.GetValue<string>());
        Assert.Equal("T", body["title"]!.GetValue<string>());
        Assert.Equal("99", body["parentId"]!.GetValue<string>());
        Assert.Equal("<p>hi</p>", body["body"]!["value"]!.GetValue<string>());
        Assert.Equal("storage", body["body"]!["representation"]!.GetValue<string>());
        Assert.False(body.ContainsKey("type"));
        Assert.False(body.ContainsKey("space"));
        Assert.False(body.ContainsKey("ancestors"));

        Assert.Equal("123", result["id"]!.GetValue<string>());
        Assert.Equal("PE", result["spaceKey"]!.GetValue<string>());
        Assert.Equal(1, result["versionNumber"]!.GetValue<long>());
        Assert.Equal("https://example.com/wiki/spaces/PE/pages/123/T", result["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreatePage_OmitsParentWhenNoParent()
    {
        var (client, handler) = CreateClient(req => (req.Method, req.RequestUri!.AbsolutePath) switch
        {
            (var m, "/wiki/api/v2/spaces") when m == HttpMethod.Get => Json("""
                {"results":[{"id":"777","key":"PE","name":"PE","type":"global"}]}
                """),
            (var m, "/wiki/api/v2/pages") when m == HttpMethod.Post => Json("""
                {"id":"1","title":"T","spaceId":"777","version":{"number":1}}
                """),
            _ => NotFound(),
        });

        var result = await client.CreatePageAsync("PE", "T", "");

        var body = JsonNode.Parse(handler.Requests[1].Body!)!.AsObject();
        Assert.False(body.ContainsKey("parentId"));
        Assert.Equal("PE", result["spaceKey"]!.GetValue<string>()); // falls back to the requested space
    }

    [Fact]
    public async Task UpdatePage_ReadsVersionThenPutsNextVersionAndKeepsTitle()
    {
        var (client, handler) = CreateClient(req => (req.Method, req.RequestUri!.AbsolutePath) switch
        {
            (var m, "/wiki/api/v2/pages/123") when m == HttpMethod.Get => Json("""
                {"id":"123","status":"current","title":"Old title","spaceId":"777","version":{"number":7},
                 "body":{"storage":{"representation":"storage","value":"<p>old</p>"}},
                 "_links":{"base":"https://example.com/wiki","webui":"/spaces/PE/pages/123/T"}}
                """),
            (var m, "/wiki/api/v2/pages/123") when m == HttpMethod.Put => Json("""
                {"id":"123","title":"Old title","spaceId":"777","version":{"number":8},
                 "_links":{"base":"https://example.com/wiki","webui":"/spaces/PE/pages/123/T"}}
                """),
            _ => NotFound(),
        });

        var result = await client.UpdatePageAsync("123", "<p>new</p>", versionMessage: "via MCP");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/wiki/api/v2/pages/123?body-format=storage", handler.Requests[0].Path);

        var put = handler.Requests[1];
        Assert.Equal(HttpMethod.Put, put.Method);
        Assert.Equal("/wiki/api/v2/pages/123", put.Path);
        var body = JsonNode.Parse(put.Body!)!.AsObject();
        Assert.Equal("123", body["id"]!.GetValue<string>());
        Assert.Equal("current", body["status"]!.GetValue<string>());
        Assert.Equal("777", body["spaceId"]!.GetValue<string>());
        Assert.Equal("Old title", body["title"]!.GetValue<string>());
        Assert.Equal(8, body["version"]!["number"]!.GetValue<long>());
        Assert.Equal("via MCP", body["version"]!["message"]!.GetValue<string>());
        Assert.Equal("<p>new</p>", body["body"]!["value"]!.GetValue<string>());
        Assert.Equal("storage", body["body"]!["representation"]!.GetValue<string>());

        Assert.Equal("PE", result["spaceKey"]!.GetValue<string>());
        Assert.Equal(7, result["previousVersion"]!.GetValue<long>());
        Assert.Equal(8, result["versionNumber"]!.GetValue<long>());
        Assert.Equal("replace", result["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdatePage_AppendKeepsExistingBodyAndNewTitleWins()
    {
        var (client, handler) = CreateClient(req => (req.Method, req.RequestUri!.AbsolutePath) switch
        {
            (var m, "/wiki/api/v2/pages/5") when m == HttpMethod.Get => Json("""
                {"id":"5","status":"current","title":"Old","spaceId":"777","version":{"number":1},
                 "body":{"storage":{"representation":"storage","value":"<p>old</p>"}},
                 "_links":{"webui":"/spaces/PE/pages/5/Old"}}
                """),
            (var m, "/wiki/api/v2/pages/5") when m == HttpMethod.Put => Json("""
                {"id":"5","title":"New","spaceId":"777","version":{"number":2}}
                """),
            _ => NotFound(),
        });

        var result = await client.UpdatePageAsync("5", "<p>more</p>", title: "New", append: true);

        var body = JsonNode.Parse(handler.Requests[1].Body!)!.AsObject();
        Assert.Equal("New", body["title"]!.GetValue<string>());
        Assert.Equal("<p>old</p><p>more</p>", body["body"]!["value"]!.GetValue<string>());
        Assert.False(body["version"]!.AsObject().ContainsKey("message"));
        Assert.Equal("append", result["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdatePage_NotFoundSurfacesAndNoPutIsSent()
    {
        var (client, handler) = CreateClient(_ => NotFound());

        await Assert.ThrowsAnyAsync<Exception>(() => client.UpdatePageAsync("404", "<p>x</p>"));
        Assert.Single(handler.Requests);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"No content found"}""", Encoding.UTF8, "application/json") };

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

    private sealed record Captured(HttpMethod Method, string Path, string? Body);

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Captured(request.Method, request.RequestUri!.PathAndQuery, body));
            return respond(request);
        }
    }
}
