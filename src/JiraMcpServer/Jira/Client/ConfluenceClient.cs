using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using JiraMcpServer.Jira.Errors;
using JiraMcpServer.Jira.Formatters;

namespace JiraMcpServer.Jira.Client;

/// <summary>
/// HTTP client for the Confluence Cloud REST API, reusing the authenticated request pipeline of
/// <see cref="JiraClient"/>. Confluence lives on the same Atlassian instance as Jira (under the
/// <c>/wiki</c> path), so it shares the server's <c>base_url</c>, credentials, token-bucket rate
/// limiter, retry/backoff, and per-request token masking.
///
/// Pages and spaces use the current Cloud REST API v2 (<c>/wiki/api/v2</c>); the legacy
/// <c>/wiki/rest/api</c> single-page and space endpoints have been removed by Atlassian (HTTP 410).
/// CQL search has no v2 equivalent, so it stays on the still-supported v1 search endpoint
/// (<c>/wiki/rest/api/content/search</c>).
/// </summary>
public sealed class ConfluenceClient
{
    private readonly JiraClient _jira;
    private readonly ConcurrentDictionary<string, string> _spaceKeysById = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _spaceIdsByKey = new(StringComparer.OrdinalIgnoreCase);

    public ConfluenceClient(JiraClient jira)
    {
        _jira = jira;
    }

    public const int PaginationLimit = 50;
    public const int DefaultBodyChars = 100_000;
    public const int MaxBodyCharsLimit = 500_000;

    /// <summary>
    /// Fetch a Confluence page through the v2 API with its body as ADF. Returns a compact JSON
    /// object (<c>id</c>, <c>title</c>, <c>spaceKey</c>, <c>url</c>, <c>versionNumber</c>,
    /// <c>authorId</c>, <c>createdAt</c>, <c>body_text</c>, <c>body_html</c>) so the model gets
    /// readable text plus a pragmatic HTML fallback. Falls back to the storage representation when
    /// the ADF body is missing or empty.
    ///
    /// <paramref name="bodyOffset"/> and <paramref name="maxBodyChars"/> window the plain-text body
    /// (default 100,000 chars, maximum 500,000) so long pages can be paged without losing data.
    /// <c>body_text</c> is plain text; literal placeholders such as <c>&lt;bonusId&gt;</c> are
    /// content, not HTML, and are preserved verbatim.
    /// </summary>
    public async Task<(JsonObject? Data, bool HasBody)> GetPageAsync(
        string pageId,
        int bodyOffset = 0,
        int maxBodyChars = DefaultBodyChars,
        CancellationToken cancellationToken = default)
    {
        // The unfiltered body is needed to decide whether the ADF body is genuinely empty and to
        // know the total length for pagination metadata. Only the final body_text is windowed.
        var (page, hasBody) = await FetchPageAsync(pageId, "atlas_doc_format", null, cancellationToken);
        if (page is null)
        {
            return (null, false);
        }

        var text = page["body_text"]?.GetValue<string>() ?? "";
        if (!hasBody || text.Length == 0)
        {
            // Some pages may not have an ADF body; retry with storage so HTML rendering still works.
            var spaceKey = page["spaceKey"]?.GetValue<string>();
            var (storagePage, storageHasBody) = await FetchPageAsync(pageId, "storage", spaceKey, cancellationToken);
            if (storagePage is not null &&
                (storageHasBody || (storagePage["body_html"]?.GetValue<string>() ?? "").Length > 0))
            {
                page = storagePage;
                hasBody = storageHasBody;
            }
        }

        ApplyBodyWindow(page, bodyOffset, maxBodyChars);
        return (page, hasBody);
    }

