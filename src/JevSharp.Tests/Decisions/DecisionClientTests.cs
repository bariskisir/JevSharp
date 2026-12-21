using System.Text.Json;
using Microsoft.Extensions.AI;

namespace JevSharp.Tests.Decisions;

/// <summary>Verifies the Microsoft.Extensions.AI decision adapter without network access.</summary>
public sealed class DecisionClientTests
{
    private static readonly DecisionQuestion[] Questions =
    [
        new ChoiceDecisionQuestion("department", [new("billing", "Charges and refunds"), new("technical", "Defects")], "Select a team."),
        new ScoreDecisionQuestion("urgency", [new("routine", "Routine"), new("soon", "Soon"), new("immediate", "Immediate")], "Rate urgency."),
        new BinaryDecisionQuestion("refund_requested", "Was a refund requested?"),
        new BinaryDecisionQuestion("policy_supports_refund", "Does the policy support a refund?", "Duplicate charges", null)
    ];

    /// <summary>Typed state, every question kind, and the Jev wire answers round-trip through a real client.</summary>
    [Fact]
    public async Task Decisions_round_trip_through_the_jev_wire_protocol()
    {
        using (var handler = new StubHandler(Fixtures.Standard))
        {
            using (var http = new HttpClient(handler))
            {
                using (var jev = new JevClient(Fixtures.Options(JevProtocol.TypeSafe), http))
                {
                    using (var client = jev.AsIDecisionClient("jev-1.13.0"))
                    {
                        var response = await client.GetDecisionAsync(new { ticket = "Charged twice" }, questions: Questions);

                        Assert.True(handler.Requests.TryPeek(out var capture));
                        using (var sent = JsonDocument.Parse(capture.Body))
                        {
                            var root = sent.RootElement;
                            Assert.Equal("jev-1.13.0", root.GetProperty("model").GetString());
                            Assert.Equal("Charged twice", root.GetProperty("state").GetProperty("ticket").GetString());
                            var questions = root.GetProperty("questions");
                            Assert.Equal("Charges and refunds", questions.GetProperty("department").GetProperty("criteria").GetProperty("billing").GetString());
                            Assert.Equal("Soon", questions.GetProperty("urgency").GetProperty("criteria")[1].GetString());
                            Assert.Equal("noul", questions.GetProperty("refund_requested").GetProperty("type").GetString());
                            Assert.False(questions.GetProperty("refund_requested").TryGetProperty("criteria", out _));
                            var criteria = questions.GetProperty("policy_supports_refund").GetProperty("criteria");
                            Assert.Equal("Duplicate charges", criteria.GetProperty("true").GetString());
                            Assert.False(criteria.TryGetProperty("false", out _));
                        }

                        Assert.Equal(new[] { "department", "urgency", "refund_requested", "policy_supports_refund" }, response.Answers.Select(a => a.QuestionId));
                        var department = Assert.IsType<ChoiceDecisionAnswer>(response.Answers[0]);
                        Assert.Equal("billing", department.SelectedCandidateId);
                        Assert.Equal(0.8, department.Probabilities.Single(p => p.Id == "billing").Value);
                        Assert.Equal(0.7, department.AdditionalProperties!["confidence"]);
                        var urgency = Assert.IsType<ScoreDecisionAnswer>(response.Answers[1]);
                        Assert.Equal(1.6, urgency.Score);
                        Assert.Equal(0.7, urgency.Probabilities.Single(p => p.Id == "immediate").Value);
                        Assert.Equal(0.6, urgency.AdditionalProperties!["confidence"]);
                        Assert.Equal(0.95, Assert.IsType<BinaryDecisionAnswer>(response.GetAnswer("refund_requested")).TrueProbability);
                        Assert.Equal("jev-1.13.0", response.ModelId);
                        Assert.Equal(120L, response.Usage!.InputTokenCount);
                        Assert.Equal(20L, response.Usage.OutputTokenCount);
                        Assert.Equal(0.00001m, Assert.IsType<JevResponse>(response.RawRepresentation).Usage!.Cost);
                    }
                }
            }
        }
    }

