# Pipeline Behaviors

- [Overview](#overview)
- [Defining a behavior](#defining-a-behavior)
- [Registration](#registration)
- [Unified across message types](#unified-across-message-types)
- [Per-type filtering](#per-type-filtering)
- [Behaviors and retried dispatches](#behaviors-and-retried-dispatches)
- [Inbound checks and the wire preflight](#inbound-checks-and-the-wire-preflight)

## Overview

Pipeline behaviors wrap dispatch calls with cross-cutting concerns like logging, authorization, or timing. They form a chain: each behavior calls `next()` to continue or short-circuits by returning early. First registered is outermost.

- Retry, circuit breaking and timeouts come ready-made as a behavior in `Conduit.NET.Resilience`: see [Resilience](resilience.md).
- Tracing and metrics are built in and need no behavior: see [Observability](observability.md).

## Defining a behavior

```csharp
using Conduit.Middleware;
using Microsoft.Extensions.Logging;

public class LoggingBehavior<TRequest, TResult>(
    ILogger<LoggingBehavior<TRequest, TResult>> logger)
    : IPipelineBehavior<TRequest, TResult>
{
    public async Task<TResult> HandleAsync(
        TRequest request,
        Func<Task<TResult>> next,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("Handling {RequestType}", typeof(TRequest).Name);
        var result = await next();
        logger.LogInformation("Handled {RequestType}", typeof(TRequest).Name);
        return result;
    }
}
```

Call `next()` to continue down the pipeline. Skip it to short-circuit.

## Registration

Register behaviors inside `AddConduit` with the open generic type:

```csharp
builder.Services.AddConduit(conduit =>
{
    conduit.AddPipeline(typeof(LoggingBehavior<,>));
    conduit.AddPipeline(typeof(AuthorizationBehavior<,>));
});
```

Order matters. First registered is outermost:

```
LoggingBehavior (enter)
  AuthorizationBehavior (enter)
    Validate()
    Handler
  AuthorizationBehavior (exit)
LoggingBehavior (exit)
```

## Unified across message types

The same `IPipelineBehavior<TRequest, TResult>` wraps commands, queries, and events. There is no separate event behavior interface.

For void commands and events, `TResult` is `object` and the pipeline returns `Unit.Value`. Your behavior does not need to care about this. Call `next()` and return the result.

## Per-type filtering

Behaviors are registered globally. To apply logic selectively, filter inside the behavior:

```csharp
public class AuthorizationBehavior<TRequest, TResult>(ICurrentUser user) : IPipelineBehavior<TRequest, TResult>
{
    public Task<TResult> HandleAsync(
        TRequest request,
        Func<Task<TResult>> next,
        CancellationToken cancellationToken)
    {
        if (request is ICommand && !user.CanWrite)
        {
            throw new ForbiddenException("Read-only users cannot run commands.");
        }

        return next();
    }
}
```

Check `typeof(TRequest)`, cast to an interface, look for attributes. If the behavior does not apply, call `next()` and pass through.

A behavior does not call the message's `Validate()`: dispatch runs it after every behavior, so a behavior that refuses, like the one above, refuses before the input is validated ([Validate()](core-concepts.md#validate)).

## Behaviors and retried dispatches

When the host registers a [dispatch retry policy](dispatch-retry.md), a behavior runs once **per attempt**, and every behavior and the handler of an attempt resolve from that attempt's own scope. A behavior that logs or times a dispatch sees each attempt separately; `DispatchAttempt.Current` (its `Number` and `MaxAttempts`) says which one. A behavior is never shared across attempts through the scope, only through singletons or `AsyncLocal` state.

## Inbound checks and the wire preflight

A host sometimes needs to know whether the wire would admit a request without running it: a batch endpoint that judges each item before it starts any, say. `ConduitRuntime.PreflightWireRequestAsync(contractName, payload, services, cancellationToken)` answers that. It returns a `WirePreflightResult(bool Admitted, DispatchError? Refusal)`:

| Result | Meaning |
|---|---|
| `(true, null)` | admitted: every gate passed, and either the payload read as the contract and every inbound check ran through, or the contract is routed to another endpoint, which is admitted unread and unchecked (step 2 below) |
| `(false, error)` | refused: `error` is what the wire would answer, a `ConduitException`'s code and data, a translator's refusal (`IWireExceptionTranslator`), or an unexpected failure as `InternalError` with its reference |
| `(false, null)` | an `IInboundInterceptor` gate discarded the request, which the wire answers with no error and no data |

Nothing escapes as an exception.

**Marking a check.** A pipeline behavior takes part in the preflight only if it also implements the marker `Conduit.Middleware.IInboundCheckBehavior`:

```csharp
public class AuthorizationBehavior<TRequest, TResult>(ICurrentUser user)
    : IPipelineBehavior<TRequest, TResult>, IInboundCheckBehavior
{
    public Task<TResult> HandleAsync(TRequest request, Func<Task<TResult>> next, CancellationToken cancellationToken)
    {
        // Judges only: calls next() or throws a refusal; writes nothing the request depends on.
        return next();
    }
}
```

The marker is a promise that the behavior only judges whether the request may run. An authorization check qualifies. A transaction, an audit, or a behavior that shapes the request does not, and must not carry it. The preflight reads the marker from the registered pipeline types, so a check added to the pipeline anywhere counts without further wiring.

**What the preflight runs**, in order:

1. The host's `IInboundInterceptor` [gates](security.md#gates-iinboundinterceptor), through the same gate loop the wire uses (`TypeFilterInterceptor` is one).
2. If the contract is routed to another endpoint: stop and admit. The wire forwards a routed request unread, so its checks belong to the receiving host.
3. The read: the contract is found by name among the registry's commands and queries and read from the payload with `DeserializeWire`, exactly as the wire reads it.
4. Every pipeline behavior that is an `IInboundCheckBehavior`, in the pipeline's order, closed over the contract's own result type as dispatch closes them, around a step that does nothing.

**What it never runs:** the handler, any pipeline behavior that is not an inbound check, and the contract's own `Validate()` (dispatch runs it after every behavior: [Validate()](core-concepts.md#validate)). A name the registry does not list as a command or query is answered as the wire answers an unknown type: a `BadRequest` refusal ([Error Handling](error-handling.md#unhandled-exceptions)).

**It records nothing.** The gates run under no `MessageContext`, as for a wire request no transport identified, so an inbox gate records nothing. The checks run in a fresh context with no observer attached, so nothing is audited. That context carries the caller's `Properties`, so a check that reads the caller from them (the user id an `IDispatchContextEnricher` stamped, say) judges the same caller the wire would. The caller's context is current again when it returns. It starts no transaction and no retry attempt.

---

Previous: [TypeScript Client](transports/typescript-client.md) | [Home](../README.md) | Next: [Resilience](resilience.md)
