using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using ShoppingListServer.Tests.Support;

namespace ShoppingListServer.Tests;

/// <summary>
/// End-to-end tests that talk to the API over a real Kestrel socket instead of the
/// in-memory TestServer. They cover reachability, endpoint availability, response
/// status/content and the shopping-list/article lifecycle.
/// </summary>
public sealed class LiveApiTests : IClassFixture<LiveApiWebApplicationFactory>
{
    private readonly LiveApiWebApplicationFactory _factory;

    public LiveApiTests(LiveApiWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Server_IsReachableOverTcp_AndHealthEndpointResponds()
    {
        using var client = _factory.CreateClient();
        var baseAddress = Assert.IsType<Uri>(client.BaseAddress);

        Assert.True(baseAddress.IsLoopback, $"Expected a loopback address, got {baseAddress}.");
        Assert.InRange(baseAddress.Port, 1, 65535);

        // Prove a real socket is listening — the in-memory TestServer has no TCP endpoint.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcpClient = new TcpClient();
        await tcpClient.ConnectAsync(baseAddress.Host.Trim('[', ']'), baseAddress.Port, timeout.Token);
        Assert.True(tcpClient.Connected, $"No Kestrel listener accepted a connection at {baseAddress}.");

        using var healthResponse = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Head, "/users/test"),
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
    }

    [Fact]
    public async Task SwaggerAndKnownEndpoints_AreAvailable_AndProtectedRoutesRejectAnonymousRequests()
    {
        using var client = _factory.CreateClient();

        using var swaggerUiResponse = await client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, swaggerUiResponse.StatusCode);
        Assert.Equal("text/html", swaggerUiResponse.Content.Headers.ContentType?.MediaType);

