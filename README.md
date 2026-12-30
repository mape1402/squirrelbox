# SquirrelBox

[![Build](https://github.com/mape1402/squirrelbox/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/mape1402/squirrelbox/actions/workflows/build-and-release.yml)
[![NuGet](https://img.shields.io/nuget/v/SquirrelBox.svg)](https://www.nuget.org/packages/SquirrelBox)
[![Downloads](https://img.shields.io/nuget/dt/SquirrelBox.svg)](https://www.nuget.org/packages/SquirrelBox)
[![Coverage](https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2Fmape1402%2Fsquirrelbox%2Fmain%2Fassets%2Fcoverage-badge.json%3Fv%3D4.3.0&cacheSeconds=60)](https://github.com/mape1402/squirrelbox/actions/workflows/build-and-release.yml)
[![License](https://img.shields.io/github/license/mape1402/squirrelbox.svg)](LICENSE)

![SquirrelBox README hero](https://raw.githubusercontent.com/mape1402/squirrelbox/main/assets/readme-hero.png)

SquirrelBox is the Elysium inbox/outbox toolkit for .NET services.

It protects incoming work from duplicate execution with the inbox pattern, persists outgoing work with the outbox pattern, and uses Mule durable actions for deferred execution. The core is transport-neutral: HTTP, messaging, Pigeon, custom transports, and dashboard diagnostics all use the same model.

## Packages

```bash
dotnet add package SquirrelBox
dotnet add package SquirrelBox.InMemory
dotnet add package SquirrelBox.EntityFrameworkCore
dotnet add package SquirrelBox.AspNetCore
dotnet add package SquirrelBox.AspNetCore.Dashboard
dotnet add package SquirrelBox.Messaging
dotnet add package SquirrelBox.Messaging.Pigeon
dotnet add package SquirrelBox.Mule
```

Package reference example:

```xml
<PackageReference Include="SquirrelBox" Version="4.3.0" />
<PackageReference Include="SquirrelBox.AspNetCore" Version="4.3.0" />
<PackageReference Include="SquirrelBox.AspNetCore.Dashboard" Version="4.3.0" />
<PackageReference Include="SquirrelBox.EntityFrameworkCore" Version="4.3.0" />
<PackageReference Include="SquirrelBox.Mule" Version="4.3.0" />
```

## Getting Started

Register core services, choose storage, and add Mule when you want durable deferred execution:

```csharp
using Mule.InMemory;
using SquirrelBox;
using SquirrelBox.EntityFrameworkCore;
using SquirrelBox.Mule;

services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

services
    .AddSquirrelBox(options =>
    {
        options.DefaultEntryLifetime = TimeSpan.FromHours(24);
        options.AllowPayloadHashAsIdempotencyKey = true;
        options.ScanAssemblyContaining<OrdersFingerprintProfile>();
        options.AddInboxPolicy("payments", policy =>
        {
            policy.CompletedLock = InboxCompletedLockMode.Forever;
        });
        options.AddInboxPolicy("orders-deferred", policy =>
        {
            policy.ExecutionMode = InboxExecutionMode.Deferred;
            policy.Deferred.Lane = "orders-deferred";
            policy.Deferred.MaxAttempts = 3;
            policy.Deferred.Delay = TimeSpan.FromSeconds(2);
            policy.Deferred.Backoff = InboxRetryBackoff.Exponential;
            policy.Deferred.InProgressTimeout = TimeSpan.FromMinutes(10);
        });
    })
    .UseEntityFramework<AppDbContext>(ef =>
    {
        ef.UseSqlServerDefaults(sql => sql.StoreUlidsAsBinary16());
        ef.ConfigureOutboxEnvelopes(entity =>
            entity.Property(envelope => envelope.PayloadType).HasMaxLength(256));
    });

services.AddSquirrelBoxMule();
services.AddMule(mule => mule
    .UseInMemory()
    .AddActionsFromAssemblyContaining<SquirrelBoxOutboxMuleAction>());
```

SquirrelBox storage providers are configured from the builder returned by `AddSquirrelBox`.
For EF Core, call `UseEntityFramework<TDbContext>()` after registering the application
`DbContext`. SquirrelBox augments the registered `DbContextOptions<TDbContext>`
automatically; your application `DbContext` does not need SquirrelBox `DbSet` properties,
`OnModelCreating` changes, or model builder calls.

Use `UseInMemory()` instead of EF for tests, samples, and local development.

```csharp
using SquirrelBox.InMemory;

services
    .AddSquirrelBox()
    .UseInMemory();
```

Storage providers are intentionally exposed through `AddSquirrelBox()` instead of standalone
`IServiceCollection` methods. If older code registered storage separately, move the provider
call into the SquirrelBox chain:

```csharp
services
    .AddSquirrelBox()
    .UseEntityFramework<AppDbContext>();
```

The EF provider is closed by default and extensible by registration. Applications never call
SquirrelBox model builders from `OnModelCreating`; configure table/schema, ULID storage, and
entity-level details in the provider callback instead. The default ULID storage is `char(26)`-
style text. SQL Server hosts can opt into compact `binary(16)` storage:

```csharp
services
    .AddSquirrelBox()
    .UseEntityFramework<AppDbContext>(ef =>
    {
        ef.UseSchema("integration");
        ef.UseSqlServerDefaults(sql => sql.StoreUlidsAsBinary16());
    });
```

## Inbox

The inbox pattern identifies incoming work by:

```text
Source + Operation + IdempotencyKey
```

Basic usage:

```csharp
var open = await inbox.OpenOrContinueAsync(
    InboxOpenRequest.For(
        source: "http",
        operation: "POST /orders",
        idempotencyKey: "client-key-1",
        payload: request),
    cancellationToken);

if (!open.Accepted)
    return;

try
{
    await handler.Handle(request, cancellationToken);
    await inbox.CompleteCurrentAsync(cancellationToken: cancellationToken);
}
catch (Exception ex)
{
    await inbox.FailCurrentAsync(ex, cancellationToken);
    throw;
}
```

Entries use ULID ids and move through `Started`, `Completed`, `Failed`, and `Expired`.
By default, idempotency is a time window. `DefaultEntryLifetime` is 24 hours unless you
override it. Expired entries and failed entries can be opened again, so a failed request
does not poison the same payload forever. Completed entries only block forever when the
entrypoint explicitly selects `InboxCompletedLockMode.Forever`.

### Identity Metadata

SquirrelBox now tracks two identity layers for every inbox open attempt:

```text
Operation identity: IdempotencyKey + CorrelationId
Attempt identity:   AttemptId + TraceId
```

An idempotency key keeps the same correlation id for its protected operation. If the first
request/message does not provide either value, SquirrelBox can compute the idempotency key
from the semantic payload hash and generate the correlation id. Later duplicates that
produce the same idempotency key return the original correlation id, while each duplicate
open attempt receives a new attempt id and trace id. A resolver can intentionally reuse that
correlation id across other related operations without reusing their idempotency keys.

```csharp
var identity = inbox.LastContext?.Identity;

var operationKey = identity?.Operation.IdempotencyKey.Value;
var correlationId = identity?.Operation.CorrelationId.Value;
var attemptId = identity?.Attempt.AttemptId.Value;
var traceId = identity?.Attempt.TraceId.Value;
```

Services in the current request/message scope can also inject `ISquirrelBoxIdentityAccessor`
to read the current accepted identity. The default factories are replaceable:

```csharp
services.AddSingleton<ICorrelationIdFactory, MyCorrelationIdFactory>();
services.AddSingleton<ITraceIdFactory, MyTraceIdFactory>();
services.AddSingleton<IAttemptIdFactory, MyAttemptIdFactory>();

services.AddSquirrelBox();
```

Register custom factories before `AddSquirrelBox()` or replace the service descriptor explicitly.

### Async Correlation Resolution

Factories create terminal fallback values. When a correlation id must be recovered from
application state, register one or more scoped `ICorrelationIdResolutionStrategy`
implementations instead. Strategies are transport-neutral and receive the source,
operation, effective idempotency key, payload, and incoming metadata.

```csharp
public sealed class LegacyCorrelationStrategy(AppDbContext database)
    : ICorrelationIdResolutionStrategy
{
    public string Name => "legacy-request-database";
    public int Order => 100;

    public async ValueTask<CorrelationIdResolutionResult> TryResolveAsync(
        InboxIdentityFactoryContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.Payload is not LegacyRequest request)
            return CorrelationIdResolutionResult.NotApplicable;

        var correlationId = await database.LegacyRequests
            .Where(row => row.LegacyId == request.LegacyId)
            .Select(row => row.CorrelationId)
            .SingleOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(correlationId)
            ? CorrelationIdResolutionResult.NotFound
            : CorrelationIdResolutionResult.Resolved(correlationId);
    }
}
```

Register strategies directly with normal DI. Scoped lifetime allows a strategy to consume
the application's scoped `DbContext`; SquirrelBox does not require changes to that context.

```csharp
services.AddScoped<ICorrelationIdResolutionStrategy, LegacyCorrelationStrategy>();

services.AddSquirrelBox(options =>
{
    options.AddInboxPolicy("legacy-related", policy =>
        policy.CorrelationIdResolutionMode =
            CorrelationIdResolutionMode.ResolveRequired);
});
```

Resolution always prefers an incoming correlation id. `FactoryOnly` preserves the original
behavior, `ResolveThenGenerate` evaluates strategies in `Order` and falls back to
`ICorrelationIdFactory`, and `ResolveRequired` rejects with `MissingCorrelationId` when no
strategy can recover the relationship. Strategy failures propagate instead of silently
creating a different correlation id. Selection precedence is entrypoint override, named
core policy, then `DefaultCorrelationIdResolutionMode`.

The strategy name is persisted as `squirrelbox:correlation-id-resolver`, and resolved values
use `SquirrelBoxMetadataValueSource.Resolved`. Deferred execution, outbox publication, HTTP
response headers, and messaging metadata then carry the stored correlation id normally.

## Declared Operations

Declared operations are the durable-safe path for switching HTTP or other synchronous entry points between inline and deferred execution.

```csharp
public sealed class CreateOrderOperation
    : SquirrelBoxOperation<CreateOrderRequest, OrderCreated>
{
    protected override async ValueTask<OrderCreated> ExecuteAsync(
        CreateOrderRequest request,
        SquirrelBoxOperationContext context,
        CancellationToken cancellationToken)
    {
        var service = context.Services.GetRequiredService<IOrderService>();
        return await service.CreateAsync(request, cancellationToken);
    }
}
```

Invoke from an endpoint:

```csharp
var result = await operations
    .ExecuteAsync<CreateOrderOperation, CreateOrderRequest, OrderCreated>(
        request,
        cancellationToken);

if (result.Deferred)
    return Results.Accepted($"/inbox/{result.Context.Entry.Id}");

if (result.Executed)
    return Results.Created($"/orders/{result.Result.Id}", result.Result);

return Results.Conflict(result.Decision);
```

When execution is deferred, SquirrelBox stores the inbox entry first, schedules a Mule durable action, and completes/fails the inbox later from a worker scope. Deferred retry behavior is part of the selected inbox policy:

```csharp
options.AddInboxPolicy("orders-deferred", policy =>
{
    policy.ExecutionMode = InboxExecutionMode.Deferred;
    policy.Deferred.Lane = "orders-deferred";
    policy.Deferred.MaxAttempts = 5;
    policy.Deferred.Delay = TimeSpan.FromSeconds(5);
    policy.Deferred.MaxDelay = TimeSpan.FromMinutes(1);
    policy.Deferred.Backoff = InboxRetryBackoff.Exponential;
    policy.Deferred.JitterRatio = 0.10;
    policy.Deferred.InProgressTimeout = TimeSpan.FromMinutes(15);
});
```

While Mule still has attempts available, SquirrelBox marks the inbox entry as `Retrying`.
Only the terminal Mule failure marks the entry as `Failed`. Normal `EntryLifetime` controls
the duplicate window for terminal entries; active entries stay in progress until they
complete/fail or pass the configured `InProgressTimeout`.

The sample project includes deferred HTTP endpoints for active duplicate blocking,
transient retry completion, terminal retry failure/reopen, and Pigeon deferred consumption.
It also demonstrates HTTP payload windows: expired completed entries can execute again,
while `InboxCompletedLockMode.Forever` replays the original completed response instead of
running the operation again.

## Outbox

The outbox pattern persists outgoing work before it is delivered by a transport.

```csharp
var envelope = await outbox.EnqueueAsync(new OutboxEnqueueRequest
{
    Transport = "pigeon",
    Operation = "orders.created",
    Destination = "orders",
    Payload = new OrderCreated(orderId),
    CorrelationId = correlationId
}, cancellationToken);
```

SquirrelBox stores an `OutboxEnvelope` with:

```text
Ulid Id
Transport
Operation
Destination
PayloadType
Payload
Headers
Metadata
CorrelationId
Status
```

Mule later executes `squirrelbox.outbox.publish.v1`, loads the envelope by ULID, resolves the matching `IOutboxTransportPublisher`, and marks the envelope as `Published` or `Failed`.
Each publish attempt is also recorded as an `OutboxAttempt` so dashboards and diagnostics can
show publishing, published, failed, and discarded attempts with trace ids and failures.

Custom publisher:

```csharp
public sealed class MyPublisher : IOutboxTransportPublisher
{
    public string Transport => "my-transport";

    public async ValueTask<OutboxPublishResult> PublishAsync(
        OutboxEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        await client.SendAsync(envelope.Payload, cancellationToken);
        return OutboxPublishResult.Success;
    }
}
```

By default, outbox payload types are persisted as compact CLR full names instead of long
assembly-qualified strings. Hosts that need stable aliases can replace the resolver:

```csharp
services.AddSingleton<IOutboxPayloadTypeNameResolver, MyOutboxPayloadTypeNameResolver>();
services.AddSquirrelBox();
```

## Profiles

Inbox fingerprints and outbox profiles are discovered from scanned assemblies.

```csharp
public sealed class OrdersFingerprintProfile : InboxFingerprintProfile
{
    public override void Configure(InboxFingerprintProfileBuilder builder)
    {
        builder.For<CreateOrderRequest>()
            .Use(request => new
            {
                request.CustomerId,
                request.ExternalOrderId,
                request.Amount
            });
    }
}
```

Outbox profiles can customize how enqueue requests become durable envelopes without adding noisy fluent configuration.

## ASP.NET Core

Add HTTP idempotency:

```csharp
using SquirrelBox.AspNetCore;

services.AddSquirrelBoxAspNetCore(options =>
{
    options.RequestHeaderNames.Clear();
    options.RequestHeaderNames.Add("Idempotency-Key");
    options.ResponseHeaderName = "Idempotency-Key";
    options.CaptureCompletedResponses = true;
    options.ReplayCompletedResponses = true;
});

app.UseSquirrelBox();
```

`UseSquirrelBox()` is not a global idempotency switch. A request is protected only when the
endpoint explicitly opens SquirrelBox, for example with `[SquirrelBoxInbox]`,
`.WithSquirrelBoxInbox()`, or `HttpContext.OpenSquirrelBoxAsync(...)`. Sending an
`Idempotency-Key` header to an unmarked endpoint does not activate inbox protection.

HTTP responses include the effective idempotency key, correlation id, attempt id, and trace id.
When the request uses a configured alternate header such as `X-Idempotency-Key` or
`X-Correlation-Id`, SquirrelBox propagates the same header name back. Computed keys use the
configured default response/request header name.

Entrypoints trust incoming idempotency and correlation values by default. An endpoint that owns
its canonical identity can ignore those values, recompute the key with its payload fingerprint,
and resolve or generate correlation locally:

```csharp
[HttpPost("canonical-orders")]
[SquirrelBoxInbox(
    IdempotencyKeyResolutionMode = InboxIdempotencyKeyResolutionMode.RecomputeFromPayload,
    CorrelationIdInputMode = InboxCorrelationIdInputMode.IgnoreIncoming)]
public IActionResult CreateCanonicalOrder(CreateOrderRequest request) => Ok();
```

`RecomputeFromPayload` uses the configured `InboxFingerprintProfile` and requires a bound payload.
It deliberately ignores an incoming key even when payload-hash fallback is otherwise disabled.
`IgnoreIncoming` only controls the correlation input: the configured
`CorrelationIdResolutionMode` still decides whether strategies must resolve a value or the factory
may generate one. Responses contain the effective computed/resolved values, never the ignored ones.

The same behavior can be selected globally when every unconfigured operation should own its
canonical identity. Operation and named-policy settings take precedence over these defaults:

```csharp
services.AddSquirrelBox(options =>
{
    options.DefaultIdempotencyKeyResolutionMode =
        InboxIdempotencyKeyResolutionMode.RecomputeFromPayload;
    options.DefaultCorrelationIdInputMode =
        InboxCorrelationIdInputMode.IgnoreIncoming;
});
```

For MVC controllers, add `[SquirrelBoxInbox]` to the action that receives the bound DTO:

```csharp
[HttpPost("orders")]
[SquirrelBoxInbox]
public async Task<ActionResult> Create(CreateOrderRequest request, CancellationToken cancellationToken)
{
    var result = await operations.ExecuteAsync<CreateOrderOperation, CreateOrderRequest, OrderSnapshot>(
        request,
        cancellationToken);

    return result.Executed
        ? Created($"/orders/{result.Result.Id}", result.Result)
        : Conflict(result.Decision);
}
```

The attribute is method-only and reads the `request` action argument by default. Use
`[SquirrelBoxInbox("payload")]` when the DTO parameter has a different name. The same
attribute can select a named policy, entrypoint TTL, or completed-lock behavior:

```csharp
[HttpPost("payments")]
[SquirrelBoxInbox(TtlSeconds = 86_400, CompletedLock = InboxCompletedLockMode.Forever)]
public async Task<ActionResult> CreatePayment(CreatePaymentRequest request)
{
    // ...
}
```

An MVC entrypoint can also select correlation resolution directly:

```csharp
[HttpPost("legacy/b")]
[SquirrelBoxInbox(CorrelationIdResolutionMode = CorrelationIdResolutionMode.ResolveRequired)]
public IActionResult ContinueLegacyFlow(LegacyRequest request) => Ok();
```

MVC actions can also declare deferred entrypoint settings directly:

```csharp
[HttpPost("orders/deferred")]
[SquirrelBoxInbox(
    Policy = "orders-deferred",
    DeferExecution = true,
    DeferredLane = "orders-deferred",
    RetryMaxAttempts = 3,
    RetryDelaySeconds = 2,
    RetryBackoff = InboxRetryBackoff.Exponential,
    InProgressTimeoutSeconds = 600)]
public async Task<ActionResult> CreateDeferred(CreateOrderRequest request)
{
    var result = await operations.ExecuteAsync<CreateOrderOperation, CreateOrderRequest, OrderSnapshot>(
        request,
        HttpContext.RequestAborted);

    return result.Deferred
        ? Accepted($"/inbox/{result.Context.Entry.Id}", result.Context.Entry.Id)
        : Created($"/orders/{result.Result.Id}", result.Result);
}
```

For Minimal APIs, attach the endpoint filter:

```csharp
app.MapPost("/orders/computed-key", async (
    CreateOrderRequest request,
    ISquirrelBoxOperationService operations,
    CancellationToken cancellationToken) =>
{
    var result = await operations.ExecuteAsync<CreateOrderOperation, CreateOrderRequest, OrderSnapshot>(
        request,
        cancellationToken);

    return result.Executed
        ? Results.Created($"/orders/{result.Result.Id}", result.Result)
        : Results.Conflict(result.Decision);
})
.WithSquirrelBoxInbox();
```

Minimal APIs can configure the same policy data inline:

```csharp
app.MapPost("/orders/window", HandleOrder)
   .WithSquirrelBoxInbox(options =>
   {
       options.EntryLifetime = TimeSpan.FromMinutes(30);
   });

app.MapPost("/payments", HandlePayment)
   .WithSquirrelBoxInbox(options =>
   {
       options.PolicyName = "payments";
       options.CompletedLock = InboxCompletedLockMode.Forever;
   });

app.MapPost("/legacy/b", HandleLegacyRequest)
   .WithSquirrelBoxInbox(options =>
       options.CorrelationIdResolutionMode =
           CorrelationIdResolutionMode.ResolveRequired);

app.MapPost("/canonical-orders", HandleOrder)
   .WithSquirrelBoxInbox(options =>
   {
       options.IdempotencyKeyResolutionMode =
           InboxIdempotencyKeyResolutionMode.RecomputeFromPayload;
       options.CorrelationIdInputMode = InboxCorrelationIdInputMode.IgnoreIncoming;
   });

app.MapPost("/orders/deferred", HandleDeferredOrder)
   .WithSquirrelBoxInbox(options =>
   {
       options.PolicyName = "orders-deferred";
       options.ExecutionMode = InboxExecutionMode.Deferred;
       options.Deferred.Lane = "orders-deferred";
       options.Deferred.MaxAttempts = 3;
       options.Deferred.Delay = TimeSpan.FromSeconds(2);
       options.Deferred.InProgressTimeout = TimeSpan.FromMinutes(10);
   });
```

Payload-aware endpoints let `UseSquirrelBox()` defer the open step until after model binding.
The filter opens or continues the inbox with the bound DTO, verifies that repeated explicit
keys keep the same payload hash, and reuses the middleware response behavior for replay and
conflict responses.

SquirrelBox 4.0 renamed the payload-aware HTTP API to make the intent explicit:

```text
[SquirrelBoxPayload]      -> [SquirrelBoxInbox]
.WithSquirrelBoxPayload() -> .WithSquirrelBoxInbox()
```

## Dashboard

Add the event-driven dashboard:

```csharp
using SquirrelBox.AspNetCore.Dashboard;

services.AddSquirrelBoxDashboard(options =>
{
    options.Authentication.RootUser.Username = "admin";
    options.Authentication.RootUser.Password = "<from-secret-store>";
});

app.MapSquirrelBoxDashboard("/squirrelbox");
```

The dashboard:

- Loads initial Inbox/Outbox history from storage.
- Receives live events through Server-Sent Events.
- Does not poll the database.
- Shows Inbox, Outbox, Deferred Work, and live Events.
- Uses the SquirrelBox logo palette.
- Is closed by default: root user, ASP.NET Core auth, or custom auth must be configured.

ASP.NET Core auth mode:

```csharp
services.AddSquirrelBoxDashboard(options =>
{
    options.Authentication.Mode = SquirrelBoxDashboardAuthenticationMode.AspNetCoreAuthentication;
});

app.MapSquirrelBoxDashboard("/squirrelbox")
   .RequireAuthorization("SquirrelBoxDashboard");
```

Custom auth mode:

```csharp
services.AddSingleton<ISquirrelBoxDashboardAuthenticator, MyDashboardAuthenticator>();
services.AddSquirrelBoxDashboard(options =>
{
    options.Authentication.Mode = SquirrelBoxDashboardAuthenticationMode.Custom;
});
```

## Messaging

Use `SquirrelBox.Messaging` when building a transport adapter or orchestration layer. Messaging
inbox is explicit: define policy profiles for the topics, versions, subscriptions, or operations
that should be protected.

```csharp
services.AddSquirrelBoxMessaging(options =>
{
    options.ScanAssemblyContaining<OrdersMessageInboxProfile>();
});
```

```csharp
public sealed class OrdersMessageInboxProfile : InboxMessagePolicyProfile
{
    public override void Configure(InboxMessagePolicyProfileBuilder builder)
    {
        builder
            .ForTopic("orders")
            .Version("1.0.0")
            .Subscription("billing")
            .WithEntryLifetime(TimeSpan.FromHours(12));

        builder
            .ForTopic("payments")
            .WithCompletedLock(InboxCompletedLockMode.Forever);

        builder
            .ForTopic("canonical.orders")
            .WithIdempotencyKeyResolution(
                InboxIdempotencyKeyResolutionMode.RecomputeFromPayload)
            .WithCorrelationIdInput(
                InboxCorrelationIdInputMode.IgnoreIncoming);

        builder
            .Match(
                topic: "legacy.related",
                version: "1.0.0",
                subscription: "legacy-consumer",
                operation: "continue")
            .WithCorrelationIdResolution(
                CorrelationIdResolutionMode.ResolveRequired);
    }
}
```

Messaging applies these modes after reading the structured `SquirrelBoxMetadata` section. The
effective computed key and locally resolved correlation id are written back as one structured
metadata section for replies and subsequent publishes. Pigeon requires no adapter-specific
configuration beyond the normal SquirrelBox integration.

Then open from the adapter or orchestration layer:

```csharp
var result = await messages.OpenAsync(new InboxMessageContext
{
    Transport = "rabbitmq",
    Topic = "orders",
    Version = "1.0.0",
    Subscription = "billing",
    Operation = "created",
    MessageId = messageId,
    Payload = payload,
    Metadata = metadata
});

if (!result.Enabled)
{
    await consumer.Handle(payload, cancellationToken);
    return;
}

if (result.ShouldExecute)
{
    await consumer.Handle(payload, cancellationToken);
    await inbox.CompleteCurrentAsync(cancellationToken: cancellationToken);
}

messages.AttachEffectiveKey(replyMetadata);
```

The default operation shape is:

```text
topic:version/subscription/operation
```

`AttachEffectiveKey` writes the complete SquirrelBox identity as one structured metadata section:

```json
{
  "SquirrelBoxMetadata": {
    "idempotencyKey": "orders:...",
    "correlationId": "01K...",
    "traceId": "01K...",
    "attemptId": "01K..."
  }
}
```

Messaging adapters read only the `SquirrelBoxMetadata` section for SquirrelBox identity propagation.
Broker metadata such as `message-id` can still be used as a fallback idempotency source when configured,
and payload hashing remains the final fallback when enabled.

Adapters can use `ISquirrelBoxMessageMetadataEnricher` directly when they need to attach the
current identity to replies, orchestration metadata, or outgoing messages without depending on
Pigeon.

## Pigeon

`SquirrelBox.Messaging.Pigeon` targets Pigeon 4.2.0 and integrates with consume, publish, and terminal-decision observation.

```csharp
services.AddSquirrelBoxMessaging(options =>
{
    options.ScanAssemblyContaining<OrdersMessageInboxProfile>();
});

services.AddSquirrelBoxPigeon(options =>
{
    options.Transport = "pigeon";
    options.EnableOutbox = true;
});
```

Consume:

- Decision interceptor opens the inbox before the consumer handler only when a messaging inbox profile matches the topic/version/subscription/operation.
- Execution interceptor completes or fails inline inbox entries after the handler.
- Deferred replay uses `IPigeonConsumerInvoker`. After successful execution, the interceptor copies reply metadata into the original owning context's `PendingCompletion`; the Mule action persists it when completing the inbox. A completed duplicate therefore retains the original response without running the handler again. Borrowed or replaced contexts do not receive that completion, and failures remain owned by Mule's retry policy.
- Terminal decisions include a typed `PigeonConsumeOutcome`: in-progress duplicates are `Skipped`, completed duplicates are `AlreadyProcessed`, rejected inbox decisions are `Rejected`, and durable scheduling is `Deferred`.
- Rejected outcomes include `PigeonConsumeFailure` with a stable `SquirrelBox.Inbox.{InboxOpenState}` code.
- The complete structured `SquirrelBoxMetadata` section is available to Pigeon observers before broker settlement.

Register an observer when an orchestrator, request/reply adapter, or diagnostics component must react to a terminal inbox decision:

```csharp
var pigeon = services.AddPigeon(configuration, settings =>
{
    settings.UseInMemoryBroker(); // Or another Pigeon transport.
});

pigeon.AddConsumeDecisionObserver<WorkflowDecisionObserver>(
    ObserverFailureBehavior.Fail);

public sealed class WorkflowDecisionObserver : IConsumeDecisionObserver
{
    public async ValueTask ObserveAsync(
        ConsumeDecisionObservation observation,
        CancellationToken cancellationToken = default)
    {
        SquirrelBoxMessageMetadata.TryReadFrom(
            observation.Result.Metadata,
            out var metadata);

        await PublishTerminalCallbackAsync(
            observation.Result.Outcome,
            metadata,
            cancellationToken);
    }
}
```

Pigeon invokes the observer in the active message scope before applying `AckAndSkip`, `Reject`, `Retry`, or `Defer`. With `ObserverFailureBehavior.Fail`, an observer failure prevents the original settlement and requests redelivery when the transport supports it. SquirrelBox does not register an orchestrator-specific observer; the host owns that adapter.

Messaging policies can select core policies or configure deferred retry settings directly:

```csharp
public sealed class OrdersMessageInboxProfile : InboxMessagePolicyProfile
{
    public override void Configure(InboxMessagePolicyProfileBuilder builder)
    {
        builder.Match(topic: "orders.deferred", version: "1.0.0", subscription: "billing")
            .UseCorePolicy("orders-deferred");

        builder.ForTopic("orders.priority")
            .DeferExecution()
            .WithDeferred(deferred =>
            {
                deferred.Lane = "orders-priority";
                deferred.MaxAttempts = 5;
                deferred.Delay = TimeSpan.FromSeconds(1);
                deferred.Backoff = InboxRetryBackoff.Linear;
                deferred.InProgressTimeout = TimeSpan.FromMinutes(5);
            });
    }
}
```

Publish:

- Publish decision interceptor persists Pigeon's prepared `PigeonPublishEnvelope` in SquirrelBox Outbox.
- Pigeon publish is skipped inline after the envelope is durable.
- Outgoing Pigeon envelopes are enriched with a single `SquirrelBoxMetadata` section when a current inbox identity exists.
- Durable Pigeon outbox replay also verifies the serialized `WrappedPayload<T>.Metadata` body and repairs it before publishing when the durable envelope has `SquirrelBoxMetadata` but the body does not.
- Mule later publishes through `IPigeonPublisherInvoker` without rerunning producer interceptors, publish decision interceptors, or Pigeon's internal outbox logic.
- Normal and raw publish flows are supported.

### Durable callbacks

When a consumer publishes a callback through Pigeon's normal producer pipeline, SquirrelBox
persists the callback before the consume execution interceptor marks the inbox entry as completed:

```text
consumer executes
  -> callback enters Pigeon publish pipeline
  -> SquirrelBox persists outbox envelope and Mule action
  -> publish returns Skip
  -> inbox becomes Completed
  -> Mule publishes the callback with retries
```

The host decides which publishes require this guarantee. For example, only callback topics can
be selected without coupling SquirrelBox to an orchestrator:

```csharp
services.AddSquirrelBoxPigeon(options =>
{
    options.EnableOutbox = true;
    options.OutboxPredicate = context =>
        context.Route?.Topic?.EndsWith(".replies", StringComparison.Ordinal) == true;
});
```

If outbox persistence throws, the Pigeon execution interceptor marks the current inline inbox
entry as `Failed`; it is not left completed without a durable callback. If broker publication
fails later, Mule retries the outbox action while the successfully executed inbox entry remains
`Completed`. The callback receiver must therefore process repeated callbacks idempotently.

A completed duplicate produces `AckAndSkip` with `PigeonConsumeOutcomeKind.AlreadyProcessed`.
It does not execute the consumer again and does not synthesize a business response. The original
durable callback remains the authoritative result.

Pigeon currently deserializes a delivery before consume decision interceptors run. A malformed
payload therefore creates no SquirrelBox inbox entry; broker retry/dead-letter handling and any
Pigeon pre-dispatch failure observer own that failure.

## Mule

Register SquirrelBox actions with Mule:

```csharp
services.AddSquirrelBoxMule();
services.AddMule(mule => mule
    .UseInMemory()
    .AddActionsFromAssemblyContaining<SquirrelBoxOutboxMuleAction>()
    .AddActionsFromAssemblyContaining<SquirrelBoxPigeonMuleAction>());
```

SquirrelBox 4 uses Mule 2.0. Durable action ids returned by
`IInboxMuleScheduler.EnqueueCurrentAsync` are `Mule.Ulid`; inbox and outbox entity ids
remain `System.Ulid`.

SquirrelBox attaches durable metadata such as `squirrelbox-inbox-id`, `squirrelbox-outbox-id`, retry policy metadata, and the structured `SquirrelBoxMetadata` section. When an inbox policy configures deferred retries, `AddSquirrelBoxMule()` creates or updates the Mule lane retry policy automatically. User Mule configuration can still override lane behavior by configuring the same lane after SquirrelBox registration.

## Observability

SquirrelBox uses `Microsoft.Extensions.Logging` and emits structured logs from the core inbox,
outbox, messaging, and Pigeon adapters. No payload bodies are logged by default.

Useful categories:

```text
SquirrelBox.DefaultInbox
SquirrelBox.DefaultOutboxService
SquirrelBox.Messaging.DefaultInboxMessageService
SquirrelBox.Messaging.Pigeon.SquirrelBoxPigeonDecisionInterceptor
SquirrelBox.Messaging.Pigeon.SquirrelBoxPigeonOutboxInterceptor
SquirrelBox.Messaging.Pigeon.SquirrelBoxPigeonOutboxPublisher
```

Example `appsettings.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "SquirrelBox": "Information",
      "SquirrelBox.Messaging": "Information",
      "SquirrelBox.Messaging.Pigeon": "Information"
    }
  }
}
```

Warnings are emitted for rejected inbox decisions such as `MissingIdempotencyKey`,
`PayloadConflict`, expired entries, missing messaging metadata, and Pigeon wrapped payload
metadata repairs. Errors are emitted when inbox execution or outbox publication fails.
Every log includes operational metadata such as entry/envelope ids, operation, transport,
topic/version/subscription, idempotency key, correlation id, trace id, and attempt id when
available.

## Sample

Run the sample app:

```bash
dotnet run --project samples/SquirrelBox.Sample/SquirrelBox.Sample.csproj --urls http://127.0.0.1:5188
```

Try:

```bash
curl -i -X POST http://127.0.0.1:5188/orders/inline \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: inline-key-1" \
  -d "{\"customerId\":\"cust-1\",\"externalOrderId\":\"inline-1\",\"amount\":42.5}"

curl -i -X POST http://127.0.0.1:5188/orders/no-inbox \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: ignored-by-unmarked-endpoint" \
  -d "{\"customerId\":\"cust-1\",\"externalOrderId\":\"direct-1\",\"amount\":10.0}"

curl -i -X POST http://127.0.0.1:5188/legacy/a \
  -H "Content-Type: application/json" \
  -d "{\"legacyId\":\"123\",\"value\":\"create\"}"

curl -i -X POST http://127.0.0.1:5188/legacy/b \
  -H "Content-Type: application/json" \
  -d "{\"legacyId\":\"123\",\"value\":\"continue\"}"

curl -i -X POST http://127.0.0.1:5188/orders/window \
  -H "Content-Type: application/json" \
  -d "{\"customerId\":\"cust-2\",\"externalOrderId\":\"window-1\",\"amount\":25.0}"

curl -i -X POST http://127.0.0.1:5188/orders/deferred \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: deferred-key-1" \
  -d "{\"customerId\":\"cust-3\",\"externalOrderId\":\"deferred-1\",\"amount\":99.99}"

curl -i -X POST http://127.0.0.1:5188/pigeon/inline \
  -H "Content-Type: application/json" \
  -d "{\"orderId\":\"pigeon-inline-1\",\"customerId\":\"cust-4\",\"amount\":12.50}"

# Send this request twice. The consumer executes once, the callback is outboxed once,
# and the second delivery is observed as AlreadyProcessed.
curl -i -X POST http://127.0.0.1:5188/pigeon/callback \
  -H "Content-Type: application/json" \
  -d "{\"orderId\":\"callback-1\",\"customerId\":\"cust-5\",\"amount\":18.75}"

curl -i -X POST http://127.0.0.1:5188/pigeon/callback \
  -H "Content-Type: application/json" \
  -d "{\"orderId\":\"callback-1\",\"customerId\":\"cust-5\",\"amount\":18.75}"

curl http://127.0.0.1:5188/pigeon/callbacks
curl http://127.0.0.1:5188/pigeon/decisions

curl -i -X POST http://127.0.0.1:5188/outbox/direct \
  -H "Content-Type: application/json" \
  -d "{\"orderId\":\"audit-1\",\"reason\":\"manual-check\"}"
```

Open the dashboard at `http://127.0.0.1:5188/squirrelbox` with `admin / secret`.

## Testing

The test suite covers:

- Core inbox lifecycle, policies, fingerprints, operation execution, and outbox publication.
- In-memory inbox/outbox storage.
- ASP.NET Core idempotency and dashboard auth/state.
- Messaging and Pigeon consume/publish adapters.
- Pigeon callback durability, outbox persistence ordering, Mule retry, and completed-duplicate acknowledgement.
- Mule deferred inbox and outbox execution.
- EF Core SQL Server e2e tests using Docker.
- Async correlation resolution through scoped application strategies across Core, HTTP, Messaging, and SQL Server.
- A single total coverage badge, with CI independently requiring 100% of executable lines and branches.

Run everything:

```bash
dotnet test SquirrelBox.slnx -c Debug
```