    /// <summary>
    /// Apply the caller's character window to <c>body_text</c> and attach pagination metadata:
    /// <c>body_text_total_chars</c>, <c>body_text_offset</c>, <c>body_text_returned_chars</c>,
    /// <c>body_text_truncated</c>, and (when more remains) <c>body_text_next_offset</c>.
    /// </summary>
    private static void ApplyBodyWindow(JsonObject page, int bodyOffset, int maxBodyChars)
    {
        var fullText = page["body_text"]?.GetValue<string>() ?? "";
        var offset = Math.Max(0, bodyOffset);
        var limit = Math.Clamp(maxBodyChars, 1, MaxBodyCharsLimit);
        var total = fullText.Length;
        var start = Math.Min(offset, total);
        var count = Math.Min(limit, total - start);
        var chunk = count > 0 ? fullText.Substring(start, count) : "";
        var hasMore = start + count < total;
        var nextOffset = start + count;

        page["body_text"] = hasMore
            ? chunk + $"\n[… truncated at {nextOffset} chars; next body_offset={nextOffset}]"
            : chunk;
        page["body_text_total_chars"] = total;
        page["body_text_offset"] = offset;
        page["body_text_returned_chars"] = count;
        page["body_text_truncated"] = hasMore;
        if (hasMore)
        {
            page["body_text_next_offset"] = nextOffset;
        }
        else
        {
            page["body_text_next_offset"] = null;
        }

        // body_html is only a storage-format fallback; cap it to the same window size so it cannot
        // balloon the response when body_text is paged.
        var html = page["body_html"]?.GetValue<string>() ?? "";
        if (html.Length > 0)
        {
            page["body_html"] = Cap(html, limit);
        }
    }

    private async Task<(JsonObject? Data, bool HasBody)> FetchPageAsync(
        string pageId,
        string bodyFormat,
        string? knownSpaceKey,
        CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["body-format"] = bodyFormat,
        };

        using var response = await _jira.RequestAsync(HttpMethod.Get, $"/wiki/api/v2/pages/{pageId}", query, cancellationToken: cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        var spaceKey = knownSpaceKey;
        if (string.IsNullOrEmpty(spaceKey))
        {
            spaceKey = SpaceKeyFromWebui(root);
        }

        if (string.IsNullOrEmpty(spaceKey))
        {
            spaceKey = await ResolveSpaceKeyAsync(SafeString(root, "spaceId"), cancellationToken);
        }

        return BuildPage(root, spaceKey);
    }

    /// <summary>
    /// Search Confluence with CQL. Returns <c>{"results": [...], "total": n, "limit": l, "start": s}</c>
    /// with summaries for each hit (id/title/spaceKey/type/url). Include the body via <paramref name="includeBody"/>.
    /// </summary>
    public async Task<JsonObject> SearchAsync(
        string cql,
        int limit,
        int start,
        bool includeBody,
        bool includePlainText,
        CancellationToken cancellationToken = default)
    {
        var capped = Math.Clamp(limit, 1, PaginationLimit);
        var query = new Dictionary<string, string?>
        {
            ["cql"] = cql,
            ["limit"] = capped.ToString(),
            ["start"] = Math.Max(0, start).ToString(),
        };

        // The v1 search endpoint caps expanded bodies at 50 results regardless of limit.
        var expand = new List<string>();
        if (includeBody)
        {
            expand.Add("body.storage");
        }
        else if (includePlainText)
        {
            expand.Add("body.storage");
        }

        if (expand.Count > 0)
        {
            query["expand"] = string.Join(",", expand);
        }

        using var response = await _jira.RequestAsync(HttpMethod.Get, "/wiki/rest/api/content/search", query, cancellationToken: cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        var compact = new JsonObject
        {
            ["cql"] = cql,
            ["limit"] = capped,
            ["start"] = Math.Max(0, start),
            ["total"] = root.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
            ["results"] = new JsonArray(),
        };

        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            var array = new JsonArray();
            foreach (var item in results.EnumerateArray())
            {
                array.Add(BuildSearchItem(item, includeBody));
            }

            compact["results"] = array;
        }

        return compact;
    }

