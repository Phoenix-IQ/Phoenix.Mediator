---
name: phoenix-mediator
description: How to use the Phoenix.Mediator NuGet packages in an ASP.NET Core Minimal API - requests, handlers, endpoint groups, responses, errors, validation, pipeline behaviors, roles, uploads and logging. Use when a project references Phoenix.Mediator (or Phoenix.Mediator.All, .Validation, .Sentry, .Serilog) and the task adds or changes an endpoint, request, handler or validator, changes the setup in Program.cs, or upgrades the package.
---

# Using Phoenix.Mediator

An endpoint sends a request through `ISender`, a handler answers it, and the endpoint helpers turn the answer into the
HTTP response. Endpoints hold no logic.

## Check the version first

Find the version in the `.csproj` files or `Directory.Packages.props`. This page describes **4.0.0** (.NET 10 and 11).
Write code for the version the project has, the way its existing endpoints do, and don't upgrade it unless asked.

| Project is on | What differs |
|---|---|
| before 4.0.0 | No `Query` helper. A C# union isn't mapped: an `ErrorResponse` in one is sent with a `200`. |
| before 3.0.0 | Endpoints return `sender.SendAsApiResult(x, ct)`, not `sender.Send(x, ct)`. |
| before 2.4.0 | `AddMediatorValidation(assembly)` needs the assembly passed to it. |
| before 2.3.0 | Groups override `Map(WebApplication app)`. No `AddMediatorBehavior`, `IRequestBehavior`, `ExceptionHandlingOptions`, `RoutePrefix`, `MissingHandlerHandling`, or `Unauthorized`/`Forbidden`/`ConflictException`: throw `HttpResponseException` instead. |
| before 2.0.6 | `[FromRoute]` and the like on a member of a body request do nothing: the body can set it. |
| before 2.0.0 | One package. `AddMediator(assembly)` also adds the validators and the validation and Sentry behaviors. |

The README of the exact version is in the NuGet cache, at `~/.nuget/packages/phoenix.mediator/<version>/README.md`. Read
it for anything not covered here. To upgrade, go through every "Upgrading" note between the two versions, in the README
of the new one.

## Setup

```csharp
using Phoenix.Mediator.Mediator;
using Phoenix.Mediator.Validation;
using Phoenix.Mediator.Web;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddMediator(typeof(PlaceOrderCommand).Assembly) // every assembly that holds handlers
    .AddMediatorValidation();                        // FluentValidation validators from the same assemblies

var app = builder.Build();
app.MapEndpoints(); // every endpoint group, the exception handling, and /health
app.Run();
```

- An endpoint group in an assembly that is neither the app nor passed to `AddMediator` needs `app.MapEndpoints(assembly)`.
- A prefix or a policy for every group goes in one place:
  `new MapEndpointsOptions { RoutePrefix = "api", ConfigureEndpoints = endpoints => endpoints.RequireAuthorization() }`.
- Handlers, validators and groups are discovered. Don't register them by hand.

## Adding a feature

```csharp
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Phoenix.Mediator.Abstractions;
using Phoenix.Mediator.Exceptions;
using Phoenix.Mediator.Web;
using Phoenix.Mediator.Wrappers;

public sealed record PlaceOrderCommand(int ProductId, int Quantity) : IRequest<SingleResponse<int>>;

public sealed class PlaceOrderCommandValidator : AbstractValidator<PlaceOrderCommand>
{
    public PlaceOrderCommandValidator() => RuleFor(x => x.Quantity).GreaterThan(0);
}

public sealed class PlaceOrderCommandHandler(IOrderStore orders) : IRequestHandler<PlaceOrderCommand, SingleResponse<int>>
{
    public async Task<SingleResponse<int>> Handle(PlaceOrderCommand request, CancellationToken cancellationToken)
    {
        if (!await orders.ProductExistsAsync(request.ProductId, cancellationToken))
            throw new NotFoundException("Product not found.");

        return new SingleResponse<int>(await orders.AddAsync(request.ProductId, request.Quantity, cancellationToken));
    }
}

public sealed class OrderEndpoints : BaseEndpointGroup // GroupName is "order": the class name without "Endpoints"
{
    public override void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(GroupName);

        group.Post("", (ISender sender, PlaceOrderCommand command, CancellationToken ct) => sender.Send(command, ct));

        // The route value is not read from the body, so the endpoint has to assign it.
        group.Put("{id:int}", (ISender sender, int id, UpdateOrderCommand command, CancellationToken ct) =>
            sender.Send(command with { Id = id }, ct));

        group.Get("", (ISender sender, [AsParameters] GetOrdersQuery query, CancellationToken ct) => sender.Send(query, ct));
    }
}

public sealed record UpdateOrderCommand([FromRoute] int Id, int Quantity) : IRequest; // no response

public sealed record GetOrdersQuery(int PageNum = 1, int PageSize = 20, string? Query = null) : IPagedRequest<OrderDto>;
```

