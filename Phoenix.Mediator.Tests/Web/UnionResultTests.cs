#if NET11_0_OR_GREATER
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Phoenix.Mediator.Abstractions;
using Phoenix.Mediator.Mediator;
using Phoenix.Mediator.Tests.Infrastructure;
using Phoenix.Mediator.Web;
using Phoenix.Mediator.Wrappers;
using Xunit;

namespace Phoenix.Mediator.Tests;

/// <summary>
/// A handler returning a C# union, <c>union PlaceOrderResult(OrderDto, ErrorResponse)</c>, is answered as the case it
/// returned, and the endpoint documents only the cases a <c>200</c> can carry.
/// </summary>
public sealed class UnionResultTests
{
    // ------------------------------------------------------------------
    // The response
    // ------------------------------------------------------------------

    [Fact]
    public async Task SuccessCase_Answers200WithTheCaseAsTheBody()
    {
        var (status, body) = await SendAsync(new UnionPayload("ok"));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("""{"name":"ok"}""", body);
    }

    // It used to be a 200 with {"httpStatusCode":409,"errors":[...]} as its body.
    [Fact]
    public async Task ErrorResponseCase_AnswersWithItsStatusAndTheErrorsBody()
    {
        var (status, body) = await SendAsync(new ErrorResponse(HttpStatusCode.Conflict, ["already exists"]));

        Assert.Equal(StatusCodes.Status409Conflict, status);
        AssertErrorsBody(body, "already exists");
    }

    [Fact]
    public async Task ErrorResponseCase_OfANestedUnion_AnswersWithItsStatus()
    {
        var (status, body) = await SendAsync(new UnionNested(new ErrorResponse(HttpStatusCode.NotFound, ["gone"])));

        Assert.Equal(StatusCodes.Status404NotFound, status);
        AssertErrorsBody(body, "gone");
    }

    [Fact]
    public async Task HttpResultCase_IsPassedThrough()
    {
        var (status, body) = await SendAsync(new UnionHttpResult());

        Assert.Equal(StatusCodes.Status418ImATeapot, status);
        Assert.Equal(string.Empty, body);
    }

    // A union that holds nothing is a handler returning null.
    [Theory]
    [InlineData(EmptyResponseStatusCode.NoContent, StatusCodes.Status204NoContent)]
    [InlineData(EmptyResponseStatusCode.Ok, StatusCodes.Status200OK)]
    public async Task NoCase_AnswersWithTheConfiguredEmptyStatus(EmptyResponseStatusCode configured, int expected)
    {
        var (status, body) = await SendAsync(default, configured);

        Assert.Equal(expected, status);
        Assert.Equal(string.Empty, body);
    }

    // The union itself is what gets written, so a converter that adds a discriminator, for instance, keeps working.
    [Fact]
    public async Task SuccessCase_IsWrittenByTheUnionsOwnJsonConverter()
    {
        await using var app = CreateApp();
        app.Get("converted", static () => (UnionConverted)new UnionPayload("ok"));
        app.Get("converted-error", static () => (UnionConverted)new ErrorResponse(HttpStatusCode.Conflict, ["no"]));

        Assert.Equal((StatusCodes.Status200OK, "\"converted\""), await GetAsync(app, "converted"));
        Assert.Equal(StatusCodes.Status409Conflict, (await GetAsync(app, "converted-error")).Status);
    }

    // ------------------------------------------------------------------
    // The documented 200
    // ------------------------------------------------------------------

    [Fact]
    public async Task Documented200_LeavesOutTheErrorCase_WhenTheRequestIsAParameter()
    {
        await using var app = CreateApp();
        app.Post("union-doc", static (ISender sender, UnionOrErrorRequest request, CancellationToken ct) => sender.Send(request, ct));

        Assert.Equal([typeof(UnionPayload)], OkTypes(app, "union-doc"));
    }

    // Here the only 200 is the one ASP.NET Core infers from what the delegate returns.
    [Fact]
    public async Task Documented200_LeavesOutTheErrorCase_WhenOnlyTheReturnTypeSaysSo()
    {
        await using var app = CreateApp();
        app.Get("union-doc", static (ISender sender, CancellationToken ct) => sender.Send(new UnionOrErrorRequest(), ct));

        Assert.Equal([typeof(UnionPayload)], OkTypes(app, "union-doc"));
    }

