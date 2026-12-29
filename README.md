# Phoenix.Mediator

`Phoenix.Mediator` is a lightweight mediator library for ASP.NET Core Minimal APIs.

The core package has **no third-party runtime dependencies**. Validation, Sentry, and Serilog
support live in opt-in companion packages, so you only pull in what you use.

It provides:
- Request/handler abstractions (`IRequest`, `IRequest<TResponse>`, `IRequestHandler<...>`)
- Endpoint-group discovery for Minimal APIs (`BaseEndpointGroup` + `MapEndpoints()`), with an optional shared route
  prefix and conventions
- Consistent API result mapping (endpoints return what `sender.Send(...)` returns; the endpoint helpers map it) and
  error wrappers, with your own exception-to-status mappings
- Pipeline behaviors: your own, written once for every request, plus opt-in FluentValidation and Sentry behaviors via
  companion packages
- Opt-in Serilog/Sentry bootstrapping helpers via a companion package

## Packages

| Package | Purpose | Adds dependency on |
|---------|---------|--------------------|
| `Phoenix.Mediator` | Core mediator, endpoints, error handling | (none — `Microsoft.AspNetCore.App` only) |
| `Phoenix.Mediator.Validation` | `AddMediatorValidation()` — FluentValidation behavior | FluentValidation |
| `Phoenix.Mediator.Sentry` | `AddMediatorSentry()` — Sentry tracing/error behavior | Sentry |
| `Phoenix.Mediator.Serilog` | `AddLogging()` / request log enrichment | Serilog (no Sentry) |
| `Phoenix.Mediator.Serilog.Sentry` | `AddSentry()` + `WriteToSentry()` add-on | Sentry, Sentry.Serilog |
| `Phoenix.Mediator.All` | Convenience bundle — depends on all of the above | everything above |

## Install

Pick the individual packages you need:

```bash
dotnet add package Phoenix.Mediator
# optional:
dotnet add package Phoenix.Mediator.Validation
dotnet add package Phoenix.Mediator.Sentry
dotnet add package Phoenix.Mediator.Serilog
dotnet add package Phoenix.Mediator.Serilog.Sentry  # only if you want the Sentry sink
```

…or pull everything in one shot with the bundle:

```bash
dotnet add package Phoenix.Mediator.All
```

`Phoenix.Mediator.All` is a meta-package: it ships no code, just transitive references to every package in the table above. Prefer the individual packages when you want to avoid unused third-party dependencies (FluentValidation, Sentry, Serilog).

## Target frameworks

- `net10.0`
- `net11.0`

Apps on .NET 8 or .NET 9, both out of support, stay on 3.0.3.

## Quick start

### 1. Register mediator

```csharp
using Phoenix.Mediator.Mediator;
using System.Reflection;

var builder = WebApplication.CreateBuilder(args);
var assembly = Assembly.GetExecutingAssembly();

builder.Services
    .AddMediator(assembly)        // core: ISender + request handlers
    .AddMediatorSentry()          // optional: Phoenix.Mediator.Sentry
    .AddMediatorValidation();     // optional: Phoenix.Mediator.Validation (validators from the same assemblies)
```

Empty `IRequest` responses default to `204 No Content`. Configure `200 OK` during registration when that better matches your API contract:

```csharp
builder.Services.AddMediator(options =>
{
    options.EmptyResponseStatusCode = EmptyResponseStatusCode.Ok;
}, assembly);
```

`AddMediator(assemblies...)` registers:
- `ISender` (scoped)
- request handlers from the provided assemblies
- the `/health` endpoint support