A paged handler returns `new MultiResponse<OrderDto>(items, totalCount, request.PageSize)`.

Rules:

- **Map with `Get`, `Post`, `Put`, `Patch`, `Delete`, `Query` and the `...MultiPart` helpers, never `MapGet`/`MapPost`.**
  Only the helpers map results and document the responses.
- **Return what `sender.Send` returns.** Don't wrap it in `Results.Ok(...)`, and don't catch exceptions in an endpoint.
- Always pass the `CancellationToken` on.
- A member marked `[FromRoute]`, `[FromQuery]` or `[FromHeader]` is left out of the JSON body and stays at its default
  until the endpoint assigns it: `command with { Id = id }`. Use a record, or a class with setters.
- One handler per request, and one endpoint per route and method. A second one stops the app at startup.
- A group's constructor is for configuration only: its services are disposed once the routes are mapped. Take services
  as parameters of the endpoint, or better, in the handler.

## What the client gets

| The handler | Response |
|---|---|
| returns a value | `200` and the value as JSON |
| is an `IRequest` without a response, or returns `null` | `204` (`200` if `EmptyResponseStatusCode.Ok` is configured) |
| returns an `ErrorResponse` | its status and the error body |
| returns an `IResult` | that result, for a `202`, a redirect or a file |
| throws one of the exceptions below | its status and the error body |
| throws anything else | `500` with a generic message, unless you mapped the exception; its own message is never sent |

The error body is always `{"errors": ["..."], "traceId": "..."}`. Failed validation gives it too, with a `400`.

| Throw | Status |
|---|---|
| `BadRequestException` | `400` |
| `UnauthorizedException` | `401`: not signed in |
| `ForbiddenException` | `403`: signed in, not allowed |
| `NotFoundException` | `404` |
| `ConflictException` | `409` |
| `HttpResponseException(new ErrorResponse(status, [message]))` | any other |

`ArgumentException`, `KeyNotFoundException` and `UnauthorizedAccessException` are `500`s, so don't throw them for the
caller's mistakes. Map a library's exception once, instead of catching it in handlers:

```csharp
builder.Services.Configure<ExceptionHandlingOptions>(options => options
    .Map<DbUpdateConcurrencyException>(HttpStatusCode.Conflict, _ => "Someone else changed this record. Reload and try again."));
```

The helpers document `400`, `401`, `403`, `500` and the success response. Chain
`.Produces<ErrorsResponse>(StatusCodes.Status409Conflict)` for any other status.

**Returning errors as values (projects on `net11.0` only).** The response can be a C# union,
`public union PlaceOrderResult(OrderDto, ErrorResponse);`. The handler returns either one, and the client gets `200` with
the order or the error's own status. Follow whichever style the project already uses.

## When the task needs it

- **Search with a large filter:** `group.Query("search", (ISender sender, SearchOrdersQuery query, CancellationToken ct) => sender.Send(query, ct))`
  maps the HTTP `QUERY` method and binds the JSON body. It is missing from the OpenAPI document on .NET 10, and proxies
  and the CORS policy must allow the method. For a few simple filters, use `Get`.
- **Uploads:** `group.PostMultiPart("documents", (ISender sender, [FromForm] UploadDocumentCommand command, CancellationToken ct) => sender.Send(command, ct), disableAntiforgery: true)`.
  Pass `disableAntiforgery: true` only when the API authenticates with bearer tokens, not cookies. The default limit is
  5 MB (`maxRequestBodySize`).
- **Roles:** `.RequireRole(AppRole.Admin, AppRole.Manager)` with the project's role enum means either role. The enum name
  is the claim value, and case matters.
- **Something around every request:** implement `IRequestBehavior<TRequest>` and register it with
  `services.AddMediatorBehavior(typeof(TimingBehavior<>))`. The first one registered is the outermost.
- **Outside an endpoint** (jobs, services, tests): `await sender.Send(query, ct)` returns the response itself.

## Before you finish

1. Build, then start the app: duplicate handlers and duplicate routes only show up at startup.
2. Call the new endpoint once with valid input and once with invalid input, and check the status and the body.