        using var swaggerResponse = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, swaggerResponse.StatusCode);
        Assert.Equal("application/json", swaggerResponse.Content.Headers.ContentType?.MediaType);

        using var document = await swaggerResponse.Content.ReadJsonDocumentAsync();
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(HasPath(paths, "/shopping/list"), "The OpenAPI document is missing /shopping/list.");
        Assert.True(HasPath(paths, "/shopping/lists"), "The OpenAPI document is missing /shopping/lists.");

        using var protectedResponse = await client.GetAsync("/shopping/lists");
        Assert.Equal(HttpStatusCode.Unauthorized, protectedResponse.StatusCode);
    }

    [Fact]
    public async Task CreateList_ReturnsCreatedList_AndItAppearsInTheListOverview()
    {
        var owner = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(owner);

        using var createResponse = await client.PostAsJsonAsync("/shopping/list", new
        {
            Name = "Live HTTP list",
            Category = "Groceries",
            DateString = string.Empty,
            Notes = "Created over a real socket",
            ProductList = Array.Empty<object>()
        });

        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        Assert.Equal("application/json", createResponse.Content.Headers.ContentType?.MediaType);

        using var createdDocument = await createResponse.Content.ReadJsonDocumentAsync();
        var created = createdDocument.RootElement;
        var syncId = created.GetProperty("syncId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(syncId));
        Assert.Equal("Live HTTP list", created.GetProperty("name").GetString());
        Assert.Equal("Groceries", created.GetProperty("category").GetString());
        Assert.Equal("Created over a real socket", created.GetProperty("notes").GetString());
        Assert.Equal(0, created.GetProperty("productList").GetArrayLength());

        using var listsResponse = await client.GetAsync("/shopping/lists");
        Assert.Equal(HttpStatusCode.OK, listsResponse.StatusCode);
        Assert.Equal("application/json", listsResponse.Content.Headers.ContentType?.MediaType);

        using var listsDocument = await listsResponse.Content.ReadJsonDocumentAsync();
        var overview = listsDocument.RootElement
            .EnumerateArray()
            .Single(list => list.GetProperty("syncId").GetString() == syncId);
        Assert.Equal("Live HTTP list", overview.GetProperty("name").GetString());

        using var detailResponse = await client.GetAsync($"/shopping/list/{syncId}");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        Assert.Equal("application/json", detailResponse.Content.Headers.ContentType?.MediaType);

        using var detailDocument = await detailResponse.Content.ReadJsonDocumentAsync();
        var detail = detailDocument.RootElement;
        Assert.Equal(syncId, detail.GetProperty("syncId").GetString());
        Assert.Equal("Live HTTP list", detail.GetProperty("name").GetString());
        Assert.Equal("Created over a real socket", detail.GetProperty("notes").GetString());
    }

    [Fact]
    public async Task Article_CanBeAddedReadUpdatedRenamedAndRemoved()
    {
        var owner = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(owner);
        var syncId = await CreateListAsync(client, "Article lifecycle");

        using var addResponse = await client.PatchAsJsonAsync("/shopping/product", new
        {
            ShoppingListId = syncId,
            NewProduct = new
            {
                Item = new { Name = "Milk" },
                Count = 2,
                Checked = false
            }
        });
        Assert.Equal(HttpStatusCode.OK, addResponse.StatusCode);

        var list = await GetListAsync(client, syncId);
        var milk = FindArticle(list, "Milk");
        Assert.Equal(2, milk.GetProperty("count").GetInt32());
        Assert.False(milk.GetProperty("checked").GetBoolean());

        using var updateResponse = await client.PatchAsJsonAsync("/shopping/product", new
        {
            ShoppingListId = syncId,
            NewProduct = new
            {
                Item = new { Name = "Milk" },
                Count = 3,
                Checked = true
            }
        });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        list = await GetListAsync(client, syncId);
        milk = FindArticle(list, "Milk");
        Assert.Equal(3, milk.GetProperty("count").GetInt32());
        Assert.True(milk.GetProperty("checked").GetBoolean());

        using var renameResponse = await client.PatchAsJsonAsync("/shopping/item", new
        {
            ShoppingListId = syncId,
            OldItemName = "Milk",
            NewItem = new { Name = "Oat Milk" }
        });
        Assert.Equal(HttpStatusCode.OK, renameResponse.StatusCode);

        list = await GetListAsync(client, syncId);
        var articles = list.GetProperty("productList").EnumerateArray().ToList();
        var renamed = articles.Single(article => article.GetProperty("item").GetProperty("name").GetString() == "Oat Milk");
        Assert.Equal(3, renamed.GetProperty("count").GetInt32());
        Assert.DoesNotContain(articles, article => article.GetProperty("item").GetProperty("name").GetString() == "Milk");

        using var removeResponse = await client.DeleteAsJsonAsync("/shopping/item", new
        {
            ShoppingListId = syncId,
            ItemName = "Oat Milk"
        });
        Assert.Equal(HttpStatusCode.OK, removeResponse.StatusCode);

        list = await GetListAsync(client, syncId);
        Assert.Empty(list.GetProperty("productList").EnumerateArray());
    }

    [Fact]
    public async Task DeleteList_RemovesItFromTheApi()
    {
        var owner = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(owner);
        var syncId = await CreateListAsync(client, "Delete me");

        using var deleteResponse = await client.DeleteAsync($"/shopping/list/{syncId}?deleteForEveryone=true");
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        using var detailResponse = await client.GetAsync($"/shopping/list/{syncId}");
        Assert.Equal(HttpStatusCode.NotFound, detailResponse.StatusCode);

        using var listsResponse = await client.GetAsync("/shopping/lists");
        Assert.Equal(HttpStatusCode.OK, listsResponse.StatusCode);

        using var listsDocument = await listsResponse.Content.ReadJsonDocumentAsync();
        Assert.DoesNotContain(
            listsDocument.RootElement.EnumerateArray(),
            list => list.GetProperty("syncId").GetString() == syncId);
    }

    private static async Task<string> CreateListAsync(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync("/shopping/list", new
        {
            Name = name,
            Category = "Groceries",
            DateString = string.Empty,
            Notes = "Created over real HTTP",
            ProductList = Array.Empty<object>()
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = await response.Content.ReadJsonDocumentAsync();
        var syncId = document.RootElement.GetProperty("syncId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(syncId));
        return syncId!;
    }

    private static async Task<JsonElement> GetListAsync(HttpClient client, string syncId)
    {
        using var response = await client.GetAsync($"/shopping/list/{syncId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var document = await response.Content.ReadJsonDocumentAsync();
        return document.RootElement.Clone();
    }

    private static JsonElement FindArticle(JsonElement list, string name)
    {
        return list.GetProperty("productList")
            .EnumerateArray()
            .Single(article => article.GetProperty("item").GetProperty("name").GetString() == name);
    }

    private static bool HasPath(JsonElement paths, string expectedPath)
    {
        return paths.EnumerateObject()
            .Any(path => string.Equals(path.Name, expectedPath, StringComparison.OrdinalIgnoreCase));
    }

    private static string UniqueEmail()
    {
        return $"live-api-{Guid.NewGuid():N}@example.test";
    }
}
