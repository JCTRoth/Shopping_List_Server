using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using ShoppingListServer.Models;
using ShoppingListServer.Models.ShoppingData;
using ShoppingListServer.Tests.Support;

namespace ShoppingListServer.Tests;

/// <summary>
/// Exercises the publicly reachable surface with malformed input, expired
/// credentials, and permission boundaries. These are the regression tests for
/// the "external trigger" hardening pass.
/// </summary>
public sealed class ExternalInputTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public ExternalInputTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task MalformedOrMissingBodies_ReturnClientErrors()
    {
        using var anonymous = _factory.CreateClient();
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var authenticated = _factory.CreateAuthenticatedClient(user);

        var anonymousCases = new (string Method, string Path, object? Body)[]
        {
            ("POST", "/users/register", new { }),
            ("POST", "/users/register", null),
            ("POST", "/users/authenticate", new { }),
            ("POST", "/users/register_apple", new { }),
            ("POST", "/users/register_google", new { }),
            ("POST", "/users/register_facebook", new { }),
            ("POST", "/rp/requestcode", new { }),
            ("POST", "/rp/codevalid", new { }),
            ("POST", "/rp/resetpassword", new { })
        };

        foreach (var testCase in anonymousCases)
        {
            using var response = await SendAsync(anonymous, testCase.Method, testCase.Path, testCase.Body);
            Assert.True(
                response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType,
                $"{testCase.Method} {testCase.Path} returned {(int)response.StatusCode} ({response.StatusCode}).");
        }

        var authenticatedCases = new (string Method, string Path, object? Body)[]
        {
            ("POST", "/users/contact", new { }),
            ("PATCH", "/users/contact", new { }),
            ("POST", "/users/contact_share_id", new { }),
            ("POST", "/users/register_fcm_token", new { }),
            ("POST", "/users/unregister_fcm_token", new { }),
            ("POST", "/users/profile_picture_transformation", new { }),
            ("POST", "/shopping/list", new { }),
            ("PATCH", "/shopping/item", new { }),
            ("PATCH", "/shopping/listproperty", new { }),
            ("PATCH", "/shopping/product", new { }),
            ("PUT", "/shopping/listpermission", new { }),
            ("POST", "/shopping/list_share_id", new { })
        };

        foreach (var testCase in authenticatedCases)
        {
            using var response = await SendAsync(authenticated, testCase.Method, testCase.Path, testCase.Body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task UnknownUserOrWrongPassword_ReturnsTheSameGenericError()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateClient();

        using var unknown = await client.PostAsJsonAsync("/users/authenticate", new
        {
            Email = UniqueEmail(),
            Password = "Password123!"
        });
        using var wrongPassword = await client.PostAsJsonAsync("/users/authenticate", new
        {
            Email = user.Email,
            Password = "WrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        Assert.Equal(
            await unknown.Content.ReadAsStringAsync(),
            await wrongPassword.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Registration_RejectsWeakOrMissingPassword()
    {
        using var client = _factory.CreateClient();

        using var weak = await client.PostAsJsonAsync("/users/register", new
        {
            EMail = UniqueEmail(),
            Username = "weak-password",
            Password = "short"
        });
        using var missing = await client.PostAsJsonAsync("/users/register", new
        {
            EMail = UniqueEmail(),
            Username = "missing-password"
        });

        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task ExpiredJwt_IsRejected()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateClient();

        var handler = new JwtSecurityTokenHandler();
        var key = Encoding.UTF8.GetBytes(TestWebApplicationFactory.JwtSecret);
        string expiredToken = handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Email, user.Email),
                new Claim(ClaimTypes.Role, user.Role)
            }),
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = DateTime.UtcNow.AddMinutes(-10),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256Signature)
        }));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", expiredToken);
        using var response = await client.GetAsync($"/users/{user.Id}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ProfilePicture_RejectsUnsupportedTypeAndOversizedUpload()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(user);

        using var unsupported = CreateProfilePictureContent(
            Encoding.UTF8.GetBytes("<script>alert(1)</script>"),
            "text/html");
        using var unsupportedResponse = await client.PostAsync("/users/profile_picture", unsupported);
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedResponse.StatusCode);

        using var oversized = CreateProfilePictureContent(new byte[6 * 1024 * 1024], "image/jpeg");
        using var oversizedResponse = await client.PostAsync("/users/profile_picture", oversized);
        Assert.True(
            oversizedResponse.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge,
            $"Unexpected status for oversized upload: {oversizedResponse.StatusCode}");

        using var infoResponse = await client.GetAsync($"/users/profile_picture_info/{user.Id}");
        Assert.Equal(HttpStatusCode.NotFound, infoResponse.StatusCode);
    }

    [Fact]
    public async Task ProfilePicture_RejectsMalformedMetadata_AndDisablesSniffing()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(user);

        using var malformed = CreateProfilePictureContent(
            new byte[] { 1, 2, 3 },
            "image/jpeg",
            "{ this is not json");
        using var malformedResponse = await client.PostAsync("/users/profile_picture", malformed);
        Assert.Equal(HttpStatusCode.BadRequest, malformedResponse.StatusCode);

        using var valid = CreateProfilePictureContent(new byte[] { 1, 2, 3 }, "image/jpeg");
        using var validResponse = await client.PostAsync("/users/profile_picture", valid);
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);

        using var pictureResponse = await client.GetAsync($"/users/profile_picture/{user.Id}");
        Assert.Equal(HttpStatusCode.OK, pictureResponse.StatusCode);
        Assert.Contains("nosniff", pictureResponse.Headers.GetValues("X-Content-Type-Options"));
    }

    [Fact]
    public async Task ListPermissions_RequireReadAccess()
    {
        var owner = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        var outsider = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var ownerClient = _factory.CreateAuthenticatedClient(owner);
        using var outsiderClient = _factory.CreateAuthenticatedClient(outsider);

        var list = await _factory.CreateListAsync(owner, "Private permissions list");

        using var ownerResponse = await ownerClient.GetAsync($"/shopping/listpermission/{list.SyncId}");
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);

        using var outsiderResponse = await outsiderClient.GetAsync($"/shopping/listpermission/{list.SyncId}");
        Assert.Equal(HttpStatusCode.Forbidden, outsiderResponse.StatusCode);

        using var unknownResponse = await outsiderClient.GetAsync($"/shopping/listpermission/{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);
    }

    [Fact]
    public async Task MemberCannotGrantMorePermissionThanTheyHave()
    {
        var owner = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        var member = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        var target = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var ownerClient = _factory.CreateAuthenticatedClient(owner);
        using var memberClient = _factory.CreateAuthenticatedClient(member);

        var list = await _factory.CreateListAsync(owner, "Delegated permissions list");
        using var grantMember = await ownerClient.PutAsJsonAsync("/shopping/listpermission", new
        {
            Item1 = member.Id,
            Item2 = list.SyncId,
            Item3 = "WriteAndAddPermission"
        });
        Assert.Equal(HttpStatusCode.OK, grantMember.StatusCode);

        using var escalate = await memberClient.PutAsJsonAsync("/shopping/listpermission", new
        {
            Item1 = target.Id,
            Item2 = list.SyncId,
            Item3 = "All"
        });
        Assert.Equal(HttpStatusCode.Forbidden, escalate.StatusCode);

        using var allowed = await memberClient.PutAsJsonAsync("/shopping/listpermission", new
        {
            Item1 = target.Id,
            Item2 = list.SyncId,
            Item3 = "Read"
        });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task FirebaseTestEndpoint_RequiresAdmin()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var anonymous = _factory.CreateClient();
        using var authenticated = _factory.CreateAuthenticatedClient(user);

        using var anonymousResponse = await anonymous.PostAsJsonAsync(
            "/shopping/test_firebase_push_message",
            new { Item1 = "token", Item2 = "body" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var authenticatedResponse = await authenticated.PostAsJsonAsync(
            "/shopping/test_firebase_push_message",
            new { Item1 = "token", Item2 = "body" });
        Assert.Equal(HttpStatusCode.Forbidden, authenticatedResponse.StatusCode);
    }

    [Fact]
    public async Task ResetPasswordRequest_DoesNotRevealWhetherAnAccountExists()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateClient();

        using var known = await client.PostAsJsonAsync("/rp/requestcode", new { Item1 = user.Email });
        using var unknown = await client.PostAsJsonAsync("/rp/requestcode", new { Item1 = UniqueEmail() });

        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
    }

    [Fact]
    public async Task UnknownProfilePictureTarget_ReturnsNotFoundForNonAdmins()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(user);
        string unknownId = Guid.NewGuid().ToString("N");

        using var info = await client.GetAsync($"/users/profile_picture_info/{unknownId}");
        using var picture = await client.GetAsync($"/users/profile_picture/{unknownId}");

        Assert.Equal(HttpStatusCode.NotFound, info.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, picture.StatusCode);
    }

    [Fact]
    public async Task UnknownShareIds_ReturnNotFound()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(user);
        string unknown = Guid.NewGuid().ToString("N");

        using var contactLookup = await client.GetAsync($"/users/contact_share_id/{unknown}");
        using var contactAdd = await client.PostAsJsonAsync("/users/contact_share_id", new { Item1 = unknown });
        using var listLookup = await client.GetAsync($"/shopping/list_share_id/{unknown}");
        using var listAdd = await client.PostAsJsonAsync("/shopping/list_share_id", new { Item1 = unknown });

        Assert.Equal(HttpStatusCode.NotFound, contactLookup.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, contactAdd.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, listLookup.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, listAdd.StatusCode);
    }

    [Fact]
    public async Task ProfilePictureWithoutFile_ReturnsBadRequest()
    {
        var user = await _factory.CreateUserAsync(UniqueEmail(), "Password123!");
        using var client = _factory.CreateAuthenticatedClient(user);

        using var content = new MultipartFormDataContent
        {
            { new StringContent("{}"), "jsonString" }
        };
        using var response = await client.PostAsync("/users/profile_picture", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, object? body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    private static MultipartFormDataContent CreateProfilePictureContent(
        byte[] bytes,
        string contentType,
        string? jsonString = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", "profile.bin");
        if (jsonString != null)
        {
            content.Add(new StringContent(jsonString), "jsonString");
        }

        return content;
    }

    private static string UniqueEmail()
    {
        return $"external-{Guid.NewGuid():N}@example.test";
    }
}