    /// <summary>
    /// List spaces through the v2 API, compacted to id/key/name/type. v2 paginates with opaque
    /// cursors; <paramref name="start"/> is kept as a caller-facing offset by walking the cursor
    /// chain and skipping that many spaces.
    /// </summary>
    public async Task<JsonObject> ListSpacesAsync(int limit, int start, CancellationToken cancellationToken = default)
    {
        var capped = Math.Clamp(limit, 1, PaginationLimit);
        var offset = Math.Max(0, start);
        var spaces = new JsonArray();
        var remainingSkip = offset;
        var fetchLimit = offset == 0 ? capped : 250;
        string? cursor = null;
        string? previousCursor = null;

        while (spaces.Count < capped)
        {
            var query = new Dictionary<string, string?>
            {
                ["limit"] = Math.Clamp(fetchLimit, 1, 250).ToString(),
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                query["cursor"] = cursor;
            }

            using var response = await _jira.RequestAsync(HttpMethod.Get, "/wiki/api/v2/spaces", query, cancellationToken: cancellationToken);
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var returned = 0;
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray())
                {
                    returned++;
                    if (remainingSkip > 0)
                    {
                        remainingSkip--;
                        continue;
                    }

                    if (spaces.Count >= capped)
                    {
                        break;
                    }

                    spaces.Add(new JsonObject
                    {
                        ["id"] = SafeString(item, "id"),
                        ["key"] = SafeString(item, "key"),
                        ["name"] = SafeString(item, "name"),
                        ["type"] = SafeString(item, "type"),
                    });
                }
            }

            if (spaces.Count >= capped)
            {
                break;
            }

            cursor = ExtractNextCursor(root);
            if (returned == 0 || string.IsNullOrEmpty(cursor) || string.Equals(cursor, previousCursor, StringComparison.Ordinal))
            {
                break;
            }