Pipeline behaviors are **opt-in** and run in registration order (first registered = outermost).
`AddMediatorSentry()` before `AddMediatorValidation()` makes the Sentry span wrap validation.
`AddMediatorValidation()` also registers the FluentValidation validators in the assemblies given to `AddMediator`; pass
it more assemblies only for validators that live elsewhere.
For your own behaviors, see [Pipeline behaviors](#pipeline-behaviors).

### 2. Create a request + handler

```csharp
using Phoenix.Mediator.Abstractions;
using Phoenix.Mediator.Wrappers;

public sealed class GetGreetingQuery : IRequest<SingleResponse<string>>
{
    public string Name { get; set; } = string.Empty;
}

public sealed class GetGreetingQueryHandler : IRequestHandler<GetGreetingQuery, SingleResponse<string>>
{
    public Task<SingleResponse<string>> Handle(GetGreetingQuery request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new SingleResponse<string>($"Hello {request.Name}"));
    }
}
```

### 3. Map endpoints via endpoint groups

```csharp
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Phoenix.Mediator.Abstractions;
using Phoenix.Mediator.Web;

public sealed class GreetingEndpoints : BaseEndpointGroup
{
    public override void Map(IEndpointRouteBuilder app)
    {
        app.MapGroup(GroupName)
            .Get("hello", async (ISender sender, [AsParameters] GetGreetingQuery query, CancellationToken ct) =>
                await sender.Send(query, ct));
    }
}
```

`MapEndpoints` hands each group a route group rather than the application, which is how the
[shared route prefix and conventions](#shared-route-prefix-and-conventions) reach its endpoints. Services a group needs
while mapping (configuration, the environment) come in through its constructor.

Then map all groups in `Program.cs`:

```csharp
using Phoenix.Mediator.Web;

var app = builder.Build();
app.MapEndpoints(); // also maps /health
app.Run();
```

If your endpoint groups live in a separate class library, pass those assemblies explicitly:

```csharp
app.MapEndpoints(typeof(GreetingEndpoints).Assembly);
```

By default `MapEndpoints` also registers the exception-handling middleware and maps `/health`. To opt out of either (e.g. you register the middleware yourself for precise ordering), pass `MapEndpointsOptions`:

```csharp
app.MapEndpoints(new MapEndpointsOptions
{
    UseExceptionHandling = false, // you call app.UsePhoenixExceptionHandling() yourself
    MapHealthChecks = false       // or app.MapPhoenixHealthChecks("/healthz")
});
```

Or compose the pieces directly: `app.UsePhoenixExceptionHandling();`, `app.MapPhoenixHealthChecks();`, then `app.MapEndpoints(...)`.

### Shared route prefix and conventions

Give every endpoint group a route prefix, and conventions every one of their endpoints gets, in one place:

```csharp
app.MapEndpoints(new MapEndpointsOptions
{
    RoutePrefix = "api",                                                // GET /api/greeting/hello
    ConfigureEndpoints = endpoints => endpoints.RequireAuthorization()  // every group, no group can forget it
});
```

- An endpoint can still relax a shared convention for itself, e.g. `.AllowAnonymous()`.
- The health endpoint is not prefixed.
- Each group's endpoints are tagged with its `GroupName`, which is how OpenAPI tools group them, unless an endpoint
  (or `ConfigureEndpoints`) sets tags of its own. Set `TagEndpointsWithGroupName = false` to turn that off.

### Duplicate routes

Mapping the same route and HTTP method twice is accepted by ASP.NET Core: it only fails when a request first matches both endpoints, with an `AmbiguousMatchException` that surfaces as a 500. A route duplicated by accident — two endpoint groups mapping `GET users/{id}`, or the same route with a different parameter name — therefore stays invisible until someone calls it.

`MapEndpoints` reports these instead, and throws before the app starts:

```
1 route is mapped more than once. ASP.NET Core does not fail on this while routes are built; it throws
AmbiguousMatchException (HTTP 500) the first time a request matches more than one endpoint:

  GET /users/{id}:
    - HTTP: GET users/{id} (mapped in Sample.Api.UserEndpoints)
    - HTTP: GET users/{userId} (mapped in Sample.Api.AdminEndpoints)
```

Routes the matcher can tell apart are not reported: a different HTTP method, a route constraint (`{id:int}` next to `{slug}`), a different `WithOrder`, a different `RequireHost`, a different accepted content type, or an endpoint mapped for every method (like `/health`) next to one mapped for a specific method.

Nor are endpoints that a registered matcher policy chooses between per request. API versioning (Asp.Versioning) is
the common case: it maps one endpoint per version on the same route, and its policy picks one by the requested
version. A policy saying it applies to endpoints only means it *might* tell them apart, so two endpoints on one route
and the same API version are not reported either.

To log instead of throwing, or to turn the check off:

```csharp
app.MapEndpoints(new MapEndpointsOptions
{
    DuplicateEndpointHandling = DuplicateEndpointHandling.Warn // or .None
});
```

Only endpoints mapped by the time `MapEndpoints` returns are checked. If you map more afterwards, call `app.ValidateNoDuplicateEndpoints();` once you are done.

## Sending requests

In endpoints, return what `Send` returns, as the quick start's `GreetingEndpoints` does. The
[endpoint helpers](#endpoint-helpers) (`Get`, `Post`, `Put`, `Patch`, `Delete`, `Query` and the `...MultiPart` ones)
turn it into the response (see [Response and error behavior](#response-and-error-behavior)).

Everywhere else (services, background jobs, tests), `Send` gives you the handler's response itself:

```csharp
// IRequest<TResponse>: the response type is inferred from the request.
SingleResponse<string> greeting = await sender.Send(query, cancellationToken);

// IRequest (no response): returns a plain Task.
await sender.Send(command, cancellationToken);
```

The explicit form, `sender.Send<GetGreetingQuery, SingleResponse<string>>(query, cancellationToken)`, still works.

A request held as a base type — `IRequest`/`IRequest<T>`, or an abstract base record shared by a family of commands —
is dispatched to the handler registered for its runtime type. The one exception is a base class with a handler of its
own: when the base class is the type argument, as in `sender.Send<PaymentCommand, Receipt>(payment)` or a void
`sender.Send(command)` on a variable of the base class, that handler runs. `sender.Send(query)` without type arguments
always goes by the runtime type, so there a subclass needs a handler of its own.

## Response and error behavior

Success responses come from the endpoint helpers, which map whatever the endpoint returns. Errors come from the
exception-handling middleware: the helpers don't catch exceptions, they let them propagate. `MapEndpoints` registers
the middleware by default; if you set `UseExceptionHandling = false`, call `app.UsePhoenixExceptionHandling()` yourself.

- `IRequest<TResponse>`: returns JSON body (`200 OK`) on success
- `IRequest` (no response), or a handler returning `null`: returns configured empty response status on success
  (`204 No Content` by default, or `200 OK`)
- A handler returning an `ErrorResponse`: its status, with the error body below
- On .NET 11, a handler returning a C# union: whatever the case it holds gives (see
  [Returning an error as a value](#returning-an-error-as-a-value))
- A handler or endpoint returning an `IResult`: that result, untouched

Only the helpers map results: an endpoint mapped with ASP.NET Core's own `MapGet`/`MapPost` answers the way ASP.NET Core
does.

- `HttpResponseException` (or derived exceptions): returns `{"errors":[...]}` with mapped status code
- An exception you mapped: the status you mapped it to (see [Mapping your own exceptions](#mapping-your-own-exceptions))
- A request ASP.NET Core can't bind, such as one with a missing or malformed JSON body: its status (`400`, `415`) with
  ASP.NET Core's message (see [Requests that fail to bind](#requests-that-fail-to-bind))
- Unhandled exceptions: returns `500` with the configured unknown-error message
- A request the client abandoned: ends with `499`, logged at `Debug`. A request timeout is rethrown instead, so
  `UseRequestTimeouts` writes its `504`

Unknown-error messages can be configured per consuming project in JSON. The middleware matches `Accept-Language` case-insensitively, including `ar`, `Arabic`, `en`, and `English`; if the header is missing, it uses `Default`/`DefaultLanguage`, then English.

```json
{
  "ErrorMessages": {
    "Default": "En",
    "Ar": "حصل خطأ غير معرف",
    "En": "Unknown error occurred"
  }
}
```

Built-in exception types:
- `BadRequestException` (400)
- `UnauthorizedException` (401): not signed in, or credentials no longer valid. Clients typically sign in again.
- `ForbiddenException` (403): signed in, but not allowed to do this.
- `NotFoundException` (404)
- `ConflictException` (409): a duplicate, or a record someone else changed in the meantime.

Error body shape (the `traceId` correlates the response with your logs/Sentry):

```json
{
  "errors": ["message 1", "message 2"],
  "traceId": "0af7651916cd43dd8448eb211c80319c"
}
```

### Returning an error as a value

On .NET 11, a handler can return an expected error instead of throwing it, with a C# union as the response type:

```csharp
public union PlaceOrderResult(OrderDto, ErrorResponse);

public sealed record PlaceOrderCommand(int ProductId, int Quantity) : IRequest<PlaceOrderResult>;

public sealed class PlaceOrderCommandHandler(IStock stock) : IRequestHandler<PlaceOrderCommand, PlaceOrderResult>
{
    public async Task<PlaceOrderResult> Handle(PlaceOrderCommand request, CancellationToken cancellationToken)
    {
        if (!await stock.TryReserveAsync(request.ProductId, request.Quantity, cancellationToken))
            return new ErrorResponse(HttpStatusCode.Conflict, ["Not enough stock."]);

        return new OrderDto(/* ... */);
    }
}
```

The endpoint is the usual one, and answers with the case the handler returned: `200` with the `OrderDto`, or `409` with
the error body above. A case that is an `IResult` is returned untouched, and a union that holds nothing is an empty
response.

The OpenAPI `200` describes only the success cases. Declare the statuses your errors use, other than the `400` and `500`
that are always there: `.Produces<ErrorsResponse>(StatusCodes.Status409Conflict)`.

### Mapping your own exceptions

An exception the middleware doesn't recognize becomes a `500`. Map the ones that mean something else:

```csharp
builder.Services.Configure<ExceptionHandlingOptions>(options => options
    .Map<DbUpdateConcurrencyException>(HttpStatusCode.Conflict, _ => "Someone else changed this record. Reload and try again.")
    .Map<BrokenCircuitException>(HttpStatusCode.ServiceUnavailable));
```

- `Map<T>(status)` answers with the generic unknown-error message, localized like the others; `Map<T>(status, message)`
  answers with your message. The exception's own message is never sent: it can hold SQL, connection strings or file
  paths.
- `Map<T>(exception => new ErrorResponse(...))` builds the whole response, status and messages. Return `null` to
  leave the exception to the mapping for its base type — to map only the database errors that are a unique-key
  violation, for instance.
- A mapping also covers exceptions derived from its type, and the most specific mapping wins.
- `HttpResponseException`, the framework's bad-request exceptions and cancelled requests are handled before any mapping.

`ArgumentException`, `KeyNotFoundException` and `UnauthorizedAccessException` are `500`s too: they are usually
server-side bugs rather than bad requests. Where you mean `400`, `401`, `403` or `404`, throw `BadRequestException`,
`UnauthorizedException`, `ForbiddenException` or `NotFoundException`.

### Requests that fail to bind

ASP.NET Core rejects a request it can't bind before the handler runs: a JSON body that is missing, `null` or malformed,
a body that isn't JSON, or a route or query value that doesn't parse, such as `not-a-guid` for a `Guid`. On its own it
throws for these only in Development and answers with a bare status code everywhere else. `AddMediator` turns on
`RouteHandlerOptions.ThrowOnBadRequest` in every environment, so the exception-handling middleware answers with ASP.NET
Core's status (`400`, or `415` for a body that isn't JSON) and the error body:

```json
{
  "errors": ["Failed to bind parameter \"Guid id\" from \"not-a-guid\"."],
  "traceId": "0af7651916cd43dd8448eb211c80319c"
}
```

This covers every Minimal API endpoint in the app, not only the ones the helpers map, and it relies on that
middleware. Without it, Kestrel still answers with the status code, but logs each bad request as an unhandled
exception, at `Error`. An app that handles exceptions another way can restore ASP.NET Core's default by configuring the
option after `AddMediator` (the later configuration wins):

```csharp
builder.Services.AddMediator(assembly);
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = builder.Environment.IsDevelopment());
```

Where the option is off, such a request gets ASP.NET Core's bare status code, never the empty-response status.

### Logging

Client errors (4xx) are logged at `Information`, without the stack trace. A 404 or a failed validation is the
caller's doing, and a stack trace per bad request buried the real failures in the exception logs. The log line keeps
the route, the status, the exception type and the messages. Change the level with
`ExceptionHandlingOptions.ClientErrorLogLevel`. Server errors (5xx) are logged at `Error`, with the exception.

## Endpoint helpers

`Phoenix.Mediator.Web.EndpointsExtensions` adds helpers for:
- `Get`, `Post`, `Put`, `Delete`, `Patch`, `Query`
- `PostMultiPart`, `PutMultiPart`, `PatchMultiPart`

These helpers:
- Add default OpenAPI responses (`401`, `403`, `400`, `500`)
- Infer success response metadata from request type (`IRequest<T>` => `200`, `IRequest` => configured empty response status)

These are defaults: chain `.Produces<T>(statusCode)` after a helper to document something else for that status.

`Query` maps the HTTP `QUERY` method: a read, like `GET`, for a search whose filter is too large or too nested for the
query string. The request is bound from the JSON body, as with `Post`:

```csharp
group.Query("search", (ISender sender, SearchOrdersQuery query, CancellationToken ct) => sender.Send(query, ct));
```

The method is new, so check that what sits between your clients and the API lets it through: proxies, gateways, and the
CORS policy when a browser calls from another origin (`WithMethods("QUERY")`). On .NET 10 these endpoints work but
are missing from the OpenAPI document; ASP.NET Core documents them from .NET 11.

## File uploads (multipart)

`PostMultiPart` / `PutMultiPart` / `PatchMultiPart` map the route and add a body size limit (5 MB by default,
applied to both the server limit and the multipart form limit), a request timeout (120 s by default), and the
default OpenAPI responses.

```csharp
group.PostMultiPart("documents", async (ISender sender, [FromForm] UploadDocumentCommand command, CancellationToken ct) =>
    await sender.Send(command, ct), disableAntiforgery: true);
```

Two things decide whether these endpoints work, and neither is specific to this package:

**Antiforgery.** ASP.NET Core protects *any* endpoint whose delegate binds form data (`IFormFile`,
`IFormFileCollection`, `IFormCollection`, `[FromForm]`) against cross-site requests. On .NET 11 that works without any
setup: it rejects uploads a browser sends from another origin with a `400`, and accepts the rest, clients that aren't
browsers included. A frontend on another origin, a sibling subdomain included, is rejected too, unless the CORS policy
allows that origin with `AllowCredentials()`; an API with bearer tokens passes `disableAntiforgery: true` instead. Before
.NET 11, or with `DisableCsrfProtection` set to `true` in the configuration, these endpoints need an antiforgery token,
so pick one:

- **APIs authenticated with bearer tokens** (no cookies): pass `disableAntiforgery: true`. Cookies are what CSRF
  abuses, so there is nothing to protect here.
- **Cookie-authenticated apps**: call `services.AddAntiforgery()` **and** `app.UseAntiforgery()`, expose the token
  (`IAntiforgery.GetAndStoreTokens(httpContext)`), and have clients send it in the `RequestVerificationToken` header
  (or the `__RequestVerificationToken` form field) along with the antiforgery cookie. Registering the services
  without the middleware is not enough: requests then fail with a 500 whose cause is only in the log. The helpers
  log a warning at startup when the services are missing entirely.

A delegate that reads `HttpRequest.Form` itself is never validated, whatever `disableAntiforgery` says, because
validation is enforced by form parameter binding. Validate such endpoints yourself with `IAntiforgery`.

**Timeouts.** `timeoutSeconds` only adds metadata. It is enforced only if the app calls
`services.AddRequestTimeouts()` and `app.UseRequestTimeouts()`, and it covers the whole request, so a large upload
over a slow connection can hit it.

## Route, query, and header members in body requests

Minimal APIs bind a request like `UpdateStudentCommand` from the JSON body as a whole, and only honor `[FromRoute]`, `[FromQuery]`, and `[FromHeader]` on its members under `[AsParameters]`. On their own, those attributes do nothing here: a route `id` is still read from the body and shows up in the OpenAPI request schema.

`AddMediator` keeps mediator-request members marked with those attributes out of the JSON body, so they aren't read from or written to it and the OpenAPI schema leaves them out. No `[JsonIgnore]` needed. Assign the value in the endpoint, and keep the parameter in the delegate so OpenAPI documents it:

```csharp
public record UpdateStudentCommand : IRequest<SingleResponse<int>>
{
    [FromRoute]
    public int Id { get; init; }
    public string? Name { get; init; }
}

group.Patch("{id}", (ISender sender, int id, UpdateStudentCommand command, CancellationToken ct) =>
    sender.Send(command with { Id = id }, ct));
```

Positional records work the same way: `public record UpdateStudentCommand([FromRoute] int Id, string? Name) : IRequest<SingleResponse<int>>;`

**The endpoint must assign the value.** An excluded member is always `default` after body binding, so a forgotten
`with { Id = id }` means the handler silently gets `0`/`Guid.Empty`/`null`. The request therefore needs a shape you
can still write to:

| Request shape | Assigning the route value |
|---|---|
| `record` with `{ get; init; }`, or a positional `record` | `command with { Id = id }` |
| `class` with `{ get; set; }` | `command.Id = id;` |
| `class` with `{ get; init; }`, or get-only properties set by a constructor | **not possible** — use a record or a settable property |

Two limits to keep in mind:

- **Only the JSON body is filtered.** A request bound from a form (`[FromForm]`, the multipart helpers) still reads
  those members from the form fields, so a caller can post `Id=999` to `/students/5`. In form endpoints, assign the
  route value after binding, or read it from the route parameter instead of the command.
- **OpenAPI support depends on the generator.** `Microsoft.AspNetCore.OpenApi` builds schemas from the same
  JSON contract and leaves these members out. Swashbuckle builds schemas by reflection and still shows them; add a
  schema filter there if the published schema matters.

This only affects the Minimal API JSON options (`ConfigureHttpJsonOptions`). Serializing the request with other `JsonSerializerOptions`, for example in logs, still includes the member.

Alternatively, let ASP.NET Core bind everything and skip the manual assignment. This works for classes and records
alike, and every OpenAPI generator documents it correctly:

```csharp
public record UpdateStudentCommand([FromRoute] int Id, [FromBody] UpdateStudentBody Body) : IRequest<SingleResponse<int>>;

group.Patch("{id}", (ISender sender, [AsParameters] UpdateStudentCommand command, CancellationToken ct) =>
    sender.Send(command, ct));
```

## Authorization

`Phoenix.Mediator.Web.AuthorizationExtensions.RequireRole<TBuilder, TRole>(...)` is a thin wrapper over
`RequireAuthorization(...)` that takes any **enum** as the role type. Enum member names are used as the
role-claim values, so they must match the roles your identity provider issues.

Define your roles as an enum and gate endpoints with them:

```csharp
public enum AppRole
{
    Admin,
    Manager,
    User
}

public sealed class AdminEndpoints : BaseEndpointGroup
{
    public override void Map(IEndpointRouteBuilder app)
    {
        app.MapGroup(GroupName)
            .Get("admin/stats", (ISender sender, CancellationToken ct) => /* ... */)
            .RequireRole(AppRole.Admin);                       // single role

        app.MapGroup(GroupName)
            .Post("reports", (ISender sender, CancellationToken ct) => /* ... */)
            .RequireRole(AppRole.Admin, AppRole.Manager);      // OR — either role works
    }
}
```

Notes:
- Multiple roles **in one call** are **OR**-combined (matches ASP.NET Core's `AuthorizeAttribute.Roles` semantics).
  Calling it more than once — on the group and again on the endpoint, for example — is **AND**: each call adds its
  own requirement, so the caller must be in a role from every call.
- Role matching is **case-sensitive**, and the enum member name is the claim value. When your identity provider
  issues a different spelling, map it with `[EnumMember]`:
  ```csharp
  public enum AppRole
  {
      Admin,
      [EnumMember(Value = "super-admin")] SuperAdmin,   // claim value: "super-admin"
  }
  ```
- Roles are matched against claims of the identity's role claim type (`ClaimTypes.Role` by default). With JWT
  bearer tokens carrying a `"role"`/`"roles"` claim and `MapInboundClaims = false`, set
  `TokenValidationParameters.RoleClaimType` to match, or every check fails with `403`. Providers that nest roles
  (Keycloak's `realm_access.roles`) need a claims transformation first.
- `[Flags]` combinations (`AppRole.Admin | AppRole.Manager`) and undefined values are rejected with an
  `ArgumentException` at startup: a combination is ambiguous — pass the roles as separate arguments for OR.
- Calling `RequireRole<TBuilder, TRole>()` with no roles is equivalent to `RequireAuthorization()`
  (any authenticated user). For that case, prefer `RequireAuthorization()` directly — type inference
  can't pick `TRole` from an empty argument list.
- Both type parameters are inferred at the call site, so you write `.RequireRole(AppRole.Admin)`,
  not `.RequireRole<RouteHandlerBuilder, AppRole>(AppRole.Admin)`.

## Validation

Install `Phoenix.Mediator.Validation` and call `AddMediatorValidation()` — it registers the validation pipeline
behavior and the FluentValidation validators in the assemblies given to `AddMediator(...)`, whichever of the two is
called first. A validator kept in another assembly needs that assembly passed:
`AddMediatorValidation(typeof(SomeValidator).Assembly)`.
Validation failures are returned as `400` with the `errors` response body (see
[Response and error behavior](#response-and-error-behavior)).

A handler that validates on its own, with `await validator.ValidateAndThrowAsync(command)`, gets the same `400`:
`AddMediatorValidation` maps FluentValidation's `ValidationException`, which would otherwise be a `500`.

Visibility does not matter: `public`, `internal`, `file`-scoped and `private` nested validators are all
discovered, the same way handlers are.

A validator that is never registered fails silently — the behavior finds no validators for the request,
reports no failures and lets it through, so invalid input is accepted exactly as if it had been checked.
Each case that causes it is logged as a warning once at host startup:

| Warning | Cause |
| --- | --- |
| `AddMediatorValidation() found no assemblies to scan` | No assembly was given to `AddMediator(...)` or `AddMediatorValidation(...)`, so nothing is scanned. Intentional only if you register your `IValidator<T>` implementations yourself — the warning is suppressed when you have. |
| `found no FluentValidation validators in the scanned assemblies` | The scanned assemblies hold no validators. If yours live in another assembly, pass it to `AddMediatorValidation(...)`. |
| `still has unbound type parameters` | The validator is generic, or is nested inside a generic type and inherits its type parameters. The scan skips it. Move it out of the generic type, or register a closed version explicitly. |
| `has no public constructor` | The validator is registered but the container cannot construct it, so the first request that uses it throws `A suitable constructor ... could not be located`. |

## Pipeline behaviors

Write a behavior once, as an `IRequestBehavior<TRequest>`, and it runs for every request, with or without a response:

```csharp
using System.Diagnostics;
using Phoenix.Mediator.Abstractions;

public sealed class TimingBehavior<TRequest>(ILogger<TimingBehavior<TRequest>> logger) : IRequestBehavior<TRequest>
{
    public async Task<TResponse> Handle<TResponse>(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await next();
        }
        finally
        {
            logger.LogInformation("{Request} took {ElapsedMs} ms", typeof(TRequest).Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

builder.Services.AddMediatorBehavior(typeof(TimingBehavior<>));
```

- For a request without a response, `TResponse` is `NoResponse`.
- To short-circuit, return without calling `next()`. A caching behavior returns its cached value cast to `TResponse`.
- Constrain `TRequest` to limit a behavior to some requests (`where TRequest : ICommand`); other requests skip it.
  Closing it over a supertype instead (`IRequestBehavior<object>`, `IRequestBehavior<ICommand>`) doesn't work — the
  container applies no variance — so `AddMediatorBehavior` refuses it.
- `IPipelineBehavior<TRequest, TResponse>` and `IPipelineBehavior<TRequest>` still work, for behaviors that need the
  response type. `AddMediatorBehavior` registers those as well, open generic or closed.

All behaviors run in one registration order, first registered outermost, whichever interface they implement —
registrations made through a factory included. A behavior registered directly in a third-party container (outside
`IServiceCollection`) still runs, but its place relative to the other kind of behavior is a best guess.

## Checking handlers at startup

A request without a handler only fails when it is first sent, typically as a `500` from an endpoint. To catch a
forgotten handler, or an assembly never passed to `AddMediator`, at startup instead:

```csharp
builder.Services.AddMediator(options =>
{
    options.MissingHandlerHandling = builder.Environment.IsDevelopment()
        ? MissingHandlerHandling.Throw
        : MissingHandlerHandling.Warn;
}, assembly);
```

It checks every concrete request type in the assemblies passed to `AddMediator`, and counts handlers registered by
hand too; abstract and open generic request types are skipped. A subclass handled only through its base class's
handler is reported as well, since sending it by its own type fails; skip the check (`None`) if your design relies on
that. It is off (`None`) by default.

## Optional logging helpers

Install `Phoenix.Mediator.Serilog` (Serilog only, no Sentry dependency):

```csharp
using Phoenix.Mediator.Serilog;

builder.AddLogging();
var app = builder.Build();
app.UsePhoenixRequestLogEnrichment();
```

To also send events to Sentry, install `Phoenix.Mediator.Serilog.Sentry` and compose the add-on:

```csharp
using Phoenix.Mediator.Serilog;
using Phoenix.Mediator.Serilog.Sentry;

builder.AddSentry(); // Sentry ASP.NET integration (error capture + tracing + IHub)
// initializeSdk: false — AddSentry() already initialized the SDK, and it must be initialized exactly once.
builder.AddLogging(configureSinks: lc => lc.WriteToSentry(builder.Configuration, initializeSdk: false));
```

Using the Serilog sink on its own (without `AddSentry()`)? Leave `initializeSdk` at its default, so the sink
initializes the SDK.

File logging is on by default (rolling files under `{ContentRoot}/logs`). For containerized or horizontally-scaled deployments, disable it and rely on stdout collection:

```csharp
builder.AddLogging(enableFileLogging: false);
```

Sentry PII remains disabled unless you explicitly set `Sentry:SendDefaultPii=true`. Client-IP log enrichment is also off unless PII is enabled (or you pass `app.UsePhoenixRequestLogEnrichment(logClientIp: true)`); the trace id is always enriched.

### Log levels

`AddLogging()` applies the standard `Logging:LogLevel` section. `UseSerilog` replaces the Microsoft logger factory that normally enforces it, so the package maps it onto Serilog's minimum levels: `Default` sets the minimum level, and every other key sets the level for that category and everything beneath it.

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore": "Warning",
      "Hangfire": "Warning"
    }
  }
}
```

Notes:
- Without the section, the built-in levels apply: `Information`, with `Microsoft.AspNetCore` at `Warning`. They also stay in effect for anything the section doesn't set, so add `"Microsoft.AspNetCore": "Information"` explicitly if you want per-request logs.
- Values are `LogLevel` names (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`). `None` behaves as `Critical`, so that category still logs Critical events. Unrecognized values are skipped and reported on stderr through Serilog's `SelfLog`.
- Keys match whole dot-separated segments: `Microsoft.EntityFrameworkCore` covers `Microsoft.EntityFrameworkCore.Database.Command`, but `Microsoft.EntityFramework` doesn't. `*` wildcards and provider-specific sections such as `Logging:Console:LogLevel` aren't supported.
- Levels are read once at startup; restart the app to pick up changes.
- Minimum levels set in `configureSinks` are applied after the section, so they take precedence.

## Upgrading

### 4.0.1

- **The DLLs carry the release version.** Their file and product versions said `1.0.0` before. No API or behavior
  changed.

### 4.0.0

- **.NET 8 and .NET 9 are no longer supported.** Both reached end of support on 2026-11-10, so the packages now target
  `net10.0` and `net11.0`. An app still on .NET 8 or 9 stays on 3.0.3. No API was removed or changed: an app on .NET 10
  only has to update the version.
- **.NET 11 is supported:** the packages now include a `net11.0` build. An app on .NET 11 that uses an older version gets
  the `net10.0` build, without the .NET 11 changes below.
- **New `Query` helper** for the HTTP `QUERY` method, a search with its filter in the body. See
  [Endpoint helpers](#endpoint-helpers).
- **On .NET 11, a handler can return a C# union**, such as `union PlaceOrderResult(OrderDto, ErrorResponse)`, and the
  response is the case it holds. An `ErrorResponse` in a union used to be answered with a `200`. See
  [Returning an error as a value](#returning-an-error-as-a-value).
- **On .NET 11, a response you declare still replaces the helper's default.** .NET 11 documents every response declared
  for a status where earlier versions kept only the last, so `.Produces<T>(400)` after a helper would have been
  documented as `anyOf` your type and `ErrorsResponse`. Several responses you declare for one status are all documented.
- **On .NET 11, the multipart helpers no longer warn that uploads will fail without antiforgery services.** They work
  there: ASP.NET Core 11 protects them by itself. The warning is still logged when `DisableCsrfProtection` is on. See
  [File uploads](#file-uploads-multipart).

### 3.0.3

- **A request that fails to bind gets its `4xx` and the error body in every environment.** In 3.0.0 to 3.0.2, outside
  Development, an endpoint mapped with the helpers answered a request whose JSON body was missing or `null`, or whose
  route or query value didn't parse (`not-a-guid` for a `Guid`, `pageNum=abc`), with the configured empty status: `200`
  or `204`, and no body. The handler never ran, so the client was told that a request nobody handled had succeeded.
  Such a request now gets `400` and `{"errors":[...],"traceId":"..."}`, as it already did in Development, and so do
  requests with a malformed JSON body or a body that isn't JSON, which got a bare `400` or `415`. `AddMediator` does this
  by turning on `RouteHandlerOptions.ThrowOnBadRequest` in every environment, so it covers every Minimal API endpoint in
  the app, and a `Configure<RouteHandlerOptions>` line that sets it to work around this can go. The exception-handling
  middleware logs each one at `ClientErrorLogLevel` (`Information`); ASP.NET Core logged them at `Debug`. An app that
  doesn't use the middleware should restore ASP.NET Core's default: see
  [Requests that fail to bind](#requests-that-fail-to-bind).
- **An endpoint that sets an error status itself and returns nothing keeps that status.** The helpers used to answer
  it with the configured empty status.

### 3.0.2

- **Errors from the exception-handling middleware are written the way ASP.NET Core writes JSON**, as a returned
  `ErrorResponse` already was, so an error reads the same whether the handler threw it or returned it. The
  `Content-Type` is `application/json; charset=utf-8` (it was `application/json`), a quote is written as `\"` instead of
  `\u0022`, and `<`, `>`, `&`, `'` and `+` are no longer escaped. A client that parses the body reads the same
  strings; only code that compares the raw text or the exact header value sees a difference.

### 3.0.1

- **`ExceptionHandlingOptions.MapCommonExceptions` is removed** — a breaking change, made in a patch release while 3.0.0
  is new. Code that sets it no longer compiles: delete the line. An app that set it to `true` now gets `500` for
  `ArgumentException`, `KeyNotFoundException` and `UnauthorizedAccessException`, like any other exception nothing maps:
  where a handler means `400`, `401`, `403` or `404`, throw the exceptions the 3.0.0 note lists.

### 3.0.0

- **Endpoints return what `sender.Send(...)` returns; `SendAsApiResult` and `ToApiResult` are removed** — a breaking
  change. The endpoint helpers (`Get`, `Post`, `Put`, `Patch`, `Delete` and the `...MultiPart` ones) now map the
  result themselves, the way both of those did. In endpoints, replace
  `sender.SendAsApiResult(x, ct)` with `sender.Send(x, ct)`, and `(await sender.Send(x, ct)).ToApiResult()` with
  `await sender.Send(x, ct)`. An endpoint mapped with ASP.NET Core's own `MapGet`/`MapPost` isn't mapped: switch it to
  the helpers. `IMediatorOptionsAccessor` only existed for `SendAsApiResult` and is removed too; read the options from
  `IOptions<MediatorOptions>`.
- **Endpoints that already returned plain `Send` now answer like the rest.** A request with no response, or a handler
  returning `null`, gets the configured empty status: `204` unless you set `EmptyResponseStatusCode.Ok`, where it used
  to be `200`. A `string` response is written as JSON instead of plain text, and an `ErrorResponse` gets its own status
  and the error body instead of a `200`. Set `EmptyResponseStatusCode.Ok` to keep `200` for empty responses. An
  endpoint that returns an `IResult` itself is left alone.
- **The error body for a returned `ErrorResponse` always has a trace id.** Without an `Activity` it falls back to
  `HttpContext.TraceIdentifier`, like the exception middleware; it used to be `null`.
- **`BaseEndpointGroup.Map(WebApplication)` is removed** — a breaking change. Groups override
  `Map(IEndpointRouteBuilder)` (namespace `Microsoft.AspNetCore.Routing`), which is now abstract:
  `public override void Map(IEndpointRouteBuilder app)`. Usually only the parameter type changes, along with that of
  any helper method the group passes `app` to. A group that used `app.Configuration` or `app.Environment` takes
  `IConfiguration` or `IWebHostEnvironment` in its constructor instead. Every group is now mapped under a route group, so
  `RoutePrefix` and `ConfigureEndpoints` reach all of them, and their endpoints are tagged with the group's `GroupName`
  unless they set tags of their own: OpenAPI tools such as Swagger UI then list them under that name. Set
  `TagEndpointsWithGroupName = false` to keep them untagged.
- **`ResponseDto` is removed**, with the `responseDtos` parameter of the endpoint helpers and the
  `Phoenix.Mediator.Web.Dtos` namespace — a breaking change. The helpers document the success
  response the way they did when no `ResponseDto` was passed: from the request the delegate takes. Delete the
  `ResponseDto` arguments and `using Phoenix.Mediator.Web.Dtos;`. To document another response, chain ASP.NET Core's
  `.Produces<T>(statusCode)` on the endpoint.
- **A client that disconnects no longer leaves an unhandled exception.** The exception-handling middleware ends the
  request with `499`, logged at `Debug`, instead of rethrowing the cancellation: Sentry's ASP.NET Core middleware, which
  sits outside it, reported every disconnect as an unhandled error. A request timeout is still rethrown, so
  `UseRequestTimeouts` writes its `504`. Only `UseRequestTimeouts` is told apart from a disconnect: a timeout
  middleware of your own that cancels `RequestAborted` now sees the request end with `499` instead of the exception.
- **`ArgumentException`, `KeyNotFoundException` and `UnauthorizedAccessException` are `500`s by default**, logged at
  `Error`: `ExceptionHandlingOptions.MapCommonExceptions` now defaults to `false`. They used to be `400`, `404` and
  `401`, which told the caller they had sent a bad request when the cause was usually a server-side bug, and kept the
  failure out of 5xx monitoring. Where a handler means one of those statuses, throw `BadRequestException`,
  `NotFoundException`, `UnauthorizedException` (not signed in) or `ForbiddenException` (signed in but not allowed).
  `MapCommonExceptions = true` kept the old mapping until 3.0.1 removed the option.

### 2.4.0

- **`fieldErrors` is removed** — a breaking change, made in a minor release while 2.3.0 is new. Validation failures
  return the `errors` + `traceId` body again, as in 2.2.0. Code that set or read `ErrorResponse.FieldErrors`,
  `ErrorsResponse.FieldErrors` or `HttpResponseException.FieldErrors` no longer compiles: use `Errors`, which always
  held the same messages.
- **`AddLogging()` applies the `Logging:LogLevel` section** (see [Log levels](#log-levels)). `UseSerilog` bypassed it, so
  it was silently ignored — EF Core, for one, logged every SQL command at `Information` even where the section said
  `Warning`. Levels now follow the section, so a level set there and never noticed (`"Default": "Debug"`, say) takes
  effect.
- **`AddMediatorValidation()` scans the assemblies given to `AddMediator(...)`**, so
  `AddMediator(assembly).AddMediatorValidation()` is enough. Assemblies passed to `AddMediatorValidation(...)` are
  scanned as well, and an assembly given to both is scanned once, so existing calls keep working unchanged. Before,
  `AddMediatorValidation()` with no assemblies registered no validators: an app that relied on that and registers its
  validators by hand now also gets the ones in its `AddMediator` assemblies (FluentValidation skips any already
  registered).

### 2.3.0

Most apps upgrade without code changes; the bullets below that can need one say what to change.

- **API versioning no longer fails startup.** 2.2.0's duplicate-route check reported one endpoint per API version as
  a duplicate and threw. Endpoints a registered matcher policy chooses between are no longer reported.
- **Client errors are logged at `Information`, without the stack trace** (they were `Warning`, with it), and a `5xx`
  `HttpResponseException` is logged at `Error`. The messages changed too: `HttpResponseException occurred for …` and
  `Bad request for …` are now `{ExceptionType} for {Method} {Path}; responding {StatusCode}: {Errors}`, so update
  alerts or saved log queries that match the old text. See [Logging](#logging).
- **`sender.Send(query)` and `sender.SendAsApiResult(query)` go through the new `Send<TResponse>(IRequest<TResponse>)`.**
  `Send(query)` used to bind to `Send(object)` and return `object?`, so code relying on that type needs adjusting, and
  a test double or mock set up only for `Send(object)` no longer sees these calls. A bare `null` passed with one
  explicit type argument (`sender.Send<SomeCommand>(null!)`) no longer compiles; cast it (`(SomeCommand)null!`).
- **A request sent through a base class reaches its runtime type's handler** when the base class has no handler of
  its own; it used to fail. A missing handler is still an `InvalidOperationException`, with a clearer message.
- **A FluentValidation `ValidationException` thrown by a handler is a `400`**, not a `500`, when `AddMediatorValidation`
  is used. Validation failures carry `fieldErrors` (removed again in 2.4.0); every other error body is unchanged.
- **New `UnauthorizedException`, `ForbiddenException` and `ConflictException`.** A project that defines its own types
  with those names and imports `Phoenix.Mediator.Exceptions` gets an ambiguous-name error: delete its own if they only
  set the status, or qualify the name.
- **`BaseEndpointGroup.Map(IEndpointRouteBuilder)`** is the overload to override. `Map(WebApplication)` (removed in
  3.0.0) keeps working on its own, but not together with `RoutePrefix` or `ConfigureEndpoints`.

### 2.2.0

- **Duplicate routes fail at startup.** `MapEndpoints` throws `DuplicateEndpointException` when a route and method are
  mapped twice (see [Duplicate routes](#duplicate-routes)). Set `DuplicateEndpointHandling` to `Warn` or `None` to
  start regardless.
- **Validators that can never run are reported at startup**, as warnings (see [Validation](#validation)).

### 2.1.0

- **Duplicate handlers now fail at startup.** Two handlers for the same request used to be resolved by scan order,
  silently. `AddMediator`/`AddMediatorHandlers` now throw and name both types. Register the one you want explicitly
  before the scan if you need to override a handler.
- **`RequireRole` rejects `[Flags]` combinations and undefined enum values** with an `ArgumentException` at startup.
  Pass roles as separate arguments for OR semantics.
- **Cancelled requests are no longer turned into `500`.** The exception-handling middleware rethrows cancellation
  when the request was aborted, so `UseRequestTimeouts` can write its `504` and client disconnects stop filling the
  error log. (Since 3.0.0 only a timeout is rethrown; a disconnect ends with `499`.)
- **Framework bad requests keep their status code.** Malformed JSON, missing required parameters, invalid
  antiforgery tokens and oversized forms return their real status (`400`, `413`, ...) with the standard
  `{"errors":[...],"traceId":"..."}` body, instead of `500` in Development.
- **`UnauthorizedAccessException` is logged** (still mapped to `401`; a `500` since 3.0.0). .NET throws it for
  file-permission errors too, so it should never pass silently.
- **`MultiResponse<T>`** takes an `IReadOnlyList<T>` in its constructor and exposes `PageSize`, so it can be
  deserialized (`ReadFromJsonAsync<MultiResponse<T>>`) as well as serialized. Existing `new MultiResponse<T>(list, …)`
  calls keep compiling.
- **`WriteToSentry(configuration)`** takes an optional `initializeSdk` parameter; pass `false` when the app also
  calls `AddSentry()`.
- **`BaseEndpointGroup.GroupName`** lower-cases with the invariant culture, so Turkish/Azerbaijani servers no longer
  produce `ınvoice` route prefixes.

### 2.0.6

`AddMediator` began excluding mediator-request members marked `[FromRoute]`/`[FromQuery]`/`[FromHeader]` from the
JSON body. If an app previously relied on those values arriving in the body, they now arrive as `default` — assign
them in the endpoint, as shown in
[Route, query, and header members in body requests](#route-query-and-header-members-in-body-requests).


