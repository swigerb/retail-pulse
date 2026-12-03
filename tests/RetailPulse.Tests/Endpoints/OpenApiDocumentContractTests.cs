using System.Net;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetailPulse.Api.Endpoints;
using RetailPulse.Api.Models;
using RetailPulse.Contracts;

namespace RetailPulse.Tests.Endpoints;

/// <summary>
/// Runtime contract for the OpenAPI document the API publishes at <c>/openapi/v1.json</c>.
/// <para>
/// <c>Microsoft.AspNetCore.OpenApi</c> and <c>Microsoft.OpenApi</c> have to be a matching pair.
/// A mismatch compiles, builds and starts cleanly and only fails when the document is
/// generated, so the only way to catch it is to generate the document. This test generates it
/// in-process from the REAL <see cref="ChatEndpoints.MapChatEndpoints"/> map and checks the
/// parts of the contract that clients depend on: the OpenAPI 3 envelope, the chat routes and
/// the <see cref="ChatRequest"/> schema. It does not snapshot the document, so framework
/// formatting changes do not break it.
/// </para>
/// <para>
/// <c>Program.cs</c> cannot be hosted in-process (it fails fast without Azure credentials), so
/// this follows the neighbouring chat-endpoint tests: a slim <see cref="WebApplication"/> on a
/// <see cref="TestServer"/> with the real endpoint map. <c>Program.cs</c> only adds
/// <c>AddOpenApi()</c> and, in Development, <c>MapOpenApi()</c>; the test makes the same two
/// calls itself, so it does not cover that wiring.
/// </para>
/// </summary>
public sealed class OpenApiDocumentContractTests
{
    [Fact]
    public async Task GeneratedDocument_IsOpenApi3_AndDescribesTheRealChatContract()
    {
        await using WebApplication app = BuildChatEndpointHost();
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync("/openapi/v1.json");
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the OpenAPI document has to generate; response body: {0}", body);

        using var document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;

        At(root, "openapi").GetString().Should().StartWith("3.", "the API publishes an OpenAPI 3 document");
        At(root, "info", "title").GetString().Should().NotBeNullOrWhiteSpace("the document needs a title");

        string[] operations =
        [
            .. At(root, "paths").EnumerateObject().SelectMany(
                path => path.Value.EnumerateObject().Select(operation => $"{operation.Name.ToUpperInvariant()} {path.Name}")),
        ];
        operations.Should().Contain(
            ["POST /api/chat", "POST /api/chat/stream", "GET /api/info"],
            "these routes come from MapChatEndpoints and are part of the published contract");

        string[] chatRequestProperties = [.. At(root, "components", "schemas", "ChatRequest", "properties").EnumerateObject().Select(property => property.Name)];
        chatRequestProperties.Should().Contain(
            ["message", "sessionId", "user", "history"],
            "ChatRequest is the JSON body clients send to POST /api/chat");

        At(root, "paths", "/api/chat", "post", "requestBody", "content", "application/json", "schema", "$ref")
            .GetString().Should().EndWith("/schemas/ChatRequest", "POST /api/chat takes ChatRequest as its JSON body");
    }

    private static JsonElement At(JsonElement root, params string[] path)
    {
        JsonElement current = root;
        for (int depth = 0; depth < path.Length; depth++)
        {
            string walked = string.Join(" > ", path.Take(depth + 1));
            current.ValueKind.Should().Be(JsonValueKind.Object, "'{0}' has to be a JSON object to contain '{1}'", string.Join(" > ", path.Take(depth)), path[depth]);
            current.TryGetProperty(path[depth], out JsonElement next).Should().BeTrue(
                "the OpenAPI document has to contain '{0}'; present at that level: [{1}]",
                walked,
                string.Join(", ", current.EnumerateObject().Select(property => property.Name)));
            current = next;
        }

        return current;
    }

    private static WebApplication BuildChatEndpointHost()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLogging();
        builder.Services.AddRouting();
        builder.Services.AddSignalR();

        // A direct AddOpenApi() call makes the package's source generator emit an interceptor that
        // this project does not enable (CS9137). Taking the method group avoids the interception
        // without touching the project file; the generated document is not affected.
        Func<IServiceCollection, IServiceCollection> addOpenApi = OpenApiServiceCollectionExtensions.AddOpenApi;
        addOpenApi(builder.Services);
        RegisterApiTypesAsServices(builder.Services);

        WebApplication app = builder.Build();
        app.MapOpenApi();
        app.MapChatEndpoints(new AgentDefinition { Name = "test" });
        return app;
    }

    // A handler parameter whose type is registered in DI is bound as a service, anything else that
    // is a class becomes the request body, so the endpoint map can only be built once every
    // collaborator type is registered (the same trick EndpointAuthorizationCoverageTests uses).
    // The request DTO is then un-registered so it is read as the JSON body again.
    private static void RegisterApiTypesAsServices(IServiceCollection services)
    {
        Assembly[] assemblies = [typeof(AgentDefinition).Assembly, typeof(ChatRequest).Assembly];
        IEnumerable<Type> serviceTypes = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => (type.IsInterface || type.IsClass) && !type.IsGenericTypeDefinition);

        foreach (Type type in serviceTypes)
        {
            services.AddScoped(type, static _ => null!);
        }

        services.RemoveAll<ChatRequest>();
    }
}