            previousCursor = cursor;
        }

        return new JsonObject
        {
            ["limit"] = capped,
            ["start"] = offset,
            ["total"] = spaces.Count,
            ["results"] = spaces,
        };
    }

    /// <summary>Get a single space by key through the v2 API.</summary>
    public async Task<JsonObject> GetSpaceAsync(string spaceKey, CancellationToken cancellationToken = default)
    {
        var space = await FindSpaceAsync(spaceKey, cancellationToken);
        return space ?? throw new JiraNotFoundError($"Confluence space {spaceKey} was not found", statusCode: 404);
    }

    private async Task<JsonObject?> FindSpaceAsync(string spaceKey, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["keys"] = spaceKey,
            ["limit"] = "1",
        };

        using var response = await _jira.RequestAsync(HttpMethod.Get, "/wiki/api/v2/spaces", query, cancellationToken: cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        if (!root.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array ||
            results.GetArrayLength() == 0)
        {
            return null;
        }

        var item = results[0];
        var id = SafeString(item, "id");
        var key = SafeString(item, "key") ?? spaceKey;
        if (!string.IsNullOrEmpty(id))
        {
            _spaceIdsByKey[key] = id;
            _spaceKeysById[id] = key;
        }

        return new JsonObject
        {
            ["key"] = key,
            ["name"] = SafeString(item, "name"),
            ["type"] = SafeString(item, "type"),
            ["id"] = id,
        };
    }

    private async Task<string?> ResolveSpaceKeyAsync(string? spaceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(spaceId))
        {
            return null;
        }

        if (_spaceKeysById.TryGetValue(spaceId, out var cached))
        {
            return cached;
        }

        try
        {
            using var response = await _jira.RequestAsync(HttpMethod.Get, $"/wiki/api/v2/spaces/{spaceId}", cancellationToken: cancellationToken);
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var key = SafeString(doc.RootElement, "key");
            if (!string.IsNullOrEmpty(key))
            {
                _spaceKeysById[spaceId] = key;
                _spaceIdsByKey[key] = spaceId;
            }

            return key;
        }
        catch (JiraError)
        {
            // Space metadata is auxiliary: a page read should still succeed without the key.
            return null;
        }
    }

    private async Task<string> ResolveSpaceIdByKeyAsync(string spaceKey, CancellationToken cancellationToken)
    {
        if (_spaceIdsByKey.TryGetValue(spaceKey, out var cached))
        {
            return cached;
        }

        var space = await FindSpaceAsync(spaceKey, cancellationToken);
        if (space is null || string.IsNullOrEmpty(space["id"]?.GetValue<string>()))
        {
            throw new JiraNotFoundError($"Confluence space {spaceKey} was not found", statusCode: 404);
        }

        return space["id"]!.GetValue<string>();
    }

    // ------------------------------------------------------------------
    // Writes
    // ------------------------------------------------------------------
    /// <summary>
    /// Create a page in a space. <paramref name="storageBody"/> is Confluence storage format
    /// (XHTML); an optional <paramref name="parentId"/> nests the page under an existing page.
    /// Returns a compact summary: id, title, spaceKey, versionNumber, url.
    /// </summary>
    public async Task<JsonObject> CreatePageAsync(
        string spaceKey,
        string title,
        string storageBody,
        string? parentId = null,
        CancellationToken cancellationToken = default)
    {
        var spaceId = await ResolveSpaceIdByKeyAsync(spaceKey, cancellationToken);
        var body = new JsonObject
        {
            ["spaceId"] = spaceId,
            ["status"] = "current",
            ["title"] = title,
            ["body"] = StorageBody(storageBody),
        };

        if (!string.IsNullOrEmpty(parentId))
        {
            body["parentId"] = parentId;
        }

        using var response = await _jira.RequestAsync(HttpMethod.Post, "/wiki/api/v2/pages", jsonBody: body, cancellationToken: cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return BuildWriteSummary(doc.RootElement, fallbackSpaceKey: spaceKey);
    }

    /// <summary>
    /// Write new content to an existing page. Confluence requires the next version number and the
    /// title on every update, so the current page is read first. With <paramref name="append"/> the
    /// new storage markup is added after the existing body; otherwise the body is replaced.
    /// <paramref name="title"/> keeps the current title when null. Returns the same compact summary
    /// as <see cref="CreatePageAsync"/> plus <c>previousVersion</c> and <c>mode</c>.
    /// </summary>
    public async Task<JsonObject> UpdatePageAsync(
        string pageId,
        string storageBody,
        string? title = null,
        bool append = false,
        string? versionMessage = null,
        CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?> { ["body-format"] = "storage" };
        string currentTitle;
        string currentBody;
        long currentVersion;
        string? spaceId;
        string? spaceKey;

        using (var getResponse = await _jira.RequestAsync(HttpMethod.Get, $"/wiki/api/v2/pages/{pageId}", query, cancellationToken: cancellationToken))
        using (var getStream = await getResponse.Content.ReadAsStreamAsync(cancellationToken))
        using (var getDoc = await JsonDocument.ParseAsync(getStream, cancellationToken: cancellationToken))
        {
            var current = getDoc.RootElement;
            currentTitle = SafeString(current, "title") ?? "";
            currentBody = SafeString(current, "body", "storage", "value") ?? "";
            spaceId = SafeString(current, "spaceId");
            spaceKey = SpaceKeyFromWebui(current);
            if (string.IsNullOrEmpty(spaceKey) && !string.IsNullOrEmpty(spaceId))
            {
                spaceKey = await ResolveSpaceKeyAsync(spaceId, cancellationToken);
            }

            if (!current.TryGetProperty("version", out var version) ||
                !version.TryGetProperty("number", out var number) ||
                number.ValueKind != JsonValueKind.Number)
            {
                throw new Errors.JiraApiError($"Confluence page {pageId} did not report a version number; cannot update", statusCode: null);
            }

            currentVersion = number.GetInt64();
        }

        var versionNode = new JsonObject { ["number"] = currentVersion + 1 };
        if (!string.IsNullOrWhiteSpace(versionMessage))
        {
            versionNode["message"] = versionMessage;
        }

        var body = new JsonObject
        {
            ["id"] = pageId,
            ["status"] = "current",
            ["title"] = string.IsNullOrWhiteSpace(title) ? currentTitle : title,
            ["version"] = versionNode,
            ["body"] = StorageBody(append ? currentBody + storageBody : storageBody),
        };

        if (!string.IsNullOrEmpty(spaceId))
        {
            body["spaceId"] = spaceId;
        }

        using var response = await _jira.RequestAsync(HttpMethod.Put, $"/wiki/api/v2/pages/{pageId}", jsonBody: body, cancellationToken: cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var summary = BuildWriteSummary(doc.RootElement, fallbackSpaceKey: spaceKey);
        summary["previousVersion"] = currentVersion;
        summary["mode"] = append ? "append" : "replace";
        return summary;
    }

    private static JsonObject StorageBody(string storageValue) => new()
    {
        ["representation"] = "storage",
        ["value"] = storageValue,
    };

    /// <summary>Compact result of a create/update: id, title, spaceKey, versionNumber, url.</summary>
    private static JsonObject BuildWriteSummary(JsonElement root, string? fallbackSpaceKey)
    {
        var id = SafeString(root, "id");
        var spaceKey = root.TryGetProperty("space", out var space) && space.ValueKind == JsonValueKind.Object
            ? SafeString(space, "key")
            : null;

        var summary = new JsonObject
        {
            ["id"] = id,
            ["title"] = SafeString(root, "title"),
            ["spaceKey"] = spaceKey ?? fallbackSpaceKey,
            ["versionNumber"] = root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Object &&
                                version.TryGetProperty("number", out var number) && number.ValueKind == JsonValueKind.Number
                ? number.GetInt64()
                : (long?)null,
        };

        if (root.TryGetProperty("_links", out var links) && links.ValueKind == JsonValueKind.Object)
        {
            var baseUrl = links.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var webui = links.TryGetProperty("webui", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            if (!string.IsNullOrEmpty(baseUrl))
            {
                summary["url"] = baseUrl.TrimEnd('/') + webui;
            }
            else if (!string.IsNullOrEmpty(webui))
            {
                summary["url"] = webui;
            }
        }

        return summary;
    }

    // ------------------------------------------------------------------
    // Body rendering
    // ------------------------------------------------------------------
    private static (JsonObject? Data, bool HasBody) BuildPage(JsonElement root, string? spaceKey)
    {
        var obj = new JsonObject
        {
            ["id"] = SafeString(root, "id"),
            ["title"] = SafeString(root, "title"),
            ["type"] = SafeString(root, "type") ?? "page",
            ["status"] = SafeString(root, "status"),
            ["spaceKey"] = spaceKey ?? SpaceKeyFromWebui(root),
            ["authorId"] = SafeString(root, "version", "authorId") ?? SafeString(root, "authorId"),
            ["createdAt"] = SafeString(root, "createdAt") ?? SafeString(root, "version", "createdAt"),
            ["versionNumber"] = root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Object
                ? (version.TryGetProperty("number", out var number) && number.ValueKind == JsonValueKind.Number ? number.GetInt64() : (long?)null)
                : null,
        };

        if (root.TryGetProperty("_links", out var links) && links.ValueKind == JsonValueKind.Object)
        {
            var baseUrl = links.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var webui = links.TryGetProperty("webui", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            if (!string.IsNullOrEmpty(baseUrl))
            {
                obj["url"] = baseUrl.TrimEnd('/') + webui;
            }
            else if (!string.IsNullOrEmpty(webui))
            {
                obj["url"] = webui;
            }
        }

        var (hasBody, text, html) = ExtractBody(root);
        obj["body_text"] = text;
        obj["body_html"] = html ?? "";
        obj["has_body"] = hasBody;

        return (obj, hasBody);
    }

    /// <summary>Extract the space key from a v2 page's <c>_links.webui</c> (<c>/spaces/KEY/pages/...</c>).</summary>
    private static string? SpaceKeyFromWebui(JsonElement root)
    {
        if (!root.TryGetProperty("_links", out var links) || links.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var webui = SafeString(links, "webui");
        if (string.IsNullOrEmpty(webui))
        {
            return null;
        }

        const string marker = "/spaces/";
        var markerIndex = webui.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return null;
        }

        var start = markerIndex + marker.Length;
        var end = webui.IndexOf('/', start);
        var key = end < 0 ? webui[start..] : webui[start..end];
        return string.IsNullOrEmpty(key) ? null : Uri.UnescapeDataString(key);
    }

    /// <summary>Parse the opaque <c>cursor</c> out of a v2 <c>_links.next</c> URL.</summary>
    private static string? ExtractNextCursor(JsonElement root)
    {
        if (!root.TryGetProperty("_links", out var links) || links.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var next = SafeString(links, "next");
        if (string.IsNullOrEmpty(next))
        {
            return null;
        }

        var queryIndex = next.IndexOf('?');
        if (queryIndex < 0)
        {
            return null;
        }

        var query = next[(queryIndex + 1)..];
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            if (string.Equals(Uri.UnescapeDataString(part[..equals]), "cursor", StringComparison.Ordinal))
            {
                var value = part[(equals + 1)..];
                return string.IsNullOrEmpty(value) ? null : Uri.UnescapeDataString(value);
            }
        }

        return null;
    }

    /// <summary>
    /// Extract a readable body from a page payload. The Confluence API returns every representation
    /// as <c>{value: "&lt;string&gt;", representation: ...}</c>: <c>body.atlas_doc_format.value</c> is a
    /// JSON-stringified ADF document (best fidelity), while <c>body.storage.value</c> is HTML
    /// (converted with <see cref="HtmlToText"/>). ADF wins when parseable; HTML is the fallback.
    /// </summary>
    private static (bool HasBody, string Text, string? Html) ExtractBody(JsonElement root)
    {
        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
        {
            return (false, "", null);
        }

        // 1) atlas_doc_format: a JSON-string ADF document. ADF text nodes are rendered verbatim,
        // so literal placeholders like <bonusId> survive as plain text.
        if (body.TryGetProperty("atlas_doc_format", out var adfObj) && adfObj.ValueKind == JsonValueKind.Object &&
            adfObj.TryGetProperty("value", out var adfValue) && adfValue.ValueKind == JsonValueKind.String)
        {
            var adfText = AdfJsonStringToText(adfValue.GetString());
            if (!string.IsNullOrWhiteSpace(adfText))
            {
                return (true, adfText, null);
            }
        }

        // 2) storage: HTML. Keep the HTML as a pragmatic fallback for the model.
        if (body.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.Object &&
            storage.TryGetProperty("value", out var storageValue) && storageValue.ValueKind == JsonValueKind.String)
        {
            var html = storageValue.GetString() ?? "";
            var text = HtmlToText.Convert(html);
            return (text.Length > 0 || html.Length > 0,
                text.Length > 0 ? text : html,
                html);
        }

        return (false, "", null);
    }

    /// <summary>Render a JSON-string ADF document (from <c>atlas_doc_format.value</c>) to plain text.</summary>
    private static string AdfJsonStringToText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        try
        {
            return ConfluenceAdf.AdfToText(JsonNode.Parse(raw)) ?? "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>Build a compact search hit: id/title/spaceKey/type/url plus optional body fields.</summary>
    private static JsonObject BuildSearchItem(JsonElement item, bool includeBody)
    {
        var hit = new JsonObject
        {
            ["id"] = SafeString(item, "id"),
            ["type"] = SafeString(item, "type"),
            ["title"] = SafeString(item, "title"),
            ["spaceKey"] = item.TryGetProperty("space", out var space) && space.ValueKind == JsonValueKind.Object
                ? SafeString(space, "key")
                : null,
        };

        if (item.TryGetProperty("_links", out var links) && links.ValueKind == JsonValueKind.Object)
        {
            var baseUrl = links.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var webui = links.TryGetProperty("webui", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            if (!string.IsNullOrEmpty(baseUrl))
            {
                hit["url"] = baseUrl.TrimEnd('/') + webui;
            }
            else if (!string.IsNullOrEmpty(webui))
            {
                hit["url"] = webui;
            }
        }

        if (includeBody && item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            // The v1 search endpoint returns body.storage as HTML (not ADF).
            if (body.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.Object &&
                storage.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
            {
                var html = value.GetString() ?? "";
                var text = HtmlToText.Convert(html);
                hit["excerpt"] = Cap(text.Length > 0 ? text : html, 4_000);
            }
        }

        return hit;
    }

    private static string? SafeString(JsonElement obj, params string[] path)
    {
        JsonElement current = obj;
        foreach (var key in path)
        {
            if (!current.TryGetProperty(key, out var next))
            {
                return null;
            }

            current = next;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : current.ToString();
    }

    private static string Cap(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        return text[..maxChars] + $"\n[… truncated at {maxChars} chars]";
    }
}
