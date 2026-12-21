# Microsoft.Extensions.AI decisions

`AsIDecisionClient` exposes any `IJevClient` as an `IDecisionClient` from `Microsoft.Extensions.AI.Abstractions`. Code written against that interface can then use Jev without referencing JevSharp types. The interface is experimental (diagnostic `MEAI001`), so this adapter is experimental too and may change when the abstraction changes.

```csharp
#pragma warning disable MEAI001
using JevSharp.Core.Clients;
using JevSharp.Core.Configuration;
using Microsoft.Extensions.AI;

using var jev = new JevClient(new JevClientOptions().UseTypeSafe(apiKey));
using IDecisionClient decisions = jev.AsIDecisionClient();

var response = await decisions.GetDecisionAsync(
    new { ticket = "I was charged twice for the same order." },
    questions:
    [
        new ChoiceDecisionQuestion("department", [new("billing", "Charges and refunds"), new("technical", "Defects")], "Select a team."),
        new ScoreDecisionQuestion("urgency", [new("routine", "Routine"), new("soon", "Soon"), new("immediate", "Immediate")], "Rate urgency."),
        new BinaryDecisionQuestion("refund_requested", "Was a refund requested?")
    ]);

if (response.GetAnswer("department") is ChoiceDecisionAnswer department)
{
    Console.WriteLine(department.SelectedCandidateId);
}
```

## Typed decisions

With the `Microsoft.Extensions.AI` package, a `DecisionDefinition<T>` builds the questions from a record and binds the answers back to it. Enum members become choice candidate IDs, and `[Description]` attributes become instructions and candidate descriptions.

```csharp
var definition = DecisionDefinition<TicketDecision>.Create(builder =>
{
    builder.Choice(result => result.Department);
    builder.BinaryProbability(result => result.RefundProbability, "Was a refund requested?");
    builder.ExpectedScore(result => result.Urgency,
    [
        new("routine", "Can wait for normal processing."),
        new("soon", "Should be handled today."),
        new("immediate", "Needs immediate attention."),
    ]);
});

DecisionResponse<TicketDecision> response = await decisions.GetDecisionAsync(
    new { ticket = "I was charged twice for the same order." }, definition);

TicketDecision decision = response.Result;
Console.WriteLine($"{decision.Department}, refund {decision.RefundProbability:P0}, urgency {decision.Urgency:F2}");

public sealed record TicketDecision(
    [Description("Which team should handle the ticket?")] Department Department,
    double RefundProbability,
    double Urgency);

public enum Department
{
    [Description("Charges and refunds.")] Billing,
    [Description("Product defects.")] Technical,
}
```

`response.Answers` still holds the underlying answers, including each `JevAnswer` in `RawRepresentation`.

## Dependency injection

`AddJev` registers `IJevClient`; register the decision client from it. The container owns the Jev client, and disposing the decision client never disposes it.

With the `Microsoft.Extensions.AI` package, `AddDecisionClient` registers the client and returns a builder for middleware such as logging:

```csharp
builder.Services.AddJev(options => options.UseTypeSafe(apiKey));
builder.Services.AddDecisionClient(sp => sp.GetRequiredService<IJevClient>().AsIDecisionClient())
    .UseLogging();
```

With only `Microsoft.Extensions.AI.Abstractions`, which JevSharp already references, register it directly:

```csharp
builder.Services.AddSingleton<IDecisionClient>(sp => sp.GetRequiredService<IJevClient>().AsIDecisionClient());
```

## Mapping

| Microsoft.Extensions.AI | Jev |
|---|---|
| `DecisionRequest.State` | `state` (JSON string, object, or array) |
| `DecisionRequest.Contents` (text only, without `State`) | `state` string; multiple items are joined with a blank line |
| `BinaryDecisionQuestion` | `noul`; true and false descriptions become `criteria` when present |
| `ChoiceDecisionQuestion` | `choice`; candidate IDs become criteria keys |
| `ScoreDecisionQuestion` | `score`; levels become ordered criteria and probabilities are keyed by level ID |
| `DecisionOptions.ModelId` | `model`, after a `JevRequest.Model` from `RawRepresentationFactory` and before the `AsIDecisionClient` default |
| `DecisionOptions.RawRepresentationFactory` returning a `JevRequest` | Supplies `Model` and `VercelProviderOptions` |
| Answer `confidence` | `AdditionalProperties["confidence"]` |
| `JevResponse.Model` and input/output tokens | `ModelId` and `Usage` |

Each answer's `RawRepresentation` is its `JevAnswer`, and the response's `RawRepresentation` is the `JevResponse`, including cost, warnings, and provider metadata. A question without an answer becomes `UnansweredDecisionAnswer`. `GetService(typeof(IJevClient))` returns the wrapped client.

## Limits

Inputs Jev cannot represent throw `NotSupportedException` before any request is sent: non-text contents, instructions, or descriptions; contents combined with `State`; state that is a JSON number, boolean, or null; choice questions with more than 255 candidates; and score questions outside two to ten levels. JevSharp exceptions such as `JevApiException` and `JevInvalidResponseException` propagate unchanged.