    [Fact]
    public async Task Documented200_ListsEverySuccessCase_NestedUnionsIncluded()
    {
        await using var app = CreateApp();
        app.Post("union-doc", static (ISender sender, UnionRequest request, CancellationToken ct) => sender.Send(request, ct));

        Assert.Equal([typeof(int), typeof(UnionPayload)], OkTypes(app, "union-doc").OrderBy(static type => type!.Name));
    }

    [Fact]
    public async Task Documented200_KeepsTheUnion_WhenEveryCaseIsASuccess()
    {
        await using var app = CreateApp();
        app.Get("union-doc", static () => (UnionOfSuccesses)1);

        Assert.Equal([typeof(UnionOfSuccesses)], OkTypes(app, "union-doc"));
    }

    [Fact]
    public async Task Documented200_IsTheOneTheAppDeclares()
    {
        await using var app = CreateApp();
        app.Post("union-doc", static (ISender sender, UnionRequest request, CancellationToken ct) => sender.Send(request, ct))
            .Produces<string>();

        Assert.Equal([typeof(string)], OkTypes(app, "union-doc"));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static WebApplication CreateApp(EmptyResponseStatusCode emptyResponseStatusCode = EmptyResponseStatusCode.NoContent)
    {
        var builder = TestApps.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMediator(options => options.EmptyResponseStatusCode = emptyResponseStatusCode);
        builder.Services.AddTransient<IRequestHandler<UnionRequest, UnionResult>, UnionRequestHandler>();
        builder.Services.AddTransient<IRequestHandler<UnionOrErrorRequest, UnionOrError>, UnionOrErrorRequestHandler>();
        return builder.Build();
    }

    private static async Task<(int Status, string Body)> SendAsync(
        UnionResult result,
        EmptyResponseStatusCode emptyResponseStatusCode = EmptyResponseStatusCode.NoContent)
    {
        await using var app = CreateApp(emptyResponseStatusCode);
        app.Get("union", (ISender sender, CancellationToken ct) => sender.Send(new UnionRequest { Result = result }, ct));

        return await GetAsync(app, "union");
    }

    private static async Task<(int Status, string Body)> GetAsync(WebApplication app, string path)
    {
        if (!app.Lifetime.ApplicationStarted.IsCancellationRequested)
            await app.StartAsync();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static void AssertErrorsBody(string body, string expectedError)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(["errors", "traceId"], json.RootElement.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(expectedError, Assert.Single(json.RootElement.GetProperty("errors").EnumerateArray()).GetString());
    }

    private static Type?[] OkTypes(WebApplication app, string route)
    {
        return app.Endpoint(route).Metadata
            .OfType<IProducesResponseTypeMetadata>()
            .Where(static response => response.StatusCode == StatusCodes.Status200OK)
            .Select(static response => response.Type)
            .ToArray();
    }
}

public sealed record UnionPayload(string Name);

public union UnionNested(int, ErrorResponse);

public union UnionResult(UnionPayload, ErrorResponse, UnionNested, UnionHttpResult);

public union UnionOrError(UnionPayload, ErrorResponse);

public union UnionOfSuccesses(UnionPayload, int);

[JsonConverter(typeof(UnionConvertedJsonConverter))]
public union UnionConverted(UnionPayload, ErrorResponse);

public sealed class UnionConvertedJsonConverter : JsonConverter<UnionConverted>
{
    public override UnionConverted Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, UnionConverted value, JsonSerializerOptions options)
        => writer.WriteStringValue("converted");
}

public sealed class UnionHttpResult : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status418ImATeapot;
        return Task.CompletedTask;
    }
}

public sealed class UnionRequest : IRequest<UnionResult>
{
    [JsonIgnore]
    public UnionResult Result { get; init; }
}

public sealed class UnionRequestHandler : IRequestHandler<UnionRequest, UnionResult>
{
    public Task<UnionResult> Handle(UnionRequest request, CancellationToken cancellationToken) => Task.FromResult(request.Result);
}

public sealed class UnionOrErrorRequest : IRequest<UnionOrError>
{
}

public sealed class UnionOrErrorRequestHandler : IRequestHandler<UnionOrErrorRequest, UnionOrError>
{
    public Task<UnionOrError> Handle(UnionOrErrorRequest request, CancellationToken cancellationToken)
        => Task.FromResult<UnionOrError>(new UnionPayload("ok"));
}
#endif