    /// <summary>Text contents become the state and the model resolves from the raw template, options, then default.</summary>
    [Fact]
    public async Task Contents_and_models_map_to_the_jev_request()
    {
        var jev = new FakeJevClient(_ => Answered());
        var providerOptions = JevValue.FromObject(new { gateway = new { order = new[] { "typesafe" } } });
        using (var client = jev.AsIDecisionClient("default-model"))
        {
            var request = new DecisionRequest([Questions[2]]) { Contents = [new TextContent("First"), new TextContent("Second")] };
            await client.GetDecisionAsync(request);
            await client.GetDecisionAsync(request, new() { ModelId = "option-model" });
            await client.GetDecisionAsync(request, new()
            {
                ModelId = "option-model",
                RawRepresentationFactory = _ => new JevRequest("ignored", new Dictionary<string, JevQuestion>())
                {
                    Model = "raw-model",
                    VercelProviderOptions = providerOptions
                }
            });
        }

        Assert.Equal("First\n\nSecond", jev.Requests[0].State.Json.GetString());
        Assert.Equal(new[] { "default-model", "option-model", "raw-model" }, jev.Requests.Select(r => r.Model));
        Assert.Same(providerOptions, jev.Requests[2].VercelProviderOptions);
        Assert.Equal("Was a refund requested?", jev.Requests[2].Questions["refund_requested"].Instructions.Json.GetString());
    }

    /// <summary>Inputs that Jev cannot represent are rejected before any evaluation instead of being dropped.</summary>
    [Fact]
    public async Task Unrepresentable_inputs_are_rejected_before_evaluation()
    {
        var jev = new FakeJevClient(_ => Answered());
        var binary = Questions[2];
        var state = JsonSerializer.SerializeToElement(new { ticket = "Charged twice" });
        var image = new DataContent(new byte[] { 1 }, "image/png");
        using (var client = jev.AsIDecisionClient())
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(new DecisionRequest([binary]) { Contents = [image] }));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(new DecisionRequest([binary]) { State = state, Contents = [new TextContent("More text")] }));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(new DecisionRequest([binary]) { State = JsonSerializer.SerializeToElement(42) }));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(new DecisionRequest([new BinaryDecisionQuestion("image", [image], null, null)]) { State = state }));
            await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(new DecisionRequest([binary])));
        }

        Assert.Empty(jev.Requests);
    }

    /// <summary>Missing answers are unanswered, while mismatched answers fail instead of being misreported.</summary>
    [Fact]
    public async Task Missing_and_mismatched_answers_are_reported()
    {
        using (var client = new FakeJevClient(_ => Answered()).AsIDecisionClient())
        {
            var response = await client.GetDecisionAsync(new DecisionRequest([Questions[1], Questions[2]]) { Contents = [new TextContent("Ticket")] });
            Assert.Equal(DecisionKind.Score, Assert.IsType<UnansweredDecisionAnswer>(response.Answers[0]).Kind);
            Assert.IsType<BinaryDecisionAnswer>(response.Answers[1]);
        }

        using (var client = new FakeJevClient(_ => Answered(("refund_requested", new ChoiceAnswer("billing", null, null)))).AsIDecisionClient())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync(new DecisionRequest([Questions[2]]) { Contents = [new TextContent("Ticket")] }));
        }

        var outOfRange = new Dictionary<string, double> { ["3"] = 1 };
        using (var client = new FakeJevClient(_ => Answered(("urgency", new ScoreAnswer(1, outOfRange, null, null)))).AsIDecisionClient())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync(new DecisionRequest([Questions[1]]) { Contents = [new TextContent("Ticket")] }));
        }
    }

    /// <summary>The inner client stays reachable, JevSharp errors propagate, and disposal leaves the caller's client open.</summary>
    [Fact]
    public async Task Services_errors_and_ownership_follow_the_contract()
    {
        var failure = new JevInvalidResponseException("TypeSafe", 1);
        var jev = new FakeJevClient(_ => throw failure);
        var client = jev.AsIDecisionClient();
        Assert.Same(jev, client.GetService(typeof(IJevClient)));
        Assert.Null(client.GetService(typeof(IJevClient), "key"));
        var thrown = await Assert.ThrowsAsync<JevInvalidResponseException>(() => client.GetDecisionAsync(new DecisionRequest([Questions[2]]) { Contents = [new TextContent("Ticket")] }));
        Assert.Same(failure, thrown);
        client.Dispose();
        Assert.False(jev.Disposed);
    }

    /// <summary>Builds a response with the given answers, defaulting to one refund answer.</summary>
    private static JevResponse Answered(params (string Id, JevAnswer Answer)[] answers)
    {
        if (answers.Length == 0)
        {
            answers = [("refund_requested", new NoulAnswer(0.9))];
        }

        return new() { Answers = answers.ToDictionary(a => a.Id, a => a.Answer).AsReadOnly(), RequestedModel = "jev-1.13.0" };
    }
}
