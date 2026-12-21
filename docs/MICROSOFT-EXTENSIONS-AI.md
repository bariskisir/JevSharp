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

Typed decision helpers in the `Microsoft.Extensions.AI` package work on top of the same client.

## Dependency injection

`AddJev` registers `IJevClient`; register the decision client from it. The container owns the Jev client, and disposing the decision client never disposes it.

```csharp
builder.Services.AddJev(options => options.UseTypeSafe(apiKey));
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
